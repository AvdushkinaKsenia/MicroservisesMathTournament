using MathTournament.Contracts;
using MathTournament.ResultsService.Domain;
using Xunit;

namespace Results.Tests;

public sealed class RankingCalculatorScaleTests
{
    private const int TeamCount = 500;

    [Theory]
    [InlineData(1, 100)]
    [InlineData(2, 98)]
    [InlineData(50, 2)]
    [InlineData(51, 0)]
    [InlineData(52, -2)]
    [InlineData(500, -898)]
    public void PointsForPlaceUsesUnboundedScale(int place, int expected)
    {
        Assert.Equal(expected, RankingCalculator.PointsForPlace(place));
    }

    [Fact]
    public void GameRankingOf500TeamsKeepsNegativePoints()
    {
        var result = RankingCalculator.CalculateGame(DistinctScores());

        Assert.Equal(TeamCount, result.Count);
        Assert.Equal(
            Enumerable.Range(1, TeamCount),
            result.Select(x => x.Place));

        Assert.Equal(2, result[49].Points);
        Assert.Equal(0, result[50].Points);
        Assert.Equal(-2, result[51].Points);
        Assert.Equal(-898, result[499].Points);
        Assert.All(result, x => Assert.Equal(
            100 - 2 * (x.Place - 1), x.Points));
    }

    [Fact]
    public void GameRankingOf500TeamsSharesPlacesOnTies()
    {
        var scores = DistinctScores().ToList();

        // Две лучшие команды получают одинаковый результат: места 1, 1, 3.
        scores[1] = new TeamScore(scores[1].TeamId, scores[0].Score);

        var result = RankingCalculator.CalculateGame(scores);

        Assert.Equal(new[] { 1, 1, 3 }, result.Take(3).Select(x => x.Place));
        Assert.Equal(new[] { 100, 100, 96 }, result.Take(3).Select(x => x.Points));
        Assert.Equal(TeamCount, result[^1].Place);
        Assert.Equal(-898, result[^1].Points);
        Assert.Equal(Enumerable.Range(3, TeamCount - 2), result.Skip(2).Select(x => x.Place));
    }

    [Fact]
    public void GameRankingDoesNotDependOnInputOrder()
    {
        var ordered = RankingCalculator.CalculateGame(DistinctScores());

        var shuffled = RankingCalculator.CalculateGame(
            DistinctScores().OrderBy(x => x.TeamId.GetHashCode() ^ 0x5bd1e995));

        Assert.Equal(
            ordered.Select(x => (x.TeamId, x.Place, x.Points)),
            shuffled.Select(x => (x.TeamId, x.Place, x.Points)));
    }

    [Fact]
    public void GameRankingDoesNotRoundScoresBeforeComparison()
    {
        var result = RankingCalculator.CalculateGame(new[]
        {
            new TeamScore("team-a", 10.0000001m),
            new TeamScore("team-b", 10.0000000m)
        });

        Assert.Equal(new[] { 1, 2 }, result.Select(x => x.Place));
    }

    [Fact]
    public void TournamentRankingOf500TeamsHasSharedWinners()
    {
        var totals = Enumerable.Range(0, TeamCount)
            .Select(i => new TournamentTeamTotal(
                TeamId: $"team-{i:D3}",
                TotalScore: 1000 - i,
                // Две лучшие команды делят первое место по сумме очков.
                TotalPoints: i < 2 ? 1000 : 1000 - i * 2))
            .ToArray();

        var result = RankingCalculator.CalculateTournament(totals);

        Assert.Equal(new[] { 1, 1, 3 }, result.Take(3).Select(x => x.Place));
        Assert.Equal(2, result.Count(x => x.IsWinner));
        Assert.Equal(TeamCount, result[^1].Place);
    }

    [Fact]
    public void TournamentRankingKeepsNegativePointTotals()
    {
        var totals = new[]
        {
            new TournamentTeamTotal("team-a", 0m, -898),
            new TournamentTeamTotal("team-b", 0m, -898),
            new TournamentTeamTotal("team-c", 0m, -1796)
        };

        var result = RankingCalculator.CalculateTournament(totals);

        Assert.Equal(new[] { 1, 1, 3 }, result.Select(x => x.Place));
        Assert.Equal(new[] { true, true, false }, result.Select(x => x.IsWinner));
    }

    private static IEnumerable<TeamScore> DistinctScores() =>
        Enumerable.Range(0, TeamCount)
            .Select(i => new TeamScore($"team-{i:D3}", TeamCount - i));
}