using System.Text.Json;
using System.Threading.Channels;
using MathTournament.Contracts;

namespace Scores.Host;

internal sealed class ScoreFactIngress(ScoreInbox inbox) : BackgroundService
{
    private readonly Channel<Receipt> queue = Channel.CreateBounded<Receipt>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });

    internal async Task ReceiveAsync(EventEnvelope<JsonElement> message, CancellationToken ct)
    {
        var receipt = new Receipt(message, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        ct.ThrowIfCancellationRequested();
        if (!queue.Writer.TryWrite(receipt))
            throw new ScoreRequestException(429, "score_fact_ingress_capacity");
        await receipt.Response.Task.WaitAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (await queue.Reader.WaitToReadAsync(stoppingToken))
        {
            // Amortize SQLite work and snapshot preparation under concurrent producers.
            await Task.Delay(TimeSpan.FromMilliseconds(4), stoppingToken);
            var receipts = new List<Receipt>(128);
            while (receipts.Count < 128 && queue.Reader.TryRead(out var receipt))
                receipts.Add(receipt);

            foreach (var group in receipts.GroupBy(x => x.Message.TournamentId, StringComparer.Ordinal))
            {
                var batch = group.ToArray();
                try
                {
                    var rejected = await inbox.ReceiveBatchAsync(batch.Select(x => x.Message).ToArray(), stoppingToken);
                    for (var index = 0; index < batch.Length; index++)
                    {
                        if (rejected[index] is { } error)
                            batch[index].Response.TrySetException(error);
                        else
                            batch[index].Response.TrySetResult();
                    }
                }
                catch (Exception exception)
                {
                    foreach (var entry in batch)
                        entry.Response.TrySetException(exception);
                }
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }

    private sealed record Receipt(EventEnvelope<JsonElement> Message, TaskCompletionSource Response);
}
