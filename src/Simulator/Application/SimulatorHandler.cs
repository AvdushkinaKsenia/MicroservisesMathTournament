using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using MathTournament.Contracts;

namespace MathTournament.Simulation;

internal sealed partial class SimulatorHandler(SimulatorDb db, SimulatorSettings settings, SimulatorJuryClient juryClient, TimeProvider time)
{
    internal void Recover()
    {
        using var session = db.Open(write: true);
        foreach (var id in session.List("SELECT DISTINCT tournament FROM receipts WHERE status='pending'", x => x.GetString(0)))
            Drain(session, id);
        session.Commit();
    }

    internal void Receive(EventEnvelope<JsonElement> item)
    {
        SimWire.Require(item.Producer == "tournament", "producer_forbidden", 403);
        var tournamentOnly = item.Type is TournamentStartedForSimulator.MessageType or DemoTournamentOwnership.MessageType
            or TournamentResultMessage.TournamentCompleted;
        var version = item.Type switch
        {
            PreparationMessage.ReserveForms => 2,
            TournamentStartedForSimulator.MessageType or DemoTournamentOwnership.MessageType or
            PreparationMessage.ReleaseForms or GameStartedForForms.MessageType or GameStartedForSimulator.MessageType or
            TournamentResultMessage.SolutionsClosed or TournamentResultMessage.AppealsClosed or TournamentResultMessage.TournamentCompleted => 1,
            _ => throw new SimRejection(403, "type_forbidden")
        };
        SimWire.Require(Guid.TryParseExact(item.Id, "N", out var id) && id != Guid.Empty && item.Version == version &&
            SimWire.Key(item.TournamentId) && item.CorrelationId == item.TournamentId &&
            (tournamentOnly ? item.GameId is null : SimWire.Key(item.GameId)) &&
            item.OccurredAt != default && item.OccurredAt.Offset == TimeSpan.Zero, "bad_envelope");

        using var session = db.Open(write: true);
        var envelope = JsonSerializer.Serialize(item, SimWire.Json);
        var old = session.One("SELECT envelope FROM receipts WHERE id=$id", r => r.GetString(0), ("id", item.Id));
        if (old is not null)
        {
            using var first = JsonDocument.Parse(old);
            using var next = JsonDocument.Parse(envelope);
            var same = JsonElement.DeepEquals(first.RootElement, next.RootElement);
            SimulatorMetrics.Inbox.Add(1, new KeyValuePair<string, object?>("result", same ? "duplicate" : "conflict"));
            SimWire.Require(same, "event_id_conflict", 409);
            return;
        }

        session.Exec("INSERT INTO receipts(id,tournament,envelope) VALUES($id,$t,$json)",
            ("id", item.Id), ("t", item.TournamentId), ("json", envelope));
        Drain(session, item.TournamentId);
        session.Commit();
    }

    private void Drain(SimSession session, string tournament)
    {
        bool progressed;
        do
        {
            progressed = false;
            var rows = session.List("SELECT envelope FROM receipts WHERE tournament=$t AND status='pending' ORDER BY rowid",
                row => JsonSerializer.Deserialize<EventEnvelope<JsonElement>>(row.GetString(0), SimWire.Json)!, ("t", tournament));
            foreach (var item in rows)
            {
                string? error = null;
                try
                {
                    if (!Apply(session, item))
                        continue;
                }
                catch (SimRejection invalid) { error = invalid.Message; }
                catch (JsonException) { error = "invalid_event_data"; }
                session.Exec("UPDATE receipts SET status=$status, reason=$reason WHERE id=$id",
                    ("status", error is null ? "applied" : "quarantine"), ("reason", error), ("id", item.Id));
                SimulatorMetrics.Inbox.Add(1, new KeyValuePair<string, object?>("result", error is null ? "applied" : "quarantine"));
                progressed = true;
            }
        } while (progressed);
    }

