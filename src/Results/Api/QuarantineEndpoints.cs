
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Api;

public static class QuarantineEndpoints
{
    private sealed record Cursor(DateTime ReceivedAtUtc, string Id);

    public static IEndpointRouteBuilder MapQuarantineEndpoints(
        this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/ops/quarantine")
            .WithTags("Inbox quarantine operations");

        group.MapGet("/", GetQuarantinedEvents)
            .WithName("GetQuarantinedEvents")
            .WithSummary("Lists quarantined incoming events");

        group.MapPost("/{eventId}/resolve", ResolveQuarantinedEvent)
            .WithName("ResolveQuarantinedEvent")
            .WithSummary("Retries or dismisses a quarantined incoming event");

        return app;
    }

    private static async Task<IResult> GetQuarantinedEvents(
        HttpContext context,
        IConfiguration configuration,
        ResultsDbContext db,
        CancellationToken cancellationToken)
    {
        if (!IsOperator(context, configuration))
        {
            return Results.Unauthorized();
        }

        var query = context.Request.Query;

        if (!TryReadSingle(query, "limit", out var limitText)
            || !TryReadSingle(query, "cursor", out var cursorText)
            || !TryReadSingle(query, "tournamentId", out var tournamentId)
            || !TryReadSingle(query, "gameId", out var gameId)
            || !TryReadSingle(query, "eventId", out var eventId))
        {
            return Results.BadRequest(new
            {
                error = "invalid_query_parameters"
            });
        }

        var limit = 100;

        if (limitText is not null
            && (!int.TryParse(
                    limitText,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out limit)
                || limit is < 1 or > 100))
        {
            return Results.BadRequest(new
            {
                error = "invalid_limit"
            });
        }

        if (tournamentId is { Length: > 200 }
            || gameId is { Length: > 200 }
            || eventId is { Length: > 200 })
        {
            return Results.BadRequest(new
            {
                error = "invalid_filter"
            });
        }

        Cursor? cursor = null;

        if (cursorText is not null)
        {
            try
            {
                var bytes = WebEncoders.Base64UrlDecode(cursorText);
                cursor = JsonSerializer.Deserialize<Cursor>(bytes);
            }
            catch (Exception error) when (
                error is JsonException
                    or FormatException
                    or ArgumentException)
            {
                return Results.BadRequest(new
                {
                    error = "invalid_cursor"
                });
            }

            if (cursor is null
                || cursor.ReceivedAtUtc == default
                || cursor.ReceivedAtUtc.Kind != DateTimeKind.Utc
                || string.IsNullOrWhiteSpace(cursor.Id)
                || cursor.Id.Length > 200)
            {
                return Results.BadRequest(new
                {
                    error = "invalid_cursor"
                });
            }
        }

        var pending = db.InboxMessages
            .AsNoTracking()
            .Where(x => x.Status == InboxStatuses.Quarantined);

        if (tournamentId is not null)
        {
            pending = pending.Where(
                x => x.TournamentId == tournamentId);
        }

        if (gameId is not null)
        {
            pending = pending.Where(
                x => x.GameId == gameId);
        }

        if (eventId is not null)
        {
            // Обычное событие находится по собственному ID.
            //
            // При конфликте повторной доставки Inbox хранит отдельную
            // служебную запись conflict-..., а исходный ID находится
            // в LastError. Поддерживаем оба варианта поиска.
            var conflictReference =
                $"Conflicting payload for event ID '{eventId}'.";

            pending = pending.Where(x =>
                x.Id == eventId
                || x.LastError == conflictReference);
        }

        if (cursor is not null)
        {
            // Исключающий курсор по паре ReceivedAtUtc + Id.
            // Второй ключ обеспечивает однозначный порядок при
            // одинаковом времени получения нескольких событий.
            pending = pending.Where(x =>
                x.ReceivedAtUtc > cursor.ReceivedAtUtc
                || (x.ReceivedAtUtc == cursor.ReceivedAtUtc
                    && string.Compare(x.Id, cursor.Id) > 0));
        }

        var messages = await pending
            .OrderBy(x => x.ReceivedAtUtc)
            .ThenBy(x => x.Id)
            .Take(limit + 1)
            .Select(x => new
            {
                x.Id,
                x.Type,
                x.Version,
                x.Producer,
                x.TournamentId,
                x.GameId,
                x.ReceivedAtUtc,
                x.Attempts,
                x.LastError
            })
            .ToListAsync(cancellationToken);

        string? nextCursor = null;

        if (messages.Count > limit)
        {
            messages.RemoveAt(limit);

            var last = messages[^1];

            var cursorTimestamp = DateTime.SpecifyKind(
                last.ReceivedAtUtc,
                DateTimeKind.Utc);

            nextCursor = WebEncoders.Base64UrlEncode(
                JsonSerializer.SerializeToUtf8Bytes(
                    new Cursor(cursorTimestamp, last.Id)));
        }

        return Results.Ok(new
        {
            items = messages,
            nextCursor
        });
    }

