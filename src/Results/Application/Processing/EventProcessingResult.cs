namespace MathTournament.ResultsService.Application.Processing;

public sealed record EventProcessingResult(
    bool Processed,
    bool Quarantined = false,
    string? Reason = null,
    bool DependencyCreated = false)
{
    public static EventProcessingResult Success(bool dependencyCreated = false) =>
        new(true, DependencyCreated: dependencyCreated);

    public static EventProcessingResult Pending(string reason) =>
        new(false, Reason: reason);

    public static EventProcessingResult Invalid(string reason) =>
        new(false, Quarantined: true, Reason: reason);
}