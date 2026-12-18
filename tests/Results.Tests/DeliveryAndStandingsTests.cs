using System.Data.Common;
using System.Net;
using System.Text.Json;
using MathTournament.ResultsService.Api;
using MathTournament.ResultsService.Infrastructure.Outbox;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Results.Tests;

public sealed class DeliveryAndStandingsTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"deliveries-{Guid.NewGuid():N}.db");
    private readonly OutboxOptions settings = new()
    {
        AttemptTimeoutSeconds = 1,
        BatchSize = 3,
        Destinations =
        [
            new() { Name = "tournament", Url = "http://localhost/tournament" },
            new() { Name = "scores", Url = "http://localhost/scores", EventTypes = ["WinnerDetermined"] }
        ]
    };

    private ResultsDbContext Open(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<ResultsDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False;Default Timeout=3")
            .AddInterceptors(interceptors).Options, Options.Create(settings));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(path + suffix);
    }

    private static OutboxMessageEntity Message(string id, string type = "WinnerDetermined") => new()
    {
        Id = id, Type = type, Producer = "results", TournamentId = "cup",
        CorrelationId = "cup", PayloadJson = "{}", CreatedAtUtc = DateTime.UtcNow
    };

    private sealed class Receiver(string failure) : HttpMessageHandler, IHttpClientFactory
    {
        public int ScoresCalls;
        public int TournamentCalls;
        public bool Ready;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/scores")
            {
                ScoresCalls++;
                return new(HttpStatusCode.OK);
            }
            TournamentCalls++;
            if (Ready) return new(HttpStatusCode.Accepted);
            if (failure == "network") throw new HttpRequestException("offline");
            if (failure == "timeout") await Task.Delay(Timeout.Infinite, token);
            return new(HttpStatusCode.ServiceUnavailable);
        }
    }

    private OutboxPublisher Publisher(ResultsDbContext db, Receiver receiver) =>
        new(db, receiver, TimeProvider.System, Options.Create(settings), NullLogger<OutboxPublisher>.Instance);

    [Theory]
    [InlineData("503")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task OnlyFailedRecipientIsRetriedAfterRestart(string failure)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var receiver = new Receiver(failure);
        await using (var db = Open())
        {
            await db.Database.MigrateAsync(token);
            db.Enqueue(Message("final"));
            await db.SaveChangesAsync(token);
            Assert.Equal(2, await db.OutboxDeliveries.CountAsync(token));
            var publisher = Publisher(db, receiver);
            await publisher.PublishBatchAsync(token);
            Assert.Equal(1, receiver.ScoresCalls);
            Assert.Equal(1, receiver.TournamentCalls);
            Assert.Equal("Pending", (await db.OutboxMessages.SingleAsync(token)).Status);
            var failed = await db.OutboxDeliveries.SingleAsync(x => x.Destination == "tournament", token);
            Assert.Equal(1, failed.Attempts);
            Assert.True(failed.NextAttemptAtUtc > DateTime.UtcNow);
            failed.NextAttemptAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(token);
        }

        settings.Destinations = [settings.Destinations[0], new() { Name = "new", Url = "http://localhost/new" }];
        await using var reopened = Open();
        receiver.Ready = true;
        var retry = Publisher(reopened, receiver);
        await retry.RestoreRoutesAsync(token);
        await retry.PublishBatchAsync(token);
        Assert.Equal(0, await retry.PublishBatchAsync(token));
        Assert.Equal(1, receiver.ScoresCalls);
        Assert.Equal(2, receiver.TournamentCalls);
        Assert.Equal("Published", (await reopened.OutboxMessages.SingleAsync(token)).Status);
        Assert.Equal(2, await reopened.OutboxDeliveries.CountAsync(token));
    }

    [Fact]
    public async Task BacklogDoesNotStarveScoresAndUpgradePreservesPublishedHistory()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var db = Open();
        await db.Database.MigrateAsync("20261206154821_InboxRetryScheduling", token);
        var published = Message("historical");
        published.Status = "Published";
        db.OutboxMessages.Add(published);
        for (var i = 0; i < 150; i++)
            db.OutboxMessages.Add(Message($"game-{i}", "GameFinalized"));
        await db.SaveChangesAsync(token);
        await db.Database.MigrateAsync(token);
        settings.MaxAttempts = 1;
        using var receiver = new Receiver("503");
        var publisher = Publisher(db, receiver);
        await publisher.RestoreRoutesAsync(token);
        await publisher.RestoreRoutesAsync(token);
        Assert.Equal(150, await db.OutboxDeliveries.CountAsync(token));
        Assert.False(await db.OutboxDeliveries.AnyAsync(x => x.EventId == "historical", token));
        db.Enqueue(Message("winner"));
        await db.SaveChangesAsync(token);
        await publisher.PublishBatchAsync(token);
        Assert.Equal(1, receiver.ScoresCalls);
        Assert.True(await db.OutboxDeliveries.AnyAsync(x => x.Destination == "scores" && x.Status == "Published", token));
        Assert.True(await db.OutboxDeliveries.AnyAsync(x => x.Destination == "tournament" && x.Status == "DeadLetter", token));
    }

    [Fact]
    public async Task DuplicateDeliveryRollsBackEnvelopeAndAllRecipients()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        await using var db = Open();
        await db.Database.MigrateAsync(token);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_scores BEFORE INSERT ON OutboxDeliveries " +
            "WHEN NEW.Destination = 'scores' BEGIN SELECT RAISE(ABORT, 'delivery failure'); END;", token);
        db.Enqueue(Message("final"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
        db.ChangeTracker.Clear();
        Assert.Empty(await db.OutboxMessages.ToListAsync(token));
        Assert.Empty(await db.OutboxDeliveries.ToListAsync(token));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_scores", token);
        db.Enqueue(Message("final"));
        await db.SaveChangesAsync(token);
        db.ChangeTracker.Clear();
        db.Enqueue(Message("final"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
        Assert.Equal(2, await db.OutboxDeliveries.CountAsync(token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnroutableMessageRequiresExplicitRecoveryAfterConfigurationChange(bool empty)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var destinations = settings.Destinations;
        settings.Destinations = empty ? [] : [destinations[1]];
        await using (var db = Open())
        {
            await db.Database.MigrateAsync(token);
            db.Enqueue(Message("unrouted", "GameFinalized"));
            await db.SaveChangesAsync(token);
            Assert.Equal("DeadLetter", (await db.OutboxMessages.SingleAsync(token)).Status);
            Assert.Equal("", (await db.OutboxDeliveries.SingleAsync(token)).Destination);
        }
        settings.Destinations = destinations;
        await using var reopened = Open();
        using var receiver = new Receiver("503");
        var publisher = Publisher(reopened, receiver);
        await publisher.RestoreRoutesAsync(token);
        Assert.Equal(0, await publisher.PublishBatchAsync(token));
        Assert.Equal("DeadLetter", (await reopened.OutboxDeliveries.SingleAsync(token)).Status);
    }

    private sealed class ReadBarrier : DbCommandInterceptor
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Queries = [];

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData data, DbDataReader reader, CancellationToken token = default)
        {
            Queries.Add(command.CommandText);
            Started.TrySetResult();
            await Resume.Task.WaitAsync(token);
            return reader;
        }
    }

    private static async Task<JsonElement> Standings(ResultsDbContext db, CancellationToken token)
    {
        var response = await ResultsEndpoints.GetStandings("cup", db, token);
        return JsonSerializer.SerializeToElement(((IValueHttpResult)response).Value, JsonSerializerOptions.Web);
    }

    [Fact]
    public async Task FinalizationDuringReadCannotMixStandingsAndStatus()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var writer = Open();
        await writer.Database.MigrateAsync(token);
        var cup = new TournamentProjectionEntity
        {
            TournamentId = "cup", Name = "Cup", TiePolicy = "SharedCompetition",
            ExpectedTeamIdsJson = "[]", ExpectedGameIdsJson = "[]"
        };
        writer.Tournaments.Add(cup);
        await writer.SaveChangesAsync(token);
        Assert.Equal(0, (await Standings(writer, token)).GetProperty("standings").GetArrayLength());
        var row = new TournamentStandingEntity { TournamentId = "cup", TeamId = "a", Place = 2, TotalPoints = 98 };
        writer.TournamentStandings.Add(row);
        await writer.SaveChangesAsync(token);
        var barrier = new ReadBarrier();
        await using var reader = Open(barrier);
        var read = Standings(reader, token);
        await barrier.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        try
        {
            cup.Status = "Completed";
            row.Place = 1;
            row.IsWinner = true;
            row.TotalPoints = 198;
            await writer.SaveChangesAsync(token);
        }
        finally
        {
            barrier.Resume.TrySetResult();
        }
        var snapshot = await read;
        Assert.Contains("LEFT JOIN", Assert.Single(barrier.Queries));
        Assert.Equal("Active", snapshot.GetProperty("status").GetString());
        var previous = snapshot.GetProperty("standings")[0];
        Assert.Equal(2, previous.GetProperty("place").GetInt32());
        Assert.False(previous.GetProperty("isWinner").GetBoolean());
        var final = await Standings(writer, token);
        Assert.Equal("Completed", final.GetProperty("status").GetString());
        Assert.True(final.GetProperty("standings")[0].GetProperty("isWinner").GetBoolean());
        Assert.Equal(198, final.GetProperty("standings")[0].GetProperty("totalPoints").GetInt32());
    }
}
