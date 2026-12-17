namespace MathTournament.ResultsService.Infrastructure.Persistence;

public sealed class OutboxDelivery
{
    public required string EventId { get; set; }
    public required string Destination { get; set; }
    public OutboxMessageEntity Message { get; set; } = null!;
    public string Status { get; set; } = OutboxStatuses.Pending;
    public int Attempts { get; set; }
    public DateTime NextAttemptAtUtc { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public string? LastError { get; set; }

    public static void Summarize(OutboxMessageEntity message, IReadOnlyList<OutboxDelivery> deliveries)
    {
        var pending = deliveries.Where(x => x.Status == OutboxStatuses.Pending)
            .OrderBy(x => x.NextAttemptAtUtc).FirstOrDefault();
        var failed = deliveries.FirstOrDefault(x => x.Status == OutboxStatuses.DeadLetter);
        message.Status = pending?.Status ?? failed?.Status ?? OutboxStatuses.Published;
        message.Attempts = deliveries.Max(x => x.Attempts);
        message.LastError = failed?.LastError ?? deliveries.FirstOrDefault(x => x.LastError != null)?.LastError;
        message.NextAttemptAtUtc = pending?.NextAttemptAtUtc ?? DateTime.MaxValue;
        message.PublishedAtUtc = message.Status == OutboxStatuses.Published
            ? deliveries.Max(x => x.PublishedAtUtc) : null;
    }
}
