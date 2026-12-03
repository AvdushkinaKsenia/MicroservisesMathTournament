using MathTournament.ResultsService.Api;
using MathTournament.ResultsService.Application.Events;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MathTournament.ResultsService.Infrastructure.Persistence;
using MathTournament.ResultsService.Application.Processing;
using MathTournament.ResultsService.Infrastructure.Processing;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args
});

// Ограничение размера входящего HTTP-запроса.
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize =
        builder.Configuration.GetValue<long?>(
            "Results:MaxRequestBodySizeBytes") ?? 131072);

// Подключение OpenAPI.
builder.Services.AddOpenApi();

// Регистрация системных часов.
builder.Services.AddSingleton(TimeProvider.System);

// Сервис приёма входящих событий.
builder.Services.AddScoped<EventIngestionService>();

// Обработка входящих событий.
builder.Services.AddScoped<EventProcessor>();
builder.Services.AddScoped<InboxProcessor>();

// Фоновый обработчик Inbox.
builder.Services.AddHostedService<InboxBackgroundService>();

builder.Services.AddScoped<GameFinalizer>();

builder.Services.AddScoped<TournamentFinalizer>();

// Определяем путь к SQLite.
var databasePath =
    builder.Configuration["Results:DatabasePath"]
    ?? "App_Data/results.db";

var absoluteDatabasePath = Path.GetFullPath(
    databasePath,
    builder.Environment.ContentRootPath);

// Создаём каталог базы данных.
var databaseDirectory = Path.GetDirectoryName(absoluteDatabasePath);

if (!string.IsNullOrWhiteSpace(databaseDirectory))
{
    Directory.CreateDirectory(databaseDirectory);
}

// Формируем строку подключения.
var connectionString = new SqliteConnectionStringBuilder
{
    DataSource = absoluteDatabasePath,
    ForeignKeys = true
}.ToString();

// Регистрируем EF Core и SQLite.
builder.Services.AddDbContext<ResultsDbContext>(options =>
    options.UseSqlite(connectionString));

var app = builder.Build();

app.MapEventEndpoints();

// Централизованная обработка непредвиденных ошибок.
// При возникновении исключения запрос перенаправляется на /error.
app.UseExceptionHandler("/error");

// Endpoint обработки ошибок.
app.MapGet("/error", () =>
    Results.Json(
        new { error = "internal_error" },
        statusCode: StatusCodes.Status500InternalServerError))
    .ExcludeFromDescription();

// Проверка доступности сервиса.
app.MapGet("/health", () =>
    TypedResults.Ok(new
    {
        service = "results",
        status = "ok"
    }))
    .WithName("GetResultsHealth")
    .WithSummary("Checks Results service availability");

// Проверка подключения к базе данных.
app.MapGet("/health/ready", async Task<IResult> (
    ResultsDbContext db,
    CancellationToken cancellationToken) =>
{
    var canConnect = await db.Database.CanConnectAsync(
        cancellationToken);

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

// Применяем миграции при запуске сервиса.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider
        .GetRequiredService<ResultsDbContext>();

    await db.Database.MigrateAsync();
}

// HTTP API для приёма событий.
app.MapEventEndpoints();

// Публикация OpenAPI.
app.MapOpenApi();

await app.RunAsync();

// Доступ к Program из интеграционных тестов.
public partial class Program;