    private bool Apply(SimSession session, EventEnvelope<JsonElement> item)
    {
        var scope = new Scope(item.TournamentId, item.GameId ?? "");
        switch (item.Type)
        {
            case DemoTournamentOwnership.MessageType:
                var owner = SimWire.Body<DemoTournamentOwnership>(item).OrganizerId;
                SimWire.Require(SimWire.Key(owner), "invalid_owner");
                var prior = Owner(session, scope.Tournament);
                SimWire.Require(prior is null || prior == owner, "owner_conflict", 409);
                session.Exec("""
                    INSERT INTO tournaments(id,owner) VALUES($t,$owner)
                    ON CONFLICT(id) DO UPDATE SET owner=excluded.owner
                    """, ("t", scope.Tournament), ("owner", owner));
                return true;
            case TournamentStartedForSimulator.MessageType:
                ApplyProjection(session, scope, SimWire.Body<TournamentStartedForSimulator>(item));
                return true;
            case TournamentResultMessage.TournamentCompleted:
                return true;
            case PreparationMessage.ReleaseForms:
                Release(session, scope, item);
                return true;
        }

        var projection = session.One("SELECT has_projection FROM tournaments WHERE id=$t", r => r.GetBoolean(0), ("t", scope.Tournament));
        if (!projection)
            return false;
        var game = Game(session, scope);
        SimWire.Require(game?.Listed == true, "unknown_game");

        switch (item.Type)
        {
            case PreparationMessage.ReserveForms:
                return Reserve(session, scope, game!, item);
            case GameStartedForForms.MessageType:
                var forms = SimWire.Body<GameStartedForForms>(item);
                return Start(session, scope, game!, forms.AttemptId, forms.SolutionsDue, forms.AppealsDue);
            case GameStartedForSimulator.MessageType:
                var demo = SimWire.Body<GameStartedForSimulator>(item);
                SimWire.Require(SimWire.Keys(demo.TaskIds, 1, settings.TaskLimit) && SimWire.Keys(demo.FormTypes, 1, 32), "invalid_demo_start");
                return Start(session, scope, game!, demo.AttemptId, demo.SolutionsDue, demo.AppealsDue, demo);
            case TournamentResultMessage.SolutionsClosed:
            case TournamentResultMessage.AppealsClosed:
                return CloseWindow(session, scope, game!, item);
            default:
                throw new SimRejection(400, "handler_missing");
        }
    }

    private void ApplyProjection(SimSession session, Scope scope, TournamentStartedForSimulator projection)
    {
        SimWire.Require(SimWire.Keys(projection.TeamIds, 2, settings.TeamLimit) && SimWire.Keys(projection.GameIds, 1, 32), "invalid_projection");
        var alreadyStarted = session.One("SELECT has_projection FROM tournaments WHERE id=$t", r => r.GetBoolean(0), ("t", scope.Tournament));
        if (alreadyStarted)
        {
            var games = session.List("SELECT game FROM games WHERE tournament=$t AND listed=1", r => r.GetString(0), ("t", scope.Tournament));
            SimWire.Require(SimWire.Set(TeamIds(session, scope.Tournament), projection.TeamIds) && SimWire.Set(games, projection.GameIds),
                "projection_conflict", 409);
            return;
        }

        session.Exec("""
            INSERT INTO tournaments(id,has_projection) VALUES($t,1)
            ON CONFLICT(id) DO UPDATE SET has_projection=1
            """, ("t", scope.Tournament));
        foreach (var id in projection.TeamIds)
            session.Exec("INSERT INTO teams(tournament,id) VALUES($t,$id)", ("t", scope.Tournament), ("id", id));
        foreach (var id in projection.GameIds)
            session.Exec("INSERT INTO games(tournament,game,listed) VALUES($t,$g,1)", ("t", scope.Tournament), ("g", id));
    }

