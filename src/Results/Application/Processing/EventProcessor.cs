
using System.Text.Json;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Application.Processing;

public sealed class EventProcessor(
    ResultsDbContext db,
    TimeProvider timeProvider,
    GameFinalizer gameFinalizer)
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<EventProcessingResult> ProcessAsync(
        InboxMessageEntity message,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(message.PayloadJson);
            var root = document.RootElement;

            if (!root.TryGetProperty("data", out var data))
            {
                return EventProcessingResult.Invalid(
                    "Event data is missing.");
            }

            return message.Type switch
            {
                "TournamentStartedForResults" =>
                    await ProcessTournamentStartedAsync(
                        message, data, cancellationToken),

                "GameStartedForResults" =>
                    await ProcessGameStartedAsync(
                        message, data, cancellationToken),

                "SolutionsClosed" =>
                    await ProcessWindowClosedAsync(
                        message, true, data, cancellationToken),

                "AppealsClosed" =>
                    await ProcessWindowClosedAsync(
                        message, false, data, cancellationToken),

                "ScoresReady" =>
                    await ProcessScoresReadyAsync(
                        message, data, cancellationToken),

                _ => EventProcessingResult.Invalid(
                    $"Unsupported event type: {message.Type}.")
            };
        }
        catch (JsonException)
        {
            return EventProcessingResult.Invalid(
                "Stored event contains invalid JSON.");
        }
    }

    private async Task<EventProcessingResult> ProcessTournamentStartedAsync(
        InboxMessageEntity message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        var existing = await db.Tournaments
            .FirstOrDefaultAsync(
                x => x.TournamentId == message.TournamentId,
                cancellationToken);

        var teams = data.GetProperty("teams");
        var gameIds = data.GetProperty("gameIds");

        var teamIds = teams.EnumerateArray()
            .Select(x => x.GetProperty("id").GetString()!)
            .ToArray();

        var expectedGameIds = gameIds.EnumerateArray()
            .Select(x => x.GetString()!)
            .ToArray();

        var name = $"Tournament {message.TournamentId}";
        var tiePolicy = data.GetProperty("tiePolicy").GetString()!;

        if (existing is not null)
        {
            if (existing.ExpectedTeamIdsJson !=
                    JsonSerializer.Serialize(teamIds, JsonOptions)
                || existing.ExpectedGameIdsJson !=
                    JsonSerializer.Serialize(expectedGameIds, JsonOptions)
                || existing.TiePolicy != tiePolicy)
            {
                return EventProcessingResult.Invalid(
                    "Tournament projection conflicts with an existing tournament.");
            }

            return EventProcessingResult.Success();
        }

        db.Tournaments.Add(new TournamentProjectionEntity
        {
            TournamentId = message.TournamentId,
            Name = name,
            TiePolicy = tiePolicy,
            Status = "Active",
            ExpectedTeamIdsJson =
                JsonSerializer.Serialize(teamIds, JsonOptions),
            ExpectedGameIdsJson =
                JsonSerializer.Serialize(expectedGameIds, JsonOptions),
            StartedAtUtc = timeProvider.GetUtcNow().UtcDateTime
        });

        await db.SaveChangesAsync(cancellationToken);

        return EventProcessingResult.Success();
    }

    private async Task<EventProcessingResult> ProcessGameStartedAsync(
        InboxMessageEntity message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        var tournamentExists = await db.Tournaments
            .AnyAsync(
                x => x.TournamentId == message.TournamentId,
                cancellationToken);

        if (!tournamentExists)
        {
            return EventProcessingResult.Pending(
                "Waiting for TournamentStartedForResults.");
        }

        if (string.IsNullOrWhiteSpace(message.GameId))
        {
            return EventProcessingResult.Invalid(
                "GameStartedForResults requires gameId.");
        }

        var expectedGames = await db.Tournaments
            .Where(x => x.TournamentId == message.TournamentId)
            .Select(x => x.ExpectedGameIdsJson)
            .FirstAsync(cancellationToken);

        var gameIds = JsonSerializer.Deserialize<string[]>(
            expectedGames,
            JsonOptions) ?? [];

        if (!gameIds.Contains(message.GameId, StringComparer.Ordinal))
        {
            return EventProcessingResult.Invalid(
                "Game is not registered in this tournament.");
        }

        var existing = await db.Games
            .FirstOrDefaultAsync(
                x => x.GameId == message.GameId,
                cancellationToken);

        if (existing is not null)
        {
            if (existing.TournamentId != message.TournamentId)
            {
                return EventProcessingResult.Invalid(
                    "Game belongs to another tournament.");
            }

            return EventProcessingResult.Success();
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;

        db.Games.Add(new GameProjectionEntity
        {
            GameId = message.GameId,
            TournamentId = message.TournamentId,
            Status = "Active",
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);

        return EventProcessingResult.Success();
    }

    private async Task<EventProcessingResult> ProcessWindowClosedAsync(
        InboxMessageEntity message,
        bool solutionsWindow,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.GameId))
        {
            return EventProcessingResult.Invalid(
                "Window closure event requires gameId.");
        }

        var game = await db.Games
            .FirstOrDefaultAsync(
                x => x.GameId == message.GameId,
                cancellationToken);

        if (game is null)
        {
            return EventProcessingResult.Pending(
                "Waiting for GameStartedForResults.");
        }

        if (game.TournamentId != message.TournamentId)
        {
            return EventProcessingResult.Invalid(
                "Game belongs to another tournament.");
        }

        if (data.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(data.GetString(), out _))
        {
            return EventProcessingResult.Invalid(
                "Invalid closure deadline.");
        }

        if (solutionsWindow)
        {
            game.SolutionsClosed = true;
        }
        else
        {
            game.AppealsClosed = true;
        }

        game.UpdatedAtUtc = timeProvider.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(cancellationToken);

        await gameFinalizer.TryFinalizeAsync(
            message.TournamentId,
            message.GameId,
            message.Id,
            cancellationToken);

        return EventProcessingResult.Success();
    }

    private async Task<EventProcessingResult> ProcessScoresReadyAsync(
        InboxMessageEntity message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.GameId))
        {
            return EventProcessingResult.Invalid(
                "ScoresReady requires gameId.");
        }

        var game = await db.Games
            .FirstOrDefaultAsync(
                x => x.GameId == message.GameId,
                cancellationToken);

        if (game is null)
        {
            return EventProcessingResult.Pending(
                "Waiting for GameStartedForResults.");
        }

        if (game.TournamentId != message.TournamentId)
        {
            return EventProcessingResult.Invalid(
                "Game belongs to another tournament.");
        }

        var tournament = await db.Tournaments
            .FirstOrDefaultAsync(
                x => x.TournamentId == message.TournamentId,
                cancellationToken);

        if (tournament is null)
        {
            return EventProcessingResult.Pending(
                "Waiting for tournament projection.");
        }

        var expectedTeams = JsonSerializer.Deserialize<string[]>(
            tournament.ExpectedTeamIdsJson,
            JsonOptions) ?? [];

        var rows = data.GetProperty("rows");

        var receivedTeams = rows.EnumerateArray()
            .Select(x => x.GetProperty("teamId").GetString()!)
            .ToArray();

        if (receivedTeams.Length != expectedTeams.Length
            || !expectedTeams.ToHashSet(StringComparer.Ordinal)
                .SetEquals(receivedTeams))
        {
            return EventProcessingResult.Invalid(
                "ScoresReady must contain exactly one row for every tournament team.");
        }

        var snapshot = data.GetRawText();

        if (game.ScoresReady)
        {
            if (game.ScoresSnapshotJson != snapshot)
            {
                return EventProcessingResult.Invalid(
                    "Conflicting ScoresReady snapshot.");
            }

            // Снимок уже сохранён, но предыдущий процесс мог завершиться
            // до финализации игры. Повторная доставка идентичного события
            // должна повторно запустить проверку условий финализации.
            await gameFinalizer.TryFinalizeAsync(
                message.TournamentId,
                message.GameId,
                message.Id,
                cancellationToken);

            return EventProcessingResult.Success();
        }

        game.ScoresSnapshotJson = snapshot;
        game.ScoresReady = true;
        game.UpdatedAtUtc = timeProvider.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(cancellationToken);

        await gameFinalizer.TryFinalizeAsync(
            message.TournamentId,
            message.GameId,
            message.Id,
            cancellationToken);

        return EventProcessingResult.Success();
    }
}
