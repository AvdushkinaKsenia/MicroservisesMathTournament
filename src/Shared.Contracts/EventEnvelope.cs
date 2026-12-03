using System.Text.Json.Serialization;

namespace MathTournament.Contracts;

public sealed record EventEnvelope<T>(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("producer")] string Producer,
    [property: JsonPropertyName("tournamentId")] string TournamentId,
    [property: JsonPropertyName("gameId")] string? GameId,
    [property: JsonPropertyName("occurredAt")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("correlationId")] string CorrelationId,
    [property: JsonPropertyName("causationId")] string? CausationId,
    [property: JsonPropertyName("data")] T Data);