using System.Diagnostics;
using Scores.Host;
using Xunit;

namespace Scores.UnitTests;

public class IsolationTests
{
    private sealed class Probe : IEqualityComparer<(string, string)>
    {
        public int Lookups { get; private set; }
        public bool Equals((string, string) x, (string, string) y) => x == y;
        public int GetHashCode((string, string) pair)
        {
            Lookups++;
            return pair.GetHashCode();
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(500)]
    public void OneIndexInsertionPerCell(int teams)
    {
        var probe = new Probe();
        var game = new GameScoreState(probe);
        for (var i = 0; i < teams * 25; i++)
            Assert.True(game.TryBind(new($"anon{i}", $"t{i / 25}", $"p{i % 25}", "normal")));
        Assert.False(game.TryBind(new("other", "t0", "p0", "normal")));
        Assert.Equal(teams * 25, game.Bindings.Count);
        Assert.Equal(teams * 25 + 1, probe.Lookups);
    }

    [Fact]
    public async Task CachedTournamentDoesNotWaitForAnotherWriter()
    {
        var writes = new ScoreWrites();
        var uri = new Uri("https://localhost/");
        using var feed = new ScoreboardFeed(null!, writes, new ScoresOptions("", uri, uri,
            new Dictionary<string, string>(), "", "", null, 10, 5, 60, GameLimits.Standard));
        static ScoreboardSnapshot Board(string id, int version) =>
            new(new(id, id, version, [], [], false, null, null), "{}");
        feed.Committed(Board("A", 1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        await writes.Gate.WaitAsync(ct);
        try
        {
            var samples = new List<double>();
            for (int i = 1; i <= 100; i++)
            {
                feed.Committed(Board("B", i));
                var start = Stopwatch.GetTimestamp();
                Assert.Equal(1, (await feed.GetAsync("A", ct))!.Board.Version);
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            Assert.True(samples.Order().ElementAt(94) < 50, $"p95 = {samples.Order().ElementAt(94)} ms");
            using var subscription = await feed.SubscribeAsync("A", ct);
            feed.Committed(Board("A", 2));
            Assert.Equal(1, subscription!.Initial.Board.Version);
            Assert.Equal(2, (await subscription.Updates.Reader.ReadAsync(ct)).Board.Version);
        }
        finally { writes.Gate.Release(); }
    }
}
