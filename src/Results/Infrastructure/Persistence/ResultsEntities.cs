
namespace MathTournament.ResultsService.Infrastructure.Persistence;

public static class InboxStatuses
{
    public const string Pending = "Pending";
    public const string Processed = "Processed";
    public const string Quarantined = "Quarantined";
    public const string Resolved = "Resolved";
}

public static class OutboxStatuses
{
    public const string Pending = "Pending";
    public const string Published = "Published";
    public const string DeadLetter = "DeadLetter";
}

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
    public DateTime NextAttemptAtUtc { get; set; }
    public DateTime? ProcessedAtUtc { get; set; }
    public string? LastError { get; set; }
}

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

public sealed class TournamentProjectionEntity
{
    public required string TournamentId { get; set; }
    public required string Name { get; set; }
    public required string TiePolicy { get; set; }
    public string Status { get; set; } = "Active";

    // Оставляем на время перехода на нормализованные таблицы.
    public required string ExpectedTeamIdsJson { get; set; }
    public required string ExpectedGameIdsJson { get; set; }

    public DateTime StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public ICollection<TournamentTeamEntity> Teams { get; set; } =
        new List<TournamentTeamEntity>();

    public ICollection<GameProjectionEntity> Games { get; set; } =
        new List<GameProjectionEntity>();
}

public sealed class TournamentTeamEntity
{
    public required string TournamentId { get; set; }
    public required string TeamId { get; set; }
    public required string Name { get; set; }

    public TournamentProjectionEntity? Tournament { get; set; }
}

public sealed class GameProjectionEntity
{
    public required string GameId { get; set; }
    public required string TournamentId { get; set; }
    public string Status { get; set; } = "Waiting";

    public bool SolutionsClosed { get; set; }
    public bool AppealsClosed { get; set; }
    public bool ScoresReady { get; set; }
    public bool Finalized { get; set; }

    // Старое поле сохраняется для обратной совместимости.
    public string? ScoresSnapshotJson { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? FinalizedAtUtc { get; set; }

    public TournamentProjectionEntity? Tournament { get; set; }
    public GameWindowEntity? Window { get; set; }
    public ICollection<GameClosureEntity> Closures { get; set; } =
        new List<GameClosureEntity>();

    public ScoresSnapshotEntity? ScoresSnapshot { get; set; }
}

public sealed class GameWindowEntity
{
    public required string TournamentId { get; set; }
    public required string GameId { get; set; }

    public DateTime SolutionsDueUtc { get; set; }
    public DateTime AppealsDueUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public GameProjectionEntity? Game { get; set; }
}

public static class GameClosureTypes
{
    public const string Solutions = "Solutions";
    public const string Appeals = "Appeals";
}

public sealed class GameClosureEntity
{
    public long Id { get; set; }

    public required string TournamentId { get; set; }
    public required string GameId { get; set; }
    public required string WindowType { get; set; }

    // В контракте событие передаёт deadline, а не время фактического получения.
    public DateTime DeadlineUtc { get; set; }

    public required string SourceEventId { get; set; }
    public DateTime ReceivedAtUtc { get; set; }

    public GameProjectionEntity? Game { get; set; }
}

public sealed class ScoresSnapshotEntity
{
    public required string TournamentId { get; set; }
    public required string GameId { get; set; }

    public required string PayloadJson { get; set; }
    public required string Fingerprint { get; set; }

    public required string SourceEventId { get; set; }
    public DateTime ConfirmedAtUtc { get; set; }

    public GameProjectionEntity? Game { get; set; }
}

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

public sealed class InboxResolutionAuditEntity
{
    public long Id { get; set; }
    public required string InboxMessageId { get; set; }
    public required string OperatorName { get; set; }
    public required string Action { get; set; }
    public required string Reason { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
