namespace MathTournament.ResultsService.Infrastructure.Persistence;

// Статус обработки входящего события.
public static class InboxStatuses
{
    public const string Pending = "Pending";
    public const string Processed = "Processed";
    public const string Quarantined = "Quarantined";
    public const string Resolved = "Resolved";
}

// Статус доставки исходящего события.
public static class OutboxStatuses
{
    public const string Pending = "Pending";
    public const string Published = "Published";
    public const string DeadLetter = "DeadLetter";
}

// Входящее событие, полученное Results.
public sealed class InboxMessageEntity
{
    public required string Id { get; set; }

    public required string Type { get; set; }

    public int Version { get; set; }

    public required string Producer { get; set; }

    public required string TournamentId { get; set; }

    public string? GameId { get; set; }

    public required string CorrelationId { get; set; }

    public string? CausationId { get; set; }

    public DateTime OccurredAtUtc { get; set; }

    public DateTime ReceivedAtUtc { get; set; }

    public required string PayloadJson { get; set; }

    public required string Fingerprint { get; set; }

    public string Status { get; set; } = InboxStatuses.Pending;

    public int Attempts { get; set; }

    // Когда событие разрешено повторно обработать.
    public DateTime NextAttemptAtUtc { get; set; }

    public DateTime? ProcessedAtUtc { get; set; }

    public string? LastError { get; set; }
}

// Исходящее событие, которое Results должен опубликовать.
public sealed class OutboxMessageEntity
{
    public required string Id { get; set; }

    public required string Type { get; set; }

    public int Version { get; set; }

    public required string Producer { get; set; }

    public required string TournamentId { get; set; }

    public string? GameId { get; set; }

    public required string CorrelationId { get; set; }

    public string? CausationId { get; set; }

    public required string PayloadJson { get; set; }

    public string Status { get; set; } = OutboxStatuses.Pending;

    public int Attempts { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime NextAttemptAtUtc { get; set; }

    public DateTime? PublishedAtUtc { get; set; }

    public string? LastError { get; set; }
}

// Состояние турнира, известное сервису Results.
public sealed class TournamentProjectionEntity
{
    public required string TournamentId { get; set; }

    public required string Name { get; set; }

    public required string TiePolicy { get; set; }

    public string Status { get; set; } = "Active";

    // Списки ID сохраняются в JSON.
    public required string ExpectedTeamIdsJson { get; set; }

    public required string ExpectedGameIdsJson { get; set; }

    public DateTime StartedAtUtc { get; set; }

    public DateTime? CompletedAtUtc { get; set; }
}

// Состояние отдельной игры.
public sealed class GameProjectionEntity
{
    public required string GameId { get; set; }

    public required string TournamentId { get; set; }

    public string Status { get; set; } = "Waiting";

    public bool SolutionsClosed { get; set; }

    public bool AppealsClosed { get; set; }

    public bool ScoresReady { get; set; }

    public bool Finalized { get; set; }

    // Полный снимок Scores в JSON.
    public string? ScoresSnapshotJson { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    public DateTime? FinalizedAtUtc { get; set; }
}

// Итог одной команды в одной игре.
public sealed class GameResultEntity
{
    public long Id { get; set; }

    public required string TournamentId { get; set; }

    public required string GameId { get; set; }

    public required string TeamId { get; set; }

    public decimal Score { get; set; }

    public int Place { get; set; }

    public int Points { get; set; }
}

// Накопительный результат команды в турнире.
public sealed class TournamentStandingEntity
{
    public long Id { get; set; }

    public required string TournamentId { get; set; }

    public required string TeamId { get; set; }

    public decimal TotalScore { get; set; }

    public int TotalPoints { get; set; }

    public int Place { get; set; }

    public bool IsWinner { get; set; }
}

// Аудит ручных решений оператора по событиям Inbox Quarantine.
public sealed class InboxResolutionAuditEntity
{
    public long Id { get; set; }

    public required string InboxMessageId { get; set; }

    public required string OperatorName { get; set; }

    public required string Action { get; set; }

    public required string Reason { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}