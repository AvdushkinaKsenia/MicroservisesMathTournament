using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.Simulation;

var builder = WebApplication.CreateBuilder(args);
var options = SimulatorSettings.Load(builder.Configuration);
var metrics = new SimulatorMetrics();
using var exporter = metrics.Listen();
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 2 * 1024 * 1024);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SimulatorDb>();
builder.Services.AddSingleton<SimulatorJuryClient>();
builder.Services.AddSingleton<SimulatorHandler>();
builder.Services.AddSingleton<DemoDeliveryQueue>();
builder.Services.AddOpenApi();
builder.Services.AddHttpClient("delivery", client => client.Timeout = TimeSpan.FromSeconds(options.LoadEnabled ? 30 : 4))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
if (options.Enabled)
    builder.Services.AddHostedService<SimulatorDelivery>();

var app = builder.Build();
app.MapGet("/health", () => TypedResults.Ok(new { service = "simulator", status = "ok", enabled = options.Enabled }));
SimulatorOperationsEndpoints.Map(app, metrics.Registry);
app.MapOpenApi();
if (options.Enabled)
{
    app.Services.GetRequiredService<SimulatorDb>().Migrate();
    app.Services.GetRequiredService<SimulatorHandler>().Recover();
    app.Use(async (http, next) =>
    {
        try { await next(http); }
        catch (SimRejection error)
        {
            http.Response.StatusCode = error.Status;
            await http.Response.WriteAsJsonAsync(new { code = error.Message });
        }
        catch (JsonException)
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsJsonAsync(new { code = "invalid_json" });
        }
    });
    app.MapPost("/internal/events", async (HttpRequest request, SimulatorHandler handler, CancellationToken ct) =>
    {
        SimWire.Authorize(request, options.TournamentToken);
        var message = await SimWire.ReadAsync<EventEnvelope<JsonElement>>(request, ct);
        handler.Receive(message);
        return Results.Accepted();
    }).Accepts<EventEnvelope<JsonElement>>("application/json").Produces(202).Produces(400).Produces(401).Produces(409);
    app.MapPost("/internal/fixtures", async (HttpRequest request, SimulatorHandler handler, CancellationToken ct) =>
    {
        SimWire.Authorize(request, options.TournamentToken);
        var command = await SimWire.ReadAsync<DemoFixtureRequest>(request, ct);
        await handler.CreateFixtureAsync(command, ct);
        return Results.Accepted();
    }).Accepts<DemoFixtureRequest>("application/json").Produces(202).Produces(400).Produces(401).Produces(403).Produces(409);
    if (options.LoadEnabled)
        app.MapPost("/internal/load-fixtures", async (HttpRequest request, SimulatorHandler handler, CancellationToken ct) =>
        {
            SimWire.Authorize(request, options.TournamentToken);
            var command = await SimWire.ReadAsync<LoadFixtureRequest>(request, ct);
            return Results.Ok(await handler.CreateLoadFixtureAsync(command, ct));
        }).Accepts<LoadFixtureRequest>("application/json").Produces<LoadFixtureResult>()
            .Produces(400).Produces(401).Produces(403).Produces(409);
}
DemoDeliveryEndpoints.Map(app, options);
await app.RunAsync();
