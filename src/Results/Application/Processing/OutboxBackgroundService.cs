using MathTournament.ResultsService.Infrastructure.Outbox;
using Microsoft.Extensions.Options;

namespace MathTournament.ResultsService.Infrastructure.Processing;

public sealed class OutboxBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxOptions> options,
    ILogger<OutboxBackgroundService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        logger.LogInformation("Results Outbox dispatcher started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();

                var publisher = scope.ServiceProvider
                    .GetRequiredService<OutboxPublisher>();

                var processed = await publisher.PublishBatchAsync(stoppingToken);

                if (processed == 0)
                {
                    var seconds = Math.Clamp(
                        options.Value.PollingIntervalSeconds,
                        1,
                        60);

                    await Task.Delay(
                        TimeSpan.FromSeconds(seconds),
                        stoppingToken);
                }
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Unexpected error in Results Outbox dispatcher.");

                await Task.Delay(
                    TimeSpan.FromSeconds(2),
                    stoppingToken);
            }
        }

        logger.LogInformation("Results Outbox dispatcher stopped.");
    }
}