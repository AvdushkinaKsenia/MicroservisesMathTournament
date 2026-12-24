using System.Security.Cryptography;
using System.Text.Json;
using MathTournament.ResultsService.Infrastructure.Outbox;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using System.Text;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Api;

public static class OutboxEndpoints
{
    public static IEndpointRouteBuilder MapOutboxEndpoints(
        this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/ops/outbox")
            .WithTags("Outbox operations");

        group.MapGet("/dead-letter", GetDeadLetters)
            .WithName("GetOutboxDeadLetters")
            .WithSummary("Lists events that exhausted automatic delivery attempts");

        group.MapPost("/{eventId}/retry", RetryDeadLetter)
            .WithName("RetryOutboxDeadLetter")
            .WithSummary("Schedules a dead-letter event for operator-approved retry");

        return app;
    }

    private sealed record Cursor(DateTime CreatedAtUtc, string EventId, string Destination);

    private static async Task<IResult> GetDeadLetters(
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
        var limit = 100;
        if (query.TryGetValue("limit", out var size) &&
            (!int.TryParse(size.ToString(), out limit) || limit is < 1 or > 100))
            return Results.BadRequest(new { error = "invalid_limit" });

        var pending = db.OutboxDeliveries.AsNoTracking().Where(x => x.Status == OutboxStatuses.DeadLetter);
        if (query.TryGetValue("cursor", out var value))
        {
            Cursor? cursor;
            try
            {
                cursor = JsonSerializer.Deserialize<Cursor>(WebEncoders.Base64UrlDecode(value.ToString()));
            }
            catch (Exception error) when (error is JsonException or FormatException or ArgumentException)
            {
                return Results.BadRequest(new { error = "invalid_cursor" });
            }
            if (cursor is null || cursor.CreatedAtUtc == default ||
                string.IsNullOrEmpty(cursor.EventId) || cursor.Destination is null)
                return Results.BadRequest(new { error = "invalid_cursor" });

            pending = pending.Where(x => x.Message.CreatedAtUtc > cursor.CreatedAtUtc ||
                (x.Message.CreatedAtUtc == cursor.CreatedAtUtc &&
                    (string.Compare(x.EventId, cursor.EventId) > 0 ||
                     (x.EventId == cursor.EventId && string.Compare(x.Destination, cursor.Destination) > 0))));
        }

        var messages = await pending.OrderBy(x => x.Message.CreatedAtUtc)
            .ThenBy(x => x.EventId).ThenBy(x => x.Destination)
            .Take(limit + 1)
            .Select(x => new
            {
                Id = x.EventId,
                x.Destination,
                x.Message.Type,
                x.Message.TournamentId,
                x.Message.GameId,
                x.Attempts,
                x.Message.CreatedAtUtc,
                x.LastError
            })
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (messages.Count > limit)
        {
            messages.RemoveAt(limit);
            var last = messages[^1];
            nextCursor = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
                new Cursor(last.CreatedAtUtc, last.Id, last.Destination)));
        }
        return Results.Ok(new { items = messages, nextCursor });
    }

    private static async Task<IResult> RetryDeadLetter(
        string eventId,
        HttpContext context,
        IConfiguration configuration,
        ResultsDbContext db,
        IOptions<OutboxOptions> options,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!IsOperator(context, configuration))
        {
            return Results.Unauthorized();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var message = await db.OutboxMessages
            .FirstOrDefaultAsync(
                x => x.Id == eventId,
                cancellationToken);

        if (message is null)
        {
            return Results.NotFound(new
            {
                error = "outbox_event_not_found"
            });
        }

        var destination = context.Request.Query["destination"].ToString();
        var deliveries = await db.OutboxDeliveries.Where(d => d.EventId == eventId)
            .ToListAsync(cancellationToken);
        var failed = deliveries.Where(d => d.Status == OutboxStatuses.DeadLetter &&
            (destination.Length == 0 || d.Destination == destination)).ToList();
        if (failed.Count == 0)
        {
            return Results.Conflict(new
            {
                error = "event_is_not_dead_letter",
                status = message.Status
            });
        }

        if (failed.Any(d => d.Destination.Length == 0))
        {
            var routes = options.Value.DeliveriesFor(message).ToList();
            if (routes.Count == 0)
                return Results.Conflict(new { error = "no_matching_destination" });

            db.OutboxDeliveries.RemoveRange(failed);
            db.OutboxDeliveries.AddRange(routes);
            deliveries = routes;
            failed = routes;
        }
        else if (failed.Any(d => !options.Value.Destinations.Any(config => config.Name == d.Destination)))
        {
            return Results.Conflict(new { error = "destination_not_configured" });
        }

        var operatorName =
            configuration["Results:Operator:Name"]
            ?? "configured-operator";

        foreach (var delivery in failed)
        {
            if (string.IsNullOrWhiteSpace(delivery.DestinationUrl))
                delivery.DestinationUrl = options.Value.Destinations.Single(x => x.Name == delivery.Destination).Url;
            delivery.Status = OutboxStatuses.Pending;
            delivery.Attempts = 0;
            delivery.NextAttemptAtUtc = timeProvider.GetUtcNow().UtcDateTime;
            delivery.LastError = null;
        }
        OutboxDelivery.Summarize(message, deliveries);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        loggerFactory.CreateLogger("Results.Outbox.OperatorAudit")
            .LogWarning(
                "Operator {OperatorName} manually requeued Outbox event {EventId} ({EventType}) to {Destinations}.",
                operatorName,
                message.Id,
                message.Type, string.Join(",", failed.Select(d => d.Destination)));

        return Results.Accepted(
            "/ops/outbox/dead-letter",
            new
            {
                eventId = message.Id,
                status = message.Status,
                message = "The event has been scheduled for delivery."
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
}