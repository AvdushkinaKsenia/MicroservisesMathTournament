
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
            .AsNoTracking()
            .Where(x =>
                x.Status == InboxStatuses.Pending
                && x.NextAttemptAtUtc <= now);

        var oldestMessages = await eligibleMessages
            .OrderBy(x => x.NextAttemptAtUtc)
            .ThenBy(x => x.ReceivedAtUtc)
            .ThenBy(x => x.Id)
            .Take(BatchSize)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var newestMessages = await eligibleMessages
            .OrderByDescending(x => x.ReceivedAtUtc)
            .ThenBy(x => x.NextAttemptAtUtc)
            .ThenBy(x => x.Id)
            .Take(BatchSize)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var messages = new List<string>(BatchSize);
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0;
             i < BatchSize && messages.Count < BatchSize;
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
            cancellationToken.ThrowIfCancellationRequested();

            var shouldCountAsProcessed = await ProcessOneAsync(
                id,
                cancellationToken);

            if (shouldCountAsProcessed)
            {
                processedCount++;
            }
        }

        return processedCount;
    }

    private async Task<bool> ProcessOneAsync(
        string id,
        CancellationToken cancellationToken)
    {
        var attempts = 0;

        try
        {
            await using var transaction =
                await db.Database.BeginTransactionAsync(cancellationToken);

            var message = await db.InboxMessages
                .SingleOrDefaultAsync(
                    row => row.Id == id
                        && row.Status == InboxStatuses.Pending,
                    cancellationToken);

            if (message is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            message.Attempts++;
            attempts = message.Attempts;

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

                if (result.DependencyCreated)
                {
                    await WakeDependentsAsync(
                        message,
                        cancellationToken);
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
                message.LastError = result.Reason;
                message.NextAttemptAtUtc =
                    CalculateNextAttempt(message.Attempts);
            }

            // ВАЖНО:
            // EventProcessor и GameFinalizer могут вызывать SaveChangesAsync,
            // но все эти записи остаются внутри текущей SQLite-транзакции.
            // Здесь сохраняется также конечный статус Inbox-сообщения.
            await db.SaveChangesAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            return result.Processed;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Отмена не должна превращаться в обычную ошибку обработки.
            // Dispose транзакции откатит незакоммиченные изменения.
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Failed to process Inbox event {EventId}. " +
                "Business changes and Outbox changes were rolled back.",
                id);

            // Очищаем отслеживаемые сущности после отката.
            // Иначе в ChangeTracker могут остаться сущности,
            // которые уже были записаны в откатившуюся транзакцию.
            db.ChangeTracker.Clear();

            var nextAttempt = CalculateNextAttempt(
                Math.Max(attempts, 1));

            // Планирование повтора выполняется отдельной короткой операцией.
            // Она не должна включать частично выполненные бизнес-изменения.
            await db.InboxMessages
                .Where(row =>
                    row.Id == id
                    && row.Status == InboxStatuses.Pending)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(
                            row => row.Attempts,
                            Math.Max(attempts, 1))
                        .SetProperty(
                            row => row.NextAttemptAtUtc,
                            nextAttempt)
                        .SetProperty(
                            row => row.LastError,
                            exception.Message),
                    cancellationToken);

            return false;
        }
    }

    private Task<int> WakeDependentsAsync(
        InboxMessageEntity dependency,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var waiting = db.InboxMessages.Where(row =>
            row.TournamentId == dependency.TournamentId
            && row.Status == InboxStatuses.Pending
            && row.NextAttemptAtUtc > now);

        waiting = dependency.Type == "TournamentStartedForResults"
            ? waiting.Where(row =>
                row.Type == "GameStartedForResults")
            : waiting.Where(row =>
                row.GameId == dependency.GameId
                && (row.Type == "ScoresReady"
                    || row.Type == "SolutionsClosed"
                    || row.Type == "AppealsClosed"));

        return waiting.ExecuteUpdateAsync(
            setters => setters.SetProperty(
                row => row.NextAttemptAtUtc,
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
