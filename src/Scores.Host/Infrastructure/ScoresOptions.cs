using Microsoft.Data.Sqlite;

namespace Scores.Host;

internal sealed record ScoresOptions(
    string ConnectionString,
    Uri TournamentEvents,
    Uri ResultsEvents,
    IReadOnlyDictionary<string, string> ProducerTokens,
    string ServiceToken,
    string OperatorToken,
    string? SimulatorContextToken,
    int MaxSseConnections,
    int MaxSsePerTournament,
    int CacheSeconds,
    GameLimits GameLimits)
{
    internal static ScoresOptions Load(IConfiguration config)
    {
        var section = config.GetSection("Scores");
        string Token(string key, int minimum = 24)
        {
            var token = section[key];
            if (token is null || token.Length < minimum || token.Length > 256 ||
                token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.' and not '~'))
                throw new InvalidOperationException($"Configure Scores:{key} with a separate token of {minimum}–256 URL-safe characters.");
            return token;
        }

        Uri Destination(string key)
        {
            if (!Uri.TryCreate(section[key], UriKind.Absolute, out var address) ||
                address.UserInfo.Length != 0 || address.Fragment.Length != 0 ||
                (address.Scheme != "https" && !(address.Scheme == "http" && address.IsLoopback)))
                throw new InvalidOperationException($"Configure Scores:{key} as HTTPS or loopback HTTP.");
            return address;
        }

        int Limit(string key, int fallback, int ceiling)
        {
            var value = section.GetValue(key, fallback);
            if (value < 1 || value > ceiling)
                throw new InvalidOperationException($"Scores:{key} must be between 1 and {ceiling}.");
            return value;
        }

        var incoming = new[] { "tournament", "team", "checking", "results" }
            .ToDictionary(name => name, name => Token("ProducerTokens:" + name), StringComparer.Ordinal);
        var service = Token("ServiceToken");
        var operatorToken = Token("OperatorToken");
        var simulatorToken = section["SimulatorContextToken"] is null ? null : Token("SimulatorContextToken", 32);
        var credentials = incoming.Values.Append(service).Append(operatorToken);
        if (simulatorToken is not null)
            credentials = credentials.Append(simulatorToken);
        if (credentials.Distinct(StringComparer.Ordinal).Count() != credentials.Count())
            throw new InvalidOperationException("Scores integration and operator tokens must be distinct.");

        foreach (var endpoint in (config["Urls"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || !address.IsLoopback))
                throw new InvalidOperationException("Scores HTTP must listen on loopback. Use HTTPS for network access.");
        }

        var path = section["Database"] ?? "scores.db";
        return new(
            new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString(),
            Destination("TournamentEvents"), Destination("ResultsEvents"), incoming, service, operatorToken, simulatorToken,
            Limit("MaxSseConnections", 64, 1024), Limit("MaxSsePerTournament", 16, 1024),
            Limit("CacheSeconds", 10, 300),
            section.GetValue("LargeGamesEnabled", false) ? GameLimits.Scale : GameLimits.Standard);
    }
}