    private bool Reserve(SimSession session, Scope scope, GameState game, EventEnvelope<JsonElement> item)
    {
        var request = SimWire.Body<ReserveForms>(item);
        SimWire.Require(SimWire.Key(request.AttemptId) && Utc(request.Deadline) &&
            SimWire.Keys(request.TeamIds, 2, settings.TeamLimit) && SimWire.Keys(request.TaskIds, 1, settings.TaskLimit) &&
            (!settings.LoadEnabled || (long)request.TeamIds.Count * request.TaskIds.Count <= 12500) &&
            SimWire.Keys(request.FormTypes, 1, 32), "invalid_reservation");
        var prior = Reservation(session, scope, request.AttemptId);
        if (prior?.Status == "released")
            return true;
        if (prior is not null)
        {
            SimWire.Require(prior.Deadline == request.Deadline &&
                SimWire.Set(Items(session, scope, request.AttemptId, "team"), request.TeamIds) &&
                SimWire.Set(Items(session, scope, request.AttemptId, "task"), request.TaskIds) &&
                SimWire.Set(Items(session, scope, request.AttemptId, "form"), request.FormTypes), "reservation_conflict", 409);
            Reply(session, scope, item.Id, request.AttemptId, prior.Status == "rejected" ?
                PreparationMessage.FormsPreparationRejected : PreparationMessage.FormsReserved, prior.Reason);
            return true;
        }

        string? failure = null;
        if (game.Attempt is not null)
            failure = "game_already_started";
        else if (request.Deadline <= time.GetUtcNow())
            failure = "preparation_expired";
        else if (!SimWire.Set(TeamIds(session, scope.Tournament), request.TeamIds))
            failure = "team_set_mismatch";
        else if (session.One("SELECT COUNT(*) FROM reservations WHERE tournament=$t AND game=$g AND status='reserved'",
            r => r.GetInt64(0), scope.Parameters) > 0)
            return false;

        session.Exec("""
            INSERT INTO reservations(tournament,game,attempt,status,deadline,reason)
            VALUES($t,$g,$a,$status,$deadline,$reason)
            """, [..scope.Attempt(request.AttemptId), ("status", failure is null ? "reserved" : "rejected"),
                ("deadline", Format(request.Deadline)), ("reason", failure)]);
        SaveItems("team", request.TeamIds);
        SaveItems("task", request.TaskIds);
        SaveItems("form", request.FormTypes);
        Reply(session, scope, item.Id, request.AttemptId, failure is null ?
            PreparationMessage.FormsReserved : PreparationMessage.FormsPreparationRejected, failure);
        return true;

        void SaveItems(string kind, IEnumerable<string> values)
        {
            foreach (var value in values)
                session.Exec("INSERT INTO reservation_items(tournament,game,attempt,kind,value) VALUES($t,$g,$a,$kind,$value)",
                    [..scope.Attempt(request.AttemptId), ("kind", kind), ("value", value)]);
        }
    }

    private void Release(SimSession session, Scope scope, EventEnvelope<JsonElement> item)
    {
        var request = SimWire.Body<ReleaseReservation>(item);
        SimWire.Require(SimWire.Key(request.AttemptId), "invalid_attempt");
        if (Reservation(session, scope, request.AttemptId)?.Status == "active")
            throw new SimRejection(409, "active_reservation_cannot_be_released");
        session.Exec("""
            INSERT INTO reservations(tournament,game,attempt,status) VALUES($t,$g,$a,'released')
            ON CONFLICT(tournament,game,attempt) DO UPDATE SET status='released', deadline=NULL, reason=NULL
            """, scope.Attempt(request.AttemptId));
        session.Exec("DELETE FROM reservation_items WHERE tournament=$t AND game=$g AND attempt=$a", scope.Attempt(request.AttemptId));
        Reply(session, scope, item.Id, request.AttemptId, PreparationMessage.FormsReleased);
    }

