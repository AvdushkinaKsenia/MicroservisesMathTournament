using System.Data.Common;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Prometheus;

namespace Scores.Host;

internal sealed class ScoreMetrics
{
    internal static readonly Meter Meter = new("Scores");
    internal static readonly Counter<long> Verdicts = Meter.CreateCounter<long>("scores.verdicts");
    internal static readonly Counter<long> Duplicates = Meter.CreateCounter<long>("scores.duplicates");
    internal static readonly Counter<long> Conflicts = Meter.CreateCounter<long>("scores.conflicts");
    internal static readonly Counter<long> OutboxSend = Meter.CreateCounter<long>("scores.outbox.send");
    internal static readonly Histogram<double> ReadySeconds = Meter.CreateHistogram<double>("scores.ready.seconds", "s");
    internal static readonly Histogram<double> ReservationSeconds = Meter.CreateHistogram<double>("scores.reservation.seconds", "s");
    internal static readonly Histogram<long> ReadyBytes = Meter.CreateHistogram<long>("scores.ready.bytes", "By");
    internal static readonly Histogram<double> SnapshotSeconds = Meter.CreateHistogram<double>("scores.snapshot.seconds", "s");
    internal static readonly Histogram<long> SnapshotBytes = Meter.CreateHistogram<long>("scores.snapshot.bytes", "By");
    internal static readonly Counter<long> Cache = Meter.CreateCounter<long>("scores.cache");
    internal static readonly UpDownCounter<long> SseActive = Meter.CreateUpDownCounter<long>("scores.sse.active");
    internal static readonly Counter<long> SseRejected = Meter.CreateCounter<long>("scores.sse.quota_rejected");
    private static readonly Counter<long> SqlCommands = Meter.CreateCounter<long>("scores.sql.commands");

    internal CollectorRegistry Registry { get; } = Metrics.NewCustomRegistry();
    internal DbCommandInterceptor Sql { get; } = new CountSqlCommands();

    internal IDisposable Listen() => MeterAdapter.StartListening(new MeterAdapterOptions
    {
        Registry = Registry,
        MetricFactory = null,
        InstrumentFilterPredicate = instrument => instrument.Meter.Name is "Scores" or "System.Runtime" ||
            instrument.Name == "http.server.request.duration",
        ResolveHistogramBuckets = instrument => instrument.Unit == "By"
            ? [1024, 16384, 65536, 262144, 524288, 1048576, 2097152, 4194304]
            : MeterAdapterOptions.DefaultHistogramBuckets
    });

    private sealed class CountSqlCommands : DbCommandInterceptor
    {
        public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
        {
            SqlCommands.Add(1);
            return result;
        }
    }
}
