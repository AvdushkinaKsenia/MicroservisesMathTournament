using System.Text.Json;
using MathTournament.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Scores.Host;

internal sealed class ScoreContext(ScoresDb db, string tournamentId, TournamentRecord? tournament)
{
    private readonly Dictionary<string, (GameRecord Row, GameScoreState State)> games = new(StringComparer.Ordinal);
    internal TournamentRecord? Tournament { get; set; } = tournament;
    internal TournamentStartedForScores? Projection => Tournament is null ? null :
        JsonSerializer.Deserialize<TournamentStartedForScores>(Tournament.Projection, EventProtocol.Json);
    internal IReadOnlyList<InboxRecord> Events { get; set; } = [];

    internal GameScoreState Game(string id)
    {
        if (games.TryGetValue(id, out var item))
            return item.State;

        var row = db.Games.Find(tournamentId, id);
        if (row is null)
        {
            row = new GameRecord { TournamentId = tournamentId, GameId = id };
            db.Games.Add(row);
        }
        var state = JsonSerializer.Deserialize<GameScoreState>(row.State, EventProtocol.Json)!;
        games.Add(id, (row, state));
        return state;
    }

    internal void SaveGames()
    {
        foreach (var (row, state) in games.Values)
            row.State = JsonSerializer.Serialize(state, EventProtocol.Json);
    }
}

internal sealed class ScoreWrites
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}

internal sealed class ScoreInbox(IDbContextFactory<ScoresDb> factory, ScoreWrites writes, TimeProvider time, ScoreboardFeed feed)
{
    internal async Task ReceiveAsync(EventEnvelope<JsonElement> message, CancellationToken cancellationToken)
    {
        await writes.Gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var prior = await db.Inbox.FindAsync([message.Id], cancellationToken);
            var payload = JsonSerializer.Serialize(message, EventProtocol.Json);
            if (prior is not null)
            {
                using var original = JsonDocument.Parse(prior.Envelope);
                using var incoming = JsonDocument.Parse(payload);
                if (!JsonElement.DeepEquals(original.RootElement, incoming.RootElement))
                    throw new ScoreRequestException(409, "event_id_conflict");
                return;
            }

            var receipt = new InboxRecord
            {
                Id = message.Id, TournamentId = message.TournamentId, GameId = message.GameId, Envelope = payload
            };
            db.Inbox.Add(receipt);
            var snapshot = await DrainAsync(db, message.TournamentId, receipt, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            feed.Committed(snapshot);
        }
        finally
        {
            writes.Gate.Release();
        }
    }