    private static bool Start(SimSession session, Scope scope, GameState game, string attempt,
        DateTimeOffset solutions, DateTimeOffset appeals, GameStartedForSimulator? demo = null)
    {
        SimWire.Require(SimWire.Key(attempt) && Utc(solutions) && Utc(appeals) && solutions <= appeals, "invalid_start");
        var reservation = Reservation(session, scope, attempt);
        if (reservation is null && game.Attempt is null)
            return false;
        if (reservation?.Status == "released")
            return true;
        SimWire.Require(reservation?.Status is "active" or "reserved", "reservation_required", 409);
        SimWire.Require(game.Attempt is null ||
            (game.Attempt == attempt && game.SolutionsDue == solutions && game.AppealsDue == appeals), "start_conflict", 409);
        if (demo is not null)
            SimWire.Require(SimWire.Set(Items(session, scope, attempt, "task"), demo.TaskIds) &&
                SimWire.Set(Items(session, scope, attempt, "form"), demo.FormTypes), "start_configuration_conflict", 409);

        session.Exec("UPDATE reservations SET status='active' WHERE tournament=$t AND game=$g AND attempt=$a", scope.Attempt(attempt));
        session.Exec("""
            UPDATE games SET attempt=$a, solutions_due=$solutions, appeals_due=$appeals,
                demo_started=max(demo_started,$demo) WHERE tournament=$t AND game=$g
            """, [..scope.Attempt(attempt), ("solutions", Format(solutions)), ("appeals", Format(appeals)), ("demo", demo is not null)]);
        return true;
    }

    private bool CloseWindow(SimSession session, Scope scope, GameState game, EventEnvelope<JsonElement> item)
    {
        if (!game.DemoStarted)
            return false;
        var solutions = item.Type == TournamentResultMessage.SolutionsClosed;
        var due = SimWire.Body<DateTimeOffset>(item);
        SimWire.Require(Utc(due) && (solutions ? game.SolutionsDue : game.AppealsDue) == due, "window_deadline_mismatch");

        if (solutions)
            session.Exec("UPDATE games SET solutions_closed=1 WHERE tournament=$t AND game=$g", scope.Parameters);
        else
            session.Exec("UPDATE games SET appeals_closed=1 WHERE tournament=$t AND game=$g", scope.Parameters);

        var facts = session.List("""
            SELECT anonymous,verdict,appeal_verdict FROM fixture_facts
            WHERE tournament=$t AND game=$g AND attempt=$a ORDER BY anonymous
            """, r => (Anonymous: r.GetString(0), Verdict: r.GetString(1),
                Appeal: r.IsDBNull(2) ? null : r.GetString(2)), scope.Attempt(game.Attempt!));
        var seals = new List<string>(2);
        if ((solutions || game.SolutionsClosed) && !game.TeamSealed)
        {
            seals.Add(Send(session, scope, "scores", "team", ScoresMessage.TeamSealed,
                new TeamManifest(facts.Select(x => x.Anonymous).ToArray()), item.Id));
            session.Exec("UPDATE games SET team_sealed=1 WHERE tournament=$t AND game=$g", scope.Parameters);
        }

        if ((solutions || game.SolutionsClosed) && (!solutions || game.AppealsClosed) && !game.ChecksSealed)
        {
            var verdicts = facts.SelectMany(x => x.Appeal is null ? [x.Verdict] : new[] { x.Verdict, x.Appeal })
                .Order(StringComparer.Ordinal).ToArray();
            seals.Add(Send(session, scope, "scores", "checking", ScoresMessage.ChecksSealed, new ChecksManifest(verdicts), item.Id));
            session.Exec("UPDATE games SET checks_sealed=1 WHERE tournament=$t AND game=$g", scope.Parameters);
        }
        if (seals.Count > 0 && IsLoadFixture(session, scope.Attempt(game.Attempt!)))
            ScheduleLoad(session, scope, game.Attempt!, seals);
        return true;
    }

