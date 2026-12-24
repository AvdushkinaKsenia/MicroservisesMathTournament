using System.Text.Json;
using System.Diagnostics;
using System.Text;
using MathTournament.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Scores.Host;

internal sealed class RelationalScoreState(ScoresDb db, string tournamentId) : IScoreContext
{
    private readonly Dictionary<string, (GameRecord Row, GameScoreState State)> loadedGames = new(StringComparer.Ordinal);
    private readonly Dictionary<(Type Type, string Game), object> storedGameRows = [];
    private TournamentRecord? tournamentRow = db.Tournaments.Find(tournamentId);
    private ScoreTournament? tournament;
    private bool tournamentLoaded;

    internal IReadOnlyList<InboxRecord> Events { get; set; } = [];

    public ScoreTournament? Tournament
    {
        get
        {
            if (tournamentLoaded)
                return tournament;
            tournamentLoaded = true;
            if (tournamentRow is null)
                return null;

            var teams = db.Set<TeamRow>().Where(row => row.TournamentId == tournamentId).OrderBy(row => row.TeamId)
                .Select(row => new PublicTeam(row.TeamId, row.Name)).ToArray();
            var jury = db.Set<JuryRow>().Where(row => row.TournamentId == tournamentId).OrderBy(row => row.JuryId)
                .Select(row => row.JuryId).ToArray();
            var ids = db.Games.Where(row => row.TournamentId == tournamentId && row.Position != null)
                .OrderBy(row => row.Position).Select(row => row.GameId).ToArray();
            var standings = db.Set<FinalRow>().Where(row => row.TournamentId == tournamentId).OrderBy(row => row.TeamId)
                .Select(row => new Standing(row.TeamId, row.Score, row.Place, row.Points)).ToArray();
            tournament = new ScoreTournament(tournamentId, new TournamentStartedForScores(
                tournamentRow.Name, teams, ids, jury, tournamentRow.SeniorJuryId))
            {
                Completed = tournamentRow.Completed,
                Standings = tournamentRow.Completed ? standings : null
            };
            return tournament;
        }
        set
        {
            if (value is null || Tournament is not null)
                throw new InvalidOperationException("The tournament projection is immutable once initialized.");
            tournament = value;
            tournamentLoaded = true;
            tournamentRow = new TournamentRecord
            {
                Id = tournamentId, Name = value.Projection.Name, SeniorJuryId = value.Projection.SeniorJuryId
            };
            db.Tournaments.Add(tournamentRow);
            db.Set<TeamRow>().AddRange(value.Projection.Teams.Select(x => new TeamRow(tournamentId, x.Id, x.Name)));
            db.Set<JuryRow>().AddRange(value.Projection.JuryIds.Select(x => new JuryRow(tournamentId, x)));
            foreach (var (gameId, position) in value.Projection.GameIds.Select((gameId, position) => (gameId, position)))
            {
                _ = Game(gameId);
                loadedGames[gameId].Row.Position = position;
            }
        }
    }

    public TournamentStartedForScores? Projection => Tournament?.Projection;

