using System.Threading.RateLimiting;
using MathTournament.TournamentService.Api;
using MathTournament.TournamentService.Application;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 128 * 1024);
builder.Services.AddDbContext<TournamentDb>(options => options
    .UseSqlite(builder.Configuration.GetConnectionString("Tournament") ?? "Data Source=tournament.db;Default Timeout=5",
        sqlite => sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
builder.Services.AddScoped<WriteTransaction>();
builder.Services.AddScoped<TournamentCommands>();
builder.Services.AddScoped<GamePreparation>();
builder.Services.AddScoped<TournamentProgress>();
builder.Services.AddScoped<TournamentInbox>();
builder.Services.AddHostedService<GameWindowWorker>();
builder.Services.AddScoped<TournamentOutbox>();
builder.Services.AddScoped<OutboxOperations>();
builder.Services.AddSingleton<IntegrationPeers>();
builder.Services.AddHostedService<PreparationTimeoutWorker>();
builder.Services.AddHostedService<TournamentDeliveryWorker>();
builder.Services.AddHttpClient(TournamentDeliveryWorker.ClientName, client => client.Timeout = TimeSpan.FromSeconds(4))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => TournamentIdentity.Read(builder.Configuration));
builder.Services.AddAuthentication(TokenAuthentication.Name)
    .AddScheme<AuthenticationSchemeOptions, TokenAuthentication>(TokenAuthentication.Name, _ => { });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(TournamentIdentity.Organizer, policy => policy.RequireRole(TournamentIdentity.Organizer))
    .AddPolicy(TournamentIdentity.Captain, policy => policy.RequireRole(TournamentIdentity.Captain))
    .AddPolicy(TournamentIdentity.Operator, policy => policy.RequireRole(TournamentIdentity.Operator));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("public", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.IsInRole(TournamentIdentity.Organizer) ? "organizer-read" : "public-read",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 200, Window = TimeSpan.FromMinutes(1) }));
    foreach (var policy in new[] { "registration", "organizer", "operator", "session" })
        options.AddFixedWindowLimiter(policy, limiter =>
        {
            limiter.PermitLimit = 200;
            limiter.Window = TimeSpan.FromMinutes(1);
            limiter.QueueLimit = 0;
        });
});
builder.Services.AddOpenApi();

var app = builder.Build();
app.Services.GetRequiredService<TournamentIdentity[]>();
await using (var scope = app.Services.CreateAsyncScope())
    await scope.ServiceProvider.GetRequiredService<TournamentDb>().Database.MigrateAsync();

app.MapDiagnostics();
app.UseExceptionHandler(error => error.Run(async context =>
{
    var violation = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    context.Response.StatusCode = violation switch
    {
        RuleViolation rule => rule.Status,
        BadHttpRequestException badRequest => badRequest.StatusCode,
        _ => StatusCodes.Status500InternalServerError
    };
    await context.Response.WriteAsJsonAsync(new ApiError(violation is RuleViolation known
        ? known.Message
        : context.Response.StatusCode >= 500 ? "internal_error" : "invalid_request"));
}));
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapGet("/health", () => Results.Ok(new { service = "tournament", status = "ok" }));
app.MapOpenApi().RequireRateLimiting("public");
app.MapTournamentEndpoints();
app.MapOperationsEndpoints();
app.MapDemoFixtureEndpoint();
await app.RunAsync();