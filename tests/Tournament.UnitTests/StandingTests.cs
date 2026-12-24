using MathTournament.Contracts;
using Xunit;

namespace MathTournament.TournamentTests;

public sealed class StandingTests
{
    [Theory]
    [InlineData(1, 1, 3, 4, true)]
    [InlineData(1, 2, 3, 4, false)]
    [InlineData(1, 1, 2, 3, false)]
    [InlineData(1, 1, 4, 3, false)]
    [InlineData(1, 1, 3, 3, false)]
    public void CompetitionPlacesMatchScores(int a, int b, int c, int d, bool expected)
    {
        Standing[] rows = [new("d", -3, d, 94), new("b", 7, b, 100),
            new("c", 1, c, 96), new("a", 7, a, 100)];
        Assert.Equal(expected, WinnerPoints.HasConsistentPlaces(rows));
    }

    [Fact]
    public void NegativePlacePointsAreValid()
    {
        var rows = Enumerable.Range(1, 500)
            .Select(i => new Standing(i.ToString(), -i, i, 100 - 2 * (i - 1))).ToArray();
        Assert.True(WinnerPoints.HasConsistentPlaces(rows));
        Assert.True(WinnerPoints.HasPlacePoints(rows));
    }
}
