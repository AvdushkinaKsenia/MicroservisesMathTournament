
using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.ResultsService.Domain;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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
        // При обработке Inbox транзакция уже открыта.
        // В таком случае используем её, не создавая вложенную SQLite-транзакцию.
        IDbContextTransaction? ownedTransaction = null;

        if (db.Database.CurrentTransaction is null)
        {
            ownedTransaction =
                await db.Database.BeginTransactionAsync(cancellationToken);
        }

        try
        {
            var game = await db.Games
                .FirstOrDefaultAsync(
                    x => x.TournamentId == tournamentId
                        && x.GameId == gameId,
                    cancellationToken);

            if (game is null || game.Finalized)
            {
                if (ownedTransaction is not null)
                {
                    await ownedTransaction.RollbackAsync(cancellationToken);
                }

                return;
            }

            if (!game.SolutionsClosed
                || !game.AppealsClosed
                || !game.ScoresReady)
            {
                if (ownedTransaction is not null)
                {
                    await ownedTransaction.RollbackAsync(cancellationToken);
                }

                return;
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

            db.Enqueue(new OutboxMessageEntity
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

            // Сохраняем игровой результат, признак финализации и Outbox.
            // Если мы внутри InboxProcessor, все записи остаются в его транзакции.
            await db.SaveChangesAsync(cancellationToken);

            // Накопительный зачёт и WinnerDetermined создаются в той же транзакции.
            await tournamentFinalizer.RecalculateInTransactionAsync(
                tournamentId,
                envelope.Id,
                cancellationToken);

            await db.SaveChangesAsync(cancellationToken);

            if (ownedTransaction is not null)
            {
                await ownedTransaction.CommitAsync(cancellationToken);
            }
        }
        catch
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.RollbackAsync(
                    CancellationToken.None);
            }

            throw;
        }
        finally
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.DisposeAsync();
            }
        }
    }
}
