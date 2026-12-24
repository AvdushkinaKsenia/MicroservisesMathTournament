using System.Security.Cryptography;
using System.Text;
using MathTournament.ResultsService.Infrastructure.Telemetry;

namespace MathTournament.ResultsService.Api;

public static class MetricsEndpoints
{
    public static IEndpointRouteBuilder MapMetricsEndpoints(
        this IEndpointRouteBuilder app)
    {
        // Отдельный ключ: права Operator и producer-токены не подходят.
        app.MapGet("/metrics", (
                HttpContext context,
                IConfiguration configuration) =>
            {
                var configured = configuration["Results:Metrics:ApiKey"];

                if (string.IsNullOrWhiteSpace(configured))
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Metrics authentication is not configured.");
                }

                if (!IsAuthorized(context, configured))
                {
                    return Results.Unauthorized();
                }

                return Results.Text(
                    ResultsMetrics.Render(),
                    "text/plain; version=0.0.4; charset=utf-8");
            })
            .ExcludeFromDescription();

        return app;
    }

    private static bool IsAuthorized(HttpContext context, string configured)
    {
        var authorization = context.Request.Headers.Authorization.ToString();

        if (!authorization.StartsWith(
                "Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var supplied = authorization["Bearer ".Length..].Trim();

        if (supplied.Length == 0)
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(configured);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);

        return expectedBytes.Length == suppliedBytes.Length
            && CryptographicOperations.FixedTimeEquals(
                expectedBytes, suppliedBytes);
    }
}