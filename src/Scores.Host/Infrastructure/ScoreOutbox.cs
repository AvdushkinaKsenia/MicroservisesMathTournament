using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MathTournament.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Scores.Host;

internal sealed class ScoreOutbox(
    IDbContextFactory<ScoresDb> factory, ScoreWrites writes, IHttpClientFactory clients,
    ScoresOptions options, TimeProvider time, ILogger<ScoreOutbox> logger) : BackgroundService
{
    internal static void Enqueue<T>(ScoresDb db, string destination, string tournamentId, string? gameId,
        string cause, string type, int version, T body, TimeProvider time)
    {
        var id = Guid.NewGuid().ToString("N");
        var message = new EventEnvelope<T>(id, version, type, "scores", tournamentId, gameId,
            time.GetUtcNow(), tournamentId, cause, body);
        var envelope = JsonSerializer.Serialize(message, EventProtocol.Json);
        if (type == ScoresMessage.ScoresReady)
            ScoreMetrics.ReadyBytes.Record(Encoding.UTF8.GetByteCount(envelope));
        db.Outbox.Add(new OutboxRecord
        {
            Id = id, Destination = destination, Envelope = envelope
        });
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RunDestinationAsync("tournament", options.TournamentEvents, stoppingToken),
        RunDestinationAsync("results", options.ResultsEvents, stoppingToken));

    private async Task RunDestinationAsync(string destination, Uri endpoint, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await DeliverOneAsync(destination, endpoint, stoppingToken))
                    continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Outbox processing failed for {Destination}", destination);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), time, stoppingToken);
        }
    }

    private async Task<bool> DeliverOneAsync(string destination, Uri endpoint, CancellationToken cancellationToken)
    {
        await using var reader = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var next = await reader.Outbox.AsNoTracking()
            .Where(x => x.Status == OutboxStatus.Pending && x.Destination == destination && x.NextAttemptMs <= now)
            .OrderBy(x => x.NextAttemptMs).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (next is null)
            return false;

        string? error;
        var permanent = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ServiceToken);
            request.Content = new StringContent(next.Envelope, Encoding.UTF8, "application/json");
            using var response = await clients.CreateClient("outbox")
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            error = response.IsSuccessStatusCode ? null : $"HTTP {status}";
            permanent = status is >= 400 and < 500 && response.StatusCode is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests;
        }
        catch (HttpRequestException)
        {
            error = "transport_error";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            error = "transport_timeout";
        }

        await writes.Gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var row = await db.Outbox.FindAsync([next.Id], cancellationToken);
            if (row?.Status == OutboxStatus.Pending)
            {
                row.Attempts++;
                row.LastError = error;
                row.Status = error is null ? OutboxStatus.Sent : permanent ? OutboxStatus.DeadLetter : OutboxStatus.Pending;
                if (row.Status == OutboxStatus.Pending)
                    row.NextAttemptMs = time.GetUtcNow().AddSeconds(Math.Min(60, Math.Pow(2, Math.Min(row.Attempts - 1, 6))))
                        .ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(cancellationToken);
                ScoreMetrics.OutboxSend.Add(1, new KeyValuePair<string, object?>("destination", destination),
                    new KeyValuePair<string, object?>("result", row.Status));
                if (destination == "results" && row.Status == OutboxStatus.Sent)
                {
                    using var document = JsonDocument.Parse(row.Envelope);
                    var queued = document.RootElement.GetProperty("occurredAt").GetDateTimeOffset();
                    ScoreMetrics.ReadySeconds.Record(Math.Max(0, (time.GetUtcNow() - queued).TotalSeconds));
                }
            }
        }
        finally
        {
            writes.Gate.Release();
        }
        return true;
    }
}
