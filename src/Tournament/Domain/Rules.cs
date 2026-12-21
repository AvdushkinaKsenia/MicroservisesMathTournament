using System.Diagnostics.CodeAnalysis;

namespace MathTournament.TournamentService.Domain;

public sealed record Settings(string? Name, DateTimeOffset Starts, DateTimeOffset Ends,
    string? Regulation, string[]? Jury, string? Senior);

public sealed record GameSettings(string? Id, string? Type, TaskSettings?[]? Tasks,
    Dictionary<string, decimal>? Modifiers, int SolutionSeconds, int AppealSeconds);

public sealed record TaskSettings(string? Id, string? Statement, string? Reference, decimal Correct, decimal Incorrect);

public sealed record TeamRegistration(string? Id, string? Name, string? Captain, string[]? Members);

internal sealed class RuleViolation(string code, int status) : Exception(code)
{
    internal int Status { get; } = status;
}

internal static class Rules
{
    internal const int MaxTasks = 32;
    internal const int MaxTaskTextLength = 4096;
    internal static void Ensure([DoesNotReturnIf(false)] bool condition, string code, int status = 409)
    {
        if (!condition)
            throw new RuleViolation(code, status);
    }

    internal static bool Text(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;

    // Keep these ranges in sync with the Scores GameStartedForScores v1 validator.
    private const decimal MaximumScoreValue = 1_000_000_000m;

    internal static bool AnswerValue(decimal value) => value is >= -MaximumScoreValue and <= MaximumScoreValue;
    internal static bool FormMultiplier(decimal value) => value is > 0m and <= MaximumScoreValue;

    internal static bool ProjectionName(string? value) =>
        Text(value, 120) && !value!.Any(char.IsControl);

    internal static bool Id(string? id) =>
        Text(id, 64) && id!.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal static void Validate(Settings settings) =>
        Ensure(ProjectionName(settings.Name) && settings.Starts < settings.Ends &&
            settings.Regulation is { Length: <= 4096 } && settings.Jury is { Length: >= 2 and <= 32 } &&
            settings.Jury.All(Id) && settings.Jury.Distinct().Count() == settings.Jury.Length &&
            settings.Jury.Contains(settings.Senior), "invalid_tournament", 400);

    internal static void Validate(GameSettings settings, string gameId) =>
        Ensure(Id(gameId) && settings.Id == gameId && Text(settings.Type, 120) &&
            settings.Tasks is { Length: >= 1 and <= MaxTasks } &&
            settings.Tasks.All(task => task is not null && Id(task.Id) &&
                Text(task.Statement, MaxTaskTextLength) && Text(task.Reference, MaxTaskTextLength) &&
                AnswerValue(task.Correct) && AnswerValue(task.Incorrect)) &&
            settings.Tasks.Select(task => task!.Id).Distinct().Count() == settings.Tasks.Length &&
            settings.Modifiers is { Count: >= 1 and <= 16 } &&
            settings.Modifiers.All(modifier => Id(modifier.Key) && FormMultiplier(modifier.Value)) &&
            settings.SolutionSeconds > 0 && settings.AppealSeconds >= settings.SolutionSeconds,
            "invalid_game", 400);

    internal static void Validate(TeamRegistration registration) =>
        Ensure(Id(registration.Id) && ProjectionName(registration.Name) &&
            registration.Members is { Length: 4 } && registration.Members.All(Id) &&
            registration.Members.Distinct().Count() == 4 && registration.Members.Contains(registration.Captain),
            "exactly_four_distinct_members", 400);
}