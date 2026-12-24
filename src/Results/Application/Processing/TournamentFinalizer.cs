using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.ResultsService.Domain;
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

        await RecalculateInTransactionAsync(
            tournamentId,
            causationId,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    // Вызывается GameFinalizer внутри его транзакции.
    public async Task RecalculateInTransactionAsync(
        string tournamentId,
        string causationId,
        CancellationToken cancellationToken)
    {
        var tournament = await db.Tournaments
            .FirstOrDefaultAsync(
                x => x.TournamentId == tournamentId,
                cancellationToken);

        if (tournament is null || tournament.Status == "Completed")
        {
            return;
        }

        var expectedGameIds =
            JsonSerializer.Deserialize<string[]>(
                tournament.ExpectedGameIdsJson,
                JsonOptions) ?? [];

        var expectedTeamIds =
            JsonSerializer.Deserialize<string[]>(
                tournament.ExpectedTeamIdsJson,
                JsonOptions) ?? [];

        if (expectedGameIds.Length == 0 || expectedTeamIds.Length == 0)
        {
            return;
        }

        var finalizedGameIds = await db.Games
            .Where(x =>
                x.TournamentId == tournamentId &&
                x.Finalized)
            .Select(x => x.GameId)
            .ToListAsync(cancellationToken);

        var allGamesFinalized = expectedGameIds.All(
            id => finalizedGameIds.Contains(
                id,
                StringComparer.Ordinal));

        if (allGamesFinalized)
        {
            // Итог объявляется только при наличии вклада каждой команды
            // в каждой ожидаемой игре (ровно один вклад на пару игра/команда).
            var contributions = await db.GameResults
                .Where(x => x.TournamentId == tournamentId)
                .Select(x => new { x.GameId, x.TeamId })
                .Distinct()
                .ToListAsync(cancellationToken);

            var contributed = contributions
                .Select(x => (x.GameId, x.TeamId))
                .ToHashSet();

            allGamesFinalized = expectedGameIds.All(gameId =>
                expectedTeamIds.All(teamId =>
                    contributed.Contains((gameId, teamId))));
        }

        await RebuildStandingsAsync(
            tournamentId,
            tournament.ExpectedTeamIdsJson,
            allGamesFinalized,
            cancellationToken);

        // Сохраняем строки, которые могли быть только что добавлены.
        await db.SaveChangesAsync(cancellationToken);

        if (!allGamesFinalized)
        {
            return;
        }

        var standings = await db.TournamentStandings
            .Where(x => x.TournamentId == tournamentId)
            .OrderBy(x => x.Place)
            .ThenBy(x => x.TeamId)
            .ToListAsync(cancellationToken);

        // score — сумма игровых points; place — место по этой сумме;
        // points — по месту (прежний формат), без повторного суммирования.
        var winnerRows = standings
            .Select(x => new Standing(
                TeamId: x.TeamId,
                Score: x.TotalPoints,
                Place: x.Place,
                Points: RankingCalculator.PointsForPlace(x.Place)))
            .ToArray();

        var now = timeProvider.GetUtcNow();

        tournament.Status = "Completed";
        tournament.CompletedAtUtc = now.UtcDateTime;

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

        db.Enqueue(new OutboxMessageEntity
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
    }

    private async Task RebuildStandingsAsync(
        string tournamentId,
        string expectedTeamIdsJson,
        bool allGamesFinalized,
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

        // Каждая зарегистрированная команда включается в таблицу,
        // даже если она пока не набрала очков.
        var teamTotals = teamIds
            .Select(teamId =>
            {
                totalsByTeam.TryGetValue(teamId, out var total);

                return new TournamentTeamTotal(
                    TeamId: teamId,
                    TotalScore: total?.TotalScore ?? 0m,
                    TotalPoints: total?.TotalPoints ?? 0);
            })
            .ToArray();

        var calculated = RankingCalculator
            .CalculateTournament(teamTotals);

        var existing = await db.TournamentStandings
            .Where(x => x.TournamentId == tournamentId)
            .ToListAsync(cancellationToken);

        var existingByTeam = existing.ToDictionary(
            x => x.TeamId,
            StringComparer.Ordinal);

        foreach (var item in calculated)
        {
            if (existingByTeam.TryGetValue(
                    item.TeamId,
                    out var standing))
            {
                standing.TotalScore = item.TotalScore;
                standing.TotalPoints = item.TotalPoints;
                standing.Place = item.Place;
                standing.IsWinner = allGamesFinalized && item.IsWinner;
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
                        Place = item.Place,
                        IsWinner = allGamesFinalized && item.IsWinner
                    });
            }
        }
    }
}