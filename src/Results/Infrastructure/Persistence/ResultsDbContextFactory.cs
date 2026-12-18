
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MathTournament.ResultsService.Infrastructure.Persistence;

public sealed class ResultsDbContextFactory
    : IDesignTimeDbContextFactory<ResultsDbContext>
{
    public ResultsDbContext CreateDbContext(string[] args)
    {
        var databasePath = Path.GetFullPath(
            Path.Combine(
                Directory.GetCurrentDirectory(),
                "src",
                "Results",
                "App_Data",
                "results.db"));

        var directory = Path.GetDirectoryName(databasePath);

        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true
        }.ToString();

        var options = new DbContextOptionsBuilder<ResultsDbContext>()
            .UseSqlite(connectionString)
            .Options;

        return new ResultsDbContext(options);
    }
}
