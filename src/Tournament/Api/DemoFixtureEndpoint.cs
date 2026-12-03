using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MathTournament.TournamentService.Application;
using System.Security.Claims;
using MathTournament.Contracts;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Api;

internal static class DemoFixtureEndpoint
{
    internal static void MapDemoFixtureEndpoint(this WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("Demo:Enabled"))
            return;

        app.MapPost("/tournaments/{id}/games/{gameId}/fixture", Forward)
            .WithTags("Tournament Demo").RequireAuthorization(TournamentIdentity.Organizer)
            .RequireRateLimiting("tournament").Produces(202);
    }

    private static async Task<IResult> Forward(string id, string gameId, HttpContext http,
        TournamentDb db, IntegrationPeers peers, IHttpClientFactory clients, TimeProvider clock, CancellationToken ct)
    {
        var organizer = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var tournament = await db.Aggregates.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id && item.Organizer == organizer, ct);
        Rules.Ensure(tournament?.IsDemo == true, "demo_tournament_not_found", 404);

        var game = tournament.Games.SingleOrDefault(item => item.Id == gameId);
        Rules.Ensure(game is not null, "game_not_found", 404);
        var attempt = game.CurrentAttempt();
        Rules.Ensure(game.Status == GameStatus.Running && !game.SolutionsClosed &&
            clock.GetUtcNow() < game.SolutionsDue && attempt?.Phase == PreparationPhase.Succeeded,
            "game_not_open_for_fixture");

        var simulator = peers.Find(IntegrationPeers.Simulator);
        Rules.Ensure(simulator?.FixtureEndpoint is not null, "demo_fixture_unconfigured", 503);

        // Only the Tournament integration credential is sent to Simulator.
        var context = new DemoFixtureRequest(id, game.Id, attempt.Id, tournament.Organizer);
        using var request = new HttpRequestMessage(HttpMethod.Post, simulator.FixtureEndpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(context, TournamentCommands.Json), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", simulator.OutgoingToken);

        try
        {
            using var client = clients.CreateClient(TournamentDeliveryWorker.ClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
                return Results.Accepted();
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                throw new RuleViolation("simulator_fixture_rejected", (int)response.StatusCode);
        }
        catch (HttpRequestException)
        {
            throw new RuleViolation("simulator_fixture_unavailable", 502);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RuleViolation("simulator_fixture_unavailable", 502);
        }

        throw new RuleViolation("simulator_fixture_unavailable", 502);
    }
}