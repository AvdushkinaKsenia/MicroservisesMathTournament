namespace Scores.Host;

internal interface IGameRow
{
    string TournamentId { get; }
    string GameId { get; }
}

internal record TeamRow(string TournamentId, string TeamId, string Name);
internal record JuryRow(string TournamentId, string JuryId);
internal record FinalRow(string TournamentId, string TeamId, decimal Score, int Place, int Points);
internal record RuleRow(string TournamentId, string GameId, string TaskId, int Position, decimal Correct, decimal Incorrect) : IGameRow;
internal record ModifierRow(string TournamentId, string GameId, string FormType, decimal Factor) : IGameRow;
internal record AttemptRow(string TournamentId, string GameId, string AttemptId, string Status, string? Reason, DateTimeOffset? Deadline) : IGameRow;
internal record AttemptItemRow(string TournamentId, string GameId, string AttemptId, string Kind, string Value) : IGameRow;
internal record CellRow(string TournamentId, string GameId, string TeamId, string TaskId, string Status, decimal Points) : IGameRow;
internal record BindingRow(string TournamentId, string GameId, string AnonymousId, string TeamId, string TaskId, string FormType) : IGameRow;
internal record VerdictRow(string TournamentId, string GameId, string AnonymousId, int Revision, string EventId,
    string Outcome, string JuryId, string Authority) : IGameRow;
internal record AliasRow(string TournamentId, string GameId, string EventId, string CanonicalId) : IGameRow;
internal record ManifestRow(string TournamentId, string GameId, string Kind, string EventId) : IGameRow;
internal record ManifestItemRow(string TournamentId, string GameId, string Kind, string Value) : IGameRow;
internal record GameFinalRow(string TournamentId, string GameId, string TeamId, decimal Score, int Place, int Points) : IGameRow;
