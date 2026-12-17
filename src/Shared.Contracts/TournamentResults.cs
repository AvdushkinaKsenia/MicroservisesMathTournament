using System.Text.Json.Serialization;

namespace MathTournament.Contracts;

public static class TournamentResultMessage
{
    public const string SolutionsClosed = "SolutionsClosed";
    public const string AppealsClosed = "AppealsClosed";
    public const string GameFinalized = "GameFinalized";
    public const string WinnerDetermined = "WinnerDetermined";
    public const string TournamentCompleted = "TournamentCompleted";
}

/// <summary>
/// GameFinalized.Score is the task score. WinnerDetermined.Score sums game placement points.
/// Points awards the place in the corresponding game or tournament (100, 98, 96, ...).
/// </summary>
public sealed record Standing(
    [property: JsonPropertyName("teamId"), JsonRequired] string TeamId,
    [property: JsonPropertyName("score"), JsonRequired] decimal Score,
    [property: JsonPropertyName("place"), JsonRequired] int Place,
    [property: JsonPropertyName("points"), JsonRequired] int Points);