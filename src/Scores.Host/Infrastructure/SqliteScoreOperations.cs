using Microsoft.EntityFrameworkCore;

namespace Scores.Host;

internal sealed class SqliteScoreOperations(IDbContextFactory<ScoresDb> factory, ScoreWrites writes, TimeProvider time,
    ScoreboardFeed feed) : IScoreOperations
{
    public async Task<ScoreDiagnostics> ReadAsync(IssueFilter filter, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var issues = await db.Inbox.AsNoTracking().Where(x => x.Status == InboxStatus.Quarantine)
            .Where(x => (filter.Id == null || x.Id == filter.Id) &&
                (filter.After == null || string.Compare(x.Id, filter.After) > 0) &&
                (filter.TournamentId == null || x.TournamentId == filter.TournamentId) &&
                (filter.GameId == null || x.GameId == filter.GameId))
            .OrderBy(x => x.Id).Take(filter.Limit).Select(x => new ScoreIssue(x.Id, x.TournamentId, x.GameId, x.Reason, x.Blocking))
            .ToListAsync(cancellationToken);
        var dead = await db.Outbox.FromSqlInterpolated($"""
            SELECT * FROM outbox WHERE Status = {OutboxStatus.DeadLetter}
              AND ({filter.Id} IS NULL OR Id = {filter.Id})
              AND ({filter.After} IS NULL OR Id > {filter.After})
              AND ({filter.TournamentId} IS NULL OR json_extract(Envelope, '$.tournamentId') = {filter.TournamentId})
              AND ({filter.GameId} IS NULL OR json_extract(Envelope, '$.gameId') = {filter.GameId})
            """).AsNoTracking()
            .OrderBy(x => x.Id).Take(filter.Limit).Select(x => new DeadLetterInfo(x.Id, x.Destination, x.LastError, x.Attempts))
            .ToListAsync(cancellationToken);
        return new(
            await db.Inbox.CountAsync(x => x.Status == InboxStatus.Pending, cancellationToken),
            await db.Outbox.CountAsync(x => x.Status == OutboxStatus.Pending, cancellationToken),
            issues, dead, feed.Counters);
    }

    public async Task RetryAsync(string id, OperatorCommand command, CancellationToken cancellationToken)
    {
        await writes.Gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            if (await OperatorAuditLog.IsRepeatAsync(db, "retry", id, command, null, cancellationToken))
                return;
            var row = await db.Outbox.FindAsync([id], cancellationToken)
                ?? throw new ScoreRequestException(404, "outbox_event_not_found");
            if (row.Status != OutboxStatus.DeadLetter)
                throw new ScoreRequestException(409, "event_not_dead_lettered");
            row.Status = OutboxStatus.Pending;
            row.NextAttemptMs = 0;
            row.LastError = null;
            OperatorAuditLog.Append(db, "retry", id, command, null, time);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            writes.Gate.Release();
        }
    }
}

internal static class OperatorAuditLog
{
    internal static async Task<bool> IsRepeatAsync(ScoresDb db, string operation, string id, OperatorCommand command,
        string? replacement, CancellationToken cancellationToken)
    {
        var prior = await db.Audit.FindAsync([command.CommandId], cancellationToken);
        if (prior is null)
            return false;
        if (prior.Operation != operation || prior.EventId != id || prior.Reason != command.Reason || prior.ReplacementId != replacement)
            throw new ScoreRequestException(409, "operator_command_conflict");
        return true;
    }

    internal static void Append(ScoresDb db, string operation, string id, OperatorCommand command, string? replacement, TimeProvider time) =>
        db.Audit.Add(new OperatorAudit
        {
            CommandId = command.CommandId, Operation = operation, EventId = id, Reason = command.Reason,
            ReplacementId = replacement, At = time.GetUtcNow()
        });
}
