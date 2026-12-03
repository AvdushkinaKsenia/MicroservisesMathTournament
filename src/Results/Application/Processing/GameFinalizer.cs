using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.ResultsService.Domain;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Application.Processing;

public sealed class GameFinalizer(
    ResultsDbContext db,
    TimeProvider timeProvider,
    TournamentFinalizer tournamentFinalizer)
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task TryFinalizeAsync(
        string tournamentId,
        string gameId,
        string causationId,
        CancellationToken cancellationToken)
    {
        await using var transaction =
            await db.Database.BeginTransactionAsync(cancellationToken);

        var game = await db.Games
            .FirstOrDefaultAsync(
                x => x.GameId == gameId,
                cancellationToken);

        if (game is null || game.Finalized)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        if (!game.SolutionsClosed
            || !game.AppealsClosed
            || !game.ScoresReady)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        if (game.TournamentId != tournamentId)
        {
            throw new InvalidOperationException(
                "Game belongs to another tournament.");
        }

        if (string.IsNullOrWhiteSpace(game.ScoresSnapshotJson))
        {
            throw new InvalidOperationException(
                "Scores snapshot is missing.");
        }

        var scoresReady =
            JsonSerializer.Deserialize<ScoresReady>(
                game.ScoresSnapshotJson,
                JsonOptions);

        if (scoresReady is null || scoresReady.Rows.Count == 0)
        {
            throw new InvalidOperationException(
                "Scores snapshot contains no results.");
        }

        // Проверяем полный состав команд турнира.
        var expectedTeamIdsJson = await db.Tournaments
            .Where(x => x.TournamentId == tournamentId)
            .Select(x => x.ExpectedTeamIdsJson)
            .FirstOrDefaultAsync(cancellationToken);

        if (expectedTeamIdsJson is null)
        {
            throw new InvalidOperationException(
                "Tournament projection is missing.");
        }

        var expectedTeamIds =
            JsonSerializer.Deserialize<string[]>(
                expectedTeamIdsJson,
                JsonOptions) ?? [];

        var receivedTeamIds = scoresReady.Rows
            .Select(x => x.TeamId)
            .ToArray();

        if (receivedTeamIds.Length != expectedTeamIds.Length
            || receivedTeamIds
                .Distinct(StringComparer.Ordinal)
                .Count() != receivedTeamIds.Length
            || !expectedTeamIds
                .ToHashSet(StringComparer.Ordinal)
                .SetEquals(receivedTeamIds))
        {
            throw new InvalidOperationException(
                "Scores snapshot must contain exactly one row for every registered team.");
        }

        // Чистый расчёт мест вынесен в Domain.
        var standings = RankingCalculator
            .CalculateGame(scoresReady.Rows)
            .ToArray();

        var now = timeProvider.GetUtcNow();

        foreach (var standing in standings)
        {
            db.GameResults.Add(new GameResultEntity
            {
                TournamentId = tournamentId,
                GameId = gameId,
                TeamId = standing.TeamId,
                Score = standing.Score,
                Place = standing.Place,
                Points = standing.Points
            });
        }

        game.Finalized = true;
        game.Status = "Finalized";
        game.FinalizedAtUtc = now.UtcDateTime;
        game.UpdatedAtUtc = now.UtcDateTime;

        var envelope = new EventEnvelope<Standing[]>(
            Id: Guid.NewGuid().ToString("N"),
            Version: 1,
            Type: TournamentResultMessage.GameFinalized,
            Producer: "results",
            TournamentId: tournamentId,
            GameId: gameId,
            OccurredAt: now,
            CorrelationId: tournamentId,
            CausationId: causationId,
            Data: standings);

        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Id = envelope.Id,
            Type = envelope.Type,
            Version = envelope.Version,
            Producer = envelope.Producer,
            TournamentId = envelope.TournamentId,
            GameId = envelope.GameId,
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

        // Сохраняем изменения внутри транзакции,
        // чтобы пересчёт турнира увидел финализированную игру.
        await db.SaveChangesAsync(cancellationToken);

        // Пересчитываем накопительную таблицу и итог турнира
        // в рамках той же транзакции.
        await tournamentFinalizer.RecalculateInTransactionAsync(
            tournamentId,
            envelope.Id,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }
}