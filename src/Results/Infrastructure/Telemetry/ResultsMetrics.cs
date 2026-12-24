using System.Diagnostics;
using System.Diagnostics.Metrics;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Infrastructure.Telemetry;

// Метки содержат только ограниченные значения: шаблон маршрута, код ответа,
// тип события, статус и имя настроенного адресата. ID турниров, игр, команд
// и событий, токены и персональные данные в метки не попадают.
public static class ResultsMetrics
{
    public const string MeterName = "MathTournament.Results";

    private static readonly Meter Meter = new(MeterName, "1.0");

    private static readonly string[] InboxStatusesToReport =
    [
        InboxStatuses.Pending,
        InboxStatuses.Processed,
        InboxStatuses.Quarantined,
        InboxStatuses.Resolved
    ];

    private static IServiceScopeFactory? scopeFactory;

    public static readonly Counter<long> HttpRequests =
        Meter.CreateCounter<long>("results_http_requests_total");

    public static readonly Histogram<double> HttpDuration =
        Meter.CreateHistogram<double>(
            "results_http_request_duration_seconds", unit: "s");

    // Каждая попытка финализации после очередного события: большинство
    // попыток завершаются сразу, пока не выполнены все условия.
    public static readonly Histogram<double> FinalizationAttemptDuration =
        Meter.CreateHistogram<double>(
            "results_finalization_attempt_duration_seconds", unit: "s");

    private static readonly ObservableGauge<long> InboxMessages =
        Meter.CreateObservableGauge<long>(
            "results_inbox_messages", ObserveInbox);

    private static readonly ObservableGauge<long> InboxOldestPending =
        Meter.CreateObservableGauge<long>(
            "results_inbox_oldest_pending_age_seconds", ObserveInboxAge);

    private static readonly ObservableGauge<long> OutboxDeliveries =
        Meter.CreateObservableGauge<long>(
            "results_outbox_deliveries", ObserveOutbox);

    private static readonly ObservableGauge<long> OutboxAttempts =
        Meter.CreateObservableGauge<long>(
            "results_outbox_delivery_attempts", ObserveOutboxAttempts);

    private static readonly ObservableGauge<long> OutboxOldestPending =
        Meter.CreateObservableGauge<long>(
            "results_outbox_oldest_pending_age_seconds", ObserveOutboxAge);

    private static readonly ObservableGauge<long> GamesFinalized =
        Meter.CreateObservableGauge<long>(
            "results_games_finalized", ObserveGamesFinalized);

    private static readonly ObservableGauge<long> TournamentsByStatus =
        Meter.CreateObservableGauge<long>(
            "results_tournaments", ObserveTournaments);

    private static readonly PrometheusExporter Exporter = new(MeterName);

    // Подключает контекст приложения; повторный вызов заменяет фабрику.
    public static void Bind(IServiceScopeFactory factory)
    {
        scopeFactory = factory;
        Exporter.Start();
    }

    public static string Render() => Exporter.Render();

