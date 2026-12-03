namespace Scores.Host;

internal interface IScoreContext
{
    ScoreTournament? Tournament { get; set; }

    MathTournament.Contracts.TournamentStartedForScores? Projection => Tournament?.Projection;
    GameScoreState Game(string id);
    bool HasBlockingFacts(string game);
    bool WasSuperseded(string game, MathTournament.Contracts.CheckingVerdict verdict) => false;
    void Send<T>(string destination, string type, string? game, string cause, int version, T body, TimeProvider time);
}
