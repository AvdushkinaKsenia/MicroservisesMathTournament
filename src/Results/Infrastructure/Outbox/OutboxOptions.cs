namespace MathTournament.ResultsService.Infrastructure.Outbox;

public sealed class OutboxOptions
{
    public const string SectionName = "Results:Outbox";

    public OutboxDestinationOptions[] Destinations { get; set; } = [];

    public int PollingIntervalSeconds { get; set; } = 2;

    public int BatchSize { get; set; } = 20;

    public int MaxAttempts { get; set; } = 10;

    public int InitialRetryDelaySeconds { get; set; } = 2;

    public int MaxRetryDelaySeconds { get; set; } = 900;
}

public sealed class OutboxDestinationOptions
{
    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string? BearerToken { get; set; }

    // Пустой список означает получение всех типов событий.
    public string[] EventTypes { get; set; } = [];
}