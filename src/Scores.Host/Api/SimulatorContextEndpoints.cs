namespace Scores.Host;

internal static class SimulatorContextEndpoints
{
    internal static void Map(WebApplication app, ScoresOptions options)
    {
        if (options.SimulatorContextToken is not { } token)
            return;

        app.MapGet("/internal/simulator/tournaments/{id}/games/{gameId}/attempts/{attemptId}/jury",
            async (string id, string gameId, string attemptId, HttpRequest request, SimulatorJuryReader reader, CancellationToken ct) =>
            {
                if (!ScoreCredentials.Matches(request, token))
                    return Results.Json(new ApiError("simulator_context_credentials_required"), statusCode: 401);
                if (!EventProtocol.Key(id) || !EventProtocol.Key(gameId) || !EventProtocol.Key(attemptId))
                    return Results.BadRequest(new ApiError("invalid_simulator_context"));
                request.HttpContext.Response.Headers.CacheControl = "no-store";
                var context = await reader.ReadAsync(id, gameId, attemptId, ct);
                return context is null ? Results.NotFound(new ApiError("active_jury_context_not_found")) : Results.Ok(context);
            })
            .WithSummary("Read jury identifiers for an active Simulator fixture attempt (dedicated credential)")
            .Produces<SimulatorJuryContext>().Produces<ApiError>(400).Produces<ApiError>(401).Produces<ApiError>(404);
    }
}
