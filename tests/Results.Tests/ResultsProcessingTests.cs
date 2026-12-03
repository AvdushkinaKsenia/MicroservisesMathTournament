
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
        """{"rows":[{"teamId":"team-a","score":100},{"teamId":"team-b","score":80}],"appliedVerdicts":[]}""";

    [Fact]
    public async Task RepeatedScoresReadyFinalizesGameAfterRestart()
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
            // Первый запуск приложения:
            // старая схема, снимок ScoresReady сохранён,
            // но процесс завершился до вызова GameFinalizer.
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

                firstDb.InboxMessages.Add(
                    new InboxMessageEntity
                    {
                        Id = EventId,
                        Type = "ScoresReady",
                        Version = 2,
                        Producer = "scores",
                        TournamentId = TournamentId,
                        GameId = GameId,
                        CorrelationId = TournamentId,
                        CausationId = null,
                        OccurredAtUtc = now,
                        ReceivedAtUtc = now,
                        PayloadJson = $$"""{"data":{{ScoresData}}}""",
                        Fingerprint = "recovery-test-fingerprint",
                        Status = InboxStatuses.Pending,
                        Attempts = 0
                    });

                await firstDb.SaveChangesAsync();
            }

            // Второй запуск приложения:
            // открываем ту же БД новым соединением и повторно
            // обрабатываем идентичное событие ScoresReady.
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
                await secondDb.Database.MigrateAsync();

                var message = await secondDb.InboxMessages
                    .SingleAsync(x => x.Id == EventId);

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

                var result = await processor.ProcessAsync(
                    message,
                    CancellationToken.None);

                Assert.True(result.Processed);
                Assert.False(result.Quarantined);

                var game = await secondDb.Games
                    .SingleAsync(x => x.GameId == GameId);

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
                        .SingleAsync(x => x.TournamentId == TournamentId))
                    .Status);

                Assert.Equal(
                    2,
                    await secondDb.OutboxMessages.CountAsync(
                        x => x.TournamentId == TournamentId));

                // Ещё одна доставка того же события не должна
                // создавать повторные результаты и сообщения Outbox.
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

    private sealed class FixedTimeProvider(
        DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
