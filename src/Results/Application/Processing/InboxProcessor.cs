using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Application.Processing;

public sealed class InboxProcessor(
    ResultsDbContext db,
    EventProcessor eventProcessor,
    TimeProvider timeProvider,
    ILogger<InboxProcessor> logger)
{
    private const int BatchSize = 50;
    private const int MaxAttempts = 10;

    // За один запуск не сканируем бесконечную очередь.
    private const int MaxScannedPerCall = 10000;

    public async Task<int> ProcessBatchAsync(
        CancellationToken cancellationToken)
    {
        var processedCount = 0;
        var scannedCount = 0;

        bool madeProgress;

        do
        {
            madeProgress = false;

            // Курсор нужен, чтобы переходить к следующей странице,
            // даже если предыдущие сообщения остались Pending.
            DateTime? cursorReceivedAt = null;
            string? cursorId = null;

            while (scannedCount < MaxScannedPerCall)
            {
                var query = db.InboxMessages
                    .Where(x => x.Status == InboxStatuses.Pending);

                // Продолжаем выборку после последнего сообщения
                // предыдущей страницы.
                if (cursorReceivedAt.HasValue)
                {
                    var lastReceivedAt = cursorReceivedAt.Value;
                    var lastId = cursorId!;

                    query = query.Where(x =>
                        x.ReceivedAtUtc > lastReceivedAt
                        || (x.ReceivedAtUtc == lastReceivedAt
                            && string.Compare(x.Id, lastId) > 0));
                }

                var messages = await query
                    .OrderBy(x => x.ReceivedAtUtc)
                    .ThenBy(x => x.Id)
                    .Take(BatchSize)
                    .ToListAsync(cancellationToken);

                if (messages.Count == 0)
                {
                    break;
                }

                // Запоминаем последнюю запись страницы.
                cursorReceivedAt = messages[^1].ReceivedAtUtc;
                cursorId = messages[^1].Id;

                scannedCount += messages.Count;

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
                            madeProgress = true;
                        }
                        else if (result.Quarantined)
                        {
                            message.Status = InboxStatuses.Quarantined;
                            message.LastError = result.Reason;

                            madeProgress = true;
                        }
                        else
                        {
                            // Pending означает, что событие пока нельзя
                            // обработать из-за отсутствующей зависимости.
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
            }

            // Если во время прохода обработались события или часть
            // сообщений была отправлена в Quarantine, повторяем проход.
            // Это позволяет обработать события, которые раньше ждали
            // зависимости из более поздней части очереди.
        }
        while (madeProgress && scannedCount < MaxScannedPerCall);

        return processedCount;
    }
}