using MathTournament.TournamentService.Domain;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Infrastructure;

internal sealed class TournamentDb(DbContextOptions<TournamentDb> options) : DbContext(options)
{
    internal DbSet<Tournament> Tournaments => Set<Tournament>();
    internal DbSet<CommandReceipt> Receipts => Set<CommandReceipt>();
    internal DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    internal IQueryable<Tournament> Aggregates => Tournaments
        .Include(tournament => tournament.Jury)
        .Include(tournament => tournament.Games).ThenInclude(game => game.Tasks)
        .Include(tournament => tournament.Games).ThenInclude(game => game.Modifiers)
        .Include(tournament => tournament.Teams).ThenInclude(team => team.Members);

    protected override void OnModelCreating(ModelBuilder model)
    {
        var tournament = model.Entity<Tournament>().ToTable("tournaments");
        tournament.HasKey(item => item.Id);
        tournament.Property(item => item.Status).HasConversion<string>();
        tournament.HasMany(item => item.Games).WithOne().HasForeignKey(item => item.TournamentId);
        tournament.HasMany(item => item.Jury).WithOne().HasForeignKey(item => item.TournamentId);
        tournament.HasMany(item => item.Teams).WithOne().HasForeignKey(item => item.TournamentId);

        var game = model.Entity<Game>().ToTable("games");
        game.HasKey(item => new { item.TournamentId, item.Id });
        game.HasMany(item => item.Tasks).WithOne().HasForeignKey(item => new { item.TournamentId, item.GameId });
        game.HasMany(item => item.Modifiers).WithOne().HasForeignKey(item => new { item.TournamentId, item.GameId });
        model.Entity<GameTask>().ToTable("tasks").HasKey(item => new { item.TournamentId, item.GameId, item.Id });
        model.Entity<FormModifier>().ToTable("form_modifiers").HasKey(item => new { item.TournamentId, item.GameId, item.Id });
        model.Entity<JuryMember>().ToTable("jury_members").HasKey(item => new { item.TournamentId, item.Id });

        var team = model.Entity<Team>().ToTable("teams");
        team.HasKey(item => new { item.TournamentId, item.Id });
        team.HasMany(item => item.Members).WithOne().HasForeignKey(item => new { item.TournamentId, item.TeamId });
        model.Entity<Registration>().ToTable("registrations").HasKey(item => new { item.TournamentId, item.Id });

        model.Entity<CommandReceipt>().ToTable("command_receipts").HasKey(item => new { item.Actor, item.Key });
        model.Entity<OutboxMessage>().ToTable("outbox").HasKey(item => item.Id);
    }
}

internal sealed record CommandReceipt(string Actor, string Key, string Fingerprint, int StatusCode, string Response);

internal sealed record OutboxMessage(string Id, string TournamentId, string Destination, string Data, DateTimeOffset OccurredAt);