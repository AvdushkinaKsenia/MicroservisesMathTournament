namespace Scores.Host;

internal sealed record OperatorCommand(string CommandId, string Reason);
internal sealed record ResolutionCommand(string CommandId, string Reason, string Decision, string? ReplacementId = null);
internal sealed record ScoreIssue(string Id, string TournamentId, string? GameId, string? Code, bool Blocking);
internal sealed record DeadLetterInfo(string Id, string Destination, string? Error, int Attempts);
internal sealed record ScoreDiagnostics(int Pending, int OutboxPending, IReadOnlyList<ScoreIssue> Quarantine,
    IReadOnlyList<DeadLetterInfo> DeadLetters, CacheCounters Cache);
internal sealed record CacheCounters(long Hits, long Misses);

internal interface IScoreOperations
{
    Task<ScoreDiagnostics> ReadAsync(CancellationToken cancellationToken);
    Task RetryAsync(string id, OperatorCommand command, CancellationToken cancellationToken);
}
