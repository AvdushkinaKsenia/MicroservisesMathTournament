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

internal sealed class ScoreInbox(IDbContextFactory<ScoresDb> factory, ScoreWrites writes, TimeProvider time)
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
            await DrainAsync(db, message.TournamentId, receipt, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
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
                .Select(x => x.TournamentId).Distinct().ToListAsync(cancellationToken);
            foreach (var tournament in ids)
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                await DrainAsync(db, tournament, null, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
        }
        finally
        {
            writes.Gate.Release();
        }
    }

    internal static EventEnvelope<JsonElement> Read(InboxRecord receipt) =>
        JsonSerializer.Deserialize<EventEnvelope<JsonElement>>(receipt.Envelope, EventProtocol.Json)!;

    private async Task DrainAsync(ScoresDb db, string tournamentId, InboxRecord? incoming, CancellationToken cancellationToken)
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
    }
}
