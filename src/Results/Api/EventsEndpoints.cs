using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MathTournament.ResultsService.Application.Events;

namespace MathTournament.ResultsService.Api;

public static class EventsEndpoints
{
    public static IEndpointRouteBuilder MapEventEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
            "/internal/events",
            ReceiveEvent)
            .WithName("ReceiveInternalEvent")
            .WithSummary("Receives an authenticated event from a registered producer")
            .WithDescription(
                "Validates the producer credential, event envelope and duplicate delivery, " +
                "then stores the event in the durable Inbox.");

        // Совместимость со старым адресом.
        // Он также защищён авторизацией.
        endpoints.MapPost(
            "/api/events",
            ReceiveEvent)
            .ExcludeFromDescription();

        return endpoints;
    }

    private static async Task<IResult> ReceiveEvent(
        JsonElement body,
        HttpContext context,
        IConfiguration configuration,
        EventIngestionService ingestionService,
        CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("producer", out var producerElement)
            || producerElement.ValueKind != JsonValueKind.String)
        {
            return Results.BadRequest(new
            {
                error = "producer_is_required"
            });
        }

        var producer = producerElement.GetString();

        if (string.IsNullOrWhiteSpace(producer))
        {
            return Results.BadRequest(new
            {
                error = "producer_is_required"
            });
        }

        // Для каждого отправителя используется отдельный токен.
        var expectedToken =
            configuration[$"Results:ProducerTokens:{producer}"];

        if (string.IsNullOrWhiteSpace(expectedToken))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Producer authentication is not configured.");
        }

        var authorization =
            context.Request.Headers.Authorization.ToString();

        if (!authorization.StartsWith(
                "Bearer ",
                StringComparison.OrdinalIgnoreCase))
        {
            return Results.Unauthorized();
        }

        var suppliedToken =
            authorization["Bearer ".Length..].Trim();

        if (!FixedTimeEquals(expectedToken, suppliedToken))
        {
            return Results.Unauthorized();
        }

        var result = await ingestionService.AcceptAsync(
            body,
            cancellationToken);

        return result.Disposition switch
        {
            "accepted" => Results.Accepted(
                value: new
                {
                    eventId = result.EventId,
                    status = "Pending"
                }),

            "duplicate" => Results.Ok(new
            {
                eventId = result.EventId,
                status = "Duplicate"
            }),

            "conflict" => Results.Conflict(new
            {
                eventId = result.EventId,
                status = "Quarantined",
                error = result.Reason
            }),

            "quarantined" => Results.Accepted(
                value: new
                {
                    eventId = result.EventId,
                    status = "Quarantined",
                    error = result.Reason
                }),

            _ => Results.BadRequest(new
            {
                eventId = result.EventId,
                error = result.Reason
            })
        };
    }

    private static bool FixedTimeEquals(
        string expected,
        string supplied)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);

        return expectedBytes.Length == suppliedBytes.Length
            && CryptographicOperations.FixedTimeEquals(
                expectedBytes,
                suppliedBytes);
    }
}