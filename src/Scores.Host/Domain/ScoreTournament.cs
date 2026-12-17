using MathTournament.Contracts;

namespace Scores.Host;

internal sealed class ScoreTournament(string id, TournamentStartedForScores projection)
{
    internal string Id { get; } = id;
    internal TournamentStartedForScores Projection { get; } = projection;
    internal Standing[]? Standings { get; set; }
    internal bool Completed { get; set; }
}
