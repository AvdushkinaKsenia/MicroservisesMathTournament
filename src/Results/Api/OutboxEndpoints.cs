using System.Security.Cryptography;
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

        var messages = await db.OutboxMessages
            .AsNoTracking()
            .Where(x => x.Status == OutboxStatuses.DeadLetter)
            .OrderBy(x => x.CreatedAtUtc)
            .Take(100)
            .Select(x => new
            {
                x.Id,
                x.Type,
                x.TournamentId,
                x.GameId,
                x.Attempts,
                x.CreatedAtUtc,
                x.LastError
            })
            .ToListAsync(cancellationToken);

        return Results.Ok(new { items = messages });
    }

    private static async Task<IResult> RetryDeadLetter(
        string eventId,
        HttpContext context,
        IConfiguration configuration,
        ResultsDbContext db,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!IsOperator(context, configuration))
        {
            return Results.Unauthorized();
        }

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

        if (message.Status != OutboxStatuses.DeadLetter)
        {
            return Results.Conflict(new
            {
                error = "event_is_not_dead_letter",
                status = message.Status
            });
        }

        var operatorName =
            configuration["Results:Operator:Name"]
            ?? "configured-operator";

        message.Status = OutboxStatuses.Pending;
        message.Attempts = 0;
        message.NextAttemptAtUtc =
            timeProvider.GetUtcNow().UtcDateTime;
        message.PublishedAtUtc = null;
        message.LastError = null;

        await db.SaveChangesAsync(cancellationToken);

        loggerFactory.CreateLogger("Results.Outbox.OperatorAudit")
            .LogWarning(
                "Operator {OperatorName} manually requeued Outbox event {EventId} ({EventType}).",
                operatorName,
                message.Id,
                message.Type);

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