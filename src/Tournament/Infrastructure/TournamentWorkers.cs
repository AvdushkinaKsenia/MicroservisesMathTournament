using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MathTournament.TournamentService.Application;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Infrastructure;

internal sealed class PreparationTimeoutWorker(IServiceScopeFactory scopes, ILogger<PreparationTimeoutWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<GamePreparation>().Expire(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(error, "Could not process game preparation deadlines.");
            }
        }
    }
}

internal sealed class TournamentDeliveryWorker(
    IServiceScopeFactory scopes, IntegrationPeers peers, IHttpClientFactory clients,
    TimeProvider clock, ILogger<TournamentDeliveryWorker> log) : BackgroundService
{
    internal const string ClientName = "TournamentIntegration";

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(peers.Destinations.Select(destination => RunDestination(destination, stoppingToken)));

    private async Task RunDestination(string destination, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await Dispatch(destination, stoppingToken);
    }

    private async Task Dispatch(string destination, CancellationToken ct)
    {
        try
        {
            var peer = peers.Find(destination)!;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TournamentDb>();
            if (await IsPaused())
                return;
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var batch = await db.Outbox
                .Where(item => item.Destination == destination && item.SentAt == null &&
                    item.DeadLetteredAt == null && item.NextAttemptUnixMs <= now)
                .OrderBy(item => item.NextAttemptUnixMs).ThenBy(item => item.Id)
                .Take(16).ToListAsync(ct);
            if (batch.Count == 0)
                return;

            using var client = clients.CreateClient(ClientName);
            foreach (var item in batch)
            {
                if (await IsPaused())
                    break;
                await Send(client, peer, item, ct);
                await db.SaveChangesAsync(ct);
            }

            Task<bool> IsPaused() => db.DeliveryPauses.AnyAsync(item => item.Destination == destination, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            log.LogError(error, "Could not dispatch the Tournament outbox for {Destination}.", destination);
        }
    }

    private async Task Send(HttpClient client, IntegrationPeer peer, OutboxMessage item, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, peer.Endpoint)
            {
                Content = new StringContent(item.Data, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.OutgoingToken);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
            {
                item.SentAt = clock.GetUtcNow();
                item.LastError = null;
                return;
            }

            var status = (int)response.StatusCode;
            RecordFailure(item, $"HTTP {status}", status is >= 300 and < 500 &&
                response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests));
        }
        catch (HttpRequestException)
        {
            RecordFailure(item, "connection_error");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            RecordFailure(item, "request_timeout");
        }
    }

    private void RecordFailure(OutboxMessage item, string reason, bool permanent = false)
    {
        var now = clock.GetUtcNow();
        if (item.Attempts < int.MaxValue) item.Attempts++;
        item.LastError = reason;
        if (permanent)
            item.DeadLetteredAt = now;
        else
            item.NextAttemptUnixMs = now.AddSeconds(Math.Min(60, 1 << Math.Min(item.Attempts - 1, 6))).ToUnixTimeMilliseconds();
    }
}