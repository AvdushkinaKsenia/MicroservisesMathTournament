using MathTournament.Contracts;

namespace Scores.Host;

internal static class ScoringRules
{
    internal static decimal Points(TaskScoreRule rule, decimal modifier, string outcome, decimal previous) => outcome switch
    {
        "Correct" or "AppealUpheld" => rule.Correct * modifier,
        "Incorrect" => rule.Incorrect * modifier,
        "AppealRejected" => previous,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    internal static bool IsAuthorized(TournamentStartedForScores tournament, CheckingVerdict verdict) => verdict.Authority switch
    {
        "Senior" => verdict.JuryId == tournament.SeniorJuryId,
        "Jury" => tournament.JuryIds.Contains(verdict.JuryId, StringComparer.Ordinal),
        _ => false
    };

    internal static bool KeepsAppealValid(CheckingVerdict replacement, bool hasAppliedAppeal) =>
        replacement.Revision != 1 || !hasAppliedAppeal || replacement.Outcome == "Incorrect";
}
