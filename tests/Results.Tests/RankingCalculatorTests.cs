using MathTournament.Contracts;
using MathTournament.ResultsService.Domain;
using Xunit;

namespace Results.Tests;

public sealed class RankingCalculatorTests
{
    [Fact]
    public void GameRankingUsesSharedCompetitionPlaces()
    {
        var scores = new[]
        {
            new TeamScore("team-c", 80m),
            new TeamScore("team-a", 100m),
            new TeamScore("team-b", 80m),
            new TeamScore("team-d", 50m)
        };

        var result = RankingCalculator.CalculateGame(scores);

        Assert.Equal(
            new[] { "team-a", "team-b", "team-c", "team-d" },
            result.Select(x => x.TeamId));

        Assert.Equal(
            new[] { 1, 2, 2, 4 },
            result.Select(x => x.Place));

        Assert.Equal(
            new[] { 100, 98, 98, 94 },
            result.Select(x => x.Points));
    }

    [Fact]
    public void TournamentRankingCanHaveMultipleWinners()
    {
        var totals = new[]
        {
            new TournamentTeamTotal("team-a", 100m, 120),
            new TournamentTeamTotal("team-b", 90m, 120),
            new TournamentTeamTotal("team-c", 70m, 80)
        };

        var result =
            RankingCalculator.CalculateTournament(totals);

        Assert.Equal(
            new[] { 1, 1, 3 },
            result.Select(x => x.Place));

        Assert.Equal(
            new[] { true, true, false },
            result.Select(x => x.IsWinner));
    }

    [Fact]
    public void SingleTeamTournamentHasOneWinner()
    {
        var totals = new[]
        {
            new TournamentTeamTotal("solo", 0m, 0)
        };

        var result =
            RankingCalculator.CalculateTournament(totals);

        var standing = Assert.Single(result);

        Assert.Equal(1, standing.Place);
        Assert.True(standing.IsWinner);
    }

    [Fact]
    public void DuplicateTeamScoresAreRejected()
    {
        var scores = new[]
        {
            new TeamScore("team-a", 100m),
            new TeamScore("team-a", 80m)
        };

        Assert.Throws<ArgumentException>(
            () => RankingCalculator.CalculateGame(scores));
    }

    [Fact]
    public void DuplicateTournamentTeamsAreRejected()
    {
        var totals = new[]
        {
            new TournamentTeamTotal("team-a", 100m, 100),
            new TournamentTeamTotal("team-a", 80m, 80)
        };

        Assert.Throws<ArgumentException>(
            () => RankingCalculator.CalculateTournament(totals));
    }
}