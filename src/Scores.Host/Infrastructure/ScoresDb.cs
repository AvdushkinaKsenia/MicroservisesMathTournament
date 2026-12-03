using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Scores.Host;

internal sealed class ScoresDb(DbContextOptions<ScoresDb> options) : DbContext(options)
{
    internal DbSet<TournamentRecord> Tournaments => Set<TournamentRecord>();
    internal DbSet<GameRecord> Games => Set<GameRecord>();
    internal DbSet<InboxRecord> Inbox => Set<InboxRecord>();
    internal DbSet<OutboxRecord> Outbox => Set<OutboxRecord>();
    internal DbSet<OperatorAudit> Audit => Set<OperatorAudit>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<TournamentRecord>().ToTable("tournaments").HasKey(x => x.Id);
        model.Entity<GameRecord>().ToTable("games").HasKey(x => new { x.TournamentId, x.GameId });
        model.Entity<InboxRecord>().ToTable("inbox").HasKey(x => x.Id);
        model.Entity<InboxRecord>().HasIndex(x => new { x.TournamentId, x.Status, x.GameId });
        model.Entity<OutboxRecord>().ToTable("outbox").HasKey(x => x.Id);
        model.Entity<OutboxRecord>().HasIndex(x => new { x.Status, x.NextAttemptMs, x.Destination });
        model.Entity<OperatorAudit>().ToTable("operator_audit").HasKey(x => x.CommandId);
    }
}

internal sealed class TournamentRecord
{
    public required string Id { get; init; }
    public required string Projection { get; init; }
    public bool Completed { get; set; }
    public string? Standings { get; set; }
    public long SnapshotVersion { get; set; }
    public string? SnapshotJson { get; set; }
}

internal sealed class GameRecord
{
    public required string TournamentId { get; init; }
    public required string GameId { get; init; }
    public string State { get; set; } = "{}";
}

internal sealed class InboxRecord
{
    public required string Id { get; init; }
    public required string TournamentId { get; init; }
    public string? GameId { get; init; }
    public required string Envelope { get; init; }
    public string Status { get; set; } = InboxStatus.Pending;
    public string? Reason { get; set; }
    public bool Blocking { get; set; }
}

internal static class InboxStatus
{
    internal const string Pending = "Pending";
    internal const string Applied = "Applied";
    internal const string Quarantine = "Quarantine";
    internal const string Resolved = "Resolved";
    internal const string Ignored = "Ignored";
}

internal sealed class OutboxRecord
{
    public required string Id { get; init; }
    public required string Destination { get; init; }
    public required string Envelope { get; init; }
    public string Status { get; set; } = OutboxStatus.Pending;
    public int Attempts { get; set; }
    public long NextAttemptMs { get; set; }
    public string? LastError { get; set; }
}

internal static class OutboxStatus
{
    internal const string Pending = "Pending";
    internal const string Sent = "Sent";
    internal const string DeadLetter = "DeadLetter";
}

internal sealed class OperatorAudit
{
    public required string CommandId { get; init; }
    public required string Operation { get; init; }
    public required string EventId { get; init; }
    public required string Reason { get; init; }
    public string? ReplacementId { get; init; }
    public required DateTimeOffset At { get; init; }
    public string Actor { get; init; } = "operator";
}

internal sealed class ScoresDesignFactory : IDesignTimeDbContextFactory<ScoresDb>
{
    public ScoresDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ScoresDb>().UseSqlite("Data Source=scores.db").Options);
}
