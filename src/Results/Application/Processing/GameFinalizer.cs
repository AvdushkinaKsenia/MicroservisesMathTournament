
using System.Text.Json;
using MathTournament.Contracts;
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

        var sortedRows = scoresReady.Rows
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.TeamId, StringComparer.Ordinal)
            .ToList();

        var standings = new List<Standing>();

        decimal? previousScore = null;
        var currentPlace = 0;

        for (var index = 0; index < sortedRows.Count; index++)
        {
            var row = sortedRows[index];

            if (previousScore is null || row.Score != previousScore)
            {
                currentPlace = index + 1;
            }

            var points = 100 - 2 * (currentPlace - 1);

            standings.Add(new Standing(
                TeamId: row.TeamId,
                Score: row.Score,
                Place: currentPlace,
                Points: points));

            previousScore = row.Score;
        }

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
            Data: standings.ToArray());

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

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // Пересчитываем общую таблицу после фиксации результата игры.
        await tournamentFinalizer.RecalculateAsync(
            tournamentId,
            envelope.Id,
            cancellationToken);
    }
}
