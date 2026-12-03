namespace MathTournament.ResultsService.Application.Processing;

public sealed record EventProcessingResult(
    bool Processed,
    bool Quarantined = false,
    string? Reason = null)
{
    public static EventProcessingResult Success() =>
        new(true);

    public static EventProcessingResult Pending(string reason) =>
        new(false, Reason: reason);

    public static EventProcessingResult Invalid(string reason) =>
        new(false, Quarantined: true, Reason: reason);
}