    public static void RecordHttp(
        HttpContext context,
        long startedTimestamp,
        bool failed)
    {
        var route =
            (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
            ?? "unmatched";

        // Повторное выполнение конвейера для /error не считается запросом.
        if (route == "/error")
        {
            return;
        }

        var status = failed ? 500 : context.Response.StatusCode;
        var elapsed = Stopwatch.GetElapsedTime(startedTimestamp).TotalSeconds;

        var method = context.Request.Method;
        var code = status.ToString(
            System.Globalization.CultureInfo.InvariantCulture);

        HttpRequests.Add(
            1,
            new KeyValuePair<string, object?>("route", route),
            new KeyValuePair<string, object?>("method", method),
            new KeyValuePair<string, object?>("status", code));

        HttpDuration.Record(
            elapsed,
            new KeyValuePair<string, object?>("route", route),
            new KeyValuePair<string, object?>("method", method));
    }

    public static void RecordFinalizationAttempt(
        long startedTimestamp,
        string outcome)
    {
        FinalizationAttemptDuration.Record(
            Stopwatch.GetElapsedTime(startedTimestamp).TotalSeconds,
            new KeyValuePair<string, object?>("outcome", outcome));
    }

    private static IEnumerable<Measurement<long>> WithDb(
        Func<ResultsDbContext, IEnumerable<Measurement<long>>> query)
    {
        var factory = scopeFactory;

        if (factory is null)
        {
            return [];
        }

        try
        {
            using var scope = factory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ResultsDbContext>();
            return query(db).ToList();
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
            or Microsoft.Data.Sqlite.SqliteException
            or DbUpdateException)
        {
            // Недоступная база не должна ломать выдачу остальных метрик.
            return [];
        }
    }

    private static KeyValuePair<string, object?> Tag(string name, string value) =>
        new(name, value);

    private static IEnumerable<Measurement<long>> ObserveInbox() =>
        WithDb(db =>
        {
            var counts = db.InboxMessages.AsNoTracking()
                .GroupBy(x => x.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToList()
                .ToDictionary(x => x.Status, x => (long)x.Count);

            return InboxStatusesToReport.Select(status =>
                new Measurement<long>(
                    counts.GetValueOrDefault(status),
                    Tag("status", status)));
        });

    private static IEnumerable<Measurement<long>> ObserveInboxAge() =>
        WithDb(db =>
        {
            var oldest = db.InboxMessages.AsNoTracking()
                .Where(x => x.Status == InboxStatuses.Pending)
                .OrderBy(x => x.ReceivedAtUtc)
                .Select(x => (DateTime?)x.ReceivedAtUtc)
                .FirstOrDefault();

            return [new Measurement<long>(AgeSeconds(oldest))];
        });

    private static IEnumerable<Measurement<long>> ObserveOutbox() =>
        WithDb(db => db.OutboxDeliveries.AsNoTracking()
            .GroupBy(x => new { x.Destination, x.Status })
            .Select(g => new
            {
                g.Key.Destination,
                g.Key.Status,
                Count = g.Count()
            })
            .ToList()
            .Select(x => new Measurement<long>(
                x.Count,
                Tag("destination", DestinationLabel(x.Destination)),
                Tag("status", x.Status))));

    // Сумма попыток по адресату. После операторского повтора счётчик
    // доставки обнуляется, поэтому значение трактуется как gauge.
    private static IEnumerable<Measurement<long>> ObserveOutboxAttempts() =>
        WithDb(db => db.OutboxDeliveries.AsNoTracking()
            .GroupBy(x => x.Destination)
            .Select(g => new
            {
                Destination = g.Key,
                Attempts = g.Sum(x => x.Attempts)
            })
            .ToList()
            .Select(x => new Measurement<long>(
                x.Attempts,
                Tag("destination", DestinationLabel(x.Destination)))));

    private static IEnumerable<Measurement<long>> ObserveOutboxAge() =>
        WithDb(db =>
        {
            var oldest = db.OutboxDeliveries.AsNoTracking()
                .Where(x => x.Status == OutboxStatuses.Pending)
                .OrderBy(x => x.Message.CreatedAtUtc)
                .Select(x => (DateTime?)x.Message.CreatedAtUtc)
                .FirstOrDefault();

            return [new Measurement<long>(AgeSeconds(oldest))];
        });

    private static IEnumerable<Measurement<long>> ObserveGamesFinalized() =>
        WithDb(db =>
            [new Measurement<long>(
                db.Games.AsNoTracking().Count(x => x.Finalized))]);

    private static IEnumerable<Measurement<long>> ObserveTournaments() =>
        WithDb(db => db.Tournaments.AsNoTracking()
            .GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToList()
            .Select(x => new Measurement<long>(
                x.Count, Tag("status", x.Status))));

    private static string DestinationLabel(string destination) =>
        destination.Length == 0 ? "unrouted" : destination;

    private static long AgeSeconds(DateTime? oldestUtc)
    {
        if (oldestUtc is null)
        {
            return 0;
        }

        var age = DateTime.UtcNow - DateTime.SpecifyKind(
            oldestUtc.Value, DateTimeKind.Utc);

        return age < TimeSpan.Zero ? 0 : (long)age.TotalSeconds;
    }
}