using System.Diagnostics;
using MathTournament.ResultsService.Api;
using MathTournament.ResultsService.Application.Events;
using MathTournament.ResultsService.Application.Processing;
using MathTournament.ResultsService.Infrastructure.Health;
using MathTournament.ResultsService.Infrastructure.Outbox;
using MathTournament.ResultsService.Infrastructure.Persistence;
using MathTournament.ResultsService.Infrastructure.Processing;
using MathTournament.ResultsService.Infrastructure.Telemetry;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args
});

// Лимит тела HTTP-запроса. ScoresReady v2 на 500 команд и 25 000 ID
// вердиктов занимает около 0,9 МиБ, поэтому значение по умолчанию 1,5 МиБ.
// Переменная окружения для Compose: Results__MaxRequestBodySizeBytes.
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize =
        builder.Configuration.GetValue<long?>(
            "Results:MaxRequestBodySizeBytes") ?? 1536 * 1024);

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

// Готовность: только локальная база и схема.
builder.Services.AddScoped<ReadinessChecker>();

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

// Метрики HTTP: шаблон маршрута, метод и код ответа без ID и секретов.
app.Use(async (context, next) =>
{
    var started = Stopwatch.GetTimestamp();
    var failed = false;

    try
    {
        await next(context);
    }
    catch
    {
        failed = true;
        throw;
    }
    finally
    {
        ResultsMetrics.RecordHttp(context, started, failed);
    }
});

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

app.MapGet("/health/live", () =>
    TypedResults.Ok(new
    {
        service = "results",
        status = "live"
    }))
    .WithName("GetResultsLiveness")
    .WithSummary("Checks that the Results process is running");

app.MapGet("/health/ready", async Task<IResult> (
    ReadinessChecker checker,
    CancellationToken cancellationToken) =>
{
    var result = await checker.CheckAsync(cancellationToken);

    if (!result.IsReady)
    {
        return Results.Json(
            new
            {
                service = "results",
                status = "not_ready",
                reason = result.Reason
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return TypedResults.Ok(new
    {
        service = "results",
        database = "available"
    });
})
.WithName("GetResultsReadiness")
.WithSummary("Checks the local database, required tables and applied migrations");

// Применяем доступные EF Core миграции до начала приёма трафика.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider
        .GetRequiredService<ResultsDbContext>();

    await db.Database.MigrateAsync();
    await LegacyHistory.RestoreAsync(db, app.Logger, app.Lifetime.ApplicationStopping);
    await scope.ServiceProvider.GetRequiredService<OutboxPublisher>()
        .RestoreRoutesAsync(app.Lifetime.ApplicationStopping);
}

ResultsMetrics.Bind(
    app.Services.GetRequiredService<IServiceScopeFactory>());

// Каждый маршрут регистрируется ровно один раз.
app.MapEventEndpoints();
app.MapResultsEndpoints();
app.MapOutboxEndpoints();
app.MapQuarantineEndpoints();
app.MapMetricsEndpoints();

app.MapOpenApi();

await app.RunAsync();

public partial class Program;