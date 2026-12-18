using MathTournament.ResultsService.Api;
using MathTournament.ResultsService.Application.Events;
using MathTournament.ResultsService.Application.Processing;
using MathTournament.ResultsService.Infrastructure.Outbox;
using MathTournament.ResultsService.Infrastructure.Persistence;
using MathTournament.ResultsService.Infrastructure.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args
});

// ScoresReady v2 может содержать до 8192 идентификаторов вердиктов.
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize =
        builder.Configuration.GetValue<long?>(
            "Results:MaxRequestBodySizeBytes") ?? 512 * 1024);

builder.Services.AddOpenApi();
builder.Services.AddSingleton(TimeProvider.System);

// Inbox: приём и обработка входящих событий.
builder.Services.AddScoped<EventIngestionService>();
builder.Services.AddScoped<EventProcessor>();
builder.Services.AddScoped<InboxProcessor>();
builder.Services.AddHostedService<InboxBackgroundService>();

// Финализация игровых и турнирных результатов.
builder.Services.AddScoped<GameFinalizer>();
builder.Services.AddScoped<TournamentFinalizer>();

// Outbox: надёжная доставка исходящих событий.
builder.Services.AddOptions<OutboxOptions>()
    .BindConfiguration(OutboxOptions.SectionName)
    .Validate(o => o.Destinations.All(d => !string.IsNullOrWhiteSpace(d.Name)) &&
        o.Destinations.Select(d => d.Name).Distinct(StringComparer.Ordinal).Count() == o.Destinations.Length,
        "Outbox destinations require distinct nonempty names.")
    .ValidateOnStart();

builder.Services.AddHttpClient("ResultsOutbox", client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "MathTournament-Results/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddScoped<OutboxPublisher>();
builder.Services.AddHostedService<OutboxBackgroundService>();

// Подключение SQLite.
var databasePath =
    builder.Configuration["Results:DatabasePath"]
    ?? "App_Data/results.db";

var absoluteDatabasePath = Path.GetFullPath(
    databasePath,
    builder.Environment.ContentRootPath);

var databaseDirectory =
    Path.GetDirectoryName(absoluteDatabasePath);

if (!string.IsNullOrWhiteSpace(databaseDirectory))
{
    Directory.CreateDirectory(databaseDirectory);
}

var connectionString = new SqliteConnectionStringBuilder
{
    DataSource = absoluteDatabasePath,
    ForeignKeys = true
}.ToString();

builder.Services.AddDbContext<ResultsDbContext>(options =>
    options.UseSqlite(connectionString));

var app = builder.Build();

app.UseExceptionHandler("/error");

app.MapGet("/error", () =>
    Results.Json(
        new { error = "internal_error" },
        statusCode: StatusCodes.Status500InternalServerError))
    .ExcludeFromDescription();

app.MapGet("/health", () =>
    TypedResults.Ok(new
    {
        service = "results",
        status = "ok"
    }))
    .WithName("GetResultsHealth")
    .WithSummary("Checks Results service availability");

app.MapGet("/health/ready", async Task<IResult> (
    ResultsDbContext db,
    CancellationToken cancellationToken) =>
{
    var canConnect =
        await db.Database.CanConnectAsync(cancellationToken);

    if (!canConnect)
    {
        return TypedResults.StatusCode(
            StatusCodes.Status503ServiceUnavailable);
    }

    return TypedResults.Ok(new
    {
        service = "results",
        database = "available"
    });
})
.WithName("GetResultsReadiness")
.WithSummary("Checks Results database availability");

// Применяем доступные EF Core миграции до начала приёма трафика.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider
        .GetRequiredService<ResultsDbContext>();

    await db.Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<OutboxPublisher>()
        .RestoreRoutesAsync(app.Lifetime.ApplicationStopping);
}

// Каждый маршрут регистрируется ровно один раз.
app.MapEventEndpoints();
app.MapResultsEndpoints();
app.MapOutboxEndpoints();
app.MapQuarantineEndpoints();

app.MapOpenApi();

await app.RunAsync();

public partial class Program;