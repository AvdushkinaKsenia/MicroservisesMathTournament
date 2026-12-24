using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.ResultsService.Application.Events;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Application.Processing;

public sealed class EventProcessor(
    ResultsDbContext db,
    TimeProvider timeProvider,
    GameFinalizer gameFinalizer)
{
    private const string SharedCompetition = "SharedCompetition";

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

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data))
            {
                return EventProcessingResult.Invalid("Event data is missing.");
            }

            return message.Type switch
            {
                "TournamentStartedForResults" =>
                    await ProcessTournamentStartedAsync(message, data, cancellationToken),
                "GameStartedForResults" =>
                    await ProcessGameStartedAsync(message, data, cancellationToken),
                "SolutionsClosed" =>
                    await ProcessWindowClosedAsync(message, true, data, cancellationToken),
                "AppealsClosed" =>
                    await ProcessWindowClosedAsync(message, false, data, cancellationToken),
                "ScoresReady" =>
                    await ProcessScoresReadyAsync(message, data, cancellationToken),
                _ => EventProcessingResult.Invalid(
                    $"Unsupported event type: {message.Type}.")
            };
        }
        catch (JsonException)
        {
            return EventProcessingResult.Invalid("Stored event contains invalid JSON.");
        }
    }

    private static T? TryDeserialize<T>(JsonElement data) where T : class
    {
        try
        {
            return data.Deserialize<T>(JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasDistinctNonEmpty(IReadOnlyList<string?>? values) =>
        values is { Count: > 0 }
        && values.All(x => !string.IsNullOrWhiteSpace(x))
        && values.Distinct(StringComparer.Ordinal).Count() == values.Count;

    private async Task<EventProcessingResult> ProcessTournamentStartedAsync(
        InboxMessageEntity message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        var payload = TryDeserialize<TournamentStartedForResults>(data);

        if (payload?.Teams is null || payload.GameIds is null)
        {
            return EventProcessingResult.Invalid(
                "TournamentStartedForResults has an invalid payload.");
        }

        if (!string.Equals(payload.TiePolicy, SharedCompetition, StringComparison.Ordinal))
        {
            return EventProcessingResult.Invalid(
                "Only tiePolicy=SharedCompetition is supported.");
        }

        var teamIds = payload.Teams.Select(x => x?.Id).ToArray();
        var gameIds = payload.GameIds.Cast<string?>().ToArray();

        if (!HasDistinctNonEmpty(teamIds) || !HasDistinctNonEmpty(gameIds))
        {
            return EventProcessingResult.Invalid(
                "Teams and games must be non-empty and contain no duplicates.");
        }

        var teamsJson = JsonSerializer.Serialize(teamIds, JsonOptions);
        var gamesJson = JsonSerializer.Serialize(gameIds, JsonOptions);

        var existing = await db.Tournaments
            .FirstOrDefaultAsync(
                x => x.TournamentId == message.TournamentId,
                cancellationToken);

        if (existing is not null)
        {
            var savedTeams = await db.TournamentTeams
                .Where(x => x.TournamentId == message.TournamentId)
                .ToDictionaryAsync(x => x.TeamId, x => x.Name, cancellationToken);

            if (savedTeams.Count != teamIds.Length
                || !payload.Teams.All(team => savedTeams.TryGetValue(team!.Id, out var name)
                    && name == team.Name)
                || existing.ExpectedGameIdsJson != gamesJson
                || existing.TiePolicy != payload.TiePolicy)
            {
                return EventProcessingResult.Invalid(
                    "Tournament projection conflicts with an existing tournament.");
            }

            return EventProcessingResult.Success();
        }

        var teamNames = payload.Teams.Select(x => x!.Name).ToArray();

        if (teamNames.Any(string.IsNullOrWhiteSpace))
        {
            return EventProcessingResult.Invalid(
                "Every team must have a non-empty name.");
        }

        var tournament = new TournamentProjectionEntity
        {
            TournamentId = message.TournamentId,
            Name = $"Tournament {message.TournamentId}",
            TiePolicy = payload.TiePolicy,
            Status = "Active",
            ExpectedTeamIdsJson = teamsJson,
            ExpectedGameIdsJson = gamesJson,
            StartedAtUtc = timeProvider.GetUtcNow().UtcDateTime
        };

        db.Tournaments.Add(tournament);

        for (var i = 0; i < teamIds.Length; i++)
        {
            db.TournamentTeams.Add(new TournamentTeamEntity
            {
                TournamentId = message.TournamentId,
                TeamId = teamIds[i]!,
                Name = teamNames[i]
            });
        }

        await db.SaveChangesAsync(cancellationToken);

        return EventProcessingResult.Success(dependencyCreated: true);
    }

    private async Task<EventProcessingResult> ProcessGameStartedAsync(
        InboxMessageEntity message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.GameId))
        {
            return EventProcessingResult.Invalid(
                "GameStartedForResults requires gameId.");
        }

        var payload = TryDeserialize<GameStartedForResults>(data);

        if (payload is null
            || payload.SolutionsDue == default
            || payload.AppealsDue == default
            || payload.AppealsDue < payload.SolutionsDue)
        {
            return EventProcessingResult.Invalid(
                "GameStartedForResults has invalid solutionsDue/appealsDue.");
        }

        var expectedGames = await db.Tournaments
            .Where(x => x.TournamentId == message.TournamentId)
            .Select(x => x.ExpectedGameIdsJson)
            .FirstOrDefaultAsync(cancellationToken);

        if (expectedGames is null)
        {
            return EventProcessingResult.Pending(
                "Waiting for TournamentStartedForResults.");
        }

        var gameIds = JsonSerializer.Deserialize<string[]>(
            expectedGames, JsonOptions) ?? [];

        if (!gameIds.Contains(message.GameId, StringComparer.Ordinal))
        {
            return EventProcessingResult.Invalid(
                "Game is not registered in this tournament.");
        }

        var exists = await db.Games.AnyAsync(
            x => x.TournamentId == message.TournamentId
                 && x.GameId == message.GameId,
            cancellationToken);

        if (exists)
        {
            var window = await db.GameWindows.SingleOrDefaultAsync(
                x => x.TournamentId == message.TournamentId && x.GameId == message.GameId, cancellationToken);
            if (window is null || window.SolutionsDueUtc != payload.SolutionsDue.UtcDateTime
                || window.AppealsDueUtc != payload.AppealsDue.UtcDateTime)
                return EventProcessingResult.Invalid("Game deadlines conflict with the accepted start.");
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

        db.GameWindows.Add(new GameWindowEntity
        {
            TournamentId = message.TournamentId,
            GameId = message.GameId,
            SolutionsDueUtc = payload.SolutionsDue.UtcDateTime,
            AppealsDueUtc = payload.AppealsDue.UtcDateTime,
            CreatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);

        return EventProcessingResult.Success(dependencyCreated: true);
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

        if (!EventDeadline.TryRead(data, out var deadline))
        {
            return EventProcessingResult.Invalid("Invalid closure deadline.");
        }

        var game = await db.Games
            .FirstOrDefaultAsync(
                x => x.TournamentId == message.TournamentId
                     && x.GameId == message.GameId,
                cancellationToken);

        if (game is null)
        {
            return EventProcessingResult.Pending(
                "Waiting for GameStartedForResults.");
        }

        var window = await db.GameWindows.SingleOrDefaultAsync(
            x => x.TournamentId == message.TournamentId && x.GameId == message.GameId, cancellationToken);
        if (window is null || deadline.UtcDateTime != (solutionsWindow ? window.SolutionsDueUtc : window.AppealsDueUtc))
            return EventProcessingResult.Invalid("Closure deadline conflicts with the accepted start.");

        var windowType = solutionsWindow
            ? GameClosureTypes.Solutions
            : GameClosureTypes.Appeals;

        // Смысловой повтор закрытия с новым ID не повторяет эффект.
        var alreadyClosed = await db.GameClosures.AnyAsync(
            x => x.TournamentId == message.TournamentId
                 && x.GameId == message.GameId
                 && x.WindowType == windowType,
            cancellationToken);

        if (!alreadyClosed)
        {
            db.GameClosures.Add(new GameClosureEntity
            {
                TournamentId = message.TournamentId,
                GameId = message.GameId,
                WindowType = windowType,
                DeadlineUtc = deadline.UtcDateTime,
                SourceEventId = message.Id,
                ReceivedAtUtc = timeProvider.GetUtcNow().UtcDateTime
            });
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
            message.TournamentId, message.GameId, message.Id, cancellationToken);

        return EventProcessingResult.Success();
    }

    private async Task<EventProcessingResult> ProcessScoresReadyAsync(
        InboxMessageEntity message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.GameId))
        {
            return EventProcessingResult.Invalid("ScoresReady requires gameId.");
        }

        var payload = TryDeserialize<ScoresReady>(data);

        if (payload?.Rows is null
            || payload.AppliedVerdicts is null
            || payload.Rows.Any(x => x is null))
        {
            return EventProcessingResult.Invalid("ScoresReady has an invalid payload.");
        }

        // Check before dependency lookup, including retries from Quarantine.
        if (payload.AppliedVerdicts.Distinct(StringComparer.Ordinal).Count() != payload.AppliedVerdicts.Count)
            return EventProcessingResult.Invalid("ScoresReady contains duplicate applied verdict IDs.");

        var game = await db.Games
            .FirstOrDefaultAsync(
                x => x.TournamentId == message.TournamentId
                     && x.GameId == message.GameId,
                cancellationToken);

        if (game is null)
        {
            return EventProcessingResult.Pending(
                "Waiting for GameStartedForResults.");
        }

        var expectedTeamsJson = await db.Tournaments
            .Where(x => x.TournamentId == message.TournamentId)
            .Select(x => x.ExpectedTeamIdsJson)
            .FirstOrDefaultAsync(cancellationToken);

        if (expectedTeamsJson is null)
        {
            return EventProcessingResult.Pending(
                "Waiting for tournament projection.");
        }

        var expectedTeams = JsonSerializer.Deserialize<string[]>(
            expectedTeamsJson, JsonOptions) ?? [];

        var receivedTeams = payload.Rows.Select(x => x.TeamId).ToArray();

        if (receivedTeams.Any(string.IsNullOrWhiteSpace)
            || receivedTeams.Distinct(StringComparer.Ordinal).Count() != receivedTeams.Length
            || receivedTeams.Length != expectedTeams.Length
            || !expectedTeams.ToHashSet(StringComparer.Ordinal).SetEquals(receivedTeams))
        {
            return EventProcessingResult.Invalid(
                "ScoresReady must contain exactly one row for every tournament team.");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var previous = game.ScoresReady;
        if (previous)
        {
            using var accepted = JsonDocument.Parse(game.ScoresSnapshotJson!);

            if (!ScoresReadySnapshot.Matches(accepted.RootElement, data))
            {
                return EventProcessingResult.Invalid(
                    "Conflicting ScoresReady snapshot.");
            }
        }
        else
        {
            game.ScoresSnapshotJson = data.GetRawText();
            game.ScoresReady = true;
            game.UpdatedAtUtc = now;
        }

        if (!previous || !await db.ScoresSnapshots.AnyAsync(
                x => x.TournamentId == message.TournamentId && x.GameId == message.GameId, cancellationToken))
        {
            var rawSnapshot = game.ScoresSnapshotJson!;
            db.ScoresSnapshots.Add(new ScoresSnapshotEntity
            {
                TournamentId = message.TournamentId,
                GameId = message.GameId,
                PayloadJson = rawSnapshot,
                Fingerprint = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(rawSnapshot))),
                SourceEventId = message.Id,
                ConfirmedAtUtc = now
            });

            await db.SaveChangesAsync(cancellationToken);
        }

        // Повтор идентичного снимка снова проверяет условия финализации
        // (процесс мог упасть между сохранением снимка и финализацией).
        await gameFinalizer.TryFinalizeAsync(
            message.TournamentId, message.GameId, message.Id, cancellationToken);

        return EventProcessingResult.Success();
    }
}