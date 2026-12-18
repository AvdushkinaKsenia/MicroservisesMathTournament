
using System.Net;
using MathTournament.ResultsService.Infrastructure.Outbox;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

await OutboxChecks.SuccessPublishesOriginalEnvelope();
await OutboxChecks.TransientFailureSchedulesRetry();
await OutboxChecks.ExhaustedAttemptsMoveToDeadLetter();
await OutboxChecks.PendingMessageSurvivesDatabaseRestart();

Console.WriteLine("All Results Outbox checks passed.");

internal static class OutboxChecks
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    public static async Task SuccessPublishesOriginalEnvelope()
    {
        await using var database = await TestDatabase.CreateAsync();

        var message = CreateMessage();

        database.Context.OutboxMessages.Add(message);
        await database.Context.SaveChangesAsync();

        var handler = new StubHandler(
            _ => new HttpResponseMessage(HttpStatusCode.Accepted));

        var publisher = CreatePublisher(
            database.Context,
            handler,
            new OutboxOptions
            {
                Destinations =
                [
                    new OutboxDestinationOptions
                    {
                        Name = "test",
                        Url = "http://localhost/internal/events"
                    }
                ]
            });

        await publisher.RestoreRoutesAsync(CancellationToken.None);
        await publisher.PublishBatchAsync(CancellationToken.None);

        var saved =
            await database.Context.OutboxMessages.SingleAsync();

        Assert(
            saved.Status == OutboxStatuses.Published,
            "Successful delivery must publish the message.");

        Assert(
            saved.PublishedAtUtc is not null,
            "PublishedAtUtc must be set.");

        Assert(
            handler.Bodies.Count == 1,
            "Exactly one HTTP request is expected.");

        Assert(
            handler.Bodies[0].Contains(
                message.Id,
                StringComparison.Ordinal),
            "The original event ID must be preserved in the delivered envelope.");
    }

    public static async Task TransientFailureSchedulesRetry()
    {
        await using var database = await TestDatabase.CreateAsync();

        database.Context.OutboxMessages.Add(CreateMessage());
        await database.Context.SaveChangesAsync();

        var handler = new StubHandler(
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var publisher = CreatePublisher(
            database.Context,
            handler,
            new OutboxOptions
            {
                Destinations =
                [
                    new OutboxDestinationOptions
                    {
                        Name = "test",
                        Url = "http://localhost/internal/events"
                    }
                ],
                InitialRetryDelaySeconds = 5,
                MaxAttempts = 3
            });

        await publisher.RestoreRoutesAsync(CancellationToken.None);
        await publisher.PublishBatchAsync(CancellationToken.None);

        var saved =
            await database.Context.OutboxMessages.SingleAsync();

        Assert(
            saved.Status == OutboxStatuses.Pending,
            "Transient failure must remain pending.");

        Assert(
            saved.Attempts == 1,
            "Attempt counter must increase.");

        Assert(
            saved.NextAttemptAtUtc > Now.UtcDateTime,
            "Retry must be scheduled in the future.");

        Assert(
            !string.IsNullOrWhiteSpace(saved.LastError),
            "Failure reason must be persisted.");
    }

    public static async Task ExhaustedAttemptsMoveToDeadLetter()
    {
        await using var database = await TestDatabase.CreateAsync();

        database.Context.OutboxMessages.Add(CreateMessage());
        await database.Context.SaveChangesAsync();

        var handler = new StubHandler(
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        var publisher = CreatePublisher(
            database.Context,
            handler,
            new OutboxOptions
            {
                Destinations =
                [
                    new OutboxDestinationOptions
                    {
                        Name = "test",
                        Url = "http://localhost/internal/events"
                    }
                ],
                MaxAttempts = 1
            });

        await publisher.RestoreRoutesAsync(CancellationToken.None);
        await publisher.PublishBatchAsync(CancellationToken.None);

        var saved =
            await database.Context.OutboxMessages.SingleAsync();

        Assert(
            saved.Status == OutboxStatuses.DeadLetter,
            "Exhausted delivery attempts must enter DeadLetter.");

        Assert(
            saved.Attempts == 1,
            "DeadLetter must retain the final attempt count.");
    }

    public static async Task PendingMessageSurvivesDatabaseRestart()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"results-outbox-{Guid.NewGuid():N}.db");

        var connectionString =
            new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,

                // Не оставляем соединение с файлом в пуле SQLite.
                Pooling = false
            }.ToString();

        try
        {
            string eventId;

            // Первый контекст: создаём базу и сохраняем сообщение.
            await using (var firstConnection =
                         new SqliteConnection(connectionString))
            {
                await firstConnection.OpenAsync();

                var firstOptions =
                    new DbContextOptionsBuilder<ResultsDbContext>()
                        .UseSqlite(firstConnection)
                        .Options;

                await using var firstContext =
                    new ResultsDbContext(firstOptions);

                await firstContext.Database.MigrateAsync();

                var pending = CreateMessage();
                eventId = pending.Id;

                firstContext.OutboxMessages.Add(pending);
                await firstContext.SaveChangesAsync();
            }

            // Второй контекст: открываем ту же базу заново
            // и проверяем, что сообщение можно отправить.
            await using (var secondConnection =
                         new SqliteConnection(connectionString))
            {
                await secondConnection.OpenAsync();

                var secondOptions =
                    new DbContextOptionsBuilder<ResultsDbContext>()
                        .UseSqlite(secondConnection)
                        .Options;

                await using var secondContext =
                    new ResultsDbContext(secondOptions);

                var handler = new StubHandler(
                    _ => new HttpResponseMessage(HttpStatusCode.OK));

                var publisher = CreatePublisher(
                    secondContext,
                    handler,
                    new OutboxOptions
                    {
                        Destinations =
                        [
                            new OutboxDestinationOptions
                            {
                                Name = "test",
                                Url = "http://localhost/internal/events"
                            }
                        ]
                    });

                await publisher.RestoreRoutesAsync(CancellationToken.None);
                await publisher.PublishBatchAsync(
                    CancellationToken.None);

                var saved =
                    await secondContext.OutboxMessages.SingleAsync();

                Assert(
                    saved.Id == eventId,
                    "Restart must not change the event ID.");

                Assert(
                    saved.Status == OutboxStatuses.Published,
                    "A pending message must be deliverable after reopening the database.");

                Assert(
                    handler.Bodies.Single().Contains(
                        eventId,
                        StringComparison.Ordinal),
                    "The post-restart delivery must use the persisted envelope.");
            }
        }
        finally
        {
            // Закрываем оставшиеся пулы SQLite перед удалением файла.
            SqliteConnection.ClearAllPools();

            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static OutboxPublisher CreatePublisher(
        ResultsDbContext db,
        StubHandler handler,
        OutboxOptions settings)
    {
        return new OutboxPublisher(
            db,
            new StubHttpClientFactory(handler),
            new FixedTimeProvider(Now),
            Options.Create(settings),
            NullLogger<OutboxPublisher>.Instance);
    }

    private static OutboxMessageEntity CreateMessage()
    {
        var id = Guid.NewGuid().ToString("N");
        var now = Now.UtcDateTime;

        return new OutboxMessageEntity
        {
            Id = id,
            Type = "GameFinalized",
            Version = 1,
            Producer = "results",
            TournamentId = "tournament-1",
            GameId = "game-1",
            CorrelationId = "tournament-1",
            CausationId = "cause-1",
            PayloadJson =
                $$"""{"id":"{{id}}","version":1,"type":"GameFinalized","producer":"results","tournamentId":"tournament-1","gameId":"game-1","occurredAt":"2026-12-03T12:00:00Z","correlationId":"tournament-1","causationId":"cause-1","data":[]}""",
            Status = OutboxStatuses.Pending,
            Attempts = 0,
            CreatedAtUtc = now,
            NextAttemptAtUtc = now
        };
    }

    private static void Assert(
        bool condition,
        string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class FixedTimeProvider(
        DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubHttpClientFactory(
        HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Bodies.Add(
                await request.Content!.ReadAsStringAsync(
                    cancellationToken));

            return responseFactory(request);
        }
    }
}

internal sealed class TestDatabase : IAsyncDisposable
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
        var connection =
            new SqliteConnection("Data Source=:memory:");

        await connection.OpenAsync();

        var options =
            new DbContextOptionsBuilder<ResultsDbContext>()
                .UseSqlite(connection)
                .Options;

        var context = new ResultsDbContext(options);

        await context.Database.MigrateAsync();

        return new TestDatabase(connection, context);
    }

    public async ValueTask DisposeAsync()
    {
        await Context.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
