
using System.Text.Json;
using MathTournament.ResultsService.Application.Events;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Results.Tests;

public sealed class EventIngestionTests
{
    [Fact]
    public async Task ValidEventIsAccepted()
    {
        await using var database = await TestDatabase.CreateAsync();

        var service = new EventIngestionService(
            database.Context,
            new FixedTimeProvider());

        using var document = JsonDocument.Parse(
            CreateTournamentStartedEvent());

        var result = await service.AcceptAsync(
            document.RootElement,
            CancellationToken.None);

        Assert.Equal("accepted", result.Disposition);
        Assert.Equal("event-1", result.EventId);

        var stored = await database.Context.InboxMessages
            .SingleAsync();

        Assert.Equal("event-1", stored.Id);
        Assert.Equal(InboxStatuses.Pending, stored.Status);
        Assert.Equal("TournamentStartedForResults", stored.Type);
    }

    [Fact]
    public async Task RepeatedEventWithSamePayloadIsDuplicate()
    {
        await using var database = await TestDatabase.CreateAsync();

        var service = new EventIngestionService(
            database.Context,
            new FixedTimeProvider());

        using var firstDocument = JsonDocument.Parse(
            CreateTournamentStartedEvent());

        var firstResult = await service.AcceptAsync(
            firstDocument.RootElement,
            CancellationToken.None);

        using var secondDocument = JsonDocument.Parse(
            CreateTournamentStartedEvent());

        var secondResult = await service.AcceptAsync(
            secondDocument.RootElement,
            CancellationToken.None);

        Assert.Equal("accepted", firstResult.Disposition);
        Assert.Equal("duplicate", secondResult.Disposition);

        Assert.Equal(
            1,
            await database.Context.InboxMessages.CountAsync());
    }

    [Fact]
    public async Task SameEventIdWithDifferentPayloadIsConflict()
    {
        await using var database = await TestDatabase.CreateAsync();

        var service = new EventIngestionService(
            database.Context,
            new FixedTimeProvider());

        using var firstDocument = JsonDocument.Parse(
            CreateTournamentStartedEvent());

        var firstResult = await service.AcceptAsync(
            firstDocument.RootElement,
            CancellationToken.None);

        using var secondDocument = JsonDocument.Parse(
            CreateTournamentStartedEvent(
                secondTeamName: "Changed team name"));

        var secondResult = await service.AcceptAsync(
            secondDocument.RootElement,
            CancellationToken.None);

        Assert.Equal("accepted", firstResult.Disposition);
        Assert.Equal("conflict", secondResult.Disposition);

        var messages = await database.Context.InboxMessages
            .OrderBy(x => x.ReceivedAtUtc)
            .ToListAsync();

        Assert.Equal(2, messages.Count);

        Assert.Contains(
            messages,
            x => x.Id == "event-1"
                 && x.Status == InboxStatuses.Pending);

        Assert.Contains(
            messages,
            x => x.Id.StartsWith(
                     "conflict-",
                     StringComparison.Ordinal)
                 && x.Status == InboxStatuses.Quarantined);
    }

    [Fact]
    public async Task EventFromWrongProducerIsQuarantined()
    {
        await using var database = await TestDatabase.CreateAsync();

        var service = new EventIngestionService(
            database.Context,
            new FixedTimeProvider());

        using var document = JsonDocument.Parse(
            CreateTournamentStartedEvent(
                producer: "scores"));

        var result = await service.AcceptAsync(
            document.RootElement,
            CancellationToken.None);

        Assert.Equal("quarantined", result.Disposition);

        var stored = await database.Context.InboxMessages
            .SingleAsync();

        Assert.Equal(InboxStatuses.Quarantined, stored.Status);
        Assert.NotNull(stored.LastError);
    }

    [Fact]
    public async Task UnsupportedEventTypeIsQuarantined()
    {
        await using var database = await TestDatabase.CreateAsync();

        var service = new EventIngestionService(
            database.Context,
            new FixedTimeProvider());

        const string payload = """
        {
            "id": "unknown-event",
            "version": 1,
            "type": "UnknownEvent",
            "producer": "tournament",
            "tournamentId": "tournament-1",
            "gameId": null,
            "occurredAt": "2026-12-03T12:00:00Z",
            "correlationId": "tournament-1",
            "causationId": null,
            "data": {}
        }
        """;

        using var document = JsonDocument.Parse(payload);

        var result = await service.AcceptAsync(
            document.RootElement,
            CancellationToken.None);

        Assert.Equal("quarantined", result.Disposition);

        var stored = await database.Context.InboxMessages
            .SingleAsync();

        Assert.Equal(InboxStatuses.Quarantined, stored.Status);
        Assert.Contains(
            "Unsupported event type",
            stored.LastError);
    }

    private static string CreateTournamentStartedEvent(
        string producer = "tournament",
        string secondTeamName = "Team B")
    {
        return $$"""
        {
            "id": "event-1",
            "version": 1,
            "type": "TournamentStartedForResults",
            "producer": "{{producer}}",
            "tournamentId": "tournament-1",
            "gameId": null,
            "occurredAt": "2026-12-03T12:00:00Z",
            "correlationId": "tournament-1",
            "causationId": null,
            "data": {
                "teams": [
                    {
                        "id": "team-a",
                        "name": "Team A"
                    },
                    {
                        "id": "team-b",
                        "name": "{{secondTeamName}}"
                    }
                ],
                "gameIds": [
                    "game-1"
                ],
                "tiePolicy": "SharedCompetition"
            }
        }
        """;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return new DateTimeOffset(
                2026,
                12,
                3,
                12,
                0,
                0,
                TimeSpan.Zero);
        }
    }

    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        public ResultsDbContext Context { get; }

        private TestDatabase(
            SqliteConnection connection,
            ResultsDbContext context)
        {
            _connection = connection;
            Context = context;
        }

        public static async Task<TestDatabase> CreateAsync()
        {
            var connection = new SqliteConnection(
                "Data Source=:memory:");

            await connection.OpenAsync();

            var options =
                new DbContextOptionsBuilder<ResultsDbContext>()
                    .UseSqlite(connection)
                    .Options;

            var context = new ResultsDbContext(options);

            // Проверяем настоящую EF Core migration,
            // а не создаём схему напрямую из текущей модели.
            await context.Database.MigrateAsync();

            return new TestDatabase(
                connection,
                context);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