    internal async Task CreateFixtureAsync(DemoFixtureRequest command, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        SimWire.Require(SimWire.Key(command.TournamentId) && SimWire.Key(command.GameId) &&
            SimWire.Key(command.AttemptId) && SimWire.Key(command.OrganizerId), "invalid_fixture");
        var scope = new Scope(command.TournamentId, command.GameId);
        var args = scope.Attempt(command.AttemptId);
        // Check ownership before reaching Scores and never hold a SQLite write transaction over HTTP.
        using (var read = db.Open())
        {
            RequireFixtureOpen(read, scope, command, time.GetUtcNow());
            if (FixtureExists(read, args))
                return;
        }
        var jury = await juryClient.ReadAsync(command, ct);
        var ordinary = jury.JuryIds.Where(id => id != jury.SeniorJuryId).Order(StringComparer.Ordinal).ToArray();
        var primaryJury = ordinary.FirstOrDefault() ?? jury.SeniorJuryId;

        using var session = db.Open(write: true);
        var now = time.GetUtcNow();
        var game = RequireFixtureOpen(session, scope, command, now);
        if (FixtureExists(session, args))
            return;

        var teams = TeamIds(session, scope.Tournament);
        var task = Items(session, scope, command.AttemptId, "task").First();
        var forms = Items(session, scope, command.AttemptId, "form");
        var form = forms.Contains("normal", StringComparer.Ordinal) ? "normal" : forms.First();
        session.Exec("INSERT INTO fixtures(tournament,game,attempt) VALUES($t,$g,$a)", args);
        foreach (var (team, position) in teams.Select((team, position) => (team, position)))
        {
            var alternate = ordinary.FirstOrDefault(id => id != primaryJury);
            // In the rejection example the alternative reviewer declines and the senior resolves it.
            var reviewer = position == 0 ? alternate ?? jury.SeniorJuryId : jury.SeniorJuryId;
            var appeal = position < 2 && reviewer != primaryJury && !game.AppealsClosed && game.AppealsDue > now &&
                session.One("SELECT COUNT(*) FROM fixture_appeals WHERE tournament=$t AND team=$team AND task=$task",
                    r => r.GetInt64(0), ("t", scope.Tournament), ("team", team), ("task", task)) == 0;
            var anonymous = Guid.NewGuid().ToString("N");
            var bound = Send(session, scope, "scores", "team", ScoresMessage.SolutionBound,
                new SolutionBinding(anonymous, team, task, form), command.AttemptId);
            var verdict = Send(session, scope, "scores", "checking", ScoresMessage.VerdictRecorded,
                new CheckingVerdict(anonymous, 1, position == 0 && !appeal ? "Correct" : "Incorrect",
                    primaryJury, Authority(primaryJury, jury)), bound);
            string? appealVerdict = null;
            if (appeal)
            {
                session.Exec("INSERT INTO fixture_appeals(tournament,team,task) VALUES($t,$team,$task)",
                    ("t", scope.Tournament), ("team", team), ("task", task));
                appealVerdict = Send(session, scope, "scores", "checking", ScoresMessage.VerdictRecorded,
                    new CheckingVerdict(anonymous, 2, position == 0 ? "AppealUpheld" : "AppealRejected",
                        reviewer, Authority(reviewer, jury)), verdict);
            }
            session.Exec("""
                INSERT INTO fixture_facts(tournament,game,attempt,anonymous,verdict,appeal_verdict)
                VALUES($t,$g,$a,$anonymous,$verdict,$appealVerdict)
                """, [..args, ("anonymous", anonymous), ("verdict", verdict), ("appealVerdict", appealVerdict)]);
        }
        session.Commit();
        SimulatorMetrics.Generated.Add(teams.Length);
        SimulatorMetrics.GenerationSeconds.Record(Stopwatch.GetElapsedTime(start).TotalSeconds);
    }

    private static GameState RequireFixtureOpen(SimSession session, Scope scope, DemoFixtureRequest command, DateTimeOffset now)
    {
        SimWire.Require(Owner(session, scope.Tournament) == command.OrganizerId, "demo_tournament_owner_required", 403);
        var game = Game(session, scope);
        SimWire.Require(game?.DemoStarted == true && game.Attempt == command.AttemptId, "fixture_attempt_not_active", 409);
        SimWire.Require(!game!.SolutionsClosed && game.SolutionsDue > now, "solutions_closed", 409);
        return game;
    }

