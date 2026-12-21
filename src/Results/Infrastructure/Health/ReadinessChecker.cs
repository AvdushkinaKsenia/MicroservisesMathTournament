using System.Data;
using System.Data.Common;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Infrastructure.Health;

public sealed record ReadinessResult(bool IsReady, string? Reason);

// Проверяет только локальную базу: без обращения к Scores и Tournament.
public sealed class ReadinessChecker(ResultsDbContext db)
{
    private static readonly string[] RequiredTables =
    [
        "InboxMessages",
        "OutboxMessages",
        "OutboxDeliveries",
        "Tournaments",
        "TournamentTeams",
        "Games",
        "GameWindows",
        "GameClosures",
        "ScoresSnapshots",
        "GameResults",
        "TournamentStandings",
        "InboxResolutionAudits"
    ];

    public async Task<ReadinessResult> CheckAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await db.Database.CanConnectAsync(cancellationToken))
            {
                return new ReadinessResult(false, "database_unavailable");
            }

            var pending = await db.Database
                .GetPendingMigrationsAsync(cancellationToken);

            if (pending.Any())
            {
                return new ReadinessResult(false, "migrations_pending");
            }

            var existing = await ReadTableNamesAsync(cancellationToken);

            if (RequiredTables.Any(table => !existing.Contains(table)))
            {
                return new ReadinessResult(false, "schema_incomplete");
            }

            return new ReadinessResult(true, null);
        }
        catch (Exception exception)
            when (exception is DbException or InvalidOperationException)
        {
            return new ReadinessResult(false, "database_error");
        }
    }

    private async Task<HashSet<string>> ReadTableNamesAsync(
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT name FROM sqlite_master WHERE type = 'table'";

            var names = new HashSet<string>(StringComparer.Ordinal);

            await using var reader =
                await command.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                names.Add(reader.GetString(0));
            }

            return names;
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync();
            }
        }
    }
}