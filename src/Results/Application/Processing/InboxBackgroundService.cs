using MathTournament.ResultsService.Application.Processing;

namespace MathTournament.ResultsService.Infrastructure.Processing;

public sealed class InboxBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<InboxBackgroundService> logger)
    : BackgroundService
{
    private static readonly TimeSpan PollingInterval =
        TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        logger.LogInformation("Results Inbox processor started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();

                var processor = scope.ServiceProvider
                    .GetRequiredService<InboxProcessor>();

                var processed = await processor.ProcessBatchAsync(
                    stoppingToken);

                if (processed == 0)
                {
                    await Task.Delay(
                        PollingInterval,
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
                    "Unexpected error in Results Inbox processor.");

                await Task.Delay(
                    PollingInterval,
                    stoppingToken);
            }
        }

        logger.LogInformation("Results Inbox processor stopped.");
    }
}