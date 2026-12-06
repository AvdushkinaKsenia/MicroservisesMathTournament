using System.Security.Cryptography;
using System.Text;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Api;

public static class QuarantineEndpoints
{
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

        var messages = await db.InboxMessages
            .AsNoTracking()
            .Where(x => x.Status == InboxStatuses.Quarantined)
            .OrderBy(x => x.ReceivedAtUtc)
            .Take(100)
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

        return Results.Ok(new
        {
            items = messages
        });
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
                        x => x.TournamentId == message.TournamentId && x.GameId == message.GameId,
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