using System.Text.Json.Serialization;

namespace MathTournament.Contracts;

public static class ScoresMessage
{
    public const int FactsVersion = 1;
    public const int ReadyVersion = 2;
    public const string SolutionBound = "SolutionBound";
    public const string VerdictRecorded = "VerdictRecorded";
    public const string TeamSealed = "TeamSealed";
    public const string ChecksSealed = "ChecksSealed";
    public const string ScoresReady = "ScoresReady";
}

public sealed record SolutionBinding(
    [property: JsonPropertyName("anonymousId"), JsonRequired] string AnonymousId,
    [property: JsonPropertyName("teamId"), JsonRequired] string TeamId,
    [property: JsonPropertyName("taskId"), JsonRequired] string TaskId,
    [property: JsonPropertyName("formType"), JsonRequired] string FormType);

public sealed record CheckingVerdict(
    [property: JsonPropertyName("anonymousId"), JsonRequired] string AnonymousId,
    [property: JsonPropertyName("revision"), JsonRequired] int Revision,
    [property: JsonPropertyName("outcome"), JsonRequired] string Outcome,
    [property: JsonPropertyName("juryId"), JsonRequired] string JuryId,
    [property: JsonPropertyName("authority"), JsonRequired] string Authority);

public sealed record TeamManifest(
    [property: JsonPropertyName("anonymousIds"), JsonRequired] IReadOnlyList<string> AnonymousIds);

public sealed record ChecksManifest(
    [property: JsonPropertyName("verdictEventIds"), JsonRequired] IReadOnlyList<string> VerdictEventIds);

public sealed record TeamScore(
    [property: JsonPropertyName("teamId"), JsonRequired] string TeamId,
    [property: JsonPropertyName("score"), JsonRequired] decimal Score);

public sealed record ScoresReady(
    [property: JsonPropertyName("rows"), JsonRequired] IReadOnlyList<TeamScore> Rows,
    [property: JsonPropertyName("appliedVerdicts"), JsonRequired] IReadOnlyList<string> AppliedVerdicts);