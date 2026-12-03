using System.Text.Json.Serialization;

namespace MathTournament.Contracts;

public static class PreparationMessage
{
    public const string ReserveScoreboard = "ReserveScoreboard";
    public const string ReleaseScoreboard = "ReleaseScoreboard";
    public const string ScoreboardReserved = "ScoreboardReserved";
    public const string ScoreboardPreparationRejected = "ScoreboardPreparationRejected";
    public const string ScoreboardReleased = "ScoreboardReleased";
    public const string ReserveForms = "ReserveForms";
    public const string ReleaseForms = "ReleaseForms";
    public const string FormsReserved = "FormsReserved";
    public const string FormsPreparationRejected = "FormsPreparationRejected";
    public const string FormsReleased = "FormsReleased";
}

public sealed record ReserveScoreboard(
    [property: JsonPropertyName("attemptId")] string AttemptId,
    [property: JsonPropertyName("deadline")] DateTimeOffset Deadline,
    [property: JsonPropertyName("teamIds")] IReadOnlyList<string> TeamIds,
    [property: JsonPropertyName("taskIds")] IReadOnlyList<string> TaskIds);

public sealed record ReserveForms(
    [property: JsonPropertyName("attemptId")] string AttemptId,
    [property: JsonPropertyName("deadline")] DateTimeOffset Deadline,
    [property: JsonPropertyName("teamIds")] IReadOnlyList<string> TeamIds,
    [property: JsonPropertyName("taskIds")] IReadOnlyList<string> TaskIds,
    [property: JsonPropertyName("formTypes")] IReadOnlyList<string> FormTypes);

public sealed record ReleaseReservation([property: JsonPropertyName("attemptId")] string AttemptId);

public sealed record PreparationReply(
    [property: JsonPropertyName("attemptId")] string AttemptId,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record TaskScoreRule(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("correct")] decimal Correct,
    [property: JsonPropertyName("incorrect")] decimal Incorrect);

public sealed record GameStartedForScores(
    [property: JsonPropertyName("attemptId")] string AttemptId,
    [property: JsonPropertyName("solutionsDue")] DateTimeOffset SolutionsDue,
    [property: JsonPropertyName("appealsDue")] DateTimeOffset AppealsDue,
    [property: JsonPropertyName("tasks")] IReadOnlyList<TaskScoreRule> Tasks,
    [property: JsonPropertyName("modifiers")] IReadOnlyDictionary<string, decimal> Modifiers)
{
    public const string MessageType = nameof(GameStartedForScores);
}

public sealed record GameStartedForResults(
    [property: JsonPropertyName("solutionsDue")] DateTimeOffset SolutionsDue,
    [property: JsonPropertyName("appealsDue")] DateTimeOffset AppealsDue)
{
    public const string MessageType = nameof(GameStartedForResults);
}

public sealed record GameStartedForForms(
    [property: JsonPropertyName("attemptId")] string AttemptId,
    [property: JsonPropertyName("solutionsDue")] DateTimeOffset SolutionsDue,
    [property: JsonPropertyName("appealsDue")] DateTimeOffset AppealsDue)
{
    public const string MessageType = nameof(GameStartedForForms);
}

public sealed record GameStartedForSimulator(
    [property: JsonPropertyName("attemptId")] string AttemptId,
    [property: JsonPropertyName("solutionsDue")] DateTimeOffset SolutionsDue,
    [property: JsonPropertyName("appealsDue")] DateTimeOffset AppealsDue,
    [property: JsonPropertyName("taskIds")] IReadOnlyList<string> TaskIds,
    [property: JsonPropertyName("formTypes")] IReadOnlyList<string> FormTypes)
{
    public const string MessageType = nameof(GameStartedForSimulator);
}