    internal async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await writes.Gate.WaitAsync(cancellationToken);
        try
        {
            await using var reader = await factory.CreateDbContextAsync(cancellationToken);
            var ids = await reader.Inbox.Where(x => x.Status == InboxStatus.Pending)
                .Select(x => x.TournamentId).Union(reader.Tournaments.Where(x => x.SnapshotJson == null).Select(x => x.Id))
                .ToListAsync(cancellationToken);
            foreach (var tournament in ids)
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                var snapshot = await DrainAsync(db, tournament, null, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                feed.Committed(snapshot);
            }
        }
        finally
        {
            writes.Gate.Release();
        }
    }

    internal static EventEnvelope<JsonElement> Read(InboxRecord receipt) =>
        JsonSerializer.Deserialize<EventEnvelope<JsonElement>>(receipt.Envelope, EventProtocol.Json)!;

    internal async Task ResolveAsync(string id, ResolutionCommand request, CancellationToken cancellationToken)
    {
        var command = new OperatorCommand(request.CommandId, request.Reason);
        EventProtocol.Check(request.Decision switch
        {
            "replace" => EventProtocol.EventId(request.ReplacementId) && request.ReplacementId != id,
            "discard" or "adopt-manifest" => request.ReplacementId is null,
            _ => false
        });
        var operation = "quarantine:" + request.Decision;

        await writes.Gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            if (await IntegrationEndpoints.IsRepeatAsync(db, operation, id, command, request.ReplacementId, cancellationToken))
                return;
            var receipt = await db.Inbox.FindAsync([id], cancellationToken)
                ?? throw new ScoreRequestException(404, "quarantine_entry_not_found");
            if (receipt.Status != InboxStatus.Quarantine)
                throw new ScoreRequestException(409, "quarantine_entry_not_open");

            if (request.Decision == "replace")
            {
                var replacement = await db.Inbox.FindAsync([request.ReplacementId!], cancellationToken);
                if (replacement?.Status != InboxStatus.Applied || !SameSubject(Read(receipt), Read(replacement)))
                    throw new ScoreRequestException(409, "replacement_not_applicable");
            }

            if (request.Decision == "adopt-manifest")
                await ResetManifestAsync(db, receipt, cancellationToken);
            else
                receipt.Status = InboxStatus.Resolved;

            receipt.Blocking = false;
            IntegrationEndpoints.Audit(db, operation, id, command, request.ReplacementId, time);
            // Make the audited candidate and current facts visible to the regular drain inside this transaction.
            await db.SaveChangesAsync(cancellationToken);
            var snapshot = await DrainAsync(db, receipt.TournamentId, null, cancellationToken);
            if (request.Decision == "adopt-manifest" && receipt.Status != InboxStatus.Applied)
                throw new ScoreRequestException(409, "manifest_still_invalid");
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            feed.Committed(snapshot);
        }
        finally
        {
            writes.Gate.Release();
        }
    }

    private static async Task ResetManifestAsync(ScoresDb db, InboxRecord receipt, CancellationToken cancellationToken)
    {
        var type = Read(receipt).Type;
        if (type is not ScoresMessage.TeamSealed and not ScoresMessage.ChecksSealed)
            throw new ScoreRequestException(409, "manifest_required");
        var row = await db.Games.FindAsync([receipt.TournamentId, receipt.GameId!], cancellationToken)
            ?? throw new ScoreRequestException(409, "game_not_ready_for_manifest");
        var game = JsonSerializer.Deserialize<GameScoreState>(row.State, EventProtocol.Json)!;
        if (game.Ready)
            throw new ScoreRequestException(409, "score_snapshot_immutable");
        var current = type == ScoresMessage.TeamSealed ? game.TeamManifest : game.ChecksManifest;
        if (current is not null)
        {
            var prior = await db.Inbox.FindAsync([current.EventId], cancellationToken);
            if (prior is not null)
            {
                prior.Status = InboxStatus.Resolved;
                prior.Reason = "superseded_by_manifest:" + receipt.Id;
            }
        }
        if (type == ScoresMessage.TeamSealed)
            game.TeamManifest = null;
        else
            game.ChecksManifest = null;
        row.State = JsonSerializer.Serialize(game, EventProtocol.Json);
        receipt.Status = InboxStatus.Pending;
        receipt.Reason = null;
    }

    private static bool SameSubject(EventEnvelope<JsonElement> original, EventEnvelope<JsonElement> replacement)
    {
        if (original.TournamentId != replacement.TournamentId || original.GameId != replacement.GameId ||
            original.Producer != replacement.Producer || original.Type != replacement.Type)
            return false;

        if (original.Type == ScoresMessage.VerdictRecorded)
        {
            var left = EventProtocol.Body<CheckingVerdict>(original);
            var right = EventProtocol.Body<CheckingVerdict>(replacement);
            return left.AnonymousId == right.AnonymousId && left.Revision == right.Revision;
        }

        if (original.Type == ScoresMessage.SolutionBound)
            return EventProtocol.Body<SolutionBinding>(original).AnonymousId ==
                EventProtocol.Body<SolutionBinding>(replacement).AnonymousId;

        return original.Type is ScoresMessage.TeamSealed or ScoresMessage.ChecksSealed or
            TournamentResultMessage.SolutionsClosed or TournamentResultMessage.AppealsClosed or
            TournamentStartedForScores.MessageType || ScoreResults.IsResult(original.Type);
    }

    private async Task<ScoreboardSnapshot?> DrainAsync(ScoresDb db, string tournamentId, InboxRecord? incoming, CancellationToken cancellationToken)
    {
        var tournament = await db.Tournaments.FindAsync([tournamentId], cancellationToken);
        var context = new ScoreContext(db, tournamentId, tournament);
        var receipts = await db.Inbox.Where(x => x.TournamentId == tournamentId).ToListAsync(cancellationToken);
        if (incoming is not null)
            receipts.Add(incoming);
        context.Events = receipts;

        var pending = receipts.Where(x => x.Status == InboxStatus.Pending)
            .Select(x => (Receipt: x, Message: Read(x)))
            .OrderBy(x => x.Receipt.Id, StringComparer.Ordinal).ToList();

        bool progress;
        do
        {
            progress = false;
            foreach (var (receipt, message) in pending)
            {
                if (receipt.Status != InboxStatus.Pending)
                    continue;
                var outcome = ScoreLifecycle.Apply(db, context, message, time);
                if (outcome.Waiting)
                    continue;

                receipt.Status = outcome.Conflict is null ? InboxStatus.Applied : InboxStatus.Quarantine;
                receipt.Reason = outcome.Conflict;
                receipt.Blocking = outcome.Conflict is not null && outcome.Blocking;
                progress = true;
            }
            if (context.Projection is { } projection)
                foreach (var id in projection.GameIds)
                    progress |= ScoreFacts.CheckReady(db, context, id, time);
        } while (progress);

        context.SaveGames();
        return ScoreboardProjection.Store(context);
    }
}
