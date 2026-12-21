using System.Diagnostics;
using System.Text.Json;
using MathTournament.Contracts;

namespace MathTournament.Simulation;

internal sealed record LoadFixtureRequest(DemoFixtureRequest Game, int Seed, int CorrectPercent, int IncorrectPercent,
    int AppealUpheldPercent, int AppealRejectedPercent, int RepeatPercent, bool Reorder);
internal sealed record LoadTeamExpectation(string TeamId, string Outcomes);
internal sealed record LoadFixtureResult(string FormType, string[] TaskIds, LoadTeamExpectation[] Teams,
    int Solutions, int Verdicts, int Appeals, int RepeatedDeliveries);

internal sealed partial class SimulatorHandler
{
    internal async Task<LoadFixtureResult> CreateLoadFixtureAsync(LoadFixtureRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var command = request.Game ?? throw new SimRejection(400, "invalid_fixture");
        SimWire.Require(SimWire.Key(command.TournamentId) && SimWire.Key(command.GameId) &&
            SimWire.Key(command.AttemptId) && SimWire.Key(command.OrganizerId), "invalid_fixture");
        SimWire.Require(request.CorrectPercent is >= 0 and <= 100 && request.IncorrectPercent is >= 0 and <= 100 &&
            request.CorrectPercent + request.IncorrectPercent <= 100 &&
            request.AppealUpheldPercent is >= 0 and <= 100 && request.AppealRejectedPercent is >= 0 and <= 100 &&
            request.AppealUpheldPercent + request.AppealRejectedPercent <= 100 &&
            request.RepeatPercent is >= 0 and <= 100, "invalid_load_distribution");
        var scope = new Scope(command.TournamentId, command.GameId);
        var args = scope.Attempt(command.AttemptId);
        var spec = JsonSerializer.Serialize(request, SimWire.Json);
        using (var read = db.Open())
        {
            RequireFixtureOpen(read, scope, command, time.GetUtcNow());
            if (ReadLoadFixture(read, args, spec) is { } existing)
                return existing;
        }

        var jury = await juryClient.ReadAsync(command, ct);
        var primary = jury.JuryIds.Order(StringComparer.Ordinal).FirstOrDefault(id => id != jury.SeniorJuryId) ?? jury.SeniorJuryId;
        var reviewer = primary == jury.SeniorJuryId
            ? jury.JuryIds.Order(StringComparer.Ordinal).FirstOrDefault(id => id != primary) : jury.SeniorJuryId;
        using var session = db.Open(write: true);
        var now = time.GetUtcNow();
        var game = RequireFixtureOpen(session, scope, command, now);
        if (ReadLoadFixture(session, args, spec) is { } already)
            return already;
        SimWire.Require(!FixtureExists(session, args), "fixture_already_generated", 409);

        var usedAppeals = session.List("SELECT team,task FROM fixture_appeals WHERE tournament=$t",
            row => (row.GetString(0), row.GetString(1)), ("t", scope.Tournament)).ToHashSet();
        var taskIds = Items(session, scope, command.AttemptId, "task");
        var formTypes = Items(session, scope, command.AttemptId, "form");
        var form = formTypes.Contains("normal", StringComparer.Ordinal) ? "normal" : formTypes[0];
        var random = new Random(request.Seed);
        var teams = new List<LoadTeamExpectation>();
        var eventIds = new List<string>();
        var solutions = 0;
        var appeals = 0;
        foreach (var team in TeamIds(session, scope.Tournament))
        {
            var outcomes = new char[taskIds.Length];
            for (var index = 0; index < taskIds.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var task = taskIds[index];
                var primaryRoll = random.Next(100);
                var appealRoll = random.Next(100);
                var correct = primaryRoll < request.CorrectPercent;
                var submitted = primaryRoll < request.CorrectPercent + request.IncorrectPercent;
                outcomes[index] = !submitted ? 'N' : correct ? 'C' : 'I';
                if (!submitted)
                    continue;

                var anon = Guid.NewGuid().ToString("N");
                var binding = Send(session, scope, "scores", "team", ScoresMessage.SolutionBound,
                    new SolutionBinding(anon, team, task, form), command.AttemptId);
                var decision = Send(session, scope, "scores", "checking", ScoresMessage.VerdictRecorded,
                    new CheckingVerdict(anon, 1, correct ? "Correct" : "Incorrect", primary, Authority(primary, jury)), binding);
                eventIds.Add(binding);
                eventIds.Add(decision);
                solutions++;
                string? appeal = null;
                if (!correct && reviewer is not null && !game.AppealsClosed && game.AppealsDue > now &&
                    appealRoll < request.AppealUpheldPercent + request.AppealRejectedPercent && usedAppeals.Add((team, task)))
                {
                    var upheld = appealRoll < request.AppealUpheldPercent;
                    outcomes[index] = upheld ? 'U' : 'R';
                    session.Exec("INSERT INTO fixture_appeals(tournament,team,task) VALUES($t,$team,$task)",
                        ("t", scope.Tournament), ("team", team), ("task", task));
                    appeal = Send(session, scope, "scores", "checking", ScoresMessage.VerdictRecorded,
                        new CheckingVerdict(anon, 2, upheld ? "AppealUpheld" : "AppealRejected", reviewer,
                            Authority(reviewer, jury)), decision);
                    eventIds.Add(appeal);
                    appeals++;
                }
                session.Exec("""
                    INSERT INTO fixture_facts(tournament,game,attempt,anonymous,verdict,appeal_verdict)
                    VALUES($t,$g,$a,$anonymous,$verdict,$appeal)
                    """, [..args, ("anonymous", anon), ("verdict", decision), ("appeal", appeal)]);
            }
            teams.Add(new(team, new string(outcomes)));
        }

        var repeats = eventIds.Where(_ => random.Next(100) < request.RepeatPercent).ToArray();
        eventIds.AddRange(repeats);
        var order = eventIds.ToArray();
        if (request.Reorder)
            random.Shuffle(order.AsSpan());
        var result = new LoadFixtureResult(form, taskIds, teams.ToArray(), solutions, solutions + appeals, appeals, repeats.Length);
        session.Exec("INSERT INTO fixtures(tournament,game,attempt) VALUES($t,$g,$a)", args);
        session.Exec("INSERT INTO load_fixtures VALUES($t,$g,$a,$spec,$summary)",
            [..args, ("spec", spec), ("summary", JsonSerializer.Serialize(result, SimWire.Json))]);
        ScheduleLoad(session, scope, command.AttemptId, order);
        session.Commit();
        SimulatorMetrics.Generated.Add(solutions);
        SimulatorMetrics.GenerationSeconds.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        return result;
    }

