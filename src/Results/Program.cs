
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args
});

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args
});

// Ограничиваем размер входящего HTTP-запроса.
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize =
        builder.Configuration.GetValue<long?>("Results:MaxRequestBodySizeBytes") ?? 131072);

// Подключаем генерацию OpenAPI.
builder.Services.AddOpenApi();

// Регистрируем общие системные зависимости.
builder.Services.AddSingleton(TimeProvider.System);

var app = builder.Build();

// Единый обработчик непредвиденных ошибок.
// Внутренние исключения не раскрываются клиенту.
app.UseExceptionHandler(error => error.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;

    await context.Response.WriteAsJsonAsync(new
    {
        error = "internal_error"
    });
}));

// Проверка доступности сервиса.
app.MapGet("/health", () =>
    TypedResults.Ok(new HealthResponse(
        Service: "results",
        Status: "ok")))
    .WithName("GetResultsHealth")
    .WithSummary("Checks Results service availability");

// Документация API.
app.MapOpenApi();

await app.RunAsync();

// Тип ответа health endpoint.
internal sealed record HealthResponse(string Service, string Status);

// Позволяет использовать Program в интеграционных тестах.
public partial class Program;
