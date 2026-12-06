
using System.Text.Json;
using MathTournament.ResultsService.Application.Processing;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Results.Tests;

public sealed class InboxProcessorSchedulingTests
{
    private const string TournamentId = "tournament-delayed";
    private const string IndependentTournamentId =
        "tournament-independent";

    private const int WaitingEventsCount = 10_001;
    private const int InitiallyAttemptedCount = 50;

    private static readonly DateTimeOffset InitialTime =
        new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    // =========================================================
    // 1. Основной регрессионный тест P1
    // =========================================================

    [Fact]
    public async Task PendingQueueDoesNotBlockLateDependenciesOrIndependentTournaments()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"inbox-scheduling-{Guid.NewGuid():N}.db");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Pooling = false
        }.ToString();

        var timeProvider = new MutableTimeProvider(InitialTime);

        try
        {
            // -------------------------------------------------
            // ЭТАП 1. Создаём более 10 000 Pending-событий.
            // -------------------------------------------------

            await using (var connection =
                         new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                await using var db = CreateDbContext(connection);

                await db.Database.MigrateAsync();

                var waitingMessages = Enumerable
                    .Range(0, WaitingEventsCount)
                    .Select(index => CreateGameStartedMessage(
                        index,
                        GetReceivedAt(index)))
                    .ToArray();

                db.InboxMessages.AddRange(waitingMessages);

                // Независимый турнир также ожидает свою зависимость.
                db.InboxMessages.Add(
                    CreateGameStartedMessage(
                        IndependentTournamentId,
                        "independent-game",
                        "game-started-independent",
                        InitialTime.UtcDateTime.AddSeconds(-1)));

                await db.SaveChangesAsync();

                var processor = CreateInboxProcessor(
                    db,
                    timeProvider);

                var processed = await processor.ProcessBatchAsync(
                    CancellationToken.None);

                Assert.Equal(0, processed);

                // Все события основного турнира остаются Pending.
                var pendingCount = await db.InboxMessages
                    .CountAsync(x =>
                        x.Status == InboxStatuses.Pending
                        && x.TournamentId == TournamentId);

                Assert.Equal(WaitingEventsCount, pendingCount);

                // За один проход обработано ограниченное количество.
                var attemptedCount = await db.InboxMessages
                    .CountAsync(x => x.Attempts == 1);

                Assert.Equal(
                    InitiallyAttemptedCount,
                    attemptedCount);

                var attemptedMessages = await db.InboxMessages
                    .Where(x => x.Attempts == 1)
                    .ToListAsync();

                Assert.All(
                    attemptedMessages,
                    message => Assert.True(
                        message.NextAttemptAtUtc >
                        InitialTime.UtcDateTime));

                // Ни одно корректное ожидающее событие
                // не должно попасть в Quarantine.
                Assert.Equal(
                    0,
                    await db.InboxMessages.CountAsync(
                        x => x.Status == InboxStatuses.Quarantined));
            }

            // -------------------------------------------------
            // ЭТАП 2. Имитируем перезапуск Results.
            // -------------------------------------------------

            timeProvider.SetUtcNow(
                InitialTime.AddSeconds(3));

            await using (var connection =
                         new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                await using var db = CreateDbContext(connection);

                await db.Database.MigrateAsync();

                // Проверяем сохранность всех Pending-событий.
                Assert.Equal(
                    WaitingEventsCount + 1,
                    await db.InboxMessages.CountAsync(
                        x => x.Status == InboxStatuses.Pending));

                Assert.Equal(
                    WaitingEventsCount,
                    await db.InboxMessages.CountAsync(
                        x => x.Status == InboxStatuses.Pending
                             && x.TournamentId == TournamentId));

                // Проверяем, что информация о повторной попытке
                // также сохранилась после перезапуска.
                var previouslyAttempted = await db.InboxMessages
                    .Where(x => x.Attempts > 0)
                    .ToListAsync();

                Assert.Equal(
                    InitiallyAttemptedCount,
                    previouslyAttempted.Count);

                Assert.All(
                    previouslyAttempted,
                    message => Assert.True(
                        message.NextAttemptAtUtc >
                        InitialTime.UtcDateTime));

                // -------------------------------------------------
                // ЭТАП 3. Добавляем поздние зависимости.
                // -------------------------------------------------

                db.InboxMessages.Add(
                    CreateTournamentStartedMessage(
                        TournamentId,
                        "dependency-main",
                        Enumerable.Range(0, WaitingEventsCount)
                            .Select(index => $"game-{index:D5}")
                            .ToArray(),
                        timeProvider.GetUtcNow().UtcDateTime));

                db.InboxMessages.Add(
                    CreateTournamentStartedMessage(
                        IndependentTournamentId,
                        "dependency-independent",
                        ["independent-game"],
                        timeProvider.GetUtcNow().UtcDateTime));

                await db.SaveChangesAsync();

                var processor = CreateInboxProcessor(
                    db,
                    timeProvider);

                // -------------------------------------------------
                // ЭТАП 4. Проверяем, что новые зависимости
                // попадают в обработку, несмотря на старую очередь.
                // -------------------------------------------------

                var processedAfterDependencies =
                    await processor.ProcessBatchAsync(
                        CancellationToken.None);

                Assert.True(processedAfterDependencies > 0);

                Assert.True(
                    await db.Tournaments.AnyAsync(
                        x => x.TournamentId == TournamentId));

                Assert.True(
                    await db.Tournaments.AnyAsync(
                        x => x.TournamentId ==
                             IndependentTournamentId));

                // -------------------------------------------------
                // ЭТАП 5. Проверяем пробуждение старых событий.
                // -------------------------------------------------

                var mainGamesAfterWake = await db.Games
                    .CountAsync(x =>
                        x.TournamentId == TournamentId);

                Assert.True(mainGamesAfterWake > 0);

                // После появления зависимости старые сообщения
                // должны получить возможность повторной обработки.
                var retryProcessor = CreateInboxProcessor(
                    db,
                    timeProvider);

                // Обрабатываем очередь пакетами.
                // Лимит нужен, чтобы тест не мог зависнуть
                // при ошибке алгоритма планирования.
                const int maxBatches = 250;

                var totalProcessed = processedAfterDependencies;

                for (var batch = 0; batch < maxBatches; batch++)
                {
                    var pendingCount = await db.InboxMessages
                        .CountAsync(x =>
                            x.Status == InboxStatuses.Pending);

                    if (pendingCount == 0)
                    {
                        break;
                    }

                    var processed = await retryProcessor
                        .ProcessBatchAsync(
                            CancellationToken.None);

                    totalProcessed += processed;

                    // После разблокировки зависимости
                    // очередь должна продвигаться.
                    Assert.True(
                        processed > 0,
                        $"Inbox stopped progressing. " +
                        $"Pending messages: {pendingCount}");
                }

                // -------------------------------------------------
                // ЭТАП 6. Проверяем завершение всей очереди.
                // -------------------------------------------------

                var remainingPending = await db.InboxMessages
                    .CountAsync(x =>
                        x.Status == InboxStatuses.Pending);

                Assert.Equal(0, remainingPending);

                var processedMainMessages = await db.InboxMessages
                    .CountAsync(x =>
                        x.TournamentId == TournamentId
                        && x.Type == "GameStartedForResults"
                        && x.Status == InboxStatuses.Processed);

                Assert.Equal(
                    WaitingEventsCount,
                    processedMainMessages);

                var processedIndependentMessages =
                    await db.InboxMessages.CountAsync(x =>
                        x.TournamentId == IndependentTournamentId
                        && x.Type == "GameStartedForResults"
                        && x.Status == InboxStatuses.Processed);

                Assert.Equal(1, processedIndependentMessages);

                // Все ранее отложенные события получили
                // возможность завершить обработку.
                Assert.Equal(
                    0,
                    await db.InboxMessages.CountAsync(
                        x => x.Status == InboxStatuses.Quarantined));

                Assert.True(totalProcessed >= WaitingEventsCount);

                // -------------------------------------------------
                // ЭТАП 7. Проверяем независимый турнир.
                // -------------------------------------------------

                Assert.True(
                    await db.Games.AnyAsync(x =>
                        x.TournamentId == IndependentTournamentId
                        && x.GameId == "independent-game"));

                // -------------------------------------------------
                // ЭТАП 8. Проверяем отсутствие побочных дублей.
                //
                // GameStarted не финализирует игру.
                // Проверка реальной финализации и Outbox
                // находится в ResultsProcessingTests.
                // -------------------------------------------------

                Assert.Equal(
                    0,
                    await db.GameResults.CountAsync());

                Assert.Equal(
                    0,
                    await db.OutboxMessages.CountAsync());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    // =========================================================
    // 2. Отсутствие интенсивного повторного опроса
    // =========================================================

    [Fact]
    public async Task PendingMessageIsNotRetriedBeforeNextAttemptTime()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"inbox-backoff-{Guid.NewGuid():N}.db");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Pooling = false
        }.ToString();

        var timeProvider = new MutableTimeProvider(InitialTime);

        try
        {
            await using var connection =
                new SqliteConnection(connectionString);

            await connection.OpenAsync();

            await using var db = CreateDbContext(connection);

            await db.Database.MigrateAsync();

            db.InboxMessages.Add(
                CreateGameStartedMessage(
                    TournamentId,
                    "game-waiting",
                    "waiting-backoff",
                    InitialTime.UtcDateTime));

            await db.SaveChangesAsync();

            var processor = CreateInboxProcessor(
                db,
                timeProvider);

            // Первая попытка.
            var firstResult = await processor.ProcessBatchAsync(
                CancellationToken.None);

            Assert.Equal(0, firstResult);

            var message = await db.InboxMessages
                .SingleAsync(x => x.Id == "waiting-backoff");

            Assert.Equal(1, message.Attempts);

            var scheduledTime = message.NextAttemptAtUtc;

            Assert.True(
                scheduledTime > InitialTime.UtcDateTime);

            // Время не меняем.
            // Повторная попытка не должна запускаться.
            var secondResult = await processor.ProcessBatchAsync(
                CancellationToken.None);

            Assert.Equal(0, secondResult);

            await db.Entry(message).ReloadAsync();

            Assert.Equal(1, message.Attempts);

            Assert.Equal(
                scheduledTime,
                message.NextAttemptAtUtc);

            // Перемещаем время вперёд.
            timeProvider.SetUtcNow(
                new DateTimeOffset(
                    scheduledTime,
                    TimeSpan.Zero));

            // Теперь повторная попытка разрешена.
            var thirdResult = await processor.ProcessBatchAsync(
                CancellationToken.None);

            Assert.Equal(0, thirdResult);

            await db.Entry(message).ReloadAsync();

            Assert.Equal(2, message.Attempts);

            Assert.True(
                message.NextAttemptAtUtc >
                scheduledTime);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    // =========================================================
    // 3. Миграция существующей SQLite с сохранением сообщений
    // =========================================================

    [Fact]
    public async Task RetrySchedulingMigrationPreservesExistingPendingMessages()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"inbox-migration-{Guid.NewGuid():N}.db");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Pooling = false
        }.ToString();

        try
        {
            await using var connection =
                new SqliteConnection(connectionString);

            await connection.OpenAsync();

            await using var db = CreateDbContext(connection);

            // Создаём именно старую схему базы.
            await db.Database.MigrateAsync(
                "20261203172444_InitialResults");

            var oldMessageId = "legacy-pending-message";

            var receivedAt = InitialTime.UtcDateTime;

            // Записываем сообщение напрямую в старую схему,
            // в которой ещё нет NextAttemptAtUtc.
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO InboxMessages
                (
                    Id,
                    Type,
                    Version,
                    Producer,
                    TournamentId,
                    GameId,
                    CorrelationId,
                    CausationId,
                    OccurredAtUtc,
                    ReceivedAtUtc,
                    PayloadJson,
                    Fingerprint,
                    Status,
                    Attempts,
                    ProcessedAtUtc,
                    LastError
                )
                VALUES
                (
                    'legacy-pending-message',
                    'GameStartedForResults',
                    1,
                    'tournament',
                    'legacy-tournament',
                    'legacy-game',
                    'legacy-tournament',
                    NULL,
                    '2026-12-06 10:00:00',
                    '2026-12-06 10:00:00',
                    '{"data":{"solutionsDue":"2026-12-07T10:00:00Z","appealsDue":"2026-12-07T12:00:00Z"}}',
                    'legacy-fingerprint',
                    'Pending',
                    3,
                    NULL,
                    'Waiting for tournament.'
                );
                """);

            // Применяем новую миграцию.
            await db.Database.MigrateAsync();

            // Проверяем, что сообщение осталось в базе.
            var message = await db.InboxMessages
                .SingleAsync(x => x.Id == oldMessageId);

            Assert.Equal(
                InboxStatuses.Pending,
                message.Status);

            Assert.Equal(3, message.Attempts);

            Assert.Equal(
                "Waiting for tournament.",
                message.LastError);

            Assert.Equal(
                "legacy-tournament",
                message.TournamentId);

            // Новое поле должно быть заполнено.
            // Старое Pending-событие должно быть доступно
            // для обработки, а не потеряно при миграции.
            Assert.Equal(
                DateTime.MinValue,
                message.NextAttemptAtUtc);

            Assert.Equal(
                receivedAt,
                message.ReceivedAtUtc);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    // =========================================================
    // Вспомогательные методы
    // =========================================================

    private static ResultsDbContext CreateDbContext(
        SqliteConnection connection)
    {
        var options =
            new DbContextOptionsBuilder<ResultsDbContext>()
                .UseSqlite(connection)
                .Options;

        return new ResultsDbContext(options);
    }

    private static InboxProcessor CreateInboxProcessor(
        ResultsDbContext db,
        TimeProvider timeProvider)
    {
        var tournamentFinalizer = new TournamentFinalizer(
            db,
            timeProvider);

        var gameFinalizer = new GameFinalizer(
            db,
            timeProvider,
            tournamentFinalizer);

        var eventProcessor = new EventProcessor(
            db,
            timeProvider,
            gameFinalizer);

        return new InboxProcessor(
            db,
            eventProcessor,
            timeProvider,
            NullLogger<InboxProcessor>.Instance);
    }

    private static DateTime GetReceivedAt(int index)
    {
        // Первые 50 сообщений должны быть относительно новыми.
        if (index < InitiallyAttemptedCount)
        {
            return InitialTime
                .AddSeconds(-60 + index * 0.1)
                .UtcDateTime;
        }

        return InitialTime
            .AddMinutes(-2)
            .AddSeconds(-index)
            .UtcDateTime;
    }

    private static InboxMessageEntity CreateGameStartedMessage(
        int index,
        DateTime receivedAt)
    {
        var gameId = $"game-{index:D5}";

        return CreateGameStartedMessage(
            TournamentId,
            gameId,
            $"waiting-{index:D5}",
            receivedAt);
    }

    private static InboxMessageEntity CreateGameStartedMessage(
        string tournamentId,
        string gameId,
        string eventId,
        DateTime receivedAt)
    {
        var payload = JsonSerializer.Serialize(new
        {
            data = new
            {
                solutionsDue = "2026-12-07T10:00:00Z",
                appealsDue = "2026-12-07T12:00:00Z"
            }
        });

        return new InboxMessageEntity
        {
            Id = eventId,
            Type = "GameStartedForResults",
            Version = 1,
            Producer = "tournament",
            TournamentId = tournamentId,
            GameId = gameId,
            CorrelationId = tournamentId,
            CausationId = null,
            OccurredAtUtc = receivedAt,
            ReceivedAtUtc = receivedAt,
            PayloadJson = payload,
            Fingerprint = $"fingerprint-{eventId}",
            Status = InboxStatuses.Pending,
            Attempts = 0,
            NextAttemptAtUtc = receivedAt
        };
    }

    private static InboxMessageEntity CreateTournamentStartedMessage(
        string tournamentId,
        string eventId,
        string[] gameIds,
        DateTime receivedAt)
    {
        var payload = JsonSerializer.Serialize(new
        {
            data = new
            {
                teams = new[]
                {
                    new
                    {
                        id = "team-a",
                        name = "Team A"
                    }
                },
                gameIds,
                tiePolicy = "SharedCompetition"
            }
        });

        return new InboxMessageEntity
        {
            Id = eventId,
            Type = "TournamentStartedForResults",
            Version = 1,
            Producer = "tournament",
            TournamentId = tournamentId,
            GameId = null,
            CorrelationId = tournamentId,
            CausationId = null,
            OccurredAtUtc = receivedAt,
            ReceivedAtUtc = receivedAt,
            PayloadJson = payload,
            Fingerprint = $"fingerprint-{eventId}",
            Status = InboxStatuses.Pending,
            Attempts = 0,
            NextAttemptAtUtc = receivedAt
        };
    }

    // =========================================================
    // Управляемое время для тестирования повторных попыток
    // =========================================================

    private sealed class MutableTimeProvider(
        DateTimeOffset initialTime) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialTime;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTimeOffset value)
        {
            _utcNow = value;
        }
    }
}