    private static LoadFixtureResult? ReadLoadFixture(SimSession session, (string Key, object? Value)[] scope, string spec)
    {
        var stored = session.One("SELECT request,expectation FROM load_fixtures WHERE tournament=$t AND game=$g AND attempt=$a",
            row => new[] { row.GetString(0), row.GetString(1) }, scope);
        if (stored is null)
            return null;
        SimWire.Require(stored[0] == spec, "load_fixture_conflict", 409);
        return JsonSerializer.Deserialize<LoadFixtureResult>(stored[1], SimWire.Json)!;
    }

    private static bool IsLoadFixture(SimSession session, (string Key, object? Value)[] scope) =>
        session.One("SELECT count(*) FROM load_fixtures WHERE tournament=$t AND game=$g AND attempt=$a",
            row => row.GetInt64(0), scope) != 0;

    private static void ScheduleLoad(SimSession session, Scope scope, string attempt, IReadOnlyList<string> events)
    {
        if (events.Count == 0)
            return;
        var batch = Guid.NewGuid().ToString("N");
        session.Exec("INSERT INTO demo_delivery_batches(id,tournament,game,attempt) VALUES($id,$t,$g,$a)",
            [..scope.Attempt(attempt), ("id", batch)]);
        for (var index = 0; index < events.Count; index++)
            session.Exec("INSERT INTO demo_delivery_items(batch,position,event_id) VALUES($batch,$position,$event)",
                ("batch", batch), ("position", index), ("event", events[index]));
    }
}
