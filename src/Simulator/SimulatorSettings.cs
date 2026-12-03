using Microsoft.Data.Sqlite;

namespace MathTournament.Simulation;

internal sealed record SimulatorSettings(bool Enabled, string ConnectionString, Uri TournamentEvents, Uri ScoresEvents,
    string TournamentToken, string FormsToken, string TeamToken, string CheckingToken, string ScoresContextToken,
    string? DeliveryToken, bool ManualScoresDelivery)
{
    internal static SimulatorSettings Load(IConfiguration config)
    {
        var section = config.GetSection("Simulator");
        var enabled = section.GetValue("Enabled", false);
        var manualDelivery = section.GetValue("ManualScoresDelivery", false);
        string Token(string key)
        {
            var value = section[key] ?? "";
            if (enabled && (value.Length is < 32 or > 256 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')))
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
        var credentials = new[] { tournamentToken, formsToken, teamToken, checkingToken, contextToken, deliveryToken }
            .OfType<string>().ToArray();
        if (enabled && credentials.Distinct(StringComparer.Ordinal).Count() != credentials.Length)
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
            contextToken, deliveryToken, manualDelivery);
    }
}
