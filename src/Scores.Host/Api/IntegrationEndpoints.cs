using System.Text.Json;
using MathTournament.Contracts;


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
            .Produces<ApiError>(403).Produces<ApiError>(409).Produces(413).Produces<ApiError>(415)
            .Produces<ApiError>(429);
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
            .WithDescription("Authorization: Bearer configured for Scores Operator. Decisions are discard, replace, adopt-verdict, and adopt-manifest.")
            .Produces(204).Produces<ApiError>(400).Produces<ApiError>(403)
            .Produces<ApiError>(404).Produces<ApiError>(409);
    }

    private static async Task<IResult> ReceiveAsync(
        HttpRequest request, ScoresOptions options, ScoreInbox inbox, ScoreFactIngress facts, CancellationToken cancellationToken)
    {
        var producer = ScoreCredentials.Producer(request, options);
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
            EventProtocol.Validate(message, producer, options.GameLimits);
            if (ScoreFacts.IsFact(message.Type))
                await facts.ReceiveAsync(message, cancellationToken);
            else
                await inbox.ReceiveAsync(message, cancellationToken);
            return Results.Accepted();
        }
        catch (JsonException)
        {
            return Results.BadRequest(new ApiError("invalid_event"));
        }
    }

    private static Task<ScoreDiagnostics> DiagnosticsAsync(
        HttpRequest request, ScoresOptions options, IScoreOperations operations, CancellationToken cancellationToken)
    {
        ScoreCredentials.RequireOperator(request, options);
        var query = request.Query;
        string? Value(string key) => query.ContainsKey(key) ? query[key].ToString() : null;
        var filter = new IssueFilter(Value("tournamentId"), Value("gameId"), Value("id"), Value("after"),
            Value("limit") is not { } raw ? 100 : int.TryParse(raw, out var limit) ? limit : 0);
        EventProtocol.Check(filter.Limit is >= 1 and <= 100 &&
            (filter.Id is null || EventProtocol.EventId(filter.Id)) &&
            (filter.After is null || EventProtocol.EventId(filter.After)) &&
            (filter.TournamentId is null || EventProtocol.Key(filter.TournamentId)) &&
            (filter.GameId is null || EventProtocol.Key(filter.GameId)));
        return operations.ReadAsync(filter, cancellationToken);
    }

    private static async Task<IResult> RetryAsync(string id, OperatorCommand command, HttpRequest request,
        ScoresOptions options, IScoreOperations operations, CancellationToken cancellationToken)
    {
        ScoreCredentials.RequireOperator(request, options);
        ValidateCommand(id, command);
        await operations.RetryAsync(id, command, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ResolveAsync(string id, ResolutionCommand resolution, HttpRequest request,
        ScoresOptions options, ScoreInbox inbox, CancellationToken cancellationToken)
    {
        ScoreCredentials.RequireOperator(request, options);
        ValidateCommand(id, new(resolution.CommandId, resolution.Reason));
        await inbox.ResolveAsync(id, resolution, cancellationToken);
        return Results.NoContent();
    }

    internal static void ValidateCommand(string id, OperatorCommand command) =>
        EventProtocol.Check(EventProtocol.EventId(id) && EventProtocol.EventId(command.CommandId) &&
            EventProtocol.Text(command.Reason, 512));

}

internal sealed record ApiError(string Code);
