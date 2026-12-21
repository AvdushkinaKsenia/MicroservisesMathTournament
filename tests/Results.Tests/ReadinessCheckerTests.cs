using MathTournament.ResultsService.Infrastructure.Health;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Results.Tests;

public sealed class ReadinessCheckerTests : IDisposable
{
    private readonly string path = Path.Combine(
        Path.GetTempPath(), $"results-ready-{Guid.NewGuid():N}.db");

    [Fact]
    public async Task MissingDatabaseIsUnavailable()
    {
        await using var db = CreateDb();

        var result = await new ReadinessChecker(db).CheckAsync(default);

        Assert.False(result.IsReady);
        Assert.Equal("database_unavailable", result.Reason);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task DatabaseWithoutMigrationsIsNotReady()
    {
        await using var db = CreateDb();
        // Create the SQLite file without applying the model or any migrations.
        await db.Database.OpenConnectionAsync();
        await db.Database.CloseConnectionAsync();

        var result = await new ReadinessChecker(db).CheckAsync(default);

        Assert.False(result.IsReady);
        Assert.Equal("migrations_pending", result.Reason);
    }

    [Fact]
    public async Task MigratedDatabaseIsReady()
    {
        await using var db = CreateDb();
        await db.Database.MigrateAsync();

        var result = await new ReadinessChecker(db).CheckAsync(default);

        Assert.True(result.IsReady);
        Assert.Null(result.Reason);
    }

    [Fact]
    public async Task MissingRequiredTableIsNotReady()
    {
        await using var db = CreateDb();
        await db.Database.MigrateAsync();

        await db.Database.ExecuteSqlRawAsync(
            "PRAGMA foreign_keys = OFF; DROP TABLE GameClosures;");

        var result = await new ReadinessChecker(db).CheckAsync(default);

        Assert.False(result.IsReady);
        Assert.Equal("schema_incomplete", result.Reason);
    }

    private ResultsDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<ResultsDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False")
            .Options);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Временный файл будет удалён системой.
        }
    }
}