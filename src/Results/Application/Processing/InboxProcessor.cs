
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
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        // Вторая часть: самые новые сообщения.
        // Они могут содержать зависимости, необходимые старым событиям.
        var newestMessages = await eligibleMessages
            .OrderByDescending(x => x.ReceivedAtUtc)
            .ThenBy(x => x.NextAttemptAtUtc)
            .ThenBy(x => x.Id)
            .Take(BatchSize)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        // Чередуем старые и новые сообщения, не добавляя дубликаты.
        var messages = new List<string>(BatchSize);
        var selectedIds = new HashSet<string>();

        for (var i = 0;
             i < BatchSize
             && messages.Count < BatchSize;
             i++)
        {
            if (i < oldestMessages.Count
                && selectedIds.Add(oldestMessages[i]))
            {
                messages.Add(oldestMessages[i]);
            }

            if (i < newestMessages.Count
                && messages.Count < BatchSize
                && selectedIds.Add(newestMessages[i]))
            {
                messages.Add(newestMessages[i]);
            }
        }

        var processedCount = 0;

        foreach (var id in messages)
        {
            var message = await db.InboxMessages.SingleOrDefaultAsync(
                row => row.Id == id && row.Status == InboxStatuses.Pending, cancellationToken);

            if (message is null)
            {
                continue;
            }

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

                    if (result.DependencyCreated)
                    {
                        await WakeDependentsAsync(message, cancellationToken);
                    }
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

                // Discard tracked writes from a failed finalization before rescheduling.
                var attempts = message.Attempts;
                var nextAttempt = CalculateNextAttempt(attempts);
                db.ChangeTracker.Clear();
                await db.InboxMessages
                    .Where(row => row.Id == id && row.Status == InboxStatuses.Pending)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.Attempts, attempts)
                        .SetProperty(row => row.NextAttemptAtUtc, nextAttempt)
                        .SetProperty(row => row.LastError, exception.Message), cancellationToken);
            }
        }

        return processedCount;
    }

    private Task<int> WakeDependentsAsync(InboxMessageEntity dependency, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var waiting = db.InboxMessages.Where(row => row.TournamentId == dependency.TournamentId
            && row.Status == InboxStatuses.Pending && row.NextAttemptAtUtc > now);

        waiting = dependency.Type == "TournamentStartedForResults"
            ? waiting.Where(row => row.Type == "GameStartedForResults")
            : waiting.Where(row => row.GameId == dependency.GameId
                && (row.Type == "ScoresReady" || row.Type == "SolutionsClosed" || row.Type == "AppealsClosed"));

        return waiting.ExecuteUpdateAsync(
            setters => setters.SetProperty(row => row.NextAttemptAtUtc, now), cancellationToken);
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
