
using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Application.Processing;

public sealed class TournamentFinalizer(
    ResultsDbContext db,
    TimeProvider timeProvider)
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task RecalculateAsync(
        string tournamentId,
        string causationId,
        CancellationToken cancellationToken)
    {
        await using var transaction =
            await db.Database.BeginTransactionAsync(cancellationToken);

        var tournament = await db.Tournaments
            .FirstOrDefaultAsync(
                x => x.TournamentId == tournamentId,
                cancellationToken);

        if (tournament is null || tournament.Status == "Completed")
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        var expectedGameIds =
            JsonSerializer.Deserialize<string[]>(
                tournament.ExpectedGameIdsJson,
                JsonOptions) ?? [];

        if (expectedGameIds.Length == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        var finalizedGameIds = await db.Games
            .Where(x =>
                x.TournamentId == tournamentId &&
                x.Finalized)
            .Select(x => x.GameId)
            .ToListAsync(cancellationToken);

        // Пока не завершены все игры, победителя определять рано.
        if (!expectedGameIds.All(
                id => finalizedGameIds.Contains(id, StringComparer.Ordinal)))
        {
            await RebuildStandingsAsync(
                tournamentId,
                tournament.ExpectedTeamIdsJson,
                cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        await RebuildStandingsAsync(
            tournamentId,
            tournament.ExpectedTeamIdsJson,
            cancellationToken);

        var standings = await db.TournamentStandings
            .Where(x => x.TournamentId == tournamentId)
            .OrderBy(x => x.Place)
            .ThenBy(x => x.TeamId)
            .ToListAsync(cancellationToken);

        var winnerRows = standings
            .Select(x => new Standing(
                TeamId: x.TeamId,
                Score: x.TotalPoints,
                Place: x.Place,
                Points: x.TotalPoints))
            .ToArray();

        var now = timeProvider.GetUtcNow();

        tournament.Status = "Completed";
        tournament.CompletedAtUtc = now.UtcDateTime;

        // Формируем итоговое событие турнира.
        var envelope = new EventEnvelope<Standing[]>(
            Id: Guid.NewGuid().ToString("N"),
            Version: 1,
            Type: TournamentResultMessage.WinnerDetermined,
            Producer: "results",
            TournamentId: tournamentId,
            GameId: null,
            OccurredAt: now,
            CorrelationId: tournamentId,
            CausationId: causationId,
            Data: winnerRows);

        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Id = envelope.Id,
            Type = envelope.Type,
            Version = envelope.Version,
            Producer = envelope.Producer,
            TournamentId = envelope.TournamentId,
            GameId = null,
            CorrelationId = envelope.CorrelationId,
            CausationId = envelope.CausationId,
            PayloadJson = JsonSerializer.Serialize(
                envelope,
                JsonOptions),
            Status = OutboxStatuses.Pending,
            Attempts = 0,
            CreatedAtUtc = now.UtcDateTime,
            NextAttemptAtUtc = now.UtcDateTime
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task RebuildStandingsAsync(
        string tournamentId,
        string expectedTeamIdsJson,
        CancellationToken cancellationToken)
    {
        var teamIds = JsonSerializer.Deserialize<string[]>(
            expectedTeamIdsJson,
            JsonOptions) ?? [];

        var totals = await db.GameResults
            .Where(x => x.TournamentId == tournamentId)
            .GroupBy(x => x.TeamId)
            .Select(group => new
            {
                TeamId = group.Key,
                TotalScore = group.Sum(x => x.Score),
                TotalPoints = group.Sum(x => x.Points)
            })
            .ToListAsync(cancellationToken);

        var totalsByTeam = totals.ToDictionary(
            x => x.TeamId,
            StringComparer.Ordinal);

        var existing = await db.TournamentStandings
            .Where(x => x.TournamentId == tournamentId)
            .ToListAsync(cancellationToken);

        var existingByTeam = existing.ToDictionary(
            x => x.TeamId,
            StringComparer.Ordinal);

        var calculated = teamIds
            .Select(teamId =>
            {
                totalsByTeam.TryGetValue(teamId, out var total);

                return new
                {
                    TeamId = teamId,
                    TotalScore = total?.TotalScore ?? 0m,
                    TotalPoints = total?.TotalPoints ?? 0
                };
            })
            .OrderByDescending(x => x.TotalPoints)
            .ThenBy(x => x.TeamId, StringComparer.Ordinal)
            .ToList();

        var previousPoints = int.MinValue;
        var currentPlace = 0;

        for (var index = 0; index < calculated.Count; index++)
        {
            var item = calculated[index];

            if (item.TotalPoints != previousPoints)
            {
                currentPlace = index + 1;
            }

            if (existingByTeam.TryGetValue(
                    item.TeamId,
                    out var standing))
            {
                standing.TotalScore = item.TotalScore;
                standing.TotalPoints = item.TotalPoints;
                standing.Place = currentPlace;
                standing.IsWinner = currentPlace == 1;
            }
            else
            {
                db.TournamentStandings.Add(
                    new TournamentStandingEntity
                    {
                        TournamentId = tournamentId,
                        TeamId = item.TeamId,
                        TotalScore = item.TotalScore,
                        TotalPoints = item.TotalPoints,
                        Place = currentPlace,
                        IsWinner = currentPlace == 1
                    });
            }

            previousPoints = item.TotalPoints;
        }
    }
}
