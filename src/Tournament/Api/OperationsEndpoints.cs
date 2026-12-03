using System.Security.Claims;
using MathTournament.TournamentService.Application;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Api;

internal static class OperationsEndpoints
{
    internal static void MapOperationsEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/internal").WithTags("Operations")
            .RequireAuthorization(TournamentIdentity.Operator).RequireRateLimiting("tournament");
        group.MapGet("/diagnostics", Diagnostics);
        group.MapGet("/results/conflicts", ResultConflicts);
        group.MapPost("/results/conflicts/{id:long}/keep-accepted", async (long id, OperationReason request,
            TournamentProgress progress, HttpContext http, CancellationToken ct) =>
        {
            Rules.Ensure(Rules.Text(request.Reason, 400), "operation_reason_required", 400);
            await progress.KeepAcceptedResult(id, http.User.FindFirstValue(ClaimTypes.NameIdentifier)!,
                request.Reason!.Trim(), ct);
            return Results.Accepted();
        }).Produces(202);
        group.MapGet("/outbox/dead-letter", DeadLetters);
        group.MapGet("/outbox/operations", Audit);
        group.MapPost("/outbox/dead-letter/{id}/retry", async (string id, OperationReason request,
            OutboxOperations operations, HttpContext http, CancellationToken ct) =>
        {
            var (actor, key, reason) = OperationContext(http, request);
            await operations.Retry(id, actor, key, reason, ct);
            return Results.Accepted();
        }).Produces(202);
        group.MapPost("/outbox/delivery/{destination}/{action}", async (string destination,
            string action, OperationReason request, OutboxOperations operations, HttpContext http, CancellationToken ct) =>
        {
            Rules.Ensure(action is "pause" or "resume", "unknown_outbox_action", 404);
            var (actor, key, reason) = OperationContext(http, request);
            await operations.SetPaused(destination, action == "pause", actor, key, reason, ct);
            return Results.Accepted();
        }).Produces(202);
    }

    private static async Task<IResult> ResultConflicts(HttpContext http, TournamentDb db, CancellationToken ct,
        int limit = 25, long after = 0)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        Rules.Ensure(limit is >= 1 and <= 100 && after >= 0, "invalid_page", 400);
        return Results.Ok(await db.ResultConflicts.AsNoTracking().Where(item => item.Id > after)
            .OrderBy(item => item.Id).Take(limit).Select(item => new
            {
                item.Id, item.TournamentId, GameId = item.GameKey == "" ? null : item.GameKey,
                item.AcceptedEventId, item.IncomingEventId, item.DetectedAt,
                item.ResolvedAt, item.ResolvedBy, item.ResolutionReason
            }).ToListAsync(ct));
    }

    private static async Task<IResult> Diagnostics(HttpContext http, TournamentDb db, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var counts = await db.Outbox.GroupBy(_ => 1).Select(messages => new OutboxCounts(
            messages.Count(message => message.SentAt == null && message.DeadLetteredAt == null && message.NextAttemptUnixMs <= now),
            messages.Count(message => message.SentAt == null && message.DeadLetteredAt == null && message.NextAttemptUnixMs > now),
            messages.Count(message => message.DeadLetteredAt != null),
            messages.Count(message => message.SentAt != null))).SingleOrDefaultAsync(ct);
        var paused = await db.DeliveryPauses.OrderBy(item => item.Destination).Select(item => item.Destination).ToListAsync(ct);
        return Results.Ok(new { Outbox = counts ?? new OutboxCounts(0, 0, 0, 0), PausedDestinations = paused });
    }

    private static async Task<IResult> DeadLetters(HttpContext http, TournamentDb db, CancellationToken ct,
        int limit = 25, string? after = null)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        Rules.Ensure(limit is >= 1 and <= 100 && (after is null || Guid.TryParseExact(after, "N", out _)),
            "invalid_page", 400);
        var items = db.Outbox.AsNoTracking().Where(item => item.DeadLetteredAt != null);
        if (after is not null) items = items.Where(item => string.Compare(item.Id, after) > 0);
        return Results.Ok(await items.OrderBy(item => item.Id).Take(limit).Select(item => new
        {
            item.Id, item.Destination, item.Attempts, item.LastError, item.DeadLetteredAt
        }).ToListAsync(ct));
    }

    private static async Task<IResult> Audit(HttpContext http, TournamentDb db, CancellationToken ct,
        int limit = 25, long after = 0)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        Rules.Ensure(limit is >= 1 and <= 100 && after >= 0, "invalid_page", 400);
        return Results.Ok(await db.OutboxOperations.AsNoTracking().Where(item => item.Id > after)
            .OrderBy(item => item.Id).Take(limit).Select(item => new
            {
                item.Id, item.Actor, item.Action, item.Target, item.Reason, item.OccurredAt, item.PreviousError
            }).ToListAsync(ct));
    }

    private static (string Actor, string Key, string Reason) OperationContext(HttpContext http, OperationReason request)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        Rules.Ensure(Rules.Text(key, 128), "idempotency_key_required", 400);
        Rules.Ensure(Rules.Text(request.Reason, 400), "operation_reason_required", 400);
        return (http.User.FindFirstValue(ClaimTypes.NameIdentifier)!, key, request.Reason!.Trim());
    }
}

public sealed record OperationReason(string? Reason);
public sealed record OutboxCounts(int Ready, int Deferred, int DeadLettered, int Sent);