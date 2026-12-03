using MathTournament.TournamentService.Domain;
using Xunit;

namespace MathTournament.TournamentTests;

public sealed class TournamentRulesTests
{
    [Theory]
    [InlineData(-1_000_000_000, 1_000_000_000, 1_000_000_000, true)]
    [InlineData(0, 0, 1, true)]
    [InlineData(-1_000_000_001, 0, 1, false)]
    [InlineData(0, 1_000_000_001, 1, false)]
    [InlineData(0, 0, 1_000_000_001, false)]
    [InlineData(0, 0, 0, false)]
    [InlineData(0, 0, -1, false)]
    public void ValidatesScoringForCreationAndEdits(int correct, int incorrect, int multiplier, bool allowed)
    {
        var tournament = new Tournament { Id = "cup", Organizer = "owner" };
        var settings = GameSettings(correct, incorrect, multiplier);
        if (allowed)
        {
            tournament.ConfigureGame("g1", settings);
            tournament.ConfigureGame("g1", settings);
            Assert.Single(tournament.Games);
        }
        else
        {
            Assert.Equal("invalid_game",
                Assert.Throws<RuleViolation>(() => tournament.ConfigureGame("g1", settings)).Message);
            tournament.ConfigureGame("g1", GameSettings(10, 0, 1));
            Assert.Throws<RuleViolation>(() => tournament.ConfigureGame("g1", settings));
            Assert.Equal(10m, Assert.Single(Assert.Single(tournament.Games).Tasks).Correct);
        }
    }

    [Fact]
    public void ConfiguredLimitsFitDecimalEvenAtMaximumTaskAndTeamCounts()
    {
        const decimal edge = 1_000_000_000m;
        Assert.True(Rules.AnswerValue(-edge));
        Assert.True(Rules.FormMultiplier(edge));
        Assert.True(Rules.FormMultiplier(0.0000000000000000000000000001m));
        Assert.Equal(32_000_000_000_000_000_000m, Enumerable.Repeat(edge * edge, 32).Sum());
        Assert.Equal(-4_096_000_000_000_000_000_000m, Enumerable.Repeat(-edge * edge, 32 * 128).Sum());
    }

    [Fact]
    public void RegistrationIsRestrictedAndStartLocksConfiguration()
    {
        var tournament = new Tournament { Id = "cup", Organizer = "owner", Regulation = "Rules" };
        tournament.ConfigureGame("g1", GameSettings(10, 0, 1));
        var team = new TeamRegistration("a", "Team A", "a", ["a", "b", "c", "d"]);
        Assert.Throws<RuleViolation>(() => tournament.Register(team, "a"));
        tournament.Publish();
        Assert.Throws<RuleViolation>(() => tournament.Register(team, "other"));
        tournament.Register(team, "a");
        Assert.Throws<RuleViolation>(tournament.Start);
        tournament.Register(new TeamRegistration("e", "Team E", "e", ["e", "f", "g", "h"]), "e");
        tournament.Start();
        Assert.Throws<RuleViolation>(() => tournament.ConfigureGame("g1", GameSettings(0, 0, 1)));
    }

    [Fact]
    public void ProjectionNamesExcludeControlCharacters()
    {
        Assert.True(Rules.ProjectionName("Команда А"));
        Assert.False(Rules.ProjectionName("Команда\nА"));
        Assert.False(Rules.ProjectionName("Турнир\t1"));
    }

    [Fact]
    public void SagaTimeoutAndCompensationHaveStableBoundaries()
    {
        var attempt = new PreparationAttempt
        {
            Id = "attempt", TournamentId = "cup", GameId = "g1", Number = 1, DeadlineUnixMs = 100
        };
        Assert.False(attempt.HasExpired(DateTimeOffset.FromUnixTimeMilliseconds(99)));
        Assert.True(attempt.HasExpired(DateTimeOffset.FromUnixTimeMilliseconds(100)));
        Assert.False(attempt.ReceiveRelease(PreparationResource.Forms));
        attempt.BeginCompensation("timeout");
        Assert.True(attempt.ReceiveRelease(PreparationResource.Forms));
        Assert.False(attempt.ReceiveRelease(PreparationResource.Forms));
        Assert.Equal(PreparationPhase.Compensating, attempt.Phase);
        Assert.True(attempt.ReceiveRelease(PreparationResource.Scoreboard));
        Assert.Equal(PreparationPhase.Compensated, attempt.Phase);
    }

    [Fact]
    public void GameRequiresBothWindowsToCloseBeforeCompletion()
    {
        var tournament = new Tournament { Id = "cup", Organizer = "owner" };
        tournament.ConfigureGame("g1", GameSettings(10, 0, 1));
        var game = Assert.Single(tournament.Games);
        var now = DateTimeOffset.UnixEpoch;
        game.Start(now);
        Assert.False(game.CloseSolutions(999));
        Assert.True(game.CloseSolutions(1_000));
        Assert.False(game.CloseSolutions(1_000));
        Assert.False(game.TryComplete());
        Assert.True(game.CloseAppeals(2_000));
        Assert.True(game.TryComplete());
        Assert.False(game.TryComplete());
    }

    private static GameSettings GameSettings(decimal correct, decimal incorrect, decimal multiplier) =>
        new("g1", "Algebra", [new("task", "Question", "Answer", correct, incorrect)],
            new Dictionary<string, decimal> { ["normal"] = multiplier }, 1, 2);
}