    private static bool FixtureExists(SimSession session, (string Key, object? Value)[] scope) =>
        session.One("SELECT COUNT(*) FROM fixtures WHERE tournament=$t AND game=$g AND attempt=$a",
            r => r.GetInt64(0), scope) != 0;

    private static string Authority(string juryId, SimulatorJuryContext jury) =>
        juryId == jury.SeniorJuryId ? "Senior" : "Jury";

    private string Send<T>(SimSession session, Scope scope, string destination, string producer, string type, T body, string cause)
    {
        var id = Guid.NewGuid().ToString("N");
        var envelope = new EventEnvelope<T>(id, 1, type, producer, scope.Tournament, scope.Game,
            time.GetUtcNow(), scope.Tournament, cause, body);
        session.Exec("INSERT INTO outbox(id,destination,producer,envelope) VALUES($id,$dest,$producer,$json)",
            ("id", id), ("dest", destination), ("producer", producer), ("json", JsonSerializer.Serialize(envelope, SimWire.Json)));
        return id;
    }

    private void Reply(SimSession session, Scope scope, string cause, string attempt, string type, string? reason = null) =>
        Send(session, scope, "tournament", "simulator", type, new PreparationReply(attempt, reason), cause);

    private static string? Owner(SimSession session, string tournament) =>
        session.One("SELECT owner FROM tournaments WHERE id=$t", row => row.IsDBNull(0) ? null : row.GetString(0), ("t", tournament));

    private static string[] TeamIds(SimSession session, string tournament) =>
        session.List("SELECT id FROM teams WHERE tournament=$t ORDER BY id", row => row.GetString(0), ("t", tournament));

    private static string[] Items(SimSession session, Scope scope, string attempt, string kind) => session.List("""
        SELECT value FROM reservation_items WHERE tournament=$t AND game=$g AND attempt=$a AND kind=$kind ORDER BY value
        """, row => row.GetString(0), [..scope.Attempt(attempt), ("kind", kind)]);

    private static ReservationState? Reservation(SimSession session, Scope scope, string attempt) => session.One("""
        SELECT status,deadline,reason FROM reservations WHERE tournament=$t AND game=$g AND attempt=$a
        """, row => new ReservationState(row.GetString(0), row.IsDBNull(1) ? null : Parse(row.GetString(1)),
            row.IsDBNull(2) ? null : row.GetString(2)), scope.Attempt(attempt));

    private static GameState? Game(SimSession session, Scope scope) => session.One("""
        SELECT listed,attempt,solutions_due,appeals_due,demo_started,solutions_closed,appeals_closed,team_sealed,checks_sealed
        FROM games WHERE tournament=$t AND game=$g
        """, row => new GameState(row.GetBoolean(0), row.IsDBNull(1) ? null : row.GetString(1),
            row.IsDBNull(2) ? null : Parse(row.GetString(2)), row.IsDBNull(3) ? null : Parse(row.GetString(3)),
            row.GetBoolean(4), row.GetBoolean(5), row.GetBoolean(6), row.GetBoolean(7), row.GetBoolean(8)), scope.Parameters);

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
    private static string Format(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);
    private static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;

    private sealed record Scope(string Tournament, string Game)
    {
        internal (string, object?)[] Parameters => [("t", Tournament), ("g", Game)];
        internal (string, object?)[] Attempt(string id) => [..Parameters, ("a", id)];
    }

    private sealed record ReservationState(string Status, DateTimeOffset? Deadline, string? Reason);
    private sealed record GameState(bool Listed, string? Attempt, DateTimeOffset? SolutionsDue, DateTimeOffset? AppealsDue,
        bool DemoStarted, bool SolutionsClosed, bool AppealsClosed, bool TeamSealed, bool ChecksSealed);
}
