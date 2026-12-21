using System.Diagnostics.Metrics;
using Prometheus;

namespace MathTournament.Simulation;

internal sealed class SimulatorMetrics
{
    internal static readonly Meter Meter = new("Simulator");
    internal static readonly Counter<long> Generated = Meter.CreateCounter<long>("simulator.generated");
    internal static readonly Histogram<double> GenerationSeconds = Meter.CreateHistogram<double>("simulator.generation.seconds", "s");
    internal static readonly Counter<long> Delivered = Meter.CreateCounter<long>("simulator.delivery");
    internal static readonly Counter<long> Inbox = Meter.CreateCounter<long>("simulator.inbox");

    internal CollectorRegistry Registry { get; } = Metrics.NewCustomRegistry();

    internal IDisposable Listen() => MeterAdapter.StartListening(new MeterAdapterOptions
    {
        Registry = Registry,
        MetricFactory = null,
        InstrumentFilterPredicate = instrument => instrument.Meter.Name is "Simulator" or "System.Runtime" ||
            instrument.Name == "http.server.request.duration"
    });
}
