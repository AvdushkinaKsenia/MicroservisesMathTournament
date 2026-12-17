using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MathTournament.Contracts;

namespace MathTournament.Simulation;

internal sealed record SimulatorJuryContext(IReadOnlyList<string> JuryIds, string SeniorJuryId);

internal sealed class SimulatorJuryClient(IHttpClientFactory clients, SimulatorSettings settings)
{
    internal async Task<SimulatorJuryContext> ReadAsync(DemoFixtureRequest command, CancellationToken ct)
    {
        var resource = "/internal/simulator/tournaments/" + Uri.EscapeDataString(command.TournamentId) +
            "/games/" + Uri.EscapeDataString(command.GameId) + "/attempts/" + Uri.EscapeDataString(command.AttemptId) + "/jury";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(settings.ScoresEvents, resource));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ScoresContextToken);
        try
        {
            using var response = await clients.CreateClient("delivery")
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new SimRejection(409, "jury_context_not_ready");
            if (!response.IsSuccessStatusCode)
                throw new SimRejection(502, "jury_context_unavailable");
            var jury = await response.Content.ReadFromJsonAsync<SimulatorJuryContext>(SimWire.Json, ct);
            if (jury is null || !SimWire.Keys(jury.JuryIds, 1, 200) || !SimWire.Key(jury.SeniorJuryId))
                throw new SimRejection(502, "jury_context_invalid");
            return jury;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
            exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new SimRejection(502, "jury_context_unavailable");
        }
    }
}
