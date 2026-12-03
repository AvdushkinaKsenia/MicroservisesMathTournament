using MathTournament.Contracts;

namespace Scores.Host;

internal sealed class GameScoreState
{
    public Dictionary<string, ScoreboardReservation> Attempts { get; init; } = new(StringComparer.Ordinal);
    public GameStartedForScores? Started { get; set; }
    public Dictionary<string, Dictionary<string, ScoreCell>> Cells { get; init; } = new(StringComparer.Ordinal);
    public bool SolutionsClosed { get; set; }
    public bool AppealsClosed { get; set; }
}

internal sealed record ScoreboardReservation(string Status, ReserveScoreboard? Request, string? Reason = null);
internal sealed record ScoreCell(string Status = "NotSubmitted", decimal Points = 0);
