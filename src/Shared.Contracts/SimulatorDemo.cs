using System.Text.Json.Serialization;

namespace MathTournament.Contracts;

public sealed record DemoTournamentOwnership(
    [property: JsonPropertyName("organizerId")] string OrganizerId)
{
    public const string MessageType = nameof(DemoTournamentOwnership);
}

public sealed record DemoFixtureRequest(
    [property: JsonPropertyName("tournamentId")] string TournamentId,
    [property: JsonPropertyName("gameId")] string GameId,
    [property: JsonPropertyName("attemptId")] string AttemptId,
    [property: JsonPropertyName("organizerId")] string OrganizerId);