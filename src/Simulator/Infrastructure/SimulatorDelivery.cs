using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace MathTournament.Simulation;

internal sealed class SimulatorDelivery(SimulatorDb db, SimulatorSettings settings, IHttpClientFactory clients,
    TimeProvider time, ILogger<SimulatorDelivery> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RunAsync("tournament", settings.TournamentEvents, stoppingToken),
        RunAsync("scores", settings.ScoresEvents, stoppingToken));

    private async Task RunAsync(string destination, Uri endpoint, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await DeliverAsync(destination, endpoint, ct))
                    continue;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                log.LogError(exception, "Simulator Outbox could not deliver to {Destination}", destination);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), time, ct);
        }
    }

    private async Task<bool> DeliverAsync(string destination, Uri endpoint, CancellationToken ct)
    {
        Pending? row;
        using (var read = db.Open())
        {
            row = Next(read, destination, time.GetUtcNow().ToUnixTimeMilliseconds());
        }
        if (row is null)
            return false;

        var status = "pending";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", row.Producer switch
            {
                "team" => settings.TeamToken,
                "checking" => settings.CheckingToken,
                "simulator" => settings.FormsToken,
                _ => throw new InvalidOperationException("Unknown Outbox producer.")
            });
            request.Content = new StringContent(row.Envelope, Encoding.UTF8, "application/json");
            using var response = await clients.CreateClient("delivery")
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
                status = "sent";
            else if ((int)response.StatusCode is >= 400 and < 500 &&
                response.StatusCode is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests)
                status = "dead";
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        var due = time.GetUtcNow().AddSeconds(Math.Min(60, Math.Pow(2, Math.Min(row.Attempts, 6)))).ToUnixTimeMilliseconds();
        using var save = db.Open(write: true);
        if (row.Batch is not null)
        {
            save.Exec("""
                UPDATE demo_delivery_items SET status=$status, attempts=attempts+1, due=$due
                WHERE batch=$batch AND position=$position AND status='pending'
                """, ("batch", row.Batch), ("position", row.Position), ("status", status), ("due", due));
        }
        if (row.Batch is null || status == "sent")
            save.Exec("UPDATE outbox SET status=$status, attempts=attempts+1, due=$due WHERE id=$id AND status='pending'",
                ("id", row.Id), ("status", status), ("due", due));
        save.Commit();
        return true;
    }

    private Pending? Next(SimSession session, string destination, long now)
    {
        if (destination == "scores")
        {
            if (settings.DeliveryToken is not null)
            {
                var scheduled = session.One("""
                    SELECT o.id,o.producer,o.envelope,i.attempts,i.batch,i.position,i.due
                    FROM demo_delivery_items i JOIN demo_delivery_batches b ON i.batch=b.id
                    JOIN outbox o ON i.event_id=o.id
                    WHERE i.status='pending' AND o.destination='scores'
                    ORDER BY b.rowid,i.position LIMIT 1
                    """, r => new Pending(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3),
                        r.GetString(4), r.GetInt32(5), r.GetInt64(6)));
                if (scheduled is not null && scheduled.Due <= now)
                    return scheduled;
            }
            if (settings.ManualScoresDelivery)
                return null;
        }

        return session.One("""
            SELECT id,producer,envelope,attempts FROM outbox
            WHERE destination=$dest AND status='pending' AND due<=$now ORDER BY due,rowid LIMIT 1
            """, r => new Pending(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)),
            ("dest", destination), ("now", now));
    }

    private sealed record Pending(string Id, string Producer, string Envelope, int Attempts,
        string? Batch = null, int Position = 0, long Due = 0);
}
