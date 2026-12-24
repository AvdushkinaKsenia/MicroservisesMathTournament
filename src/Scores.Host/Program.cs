using Microsoft.EntityFrameworkCore;
using Scores.Host;

var builder = WebApplication.CreateBuilder(args);
var options = ScoresOptions.Load(builder.Configuration);
var metrics = new ScoreMetrics();
using var exporter = metrics.Listen();
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 2 * 1024 * 1024);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddDbContextFactory<ScoresDb>(db => db.UseSqlite(options.ConnectionString).AddInterceptors(metrics.Sql));
builder.Services.AddOpenApi();
builder.Services.AddSingleton<ScoreWrites>();
builder.Services.AddSingleton<ScoreboardFeed>();
builder.Services.AddSingleton<ScoreInbox>();
builder.Services.AddSingleton<ScoreFactIngress>();
builder.Services.AddHostedService(services => services.GetRequiredService<ScoreFactIngress>());
builder.Services.AddSingleton<IScoreOperations, SqliteScoreOperations>();
builder.Services.AddSingleton<SimulatorJuryReader>();
builder.Services.AddHttpClient("outbox", client => client.Timeout = TimeSpan.FromSeconds(3))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<ScoreOutbox>();

var app = builder.Build();
await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ScoresDb>>().CreateDbContextAsync())
    await db.Database.MigrateAsync();
await app.Services.GetRequiredService<ScoreInbox>().RecoverAsync(CancellationToken.None);

app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (ScoreRequestException exception)
    {
        context.Response.StatusCode = exception.Status;
        await context.Response.WriteAsJsonAsync(new ApiError(exception.Message));
    }
});

app.MapGet("/health", () => TypedResults.Ok(new { service = "scores", status = "ok" }));
ScoreOperationsEndpoints.Map(app, metrics.Registry);
IntegrationEndpoints.Map(app);
PublicEndpoints.Map(app);
SimulatorContextEndpoints.Map(app, options);
app.MapOpenApi();
await app.RunAsync();
