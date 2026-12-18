using MathTournament.ResultsService.Infrastructure.Outbox;
using Microsoft.Extensions.Options;

namespace MathTournament.ResultsService.Infrastructure.Processing;

public sealed class OutboxBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxOptions> options,
    ILogger<OutboxBackgroundService> logger)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // One sequential worker per configured recipient. A slow HTTP call cannot hold up another queue.
        return Task.WhenAll(options.Value.Destinations.Select(d => DispatchAsync(d.Name, stoppingToken)));
    }

    private async Task DispatchAsync(string destination, CancellationToken stoppingToken)
    {
        var idle = TimeSpan.FromSeconds(Math.Clamp(options.Value.PollingIntervalSeconds, 1, 60));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                int processed;
                await using (var scope = scopeFactory.CreateAsyncScope())
                {
                    var publisher = scope.ServiceProvider.GetRequiredService<OutboxPublisher>();
                    processed = await publisher.PublishBatchAsync(stoppingToken, destination);
                }
                if (processed == 0)
                    await Task.Delay(idle, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox dispatcher failed for {Destination}", destination);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }
}