    private static bool TryReadSingle(
        IQueryCollection query,
        string name,
        out string? value)
    {
        value = null;

        if (!query.TryGetValue(name, out var values))
        {
            return true;
        }

        if (values.Count != 1
            || string.IsNullOrWhiteSpace(values[0]))
        {
            return false;
        }

        value = values[0];

        return true;
    }

    private static async Task<IResult> ResolveQuarantinedEvent(
        string eventId,
        ResolveQuarantineRequest request,
        HttpContext context,
        IConfiguration configuration,
        ResultsDbContext db,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!IsOperator(context, configuration))
        {
            return Results.Unauthorized();
        }

        if (request is null
            || string.IsNullOrWhiteSpace(request.Action)
            || string.IsNullOrWhiteSpace(request.Reason)
            || request.Reason.Length > 1000)
        {
            return Results.BadRequest(new
            {
                error = "valid_action_and_reason_are_required"
            });
        }

        var action = request.Action.Trim().ToLowerInvariant();

        if (action is not ("retry" or "dismiss"))
        {
            return Results.BadRequest(new
            {
                error = "unsupported_resolution_action",
                allowedActions = new[] { "retry", "dismiss" }
            });
        }

        await using var transaction =
            await db.Database.BeginTransactionAsync(cancellationToken);

        var message = await db.InboxMessages
            .FirstOrDefaultAsync(
                x => x.Id == eventId,
                cancellationToken);

        if (message is null)
        {
            return Results.NotFound(new
            {
                error = "inbox_event_not_found"
            });
        }

        if (message.Status != InboxStatuses.Quarantined)
        {
            return Results.Conflict(new
            {
                error = "event_is_not_quarantined",
                status = message.Status
            });
        }

        // Конфликт повторной доставки с тем же ID и другим payload
        // нельзя повторно обработать как исходное событие.
        if (action == "retry"
            && message.Id.StartsWith(
                "conflict-",
                StringComparison.Ordinal))
        {
            return Results.Conflict(new
            {
                error = "conflicting_duplicate_cannot_be_retried"
            });
        }

        if (action == "retry")
        {
            var expectedProducer = message.Type switch
            {
                "TournamentStartedForResults" => "tournament",
                "GameStartedForResults" => "tournament",
                "SolutionsClosed" => "tournament",
                "AppealsClosed" => "tournament",
                "ScoresReady" => "scores",
                _ => null
            };

            if (expectedProducer is null
                || message.Producer != expectedProducer)
            {
                return Results.Conflict(new
                {
                    error = "event_type_or_producer_is_not_supported"
                });
            }

            var tournament = await db.Tournaments
                .FirstOrDefaultAsync(
                    x => x.TournamentId == message.TournamentId,
                    cancellationToken);

            if (tournament?.Status == "Completed")
            {
                return Results.Conflict(new
                {
                    error = "completed_tournament_is_immutable"
                });
            }

            if (message.GameId is not null)
            {
                var game = await db.Games
                    .FirstOrDefaultAsync(
                        x => x.TournamentId == message.TournamentId
                            && x.GameId == message.GameId,
                        cancellationToken);

                if (game?.Finalized == true)
                {
                    return Results.Conflict(new
                    {
                        error = "finalized_game_is_immutable"
                    });
                }
            }

            // Payload не меняется. Событие снова проходит обычную
            // обработку и все проверки EventProcessor.
            message.Status = InboxStatuses.Pending;
            message.Attempts = 0;
            message.LastError = null;

            // После Quarantine NextAttemptAtUtc = DateTime.MaxValue,
            // поэтому без сброса событие никогда не станет доступным
            // для InboxProcessor.
            message.NextAttemptAtUtc =
                timeProvider.GetUtcNow().UtcDateTime;
        }
        else
        {
            // Dismiss не создаёт и не изменяет официальный результат.
            // Событие получает отдельный статус Resolved.
            message.Status = InboxStatuses.Resolved;
        }

        var operatorName =
            configuration["Results:Operator:Name"]
            ?? "configured-operator";

        db.InboxResolutionAudits.Add(
            new InboxResolutionAuditEntity
            {
                InboxMessageId = message.Id,
                OperatorName = operatorName,
                Action = action,
                Reason = request.Reason.Trim(),
                CreatedAtUtc = timeProvider.GetUtcNow().UtcDateTime
            });

        await db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return Results.Ok(new
        {
            eventId = message.Id,
            status = message.Status,
            action
        });
    }

    private static bool IsOperator(
        HttpContext context,
        IConfiguration configuration)
    {
        var configuredKey =
            configuration["Results:Operator:ApiKey"];

        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            return false;
        }

        var authorization =
            context.Request.Headers.Authorization.ToString();

        if (!authorization.StartsWith(
                "Bearer ",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var suppliedKey =
            authorization["Bearer ".Length..].Trim();

        if (suppliedKey.Length == 0)
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(configuredKey);
        var suppliedBytes = Encoding.UTF8.GetBytes(suppliedKey);

        return expectedBytes.Length == suppliedBytes.Length
            && CryptographicOperations.FixedTimeEquals(
                expectedBytes,
                suppliedBytes);
    }

    public sealed record ResolveQuarantineRequest(
        string Action,
        string Reason);
}
