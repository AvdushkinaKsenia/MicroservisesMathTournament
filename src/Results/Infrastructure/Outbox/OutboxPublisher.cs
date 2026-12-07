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
    public async Task<int> PublishBatchAsync(
        CancellationToken cancellationToken)
    {
        var settings = options.Value;

        var messages = await db.OutboxMessages
            .Where(x =>
                x.Status == OutboxStatuses.Pending
                && x.NextAttemptAtUtc <= timeProvider.GetUtcNow().UtcDateTime)
            .OrderBy(x => x.CreatedAtUtc)
            .ThenBy(x => x.Id)
            .Take(Math.Clamp(settings.BatchSize, 1, 100))
            .ToListAsync(cancellationToken);

        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await PublishOneAsync(
                message,
                settings,
                cancellationToken);
        }

        return messages.Count;
    }

    private async Task PublishOneAsync(
        OutboxMessageEntity message,
        OutboxOptions settings,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        try
        {
            var destinations = settings.Destinations
                .Where(destination =>
                    destination.EventTypes.Length == 0
                    || destination.EventTypes.Contains(
                        message.Type,
                        StringComparer.Ordinal))
                .ToArray();

            if (destinations.Length == 0)
            {
                throw new InvalidOperationException(
                    $"No Outbox destination is configured for event type '{message.Type}'.");
            }

            // При сбое одного получателя повторно отправляем тот же envelope всем
            // подписанным получателям. Получатели должны дедуплицировать события
            // по неизменному ID.
            foreach (var destination in destinations)
            {
                if (!Uri.TryCreate(
                        destination.Url,
                        UriKind.Absolute,
                        out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp
                        && uri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new InvalidOperationException(
                        $"Invalid Outbox URL for destination '{destination.Name}'.");
                }

                if (!uri.IsLoopback
                    && uri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new InvalidOperationException(
                        $"Destination '{destination.Name}' must use HTTPS outside loopback.");
                }

                if (!uri.IsLoopback
                    && string.IsNullOrWhiteSpace(destination.BearerToken))
                {
                    throw new InvalidOperationException(
                        $"Destination '{destination.Name}' requires a Bearer token.");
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
                    message.PayloadJson,
                    Encoding.UTF8,
                    "application/json");

                using var client =
                    httpClientFactory.CreateClient("ResultsOutbox");

                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Destination '{destination.Name}' returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
                }
            }

            message.Status = OutboxStatuses.Published;
            message.PublishedAtUtc = now;
            message.LastError = null;

            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation(
                "Outbox event {EventId} ({EventType}) was delivered to {DestinationCount} destination(s).",
                message.Id,
                message.Type,
                destinations.Length);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            message.Attempts++;
            message.LastError = Truncate(exception.Message, 2000);

            if (message.Attempts >= Math.Max(1, settings.MaxAttempts))
            {
                message.Status = OutboxStatuses.DeadLetter;

                logger.LogError(
                    exception,
                    "Outbox event {EventId} moved to DeadLetter after {Attempts} attempts.",
                    message.Id,
                    message.Attempts);
            }
            else
            {
                var delay = CalculateRetryDelay(
                    message.Attempts,
                    settings.InitialRetryDelaySeconds,
                    settings.MaxRetryDelaySeconds);

                message.NextAttemptAtUtc = now.Add(delay);

                logger.LogWarning(
                    exception,
                    "Outbox event {EventId} delivery failed on attempt {Attempt}. Retry scheduled at {NextAttemptUtc}.",
                    message.Id,
                    message.Attempts,
                    message.NextAttemptAtUtc);
            }

            await db.SaveChangesAsync(cancellationToken);
        }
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