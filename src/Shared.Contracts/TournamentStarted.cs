using System.Text.Json.Serialization;

namespace MathTournament.Contracts;

public sealed record PublicTeam(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name);

public sealed record TournamentStartedForScores(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("teams")] IReadOnlyList<PublicTeam> Teams,
    [property: JsonPropertyName("gameIds")] IReadOnlyList<string> GameIds,
    [property: JsonPropertyName("juryIds")] IReadOnlyList<string> JuryIds,
    [property: JsonPropertyName("seniorJuryId")] string SeniorJuryId)
{
    public const string MessageType = nameof(TournamentStartedForScores);
}

public sealed record TournamentStartedForResults(
    [property: JsonPropertyName("teams")] IReadOnlyList<PublicTeam> Teams,
    [property: JsonPropertyName("gameIds")] IReadOnlyList<string> GameIds,
    [property: JsonPropertyName("tiePolicy")] string TiePolicy)
{
    public const string MessageType = nameof(TournamentStartedForResults);
}

public sealed record TournamentStartedForSimulator(
    [property: JsonPropertyName("teamIds")] IReadOnlyList<string> TeamIds,
    [property: JsonPropertyName("gameIds")] IReadOnlyList<string> GameIds)
{
    public const string MessageType = nameof(TournamentStartedForSimulator);
}