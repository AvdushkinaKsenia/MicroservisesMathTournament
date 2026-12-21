
using MathTournament.ResultsService.Application.Processing;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Results.Tests;

public sealed class ResultsProcessingTests
{
    private const string TournamentId = "tournament-recovery";
    private const string GameId = "game-recovery";
    private const string EventId = "scores-ready-recovery";

    private const string ScoresData =
        """{"rows":[{"teamId":"team-a","score":100},{"teamId":"team-b","score":80}],"appliedVerdicts":["v1","v2"]}""";

    [Theory]
    [InlineData(ScoresData, true)]
    [InlineData("""{ "appliedVerdicts": ["v2", "v1"], "rows": [ { "score": 80.0, "teamId": "team-b" }, { "score": 100.00, "teamId": "team-a" } ] }""", true)]
    [InlineData("""{"rows":[{"teamId":"team-a","score":101},{"teamId":"team-b","score":80}],"appliedVerdicts":["v1","v2"]}""", false)]
    [InlineData("""{"rows":[{"teamId":"team-a","score":100},{"teamId":"team-b","score":80}],"appliedVerdicts":["v1","v3"]}""", false)]
    public async Task RepeatedScoresReadyFinalizesGameAfterRestart(string replay, bool equivalent)
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"results-recovery-{Guid.NewGuid():N}.db");

        var connectionString =
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                ForeignKeys = true,
                Pooling = false
            }.ToString();

        try
        {
            // =================================================
            // ПЕРВЫЙ ЗАПУСК
            //
            // Создаём старую схему базы данных.
            // Сохраняем состояние турнира и игры.
            // Inbox-сообщение записываем напрямую в SQLite,
            // поскольку актуальная EF-модель уже содержит
            // NextAttemptAtUtc, которого в старой схеме нет.
            // =================================================

            await using (var firstConnection =
                         new SqliteConnection(connectionString))
            {
                await firstConnection.OpenAsync();

                var firstOptions =
                    new DbContextOptionsBuilder<ResultsDbContext>()
                        .UseSqlite(firstConnection)
                        .Options;

                await using var firstDb =
                    new ResultsDbContext(firstOptions);

                // Намеренно применяем только первоначальную миграцию.
                await firstDb.GetService<IMigrator>()
                    .MigrateAsync("20261203172444_InitialResults");

                var now = new DateTime(
                    2026, 12, 4, 10, 0, 0,
                    DateTimeKind.Utc);

                firstDb.Tournaments.Add(
                    new TournamentProjectionEntity
                    {
                        TournamentId = TournamentId,
                        Name = "Recovery test",
                        TiePolicy = "SharedCompetition",
                        Status = "Active",
                        ExpectedTeamIdsJson =
                            """["team-a","team-b"]""",
                        ExpectedGameIdsJson =
                            """["game-recovery"]""",
                        StartedAtUtc = now
                    });

                firstDb.Games.Add(
                    new GameProjectionEntity
                    {
                        GameId = GameId,
                        TournamentId = TournamentId,
                        Status = "Active",
                        SolutionsClosed = true,
                        AppealsClosed = true,
                        ScoresReady = true,
                        Finalized = false,
                        ScoresSnapshotJson = ScoresData,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    });

                await firstDb.SaveChangesAsync();

                // Записываем сообщение в старую схему напрямую.
                // Это имитирует сообщение, сохранённое предыдущей
                // версией Results до появления NextAttemptAtUtc.

                await InsertLegacyInboxMessageAsync(
                    firstConnection,
                    now);
            }

            // =================================================
            // ВТОРОЙ ЗАПУСК
            //
            // Открываем ту же физическую SQLite-базу.
            // Применяем оставшиеся миграции.
            // Проверяем сохранность старого Inbox-сообщения.
            // =================================================

            await using (var secondConnection =
                         new SqliteConnection(connectionString))
            {
                await secondConnection.OpenAsync();

                var secondOptions =
                    new DbContextOptionsBuilder<ResultsDbContext>()
                        .UseSqlite(secondConnection)
                        .Options;

                await using var secondDb =
                    new ResultsDbContext(secondOptions);

                // Применяем все актуальные миграции.
                await secondDb.Database.MigrateAsync();

                // Проверяем, что новая колонка действительно появилась.
                var retryColumnExists =
                    await secondDb.Database.SqlQueryRaw<int>(
                        """
                        SELECT COUNT(*) AS Value
                        FROM pragma_table_info('InboxMessages')
                        WHERE name = 'NextAttemptAtUtc'
                        """)
                        .SingleAsync();

                Assert.Equal(1, retryColumnExists);

                // Старое сообщение должно сохраниться после миграции.
                var message = await secondDb.InboxMessages
                    .SingleAsync(x => x.Id == EventId);

                Assert.Equal(
                    InboxStatuses.Pending,
                    message.Status);

                Assert.Equal(0, message.Attempts);

                Assert.Equal(TournamentId, message.TournamentId);
                Assert.Equal(GameId, message.GameId);

                Assert.Equal(
                    "recovery-test-fingerprint",
                    message.Fingerprint);

                // =================================================
                // ОБРАБОТКА СОБЫТИЯ
                // =================================================

                var timeProvider = new FixedTimeProvider(
                    new DateTimeOffset(
                        2026, 12, 4, 10, 5, 0,
                        TimeSpan.Zero));

                var tournamentFinalizer =
                    new TournamentFinalizer(
                        secondDb,
                        timeProvider);

                var gameFinalizer =
                    new GameFinalizer(
                        secondDb,
                        timeProvider,
                        tournamentFinalizer);

                var processor = new EventProcessor(
                    secondDb,
                    timeProvider,
                    gameFinalizer);

                message.PayloadJson = $$"""{"data":{{replay}}}""";
                var result = await processor.ProcessAsync(message, CancellationToken.None);

                if (!equivalent)
                {
                    Assert.True(result.Quarantined);
                    Assert.Equal("Conflicting ScoresReady snapshot.", result.Reason);
                    Assert.Empty(await secondDb.OutboxMessages.ToListAsync());
                    message.PayloadJson = $$"""{"data":{{ScoresData}}}""";
                    result = await processor.ProcessAsync(message, CancellationToken.None);
                }

                Assert.True(result.Processed);
                Assert.False(result.Quarantined);

                // =================================================
                // ПРОВЕРКА ФИНАЛИЗАЦИИ
                // =================================================

                var game = await secondDb.Games
                    .SingleAsync(x => x.GameId == GameId);

                var restored = await secondDb.ScoresSnapshots.SingleAsync();
                Assert.Equal(ScoresData, restored.PayloadJson);
                Assert.Equal(message.Id, restored.SourceEventId);
                Assert.True(game.ScoresReady);
                Assert.True(game.Finalized);
                Assert.Equal("Finalized", game.Status);
                Assert.NotNull(game.FinalizedAtUtc);

                Assert.Equal(
                    2,
                    await secondDb.GameResults.CountAsync(
                        x => x.GameId == GameId));

                Assert.Equal(
                    2,
                    await secondDb.TournamentStandings.CountAsync(
                        x => x.TournamentId == TournamentId));

                Assert.Equal(
                    "Completed",
                    (await secondDb.Tournaments
                        .SingleAsync(x =>
                            x.TournamentId == TournamentId))
                    .Status);

                Assert.Equal(
                    2,
                    await secondDb.OutboxMessages.CountAsync(
                        x => x.TournamentId == TournamentId));

                // =================================================
                // ПОВТОРНАЯ ДОСТАВКА
                //
                // Повторная обработка того же события
                // не должна создавать новые результаты.
                // =================================================

                var duplicateResult = await processor.ProcessAsync(
                    message,
                    CancellationToken.None);

                Assert.True(duplicateResult.Processed);

                Assert.Equal(
                    2,
                    await secondDb.GameResults.CountAsync(
                        x => x.GameId == GameId));

                Assert.Equal(
                    2,
                    await secondDb.OutboxMessages.CountAsync(
                        x => x.TournamentId == TournamentId));

                Assert.Equal(
                    2,
                    await secondDb.TournamentStandings.CountAsync(
                        x => x.TournamentId == TournamentId));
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

    // =====================================================
    // Создание Inbox-сообщения в старой SQLite-схеме
    // =====================================================

    private static async Task InsertLegacyInboxMessageAsync(
        SqliteConnection connection,
        DateTime now)
    {
        await using var command = connection.CreateCommand();

        command.CommandText =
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
                @id,
                @type,
                @version,
                @producer,
                @tournamentId,
                @gameId,
                @correlationId,
                @causationId,
                @occurredAt,
                @receivedAt,
                @payload,
                @fingerprint,
                @status,
                @attempts,
                @processedAt,
                @lastError
            );
            """;

        command.Parameters.AddWithValue("@id", EventId);
        command.Parameters.AddWithValue("@type", "ScoresReady");
        command.Parameters.AddWithValue("@version", 2);
        command.Parameters.AddWithValue("@producer", "scores");
        command.Parameters.AddWithValue("@tournamentId", TournamentId);
        command.Parameters.AddWithValue("@gameId", GameId);
        command.Parameters.AddWithValue("@correlationId", TournamentId);
        command.Parameters.AddWithValue("@causationId", DBNull.Value);
        command.Parameters.AddWithValue("@occurredAt", now);
        command.Parameters.AddWithValue("@receivedAt", now);

        command.Parameters.AddWithValue(
            "@payload",
            $$"""{"data":{{ScoresData}}}""");

        command.Parameters.AddWithValue(
            "@fingerprint",
            "recovery-test-fingerprint");

        command.Parameters.AddWithValue(
            "@status",
            InboxStatuses.Pending);

        command.Parameters.AddWithValue("@attempts", 0);
        command.Parameters.AddWithValue("@processedAt", DBNull.Value);
        command.Parameters.AddWithValue("@lastError", DBNull.Value);

        await command.ExecuteNonQueryAsync();
    }

    private sealed class FixedTimeProvider(
        DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
