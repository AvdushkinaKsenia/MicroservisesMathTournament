using System.Net.Http.Headers;
using System.Text;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MathTournament.ResultsService.Infrastructure.Outbox;

public sealed class OutboxPublisher(
    ResultsDbContext db,
    IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider,
    IOptions<OutboxOptions> options,
    ILogger<OutboxPublisher> logger)
{
    public async Task RestoreRoutesAsync(
        CancellationToken cancellationToken)
    {
        // Восстанавливаем маршруты для старых событий,
        // у которых ещё нет индивидуальных записей доставки.
        while (true)
        {
            var legacy = await db.OutboxMessages
                .Where(message =>
                    message.Status != OutboxStatuses.Published
                    && !db.OutboxDeliveries.Any(
                        delivery => delivery.EventId == message.Id))
                .OrderBy(message => message.CreatedAtUtc)
                .Take(100)
                .ToListAsync(cancellationToken);

            if (legacy.Count == 0)
            {
                break;
            }

            foreach (var message in legacy)
            {
                db.AssignRoutes(message, options.Value);
            }

            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        var configuredDestinations = options.Value.Destinations
            .ToDictionary(
                destination => destination.Name,
                StringComparer.Ordinal);

        // Обновляем только старые записи без сохранённого URL.
        // Уже сохранённый адрес никогда не перезаписываем.
        while (true)
        {
            var rows = await db.OutboxDeliveries
                .Where(delivery =>
                    delivery.Status == OutboxStatuses.Pending
                    && (
                        delivery.DestinationUrl == null
                        || !configuredDestinations.Keys.Contains(
                            delivery.Destination)))
                .OrderBy(delivery => delivery.NextAttemptAtUtc)
                .Take(100)
                .ToListAsync(cancellationToken);

            if (rows.Count == 0)
            {
                break;
            }

            foreach (var delivery in rows)
            {
                if (!configuredDestinations.TryGetValue(
                        delivery.Destination,
                        out var destination))
                {
                    delivery.Status = OutboxStatuses.DeadLetter;
                    delivery.LastError =
                        $"Missing destination '{delivery.Destination}'.";
                    continue;
                }

                if (string.IsNullOrWhiteSpace(delivery.DestinationUrl))
                {
                    delivery.DestinationUrl = destination.Url;
                }
            }

            var eventIds = rows
                .Select(row => row.EventId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var messages = await db.OutboxMessages
                .Where(message => eventIds.Contains(message.Id))
                .ToDictionaryAsync(
                    message => message.Id,
                    StringComparer.Ordinal,
                    cancellationToken);

            var deliveriesByEvent = await db.OutboxDeliveries
                .Where(delivery => eventIds.Contains(delivery.EventId))
                .ToListAsync(cancellationToken);

            foreach (var group in deliveriesByEvent.GroupBy(
                        delivery => delivery.EventId,
                        StringComparer.Ordinal))
            {
                if (messages.TryGetValue(group.Key, out var message))
                {
                    OutboxDelivery.Summarize(message, group.ToList());
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
    }

    public async Task<int> PublishBatchAsync(CancellationToken cancellationToken, string? destination = null)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var due = db.OutboxDeliveries.AsNoTracking()
            .Where(d => d.Status == OutboxStatuses.Pending && d.NextAttemptAtUtc <= now);
        if (destination is not null)
            due = due.Where(d => d.Destination == destination);
        var names = await due.Select(d => d.Destination).Distinct().ToListAsync(cancellationToken);
        var lanes = new List<Queue<OutboxDelivery>>();
        foreach (var name in names)
        {
            var batch = await due.Where(d => d.Destination == name)
                .Include(d => d.Message)
                .OrderBy(d => d.NextAttemptAtUtc).ThenBy(d => d.EventId)
                .Take(Math.Clamp(options.Value.BatchSize, 1, 100)).ToListAsync(cancellationToken);
            if (batch.Count > 0) lanes.Add(new Queue<OutboxDelivery>(batch));
        }

        // HTTP выполняется независимо. Все обращения к DbContext последовательны.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var active = lanes.ToDictionary(lane => SendAsync(lane.Dequeue(), stop.Token));
        var processed = 0;
        try
        {
            while (active.Count > 0)
            {
                var completed = await Task.WhenAny(active.Keys);
                var lane = active[completed];
                active.Remove(completed);
                var result = await completed;
                await RecordAsync(result.Delivery, result.Error, cancellationToken);
                processed++;
                if (result.Error is null && lane.TryDequeue(out var next))
                    active.Add(SendAsync(next, stop.Token), lane);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await ((Task)Task.WhenAll(active.Keys)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        return processed;
    }

    private async Task<(OutboxDelivery Delivery, string? Error)> SendAsync(
        OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.AttemptTimeoutSeconds, 1, 120)));
        var destination = options.Value.Destinations
            .SingleOrDefault(d => d.Name == delivery.Destination)
            ?? throw new InvalidOperationException(
                $"Missing destination '{delivery.Destination}'.");

        if (string.IsNullOrWhiteSpace(delivery.DestinationUrl))
        {
            throw new InvalidOperationException(
                $"Delivery URL is missing for '{delivery.Destination}'.");
        }

        if (!Uri.TryCreate(
                delivery.DestinationUrl,
                UriKind.Absolute,
                out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp
                && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"Invalid Outbox URL for destination '{delivery.Destination}'.");
        }

        if (!uri.IsLoopback && uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                $"Destination '{delivery.Destination}' must use HTTPS outside loopback.");
        }

        if (!uri.IsLoopback
            && string.IsNullOrWhiteSpace(destination.BearerToken))
        {
            throw new InvalidOperationException(
                $"Destination '{delivery.Destination}' requires a Bearer token.");
        }

            using var request =
                new HttpRequestMessage(HttpMethod.Post, uri);

            request.Headers.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));

            if (!string.IsNullOrWhiteSpace(destination.BearerToken))
            {
                request.Headers.Authorization =
                    new AuthenticationHeaderValue(
                        "Bearer",
                        destination.BearerToken);
            }

            request.Content = new StringContent(
                delivery.Message.PayloadJson,
                Encoding.UTF8,
                "application/json");

            using var client =
                httpClientFactory.CreateClient("ResultsOutbox");

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Destination '{destination.Name}' returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
            }

            return (delivery, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (delivery, "Delivery timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or FormatException)
        {
            return (delivery, Truncate(exception.Message, 2000));
        }
    }

    private async Task RecordAsync(OutboxDelivery attempt, string? error, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var deliveries = await db.OutboxDeliveries.Include(d => d.Message)
            .Where(d => d.EventId == attempt.EventId).ToListAsync(cancellationToken);
        var delivery = deliveries.Single(d => d.Destination == attempt.Destination);
        if (delivery.Status != OutboxStatuses.Pending) return;

        delivery.Attempts++;
        delivery.LastError = error;
        if (error is null)
        {
            delivery.Status = OutboxStatuses.Published;
            delivery.PublishedAtUtc = now;
        }
        else if (delivery.Attempts >= Math.Max(1, options.Value.MaxAttempts))
        {
            delivery.Status = OutboxStatuses.DeadLetter;
            logger.LogError("Outbox {EventId} to {Destination} exhausted retries", delivery.EventId, delivery.Destination);
        }
        else
        {
            delivery.NextAttemptAtUtc = now.Add(CalculateRetryDelay(delivery.Attempts,
                options.Value.InitialRetryDelaySeconds, options.Value.MaxRetryDelaySeconds));
        }
        OutboxDelivery.Summarize(delivery.Message, deliveries);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    private static TimeSpan CalculateRetryDelay(
        int attempt,
        int initialSeconds,
        int maximumSeconds)
    {
        var initial = Math.Clamp(initialSeconds, 1, 300);
        var maximum = Math.Clamp(maximumSeconds, initial, 86400);
        var exponent = Math.Clamp(attempt - 1, 0, 20);

        var seconds = Math.Min(
            maximum,
            initial * Math.Pow(2, exponent));

        return TimeSpan.FromSeconds(seconds);
    }

    private static string Truncate(string value, int maximumLength) =>
        value.Length <= maximumLength
            ? value
            : value[..maximumLength];
}