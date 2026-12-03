
using System.Text.Json;
using MathTournament.ResultsService.Application.Events;

namespace MathTournament.ResultsService.Api;

public static class EventsEndpoints
{
    public static IEndpointRouteBuilder MapEventEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
            "/api/events",
            async (
                JsonElement body,
                EventIngestionService ingestionService,
                CancellationToken cancellationToken) =>
            {
                var result = await ingestionService.AcceptAsync(
                    body,
                    cancellationToken);

                IResult response = result.Disposition switch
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

                return response;
            })
            .WithName("ReceiveEvent")
            .WithSummary("Receives and stores an incoming tournament event")
            .WithDescription(
                "Validates an event envelope, checks duplicate delivery " +
                "and stores the event in the durable Inbox.");

        return endpoints;
    }
}