    public GameScoreState Game(string id)
    {
        if (loadedGames.TryGetValue(id, out var item))
            return item.State;

        var row = db.Games.Find(tournamentId, id);
        var state = new GameScoreState();
        if (row is null)
        {
            row = new GameRecord { TournamentId = tournamentId, GameId = id };
            db.Games.Add(row);
        }
        else
        {
            var reservationItems = Rows<AttemptItemRow>(id).ToLookup(x => (x.AttemptId, x.Kind));
            foreach (var attempt in Rows<AttemptRow>(id))
            {
                ReserveScoreboard? request = null;
                if (attempt.Deadline is { } deadline)
                {
                    var teamIds = reservationItems[(attempt.AttemptId, "team")].Select(x => x.Value).ToArray();
                    var taskIds = reservationItems[(attempt.AttemptId, "task")].Select(x => x.Value).ToArray();
                    request = new(attempt.AttemptId, deadline, teamIds, taskIds);
                }
                state.Attempts.Add(attempt.AttemptId, new(attempt.Status, request, attempt.Reason));
            }
            if (row.AttemptId is not null)
            {
                var rules = Rows<RuleRow>(id).OrderBy(x => x.Position)
                    .Select(x => new TaskScoreRule(x.TaskId, x.Correct, x.Incorrect)).ToArray();
                var modifiers = Rows<ModifierRow>(id).ToDictionary(x => x.FormType, x => x.Factor, StringComparer.Ordinal);
                state.Started = new(row.AttemptId, row.SolutionsDue!.Value, row.AppealsDue!.Value, rules, modifiers);
            }
            foreach (var cells in Rows<CellRow>(id).GroupBy(x => x.TeamId))
                state.Cells.Add(cells.Key, cells.ToDictionary(x => x.TaskId, x => new ScoreCell(x.Status, x.Points), StringComparer.Ordinal));
            foreach (var binding in Rows<BindingRow>(id))
                if (!state.TryBind(new(binding.AnonymousId, binding.TeamId, binding.TaskId, binding.FormType)))
                    throw new InvalidDataException("Duplicate solution cell.");
            foreach (var verdicts in Rows<VerdictRow>(id).GroupBy(x => x.AnonymousId))
                state.Verdicts.Add(verdicts.Key, verdicts.ToDictionary(x => x.Revision,
                    x => new AppliedVerdict(x.EventId, new(x.AnonymousId, x.Revision, x.Outcome, x.JuryId, x.Authority))));
            foreach (var alias in Rows<AliasRow>(id))
                state.VerdictAliases.Add(alias.EventId, alias.CanonicalId);
            var items = Rows<ManifestItemRow>(id).ToLookup(x => x.Kind);
            foreach (var manifest in Rows<ManifestRow>(id))
            {
                var value = new Manifest(manifest.EventId, items[manifest.Kind].Select(x => x.Value).ToHashSet(StringComparer.Ordinal));
                if (manifest.Kind == "team")
                    state.TeamManifest = value;
                else
                    state.ChecksManifest = value;
            }
            state.SolutionsClosed = row.SolutionsClosed;
            state.AppealsClosed = row.AppealsClosed;
            state.Ready = row.Ready;
            if (row.HasOfficial)
                state.Official = Rows<GameFinalRow>(id).OrderBy(x => x.TeamId)
                    .Select(x => new Standing(x.TeamId, x.Score, x.Place, x.Points)).ToArray();
        }
        loadedGames.Add(id, (row, state));
        return state;
    }

    public bool HasBlockingFacts(string game) => Events.Any(x => (x.GameId == game || x.GameId is null) &&
        (x.Status == InboxStatus.Quarantine && x.Blocking ||
         x.Status == InboxStatus.Pending && !ScoreResults.IsResult(ScoreInbox.Read(x).Type)));

    public bool WasSuperseded(string game, CheckingVerdict verdict) => Events.Any(x => x.GameId == game &&
        x.Status == InboxStatus.Resolved && x.Reason?.StartsWith("superseded_by_verdict:", StringComparison.Ordinal) == true &&
        EventProtocol.Body<CheckingVerdict>(ScoreInbox.Read(x)) == verdict);

    public void Send<T>(string destination, string type, string? game, string cause, int version, T body, TimeProvider time) =>
        ScoreOutbox.Enqueue(db, destination, tournamentId, game, cause, type, version, body, time);

    internal ScoreboardSnapshot? Save()
    {
        ScoreboardSnapshot? changed = null;
        if (Tournament is { } aggregate && tournamentRow is { } record)
        {
            record.Completed = aggregate.Completed;
            var finals = db.Set<FinalRow>().Where(x => x.TournamentId == tournamentId);
            Sync(finals.AsNoTracking(), aggregate.Standings?.Select(x => new FinalRow(tournamentId, x.TeamId, x.Score, x.Place, x.Points)) ?? [],
                x => x.TeamId);
            var start = Stopwatch.GetTimestamp();
            var board = ScoreboardProjection.Create(this, record.SnapshotVersion);
            if (!SameSnapshot(record.SnapshotJson, board))
            {
                board = board with { Version = ++record.SnapshotVersion };
                record.SnapshotJson = JsonSerializer.Serialize(board, EventProtocol.Json);
                changed = new(board, record.SnapshotJson);
                ScoreMetrics.SnapshotBytes.Record(Encoding.UTF8.GetByteCount(record.SnapshotJson));
            }
            ScoreMetrics.SnapshotSeconds.Record(Stopwatch.GetElapsedTime(start).TotalSeconds);
        }

        foreach (var (row, state) in loadedGames.Values)
            SaveGame(row, state);
        return changed;
    }

    private static bool SameSnapshot(string? previous, PublicScoreboard board)
    {
        if (previous is null)
            return false;
        using var document = JsonDocument.Parse(previous);
        return JsonElement.DeepEquals(document.RootElement, JsonSerializer.SerializeToElement(board, EventProtocol.Json));
    }

