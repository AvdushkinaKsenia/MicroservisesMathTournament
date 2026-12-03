using Microsoft.EntityFrameworkCore;
using MathTournament.ResultsService.Infrastructure.Persistence;

namespace MathTournament.ResultsService.Application.Processing;

public sealed class InboxProcessor(
    ResultsDbContext db,
    EventProcessor eventProcessor,
    TimeProvider timeProvider,
    ILogger<InboxProcessor> logger)
{
    private const int BatchSize = 50;
    private const int MaxAttempts = 10;

    public async Task<int> ProcessBatchAsync(
        CancellationToken cancellationToken)
    {
        var messages = await db.InboxMessages
            .Where(x => x.Status == InboxStatuses.Pending)
            .OrderBy(x => x.ReceivedAtUtc)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        var processedCount = 0;

        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            message.Attempts++;

            try
            {
                var result = await eventProcessor.ProcessAsync(
                    message,
                    cancellationToken);

                if (result.Processed)
                {
                    message.Status = InboxStatuses.Processed;
                    message.ProcessedAtUtc =
                        timeProvider.GetUtcNow().UtcDateTime;
                    message.LastError = null;
                    processedCount++;
                }
                else if (result.Quarantined)
                {
                    message.Status = InboxStatuses.Quarantined;
                    message.LastError = result.Reason;
                }
                else
                {
                    message.LastError = result.Reason;

                    if (message.Attempts >= MaxAttempts)
                    {
                        logger.LogWarning(
                            "Event {EventId} remains pending after {Attempts} attempts: {Reason}",
                            message.Id,
                            message.Attempts,
                            result.Reason);
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Failed to process Inbox event {EventId}",
                    message.Id);

                message.LastError = exception.Message;

                await db.SaveChangesAsync(cancellationToken);
            }
        }

        return processedCount;
    }
}