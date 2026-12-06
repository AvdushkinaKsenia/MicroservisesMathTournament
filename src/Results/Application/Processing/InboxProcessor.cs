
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

    private static readonly TimeSpan InitialRetryDelay =
        TimeSpan.FromSeconds(2);

    private static readonly TimeSpan MaximumRetryDelay =
        TimeSpan.FromMinutes(1);

    public async Task<int> ProcessBatchAsync(
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var eligibleMessages = db.InboxMessages
            .Where(x =>
                x.Status == InboxStatuses.Pending
                && x.NextAttemptAtUtc <= now);

        // Первая часть: самые старые ожидающие сообщения.
        var oldestMessages = await eligibleMessages
            .OrderBy(x => x.NextAttemptAtUtc)
            .ThenBy(x => x.ReceivedAtUtc)
            .ThenBy(x => x.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        // Вторая часть: самые новые сообщения.
        // Они могут содержать зависимости, необходимые старым событиям.
        var newestMessages = await eligibleMessages
            .OrderByDescending(x => x.ReceivedAtUtc)
            .ThenBy(x => x.NextAttemptAtUtc)
            .ThenBy(x => x.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        // Чередуем старые и новые сообщения, не добавляя дубликаты.
        var messages = new List<InboxMessageEntity>(BatchSize);
        var selectedIds = new HashSet<string>();

        for (var i = 0;
             i < BatchSize
             && messages.Count < BatchSize;
             i++)
        {
            if (i < oldestMessages.Count
                && selectedIds.Add(oldestMessages[i].Id))
            {
                messages.Add(oldestMessages[i]);
            }

            if (i < newestMessages.Count
                && messages.Count < BatchSize
                && selectedIds.Add(newestMessages[i].Id))
            {
                messages.Add(newestMessages[i]);
            }
        }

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
                    message.NextAttemptAtUtc = DateTime.MaxValue;
                    message.LastError = null;

                    processedCount++;

                    // Успешная обработка зависимости может разблокировать
                    // другие сообщения этого же турнира.
                    await WakeTournamentMessagesAsync(
                        message.TournamentId,
                        message.Id,
                        cancellationToken);
                }
                else if (result.Quarantined)
                {
                    message.Status = InboxStatuses.Quarantined;
                    message.LastError = result.Reason;
                    message.NextAttemptAtUtc = DateTime.MaxValue;
                }
                else
                {
                    // Ожидаемая зависимость пока отсутствует.
                    // Не отправляем событие в Quarantine из-за числа попыток.
                    message.LastError = result.Reason;
                    message.NextAttemptAtUtc =
                        CalculateNextAttempt(message.Attempts);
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
                message.NextAttemptAtUtc =
                    CalculateNextAttempt(message.Attempts);

                await db.SaveChangesAsync(cancellationToken);
            }
        }

        return processedCount;
    }

    private async Task WakeTournamentMessagesAsync(
        string tournamentId,
        string processedMessageId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        await db.InboxMessages
            .Where(x =>
                x.TournamentId == tournamentId
                && x.Status == InboxStatuses.Pending
                && x.Id != processedMessageId
                && x.NextAttemptAtUtc > now)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    x => x.NextAttemptAtUtc,
                    now),
                cancellationToken);
    }

    private DateTime CalculateNextAttempt(int attempts)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 10);

        var delayMilliseconds =
            InitialRetryDelay.TotalMilliseconds
            * Math.Pow(2, exponent);

        var delay = TimeSpan.FromMilliseconds(
            Math.Min(
                delayMilliseconds,
                MaximumRetryDelay.TotalMilliseconds));

        return timeProvider.GetUtcNow().UtcDateTime.Add(delay);
    }
}