    private void SaveGame(GameRecord row, GameScoreState state)
    {
        var id = row.GameId;
        row.AttemptId = state.Started?.AttemptId;
        row.SolutionsDue = state.Started?.SolutionsDue;
        row.AppealsDue = state.Started?.AppealsDue;
        row.SolutionsClosed = state.SolutionsClosed;
        row.AppealsClosed = state.AppealsClosed;
        row.Ready = state.Ready;
        row.HasOfficial = state.Official is not null;
        Sync(Rows<AttemptRow>(id), state.Attempts.Select(x =>
            new AttemptRow(tournamentId, id, x.Key, x.Value.Status, x.Value.Reason, x.Value.Request?.Deadline)),
            x => x.AttemptId);
        Sync(Rows<AttemptItemRow>(id), state.Attempts.Where(x => x.Value.Request is not null).SelectMany(x =>
            x.Value.Request!.TeamIds.Select(value => new AttemptItemRow(tournamentId, id, x.Key, "team", value))
                .Concat(x.Value.Request.TaskIds.Select(value => new AttemptItemRow(tournamentId, id, x.Key, "task", value)))),
            x => (x.AttemptId, x.Kind, x.Value));
        Sync(Rows<RuleRow>(id), state.Started?.Tasks.Select((x, position) =>
            new RuleRow(tournamentId, id, x.Id, position, x.Correct, x.Incorrect)) ?? [], x => x.TaskId);
        Sync(Rows<ModifierRow>(id), state.Started?.Modifiers.Select(x =>
            new ModifierRow(tournamentId, id, x.Key, x.Value)) ?? [], x => x.FormType);
        Sync(Rows<CellRow>(id), state.Cells.SelectMany(team => team.Value.Select(task =>
            new CellRow(tournamentId, id, team.Key, task.Key, task.Value.Status, task.Value.Points))),
            x => (x.TeamId, x.TaskId));
        Sync(Rows<BindingRow>(id), state.Bindings.Values.Select(x =>
            new BindingRow(tournamentId, id, x.AnonymousId, x.TeamId, x.TaskId, x.FormType)), x => x.AnonymousId);
        Sync(Rows<VerdictRow>(id), state.Verdicts.Values.SelectMany(x => x.Values).Select(x =>
            new VerdictRow(tournamentId, id, x.Value.AnonymousId, x.Value.Revision, x.EventId,
                x.Value.Outcome, x.Value.JuryId, x.Value.Authority)), x => (x.AnonymousId, x.Revision));
        Sync(Rows<AliasRow>(id), state.VerdictAliases.Select(x => new AliasRow(tournamentId, id, x.Key, x.Value)),
            x => x.EventId);
        var manifests = new[] { (Kind: "team", Value: state.TeamManifest), (Kind: "checks", Value: state.ChecksManifest) }
            .Where(x => x.Value is not null).ToArray();
        Sync(Rows<ManifestRow>(id), manifests.Select(x => new ManifestRow(tournamentId, id, x.Kind, x.Value!.EventId)),
            x => x.Kind);
        Sync(Rows<ManifestItemRow>(id), manifests.SelectMany(x => x.Value!.Ids.Select(value =>
            new ManifestItemRow(tournamentId, id, x.Kind, value))), x => (x.Kind, x.Value));
        Sync(Rows<GameFinalRow>(id), state.Official?.Select(x =>
            new GameFinalRow(tournamentId, id, x.TeamId, x.Score, x.Place, x.Points)) ?? [], x => x.TeamId);
    }

    private IQueryable<T> Query<T>(string gameId) where T : class, IGameRow =>
        db.Set<T>().Where(x => EF.Property<string>(x, "TournamentId") == tournamentId &&
            EF.Property<string>(x, "GameId") == gameId);

    private T[] Rows<T>(string gameId) where T : class, IGameRow
    {
        var key = (typeof(T), gameId);
        if (!storedGameRows.TryGetValue(key, out var stored))
        {
            stored = Query<T>(gameId).AsNoTracking().ToArray();
            storedGameRows.Add(key, stored);
        }
        return (T[])stored;
    }

    private void Sync<T, TKey>(IEnumerable<T> oldRows, IEnumerable<T> values, Func<T, TKey> key)
        where T : class where TKey : notnull
    {
        var existing = oldRows.ToDictionary(key);
        var table = db.Set<T>();
        foreach (var value in values)
        {
            if (!existing.Remove(key(value), out var prior))
                table.Add(value);
            else if (!EqualityComparer<T>.Default.Equals(prior, value))
                table.Update(value);
        }
        table.RemoveRange(existing.Values);
    }
}
