namespace MathTournament.ResultsService.Infrastructure.Persistence;

public sealed class OutboxDelivery
{
    public required string EventId { get; set; }

    // Стабильное имя получателя, не зависящее от его URL.
    public required string Destination { get; set; }

    // Адрес фиксируется при создании доставки.
    // Nullable нужен для безопасного обновления старых SQLite-баз.
    public string? DestinationUrl { get; set; }

    public OutboxMessageEntity Message { get; set; } = null!;

    public string Status { get; set; } = OutboxStatuses.Pending;

    public int Attempts { get; set; }

    public DateTime NextAttemptAtUtc { get; set; }

    public DateTime? PublishedAtUtc { get; set; }

    public string? LastError { get; set; }

    public static void Summarize(
        OutboxMessageEntity message,
        IReadOnlyList<OutboxDelivery> deliveries)
    {
        if (deliveries.Count == 0)
        {
            message.Status = OutboxStatuses.DeadLetter;
            message.LastError = "No delivery records exist.";
            message.NextAttemptAtUtc = DateTime.MaxValue;
            message.PublishedAtUtc = null;
            return;
        }

        var pending = deliveries
            .Where(x => x.Status == OutboxStatuses.Pending)
            .OrderBy(x => x.NextAttemptAtUtc)
            .FirstOrDefault();

        var failed = deliveries
            .Where(x => x.Status == OutboxStatuses.DeadLetter)
            .OrderBy(x => x.Destination, StringComparer.Ordinal)
            .FirstOrDefault();

        message.Status = pending is not null
            ? OutboxStatuses.Pending
            : failed is not null
                ? OutboxStatuses.DeadLetter
                : OutboxStatuses.Published;

        message.Attempts = deliveries.Max(x => x.Attempts);

        message.LastError =
            failed?.LastError
            ?? deliveries.FirstOrDefault(x => x.LastError is not null)?.LastError;

        message.NextAttemptAtUtc =
            pending?.NextAttemptAtUtc ?? DateTime.MaxValue;

        message.PublishedAtUtc =
            message.Status == OutboxStatuses.Published
                ? deliveries.Max(x => x.PublishedAtUtc)
                : null;
    }
}