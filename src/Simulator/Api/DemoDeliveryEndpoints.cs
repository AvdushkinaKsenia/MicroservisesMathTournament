namespace MathTournament.Simulation;

internal static class DemoDeliveryEndpoints
{
    internal static void Map(WebApplication app, SimulatorSettings settings)
    {
        if (!settings.Enabled || settings.DeliveryToken is not { } token)
            return;

        var scope = app.MapGroup("/internal/demo/deliveries/{tournamentId}/{gameId}/{attemptId}");
        scope.MapGet("", (string tournamentId, string gameId, string attemptId, HttpRequest http, DemoDeliveryQueue queue) =>
        {
            SimWire.Authorize(http, token);
            return Results.Ok(queue.Events(tournamentId, gameId, attemptId));
        }).WithSummary("List event IDs eligible for Demo delivery");
        scope.MapPost("", async (string tournamentId, string gameId, string attemptId,
            HttpRequest http, DemoDeliveryQueue queue, CancellationToken ct) =>
        {
            SimWire.Authorize(http, token);
            var request = await SimWire.ReadAsync<DemoDeliveryRequest>(http, ct);
            queue.Enqueue(tournamentId, gameId, attemptId, request);
            return Results.Accepted();
        }).WithSummary("Enqueue a Demo delivery batch in the specified order")
            .Accepts<DemoDeliveryRequest>("application/json").Produces(202).Produces(400).Produces(401).Produces(404).Produces(409);
        scope.MapGet("/{commandId}", (string tournamentId, string gameId, string attemptId, string commandId,
            HttpRequest http, DemoDeliveryQueue queue) =>
        {
            SimWire.Authorize(http, token);
            return Results.Ok(queue.Batch(tournamentId, gameId, attemptId, commandId));
        }).WithSummary("Read delivery status for an ordered Demo batch");
    }
}
