using Microsoft.Data.Sqlite;

namespace MathTournament.Simulation;

internal sealed record SimulatorSettings(bool Enabled, string ConnectionString, Uri TournamentEvents, Uri ScoresEvents,
    string TournamentToken, string FormsToken, string TeamToken, string CheckingToken, string ScoresContextToken,
    string? DeliveryToken, bool ManualScoresDelivery, string? MetricsToken, bool LoadEnabled,
    int LoadParallelism, int LoadEventsPerSecond)
{
    internal int TeamLimit => LoadEnabled ? 500 : 200;
    internal int TaskLimit => LoadEnabled ? 32 : 200;

    internal static SimulatorSettings Load(IConfiguration config)
    {
        var section = config.GetSection("Simulator");
        var enabled = section.GetValue("Enabled", false);
        var manualDelivery = section.GetValue("ManualScoresDelivery", false);
        var loadEnabled = section.GetValue("LoadEnabled", false);
        var parallelism = section.GetValue("LoadParallelism", 16);
        var eventsPerSecond = section.GetValue("LoadEventsPerSecond", 0);
        if (loadEnabled && (!enabled || !manualDelivery || parallelism is < 1 or > 64 ||
            eventsPerSecond is < 0 or > 10000))
            throw new InvalidOperationException("Simulator load requires Demo, manual delivery and bounded delivery options.");
        string Token(string key, bool required = false)
        {
            var value = section[key] ?? "";
            if ((enabled || required) && (value.Length is < 32 or > 256 ||
                !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')))
                throw new InvalidOperationException($"Configure a distinct secret at Simulator:{key}.");
            return value;
        }
        Uri Destination(string key)
        {
            if (Uri.TryCreate(section[key], UriKind.Absolute, out var address) &&
                address.UserInfo.Length == 0 && address.Fragment.Length == 0 &&
                (address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback))
                return address;
            throw new InvalidOperationException($"Configure Simulator:{key} with HTTPS or loopback HTTP.");
        }
        var tournamentToken = Token("TournamentToken");
        var formsToken = Token("FormsToken");
        var teamToken = Token("TeamToken");
        var checkingToken = Token("CheckingToken");
        var contextToken = Token("ScoresContextToken");
        var deliveryToken = section["DeliveryToken"] is not null || manualDelivery ? Token("DeliveryToken") : null;
        var metricsToken = section["MetricsToken"] is null ? null : Token("MetricsToken", required: true);
        var credentials = new[] { tournamentToken, formsToken, teamToken, checkingToken, contextToken, deliveryToken, metricsToken }
            .OfType<string>().Where(token => token.Length > 0).ToArray();
        if (credentials.Distinct(StringComparer.Ordinal).Count() != credentials.Length)
            throw new InvalidOperationException("Simulator requires distinct credentials for each role.");
        foreach (var endpoint in (config["Urls"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || !address.IsLoopback))
                throw new InvalidOperationException("Simulator HTTP must listen on loopback. Use HTTPS for network access.");
        }
        return new(enabled, new SqliteConnectionStringBuilder
            { DataSource = section["Database"] ?? "simulator.db", DefaultTimeout = 5 }.ToString(),
            Destination("TournamentEvents"), Destination("ScoresEvents"), tournamentToken, formsToken, teamToken, checkingToken,
            contextToken, deliveryToken, manualDelivery, metricsToken, loadEnabled, parallelism, eventsPerSecond);
    }
}
