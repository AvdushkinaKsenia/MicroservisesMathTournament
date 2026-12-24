using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Scores.Host;

internal sealed class ScoreboardFeed(IDbContextFactory<ScoresDb> factory, ScoreWrites writes, ScoresOptions options) : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 32 });
    private readonly object subscriptionsLock = new();
    private readonly Dictionary<string, HashSet<ScoreSubscription>> subscriptions = new(StringComparer.Ordinal);
    private int subscriptionCount;
    private long hits;
    private long misses;

    internal CacheCounters Counters => new(Interlocked.Read(ref hits), Interlocked.Read(ref misses));

    internal async Task<ScoreboardSnapshot?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (Cached(id) is { } cached) return cached;
        await writes.Gate.WaitAsync(cancellationToken);
        try { return await ReadUnderGateAsync(id, cancellationToken); }
        finally { writes.Gate.Release(); }
    }

    internal async Task<ScoreSubscription?> SubscribeAsync(string id, CancellationToken cancellationToken)
    {
        lock (subscriptionsLock)
            if (Cached(id) is { } cached) return Register(id, cached);

        await writes.Gate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = await ReadUnderGateAsync(id, cancellationToken);
            if (snapshot is null)
                return null;

            lock (subscriptionsLock) return Register(id, snapshot);
        }
        finally { writes.Gate.Release(); }
    }

    private ScoreSubscription Register(string id, ScoreboardSnapshot snapshot)
    {
        subscriptions.TryGetValue(id, out var group);
        if (subscriptionCount >= options.MaxSseConnections || (group?.Count ?? 0) >= options.MaxSsePerTournament)
        {
            ScoreMetrics.SseRejected.Add(1);
            throw new ScoreRequestException(429, "scoreboard_subscription_limit");
        }
        if (group is null)
            subscriptions.Add(id, group = []);
        var subscription = new ScoreSubscription(snapshot, Remove);
        group.Add(subscription);
        subscriptionCount++;
        ScoreMetrics.SseActive.Add(1);
        return subscription;
    }

    internal void Committed(ScoreboardSnapshot? snapshot)
    {
        if (snapshot is null)
            return;
        lock (subscriptionsLock)
        {
            Put(snapshot);
            if (subscriptions.TryGetValue(snapshot.Board.TournamentId, out var group))
                foreach (var subscription in group)
                    subscription.Updates.Writer.TryWrite(snapshot);
        }
    }

    private ScoreboardSnapshot? Cached(string id)
    {
        if (cache.TryGetValue<ScoreboardSnapshot>(id, out var found))
        {
            Interlocked.Increment(ref hits);
            ScoreMetrics.Cache.Add(1, new KeyValuePair<string, object?>("result", "hit"));
            return found;
        }
        return null;
    }

    private async Task<ScoreboardSnapshot?> ReadUnderGateAsync(string id, CancellationToken cancellationToken)
    {
        if (Cached(id) is { } cached) return cached;
        Interlocked.Increment(ref misses);
        ScoreMetrics.Cache.Add(1, new KeyValuePair<string, object?>("result", "miss"));
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var json = await db.Tournaments.AsNoTracking().Where(x => x.Id == id)
            .Select(x => x.SnapshotJson).SingleOrDefaultAsync(cancellationToken);
        if (json is null)
            return null;
        var snapshot = new ScoreboardSnapshot(JsonSerializer.Deserialize<PublicScoreboard>(json, EventProtocol.Json)!, json);
        Put(snapshot);
        return snapshot;
    }

    private void Put(ScoreboardSnapshot snapshot) =>
        cache.Set(snapshot.Board.TournamentId, snapshot, new MemoryCacheEntryOptions().SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromSeconds(options.CacheSeconds)));

    private void Remove(ScoreSubscription subscription)
    {
        lock (subscriptionsLock)
        {
            var id = subscription.Initial.Board.TournamentId;
            if (subscriptions.TryGetValue(id, out var group) && group.Remove(subscription))
            {
                subscriptionCount--;
                ScoreMetrics.SseActive.Add(-1);
                if (group.Count == 0)
                    subscriptions.Remove(id);
            }
            subscription.Updates.Writer.TryComplete();
        }
    }

    public void Dispose() => cache.Dispose();
}

internal sealed class ScoreSubscription(ScoreboardSnapshot initial, Action<ScoreSubscription> remove) : IDisposable
{
    internal ScoreboardSnapshot Initial { get; } = initial;
    internal Channel<ScoreboardSnapshot> Updates { get; } = Channel.CreateBounded<ScoreboardSnapshot>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
    public void Dispose() => remove(this);
}
