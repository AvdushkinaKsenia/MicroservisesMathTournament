using System.Text.Json;
using MathTournament.Contracts;
using Scores.Host;
using Xunit;

namespace Scores.UnitTests;

public sealed class ScorePolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2032-05-01T10:00:00Z");
    private const string GameId = "game";
    private const string AnonymousId = "private";

    [Theory]
    [InlineData("Correct", 17.5)]
    [InlineData("Incorrect", 5)]
    [InlineData("AppealUpheld", 17.5)]
    [InlineData("AppealRejected", 9)]
    public void PointsUseGameRulesAndPreserveRejectedAppeal(string outcome, double expected) =>
        Assert.Equal((decimal)expected, ScoringRules.Points(new("task", 7, 2), 2.5m, outcome, 9m));

    [Theory]
    [InlineData("judge", "Jury", true)]
    [InlineData("senior", "Senior", true)]
    [InlineData("judge", "Senior", false)]
    [InlineData("stranger", "Jury", false)]
    public void VerdictAuthorityUsesProjectedJury(string juryId, string authority, bool allowed)
    {
        var ctx = new MatchContext();
        Assert.Equal(allowed, ScoringRules.IsAuthorized(ctx.Tournament!.Projection,
            new(AnonymousId, 1, "Correct", juryId, authority)));
    }

    [Fact]
    public void ReplacingPrimaryRecomputesPointsAndRetiresTransportAliases()
    {
        var ctx = new MatchContext();
        var game = ctx.Game(GameId);
        Record(ctx, 1, "Correct", "original");
        Record(ctx, 1, "Correct", "alias");
        var original = game.Verdicts[AnonymousId][1].Value;

        var candidate = new CheckingVerdict(AnonymousId, 1, "Incorrect", "judge", "Jury");
        var replaced = ScoreFacts.AdoptVerdict(ctx, GameId, "corrected", candidate);
        Assert.Equal(new[] { "alias", "original" }, replaced.Order());
        Assert.Equal(new ScoreCell("Incorrect", 5m), game.Cells["a"]["task"]);
        Assert.Equal("corrected", game.VerdictAliases.Single().Value);

        ctx.SupersededVerdicts.Add((GameId, original));
        Assert.False(ctx.WasSuperseded("other-game", original));
        Assert.Equal(Application.Skip, Deliver(ctx, "late-original", original));

        var conflict = original with { JuryId = "senior", Authority = "Senior" };
        Assert.Equal(Application.Quarantine("verdict_conflict"), Deliver(ctx, "new-conflict", conflict));
        Assert.Equal(new ScoreCell("Incorrect", 5m), game.Cells["a"]["task"]);
        Assert.Equal("corrected", game.VerdictAliases.Single().Value);
        Assert.Empty(ctx.Outgoing);
    }

    [Fact]
    public void ConflictingPrimaryCannotInvalidateAppliedAppeal()
    {
        var ctx = new MatchContext();
        Record(ctx, 1, "Incorrect", "primary");
        Record(ctx, 2, "AppealUpheld", "appeal");
        var candidate = new CheckingVerdict(AnonymousId, 1, "Correct", "judge", "Jury");

        var error = Assert.Throws<ScoreRequestException>(() => ScoreFacts.AdoptVerdict(ctx, GameId, "corrected", candidate));
        Assert.Equal("replacement_invalidates_applied_appeal", error.Message);
        Assert.Equal("AppealUpheld", ctx.Game(GameId).Cells["a"]["task"].Status);
    }

    [Fact]
    public void FrozenScoreCannotBeReopened()
    {
        var ctx = new MatchContext();
        Record(ctx, 1, "Incorrect", "primary");
        ctx.Game(GameId).Ready = true;
        var candidate = new CheckingVerdict(AnonymousId, 1, "Correct", "judge", "Jury");
        var error = Assert.Throws<ScoreRequestException>(() => ScoreFacts.AdoptVerdict(ctx, GameId, "corrected", candidate));
        Assert.Equal("score_snapshot_immutable", error.Message);
    }

    [Fact]
    public void ChecksManifestMustNameCurrentCanonicalVerdictOrAnAlias()
    {
        var ctx = new MatchContext();
        var game = ctx.Game(GameId);
        Record(ctx, 1, "Correct", "canonical");
        Record(ctx, 1, "Correct", "alias");
        game.SolutionsClosed = game.AppealsClosed = true;
        game.TeamManifest = new("team-seal", [AnonymousId]);
        game.ChecksManifest = new("checks-seal", ["missing"]);
        Assert.False(ScoreFacts.CheckReady(ctx, GameId, TimeProvider.System));
        game.ChecksManifest = new("checks-seal", ["alias"]);

        Assert.True(ScoreFacts.CheckReady(ctx, GameId, TimeProvider.System));
        Assert.False(ScoreFacts.CheckReady(ctx, GameId, TimeProvider.System));
        var payload = Assert.IsType<ScoresReady>(Assert.Single(ctx.Outgoing));
        Assert.Equal(new[] { "alias" }, payload.AppliedVerdicts);
    }

    private static void Record(MatchContext ctx, int revision, string outcome, string id) =>
        Assert.Equal(Application.Applied, Deliver(ctx, id, new(AnonymousId, revision, outcome, "judge", "Jury")));

    private static Application Deliver(MatchContext ctx, string id, CheckingVerdict verdict)
    {
        var envelope = new EventEnvelope<JsonElement>(id, 1, ScoresMessage.VerdictRecorded, "checking", "cup", GameId,
            Now, "cup", null, JsonSerializer.SerializeToElement(verdict));
        return ScoreFacts.Apply(ctx, ctx.Game(GameId), envelope);
    }

    private sealed class MatchContext : IScoreContext
    {
        private readonly GameScoreState game = new()
        {
            Started = new("attempt", Now.AddMinutes(2), Now.AddMinutes(3),
                [new("task", 7m, 2m)], new Dictionary<string, decimal> { ["special"] = 2.5m }),
            Cells = { ["a"] = new() { ["task"] = new() } },
            Bindings = { [AnonymousId] = new(AnonymousId, "a", "task", "special") }
        };

        public ScoreTournament? Tournament { get; set; } = new("cup",
            new("Cup", [new("a", "A")], [GameId], ["judge"], "senior"));
        public List<object?> Outgoing { get; } = [];
        public HashSet<(string GameId, CheckingVerdict Verdict)> SupersededVerdicts { get; } = [];
        public GameScoreState Game(string id) => game;
        public bool HasBlockingFacts(string id) => false;
        public bool WasSuperseded(string gameId, CheckingVerdict verdict) => SupersededVerdicts.Contains((gameId, verdict));
        public void Send<T>(string destination, string type, string? gameId, string cause, int version, T body, TimeProvider time) =>
            Outgoing.Add(body);
    }
}
