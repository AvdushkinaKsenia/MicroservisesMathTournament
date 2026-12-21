using System.Text.Json;
using MathTournament.Contracts;
using Scores.Host;
using Xunit;

namespace Scores.UnitTests;

public sealed class GameLimitTests
{
    [Theory]
    [InlineData(10, 10, true)]
    [InlineData(50, 20, true)]
    [InlineData(100, 25, true)]
    [InlineData(128, 32, true)]
    [InlineData(500, 25, true)]
    [InlineData(500, 26, false)]
    [InlineData(500, 32, false)]
    [InlineData(501, 1, false)]
    [InlineData(2, 33, false)]
    [InlineData(2, 0, false)]
    [InlineData(int.MaxValue, int.MaxValue, false)]
    public void CellLimitComposesWithTeamAndTaskLimits(int teams, int tasks, bool accepted) =>
        Assert.Equal(accepted, GameLimits.Scale.Fits(teams, tasks));

    [Fact]
    public void ProjectionAndResultsAllowExactlyFiveHundredDistinctTeams()
    {
        var teams = Ids(500).Select(id => new PublicTeam(id, id)).ToArray();
        var projection = new TournamentStartedForScores("Cup", teams, ["game"], ["jury"], "senior");
        Check("TournamentStartedForScores", projection, "tournament", game: null);
        Reject("TournamentStartedForScores", projection with { Teams = [.. teams, new PublicTeam("extra", "Extra")] },
            "tournament", game: null);
        Reject("TournamentStartedForScores", projection with { Teams = [.. teams.Skip(1), teams[1]] },
            "tournament", game: null);

        var standings = teams.Select((team, index) => new Standing(team.Id, -index, index + 1, 100 - 2 * index)).ToArray();
        Assert.Equal(-898, standings[^1].Points);
        foreach (var (type, game) in new[] { ("GameFinalized", "game"), ("WinnerDetermined", null) })
        {
            Check(type, standings, "results", game);
            Reject(type, standings.Append(new Standing("extra", -999, 501, -900)).ToArray(), "results", game);
            Reject(type, standings.Skip(1).Append(standings[1]).ToArray(), "results", game);
            Reject(type, standings.Skip(1).Append(standings[0] with { TeamId = "" }).ToArray(), "results", game);
        }
    }

    [Fact]
    public void ReservationAndManifestsValidateBoundsAndIdentifiers()
    {
        var reservation = new ReserveScoreboard("attempt", DateTimeOffset.UtcNow, Ids(500), Ids(25));
        Check("ReserveScoreboard", reservation, "tournament", version: 2);
        Reject("ReserveScoreboard", reservation with { TaskIds = Ids(26) }, "tournament", version: 2);
        Reject("ReserveScoreboard", reservation with { TaskIds = ["task", "task"] }, "tournament", version: 2);
        Reject("ReserveScoreboard", reservation with { TeamIds = ["", "team"] }, "tournament", version: 2);

        var solutions = Ids(12500);
        Check("TeamSealed", new TeamManifest(solutions), "team");
        Reject("TeamSealed", new TeamManifest(Ids(12501)), "team");
        Reject("TeamSealed", new TeamManifest([solutions[0], solutions[0]]), "team");
        var verdicts = Ids(25000);
        Check("ChecksSealed", new ChecksManifest(verdicts), "checking");
        Reject("ChecksSealed", new ChecksManifest(Ids(25001)), "checking");
        Reject("ChecksSealed", new ChecksManifest([verdicts[0], verdicts[0]]), "checking");
        Reject("ChecksSealed", new ChecksManifest(["missing-id"]), "checking");
    }

    private static string[] Ids(int count) => Enumerable.Range(1, count).Select(i => i.ToString("x32")).ToArray();

    private static void Check<T>(string type, T body, string producer, string? game = "game", int version = 1)
    {
        var message = new EventEnvelope<JsonElement>(Guid.NewGuid().ToString("N"), version, type, producer, "cup", game,
            DateTimeOffset.UtcNow, "cup", null, JsonSerializer.SerializeToElement(body, EventProtocol.Json));
        EventProtocol.Validate(message, producer, GameLimits.Scale);
    }

    private static void Reject<T>(string type, T body, string producer, string? game = "game", int version = 1) =>
        Assert.Equal(400, Assert.Throws<ScoreRequestException>(() => Check(type, body, producer, game, version)).Status);
}
