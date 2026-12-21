using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace MathTournament.ResultsService.Infrastructure.Telemetry;

// Минимальный экспорт .NET Metrics в текстовый формат Prometheus
// без дополнительных пакетов. Читает только указанный Meter.
internal sealed class PrometheusExporter(string meterName)
{
    private static readonly double[] Bounds =
        [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60];

    private readonly MeterListener listener = new();
    private readonly ConcurrentDictionary<(string Name, string Labels), long> counters = new();
    private readonly ConcurrentDictionary<(string Name, string Labels), long> gauges = new();
    private readonly ConcurrentDictionary<(string Name, string Labels), HistogramState> histograms = new();
    private readonly object renderLock = new();
    private int started;

    public void Start()
    {
        if (Interlocked.Exchange(ref started, 1) == 1)
        {
            return;
        }

        listener.InstrumentPublished = (instrument, subscribed) =>
        {
            if (instrument.Meter.Name == meterName)
            {
                subscribed.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>(OnLong);
        listener.SetMeasurementEventCallback<double>(OnDouble);
        listener.Start();
    }

    public string Render()
    {
        lock (renderLock)
        {
            gauges.Clear();
            listener.RecordObservableInstruments();

            var builder = new StringBuilder();

            foreach (var group in counters
                .OrderBy(x => x.Key.Name, StringComparer.Ordinal)
                .ThenBy(x => x.Key.Labels, StringComparer.Ordinal)
                .GroupBy(x => x.Key.Name))
            {
                builder.Append("# TYPE ").Append(group.Key).Append(" counter\n");

                foreach (var item in group)
                {
                    AppendSample(builder, item.Key.Name, item.Key.Labels, item.Value);
                }
            }

            foreach (var group in gauges
                .OrderBy(x => x.Key.Name, StringComparer.Ordinal)
                .ThenBy(x => x.Key.Labels, StringComparer.Ordinal)
                .GroupBy(x => x.Key.Name))
            {
                builder.Append("# TYPE ").Append(group.Key).Append(" gauge\n");

                foreach (var item in group)
                {
                    AppendSample(builder, item.Key.Name, item.Key.Labels, item.Value);
                }
            }

            foreach (var group in histograms
                .OrderBy(x => x.Key.Name, StringComparer.Ordinal)
                .ThenBy(x => x.Key.Labels, StringComparer.Ordinal)
                .GroupBy(x => x.Key.Name))
            {
                builder.Append("# TYPE ").Append(group.Key).Append(" histogram\n");

                foreach (var item in group)
                {
                    item.Value.Append(builder, item.Key.Name, item.Key.Labels);
                }
            }

            return builder.ToString();
        }
    }

    private void OnLong(
        Instrument instrument,
        long value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        var key = (instrument.Name, FormatLabels(tags));

        if (instrument.IsObservable)
        {
            gauges[key] = value;
        }
        else
        {
            counters.AddOrUpdate(key, value, (_, current) => current + value);
        }
    }

    private void OnDouble(
        Instrument instrument,
        double value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        var key = (instrument.Name, FormatLabels(tags));
        histograms.GetOrAdd(key, _ => new HistogramState()).Observe(value);
    }

    private static void AppendSample(
        StringBuilder builder,
        string name,
        string labels,
        long value)
    {
        builder.Append(name);

        if (labels.Length > 0)
        {
            builder.Append('{').Append(labels).Append('}');
        }

        builder.Append(' ')
            .Append(value.ToString(CultureInfo.InvariantCulture))
            .Append('\n');
    }

    private static string FormatLabels(
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length == 0)
        {
            return string.Empty;
        }

        return string.Join(
            ",",
            tags.ToArray()
                .OrderBy(tag => tag.Key, StringComparer.Ordinal)
                .Select(tag =>
                    $"{tag.Key}=\"{Escape(Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty)}\""));
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private sealed class HistogramState
    {
        private readonly object sync = new();
        private readonly long[] buckets = new long[Bounds.Length + 1];
        private double sum;
        private long count;

        public void Observe(double value)
        {
            var index = Array.FindIndex(Bounds, bound => value <= bound);

            if (index < 0)
            {
                index = Bounds.Length;
            }

            lock (sync)
            {
                buckets[index]++;
                sum += value;
                count++;
            }
        }

        public void Append(StringBuilder builder, string name, string labels)
        {
            long[] snapshot;
            double currentSum;
            long currentCount;

            lock (sync)
            {
                snapshot = (long[])buckets.Clone();
                currentSum = sum;
                currentCount = count;
            }

            long cumulative = 0;
            var prefix = labels.Length > 0 ? labels + "," : string.Empty;

            for (var i = 0; i < Bounds.Length; i++)
            {
                cumulative += snapshot[i];

                builder.Append(name).Append("_bucket{").Append(prefix)
                    .Append("le=\"")
                    .Append(Bounds[i].ToString(CultureInfo.InvariantCulture))
                    .Append("\"} ")
                    .Append(cumulative.ToString(CultureInfo.InvariantCulture))
                    .Append('\n');
            }

            builder.Append(name).Append("_bucket{").Append(prefix)
                .Append("le=\"+Inf\"} ")
                .Append(currentCount.ToString(CultureInfo.InvariantCulture))
                .Append('\n');

            var suffix = labels.Length > 0 ? "{" + labels + "}" : string.Empty;

            builder.Append(name).Append("_sum").Append(suffix).Append(' ')
                .Append(currentSum.ToString("R", CultureInfo.InvariantCulture))
                .Append('\n');

            builder.Append(name).Append("_count").Append(suffix).Append(' ')
                .Append(currentCount.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }
    }
}