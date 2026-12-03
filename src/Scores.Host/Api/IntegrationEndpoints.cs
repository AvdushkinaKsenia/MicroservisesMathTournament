using System.Text.Json;
using MathTournament.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Scores.Host;

internal static class IntegrationEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapPost("/internal/events", ReceiveAsync)
            .WithSummary("Receive an authenticated integration event")
            .WithDescription("Authorization: Bearer configured for the envelope producer. The producer, message type and version are checked together.")
            .Accepts<EventEnvelope<JsonElement>>("application/json")
            .Produces(202).Produces<ApiError>(400).Produces<ApiError>(401)
            .Produces<ApiError>(403).Produces<ApiError>(409).Produces(413).Produces<ApiError>(415);
        app.MapGet("/internal/diagnostics", DiagnosticsAsync)
            .WithSummary("Read Scores operational diagnostics (Operator)")
            .WithDescription("Authorization: Bearer configured for Scores Operator. Lists at most 100 conflicts and 100 dead letters.")
            .Produces<ScoreDiagnostics>().Produces<ApiError>(403);
        app.MapPost("/internal/outbox/{id}/retry", RetryAsync)
            .WithSummary("Requeue a dead letter and audit the decision (Operator)")
            .WithDescription("Authorization: Bearer configured for Scores Operator. Submit a new commandId and a reason.")
            .Produces(204).Produces<ApiError>(400).Produces<ApiError>(403)
            .Produces<ApiError>(404).Produces<ApiError>(409);
        app.MapPost("/internal/quarantine/{id}/resolve", ResolveAsync)
            .WithSummary("Resolve or replace a subject conflict and audit the decision (Operator)")
            .WithDescription("Authorization: Bearer configured for Scores Operator. Decisions are discard, replace, and adopt-manifest.")
            .Produces(204).Produces<ApiError>(400).Produces<ApiError>(403)
            .Produces<ApiError>(404).Produces<ApiError>(409);
    }

    private static async Task<IResult> ReceiveAsync(
        HttpRequest request, ScoresOptions options, ScoreInbox inbox, CancellationToken cancellationToken)
    {
        var producer = EventProtocol.Authenticate(request, options);
        if (producer is null)
            return Results.Json(new ApiError("producer_authentication_required"), statusCode: 401);
        if (!request.HasJsonContentType())
            return Results.Json(new ApiError("json_required"), statusCode: 415);
        try
        {
            using var json = await JsonDocument.ParseAsync(request.Body,
                new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
            var names = new HashSet<string>(StringComparer.Ordinal)
                { "id", "version", "type", "producer", "tournamentId", "gameId", "occurredAt", "correlationId", "causationId", "data" };
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                json.RootElement.EnumerateObject().Any(x => !names.Remove(x.Name)) || names.Count != 0 ||
                !EventProtocol.UtcText(json.RootElement.GetProperty("occurredAt")))
                throw new JsonException("Invalid envelope");
            var message = json.RootElement.Deserialize<EventEnvelope<JsonElement>>(EventProtocol.Json)!;
            EventProtocol.Validate(message, producer);
            await inbox.ReceiveAsync(message, cancellationToken);
            return Results.Accepted();
        }
        catch (JsonException)
        {
            return Results.BadRequest(new ApiError("invalid_event"));
        }
    }

    private static async Task<ScoreDiagnostics> DiagnosticsAsync(
        HttpRequest request, ScoresOptions options, IDbContextFactory<ScoresDb> factory, ScoreboardFeed feed,
        CancellationToken cancellationToken)
    {
        RequireOperator(request, options);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var issues = await db.Inbox.AsNoTracking().Where(x => x.Status == InboxStatus.Quarantine)
            .OrderBy(x => x.Id).Take(100).Select(x => new ScoreIssue(x.Id, x.TournamentId, x.GameId, x.Reason, x.Blocking))
            .ToListAsync(cancellationToken);
        var dead = await db.Outbox.AsNoTracking().Where(x => x.Status == OutboxStatus.DeadLetter)
            .OrderBy(x => x.Id).Take(100).Select(x => new DeadLetterInfo(x.Id, x.Destination, x.LastError, x.Attempts))
            .ToListAsync(cancellationToken);
        return new(
            await db.Inbox.CountAsync(x => x.Status == InboxStatus.Pending, cancellationToken),
            await db.Outbox.CountAsync(x => x.Status == OutboxStatus.Pending, cancellationToken),
            issues, dead, feed.Counters);
    }

    private static async Task<IResult> RetryAsync(string id, OperatorCommand command, HttpRequest request,
        ScoresOptions options, IDbContextFactory<ScoresDb> factory, ScoreWrites writes, TimeProvider time,
        CancellationToken cancellationToken)
    {
        RequireOperator(request, options);
        ValidateCommand(id, command);
        await writes.Gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            if (await IsRepeatAsync(db, "retry", id, command, null, cancellationToken))
                return Results.NoContent();
            var row = await db.Outbox.FindAsync([id], cancellationToken)
                ?? throw new ScoreRequestException(404, "outbox_event_not_found");
            if (row.Status != OutboxStatus.DeadLetter)
                throw new ScoreRequestException(409, "event_not_dead_lettered");
            row.Status = OutboxStatus.Pending;
            row.NextAttemptMs = 0;
            row.LastError = null;
            Audit(db, "retry", id, command, null, time);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }
        finally
        {
            writes.Gate.Release();
        }
    }

    private static async Task<IResult> ResolveAsync(string id, ResolutionCommand resolution, HttpRequest request,
        ScoresOptions options, ScoreInbox inbox, CancellationToken cancellationToken)
    {
        RequireOperator(request, options);
        ValidateCommand(id, new(resolution.CommandId, resolution.Reason));
        await inbox.ResolveAsync(id, resolution, cancellationToken);
        return Results.NoContent();
    }

    internal static void RequireOperator(HttpRequest request, ScoresOptions options)
    {
        if (!EventProtocol.Matches(request, options.OperatorToken))
            throw new ScoreRequestException(403, "operator_required");
    }

    internal static void ValidateCommand(string id, OperatorCommand command) =>
        EventProtocol.Check(EventProtocol.EventId(id) && EventProtocol.EventId(command.CommandId) &&
            EventProtocol.Text(command.Reason, 512));

    internal static async Task<bool> IsRepeatAsync(ScoresDb db, string operation, string id, OperatorCommand command,
        string? replacement, CancellationToken cancellationToken)
    {
        var prior = await db.Audit.FindAsync([command.CommandId], cancellationToken);
        if (prior is null)
            return false;
        if (prior.Operation != operation || prior.EventId != id || prior.Reason != command.Reason || prior.ReplacementId != replacement)
            throw new ScoreRequestException(409, "operator_command_conflict");
        return true;
    }

    internal static void Audit(ScoresDb db, string operation, string id, OperatorCommand command, string? replacement, TimeProvider time) =>
        db.Audit.Add(new OperatorAudit
        {
            CommandId = command.CommandId, Operation = operation, EventId = id, Reason = command.Reason,
            ReplacementId = replacement, At = time.GetUtcNow()
        });
}

internal sealed record ApiError(string Code);
internal sealed record OperatorCommand(string CommandId, string Reason);
internal sealed record ResolutionCommand(string CommandId, string Reason, string Decision, string? ReplacementId = null);
internal sealed record ScoreIssue(string Id, string TournamentId, string? GameId, string? Code, bool Blocking);
internal sealed record DeadLetterInfo(string Id, string Destination, string? Error, int Attempts);
internal sealed record ScoreDiagnostics(int Pending, int OutboxPending, IReadOnlyList<ScoreIssue> Quarantine,
    IReadOnlyList<DeadLetterInfo> DeadLetters, CacheCounters Cache);
