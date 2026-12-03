using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MathTournament.Contracts;

namespace Scores.Host;

internal sealed class ScoreRequestException(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
}

internal static class EventProtocol
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };

    internal static string? Authenticate(HttpRequest request, ScoresOptions options)
    {
        foreach (var (producer, secret) in options.ProducerTokens)
            if (Matches(request, secret))
                return producer;
        return null;
    }

    internal static bool Matches(HttpRequest request, string token) =>
        request.Headers.Authorization.Count == 1 &&
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString()),
            Encoding.UTF8.GetBytes("Bearer " + token));

    internal static void Validate(EventEnvelope<JsonElement> message, string producer)
    {
        if (message.Producer != producer)
            throw new ScoreRequestException(403, "producer_forbidden");

        var (owner, version) = message.Type switch
        {
            TournamentStartedForScores.MessageType or PreparationMessage.ReleaseScoreboard or
            GameStartedForScores.MessageType or TournamentResultMessage.SolutionsClosed or
            TournamentResultMessage.AppealsClosed => ("tournament", 1),
            PreparationMessage.ReserveScoreboard => ("tournament", 2),
            _ => throw new ScoreRequestException(403, "event_type_forbidden")
        };
        if (owner != producer)
            throw new ScoreRequestException(403, "event_type_forbidden");
        if (message.Version != version)
            throw new ScoreRequestException(400, "event_version_unsupported");

        var forTournament = message.Type == TournamentStartedForScores.MessageType;
        Check(EventId(message.Id) && Key(message.TournamentId) &&
            (forTournament ? message.GameId is null : Key(message.GameId)) &&
            message.CorrelationId == message.TournamentId &&
            (message.CausationId is null || EventId(message.CausationId)) && Utc(message.OccurredAt));

        switch (message.Type)
        {
            case TournamentStartedForScores.MessageType:
                var t = Body<TournamentStartedForScores>(message);
                Check(Text(t.Name, 256) && DistinctKeys(t.GameIds, 1, 200) &&
                    DistinctKeys(t.JuryIds, 1, 200) && Key(t.SeniorJuryId) &&
                    t.Teams is { Count: >= 2 and <= 200 } &&
                    t.Teams.All(x => x is not null && Key(x.Id) && Text(x.Name, 256)) &&
                    DistinctKeys(t.Teams.Select(x => x.Id).ToArray(), 2, 200));
                break;
            case PreparationMessage.ReserveScoreboard:
                var r = Body<ReserveScoreboard>(message);
                Check(Key(r.AttemptId) && Utc(r.Deadline) &&
                    DistinctKeys(r.TeamIds, 2, 200) && DistinctKeys(r.TaskIds, 1, 200));
                break;
            case PreparationMessage.ReleaseScoreboard:
                Check(Key(Body<ReleaseReservation>(message).AttemptId));
                break;
            case GameStartedForScores.MessageType:
                var g = Body<GameStartedForScores>(message);
                Check(Key(g.AttemptId) && Utc(g.SolutionsDue) && Utc(g.AppealsDue) &&
                    g.AppealsDue >= g.SolutionsDue && g.Tasks is { Count: >= 1 and <= 200 } &&
                    g.Tasks.All(x => x is not null && Key(x.Id) && Bounded(x.Correct) && Bounded(x.Incorrect)) &&
                    DistinctKeys(g.Tasks.Select(x => x.Id).ToArray(), 1, 200) &&
                    g.Modifiers is { Count: >= 1 and <= 32 } &&
                    g.Modifiers.All(x => Key(x.Key) && x.Value > 0 && Bounded(x.Value)));
                break;
            case TournamentResultMessage.SolutionsClosed:
            case TournamentResultMessage.AppealsClosed:
                Check(Utc(Body<DateTimeOffset>(message)));
                break;
        }
    }

    internal static T Body<T>(EventEnvelope<JsonElement> message) =>
        message.Data.Deserialize<T>(Json) ?? throw new JsonException("Missing event data");

    internal static bool EventId(string? value) =>
        value is { Length: 32 } && Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty &&
        string.Equals(id.ToString("N"), value, StringComparison.Ordinal);

    internal static bool Key(string? value) => Text(value, 128);
    internal static bool Text(string? value, int max) =>
        value is { Length: > 0 } && value.Length <= max && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    internal static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    internal static bool Bounded(decimal value) => value is >= -1_000_000_000 and <= 1_000_000_000;
    internal static bool DistinctKeys(IReadOnlyList<string>? values, int min, int max) =>
        values is not null && values.Count >= min && values.Count <= max &&
        values.All(Key) && values.Distinct(StringComparer.Ordinal).Count() == values.Count;

    internal static void Check(bool allowed)
    {
        if (!allowed)
            throw new ScoreRequestException(400, "invalid_event");
    }
}
