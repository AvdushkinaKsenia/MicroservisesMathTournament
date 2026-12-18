using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MathTournament.ResultsService.Infrastructure.Outbox;

namespace MathTournament.ResultsService.Infrastructure.Persistence;

public sealed class ResultsDbContext(
    DbContextOptions<ResultsDbContext> options, IOptions<OutboxOptions>? outbox = null)
    : DbContext(options)
{
    public DbSet<OutboxDelivery> OutboxDeliveries => Set<OutboxDelivery>();

    public void Enqueue(OutboxMessageEntity message)
    {
        OutboxMessages.Add(message);
        AssignRoutes(message, outbox?.Value ?? new OutboxOptions());
    }

    public void AssignRoutes(OutboxMessageEntity message, OutboxOptions settings)
    {
        var deliveries = settings.DeliveriesFor(message).ToList();
        if (deliveries.Count == 0)
        {
            // An empty name is reserved for an unroutable envelope. Only an operator may bind it later.
            message.Status = OutboxStatuses.DeadLetter;
            message.LastError = $"No configured destination for {message.Type}.";
            deliveries.Add(new OutboxDelivery
            {
                EventId = message.Id,
                Destination = "",
                Status = message.Status,
                Attempts = message.Attempts,
                LastError = message.LastError,
                NextAttemptAtUtc = DateTime.MaxValue
            });
        }
        OutboxDeliveries.AddRange(deliveries);
    }

    public DbSet<InboxMessageEntity> InboxMessages =>
        Set<InboxMessageEntity>();

    public DbSet<OutboxMessageEntity> OutboxMessages =>
        Set<OutboxMessageEntity>();

    public DbSet<TournamentProjectionEntity> Tournaments =>
        Set<TournamentProjectionEntity>();

    public DbSet<GameProjectionEntity> Games =>
        Set<GameProjectionEntity>();

    public DbSet<GameResultEntity> GameResults =>
        Set<GameResultEntity>();

    public DbSet<TournamentStandingEntity> TournamentStandings =>
        Set<TournamentStandingEntity>();

    public DbSet<InboxResolutionAuditEntity> InboxResolutionAudits =>
        Set<InboxResolutionAuditEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        ConfigureInbox(modelBuilder);
        ConfigureOutbox(modelBuilder);
        var delivery = modelBuilder.Entity<OutboxDelivery>();
        delivery.HasKey(x => new { x.EventId, x.Destination });
        delivery.HasOne(x => x.Message).WithMany().HasForeignKey(x => x.EventId);
        delivery.HasIndex(x => new { x.Status, x.Destination, x.NextAttemptAtUtc });
        ConfigureTournaments(modelBuilder);
        ConfigureGames(modelBuilder);
        ConfigureGameResults(modelBuilder);
        ConfigureTournamentStandings(modelBuilder);
        ConfigureInboxResolutionAudits(modelBuilder);
    }

    private static void ConfigureInbox(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<InboxMessageEntity>();

        entity.ToTable("InboxMessages");

        entity.HasKey(x => x.Id);

        entity.Property(x => x.Id).HasMaxLength(200);
        entity.Property(x => x.Type).HasMaxLength(150).IsRequired();
        entity.Property(x => x.Producer).HasMaxLength(100).IsRequired();
        entity.Property(x => x.TournamentId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.GameId).HasMaxLength(200);
        entity.Property(x => x.CorrelationId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.CausationId).HasMaxLength(200);
        entity.Property(x => x.Status).HasMaxLength(30).IsRequired();
        entity.Property(x => x.Fingerprint).HasMaxLength(128).IsRequired();
        entity.Property(x => x.PayloadJson).IsRequired();

        entity.HasIndex(x => new
        {
            x.TournamentId,
            x.GameId,
            x.Status
        });

        entity.HasIndex(x => new
        {
            x.Status,
            x.NextAttemptAtUtc,
            x.ReceivedAtUtc
        });

        entity.HasIndex(x => x.ReceivedAtUtc);

        entity.HasIndex(x => x.Fingerprint);
    }

    private static void ConfigureOutbox(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<OutboxMessageEntity>();

        entity.ToTable("OutboxMessages");

        entity.HasKey(x => x.Id);

        entity.Property(x => x.Id).HasMaxLength(200);
        entity.Property(x => x.Type).HasMaxLength(150).IsRequired();
        entity.Property(x => x.Producer).HasMaxLength(100).IsRequired();
        entity.Property(x => x.TournamentId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.GameId).HasMaxLength(200);
        entity.Property(x => x.CorrelationId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.CausationId).HasMaxLength(200);
        entity.Property(x => x.Status).HasMaxLength(30).IsRequired();
        entity.Property(x => x.PayloadJson).IsRequired();

        entity.HasIndex(x => new
        {
            x.Status,
            x.NextAttemptAtUtc
        });

        entity.HasIndex(x => new
        {
            x.TournamentId,
            x.GameId
        });
    }

    private static void ConfigureTournaments(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<TournamentProjectionEntity>();

        entity.ToTable("Tournaments");

        entity.HasKey(x => x.TournamentId);

        entity.Property(x => x.TournamentId).HasMaxLength(200);
        entity.Property(x => x.Name).HasMaxLength(300).IsRequired();
        entity.Property(x => x.TiePolicy).HasMaxLength(100).IsRequired();
        entity.Property(x => x.Status).HasMaxLength(30).IsRequired();
        entity.Property(x => x.ExpectedTeamIdsJson).IsRequired();
        entity.Property(x => x.ExpectedGameIdsJson).IsRequired();

        entity.HasIndex(x => x.Status);
    }

    private static void ConfigureGames(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<GameProjectionEntity>();

        entity.ToTable("Games");

        entity.HasKey(x => new { x.TournamentId, x.GameId });

        entity.Property(x => x.GameId).HasMaxLength(200);
        entity.Property(x => x.TournamentId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.Status).HasMaxLength(30).IsRequired();

        entity.HasIndex(x => new
        {
            x.TournamentId,
            x.Status
        });

        entity.HasIndex(x => x.Finalized);
    }

    private static void ConfigureGameResults(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<GameResultEntity>();

        entity.ToTable("GameResults");

        entity.HasKey(x => x.Id);

        entity.Property(x => x.TournamentId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.GameId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.TeamId).HasMaxLength(200).IsRequired();

        entity.HasIndex(x => new
        {
            x.TournamentId,
            x.GameId,
            x.TeamId
        }).IsUnique();

        entity.HasIndex(x => new
        {
            x.TournamentId,
            x.Place
        });
    }

    private static void ConfigureTournamentStandings(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<TournamentStandingEntity>();

        entity.ToTable("TournamentStandings");

        entity.HasKey(x => x.Id);

        entity.Property(x => x.TournamentId).HasMaxLength(200).IsRequired();
        entity.Property(x => x.TeamId).HasMaxLength(200).IsRequired();

        entity.HasIndex(x => new
        {
            x.TournamentId,
            x.TeamId
        }).IsUnique();

        entity.HasIndex(x => new
        {
            x.TournamentId,
            x.Place
        });
    }

    private static void ConfigureInboxResolutionAudits(
        ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<InboxResolutionAuditEntity>();

        entity.ToTable("InboxResolutionAudits");

        entity.HasKey(x => x.Id);

        entity.Property(x => x.InboxMessageId)
            .HasMaxLength(200)
            .IsRequired();

        entity.Property(x => x.OperatorName)
            .HasMaxLength(200)
            .IsRequired();

        entity.Property(x => x.Action)
            .HasMaxLength(50)
            .IsRequired();

        entity.Property(x => x.Reason)
            .HasMaxLength(1000)
            .IsRequired();

        entity.HasIndex(x => x.InboxMessageId);
    }
}