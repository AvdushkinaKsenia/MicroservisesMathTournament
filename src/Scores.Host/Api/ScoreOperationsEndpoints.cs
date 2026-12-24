using System.Diagnostics.Metrics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Prometheus;

namespace Scores.Host;

internal static class ScoreOperationsEndpoints
{
    internal static void Map(WebApplication app, CollectorRegistry registry)
    {
        var options = app.Services.GetRequiredService<ScoresOptions>();
        var connectionString = new SqliteConnectionStringBuilder(options.ConnectionString)
        {
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        ScoreMetrics.Meter.CreateObservableGauge("scores.queue.depth", () =>
            Queues(connectionString).Select(x => new Measurement<long>(x.Count, Tags(x))));
        ScoreMetrics.Meter.CreateObservableGauge("scores.queue.age.seconds", () =>
            Queues(connectionString).Select(x => new Measurement<double>(x.Age, Tags(x))), unit: "s");
        app.MapGet("/health/live", () => TypedResults.Ok(new { status = "live" }));
        app.MapGet("/health/ready", async (IDbContextFactory<ScoresDb> factory, CancellationToken ct) =>
        {
            await using var model = await factory.CreateDbContextAsync(ct);
            await using var connection = new SqliteConnection(connectionString);
            try
            {
                await connection.OpenAsync(ct);
                var existing = await ColumnsAsync(connection, ct);
                var entities = model.Model.GetEntityTypes();
                if (!existing.Contains(("__EFMigrationsHistory", "MigrationId")) || entities.Any(entity =>
                {
                    var table = StoreObjectIdentifier.Table(entity.GetTableName()!);
                    return entity.GetProperties().Select(p => p.GetColumnName(table)).OfType<string>()
                        .Any(column => !existing.Contains((table.Name, column)));
                }))
                    return Unready("schema_incomplete");
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory";
                await using var reader = await command.ExecuteReaderAsync(ct);
                var applied = new HashSet<string>(StringComparer.Ordinal);
                while (await reader.ReadAsync(ct))
                    applied.Add(reader.GetString(0));
                return model.Database.GetMigrations().All(applied.Contains)
                    ? Results.Ok(new { status = "ready" }) : Unready("migrations_pending");
            }
            catch (SqliteException)
            {
                return Unready("database_unavailable");
            }
        }).Produces(200).Produces(503);
        app.MapGet("/metrics", (HttpRequest request) =>
        {
            ScoreCredentials.RequireOperator(request, options);
            return Results.Stream(stream => registry.CollectAndExportAsTextAsync(stream),
                "text/plain; version=0.0.4; charset=utf-8");
        }).Produces(200, contentType: "text/plain").Produces<ApiError>(403);
    }

    private static async Task<HashSet<(string Table, string Column)>> ColumnsAsync(
        SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.name, p.name FROM sqlite_schema s JOIN pragma_table_info(s.name) p WHERE s.type='table'
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new HashSet<(string, string)>();
        while (await reader.ReadAsync(ct))
            result.Add((reader.GetString(0), reader.GetString(1)));
        return result;
    }

    private static IResult Unready(string reason) => Results.Json(new { status = "unready", reason }, statusCode: 503);

    private static KeyValuePair<string, object?>[] Tags(QueueReading item) => [new("queue", item.Queue), new("state", item.Status)];

    private static QueueReading[] Queues(string connectionString)
    {
        try
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT 'inbox', Status, count(*), coalesce(max(0,(julianday('now')-min(julianday(json_extract(Envelope,'$.occurredAt'))))*86400),0)
                FROM inbox WHERE Status IN ('Pending','Quarantine') GROUP BY Status
                UNION ALL
                SELECT 'outbox', Status, count(*), coalesce(max(0,(julianday('now')-min(julianday(json_extract(Envelope,'$.occurredAt'))))*86400),0)
                FROM outbox WHERE Status IN ('Pending','DeadLetter') GROUP BY Status
                """;
            using var reader = command.ExecuteReader();
            var result = new Dictionary<(string, string), QueueReading>();
            while (reader.Read())
            {
                var queue = reader.GetString(0);
                var status = reader.GetString(1);
                result[(queue, status)] = new(queue, status, reader.GetInt64(2), reader.GetDouble(3));
            }
            return new[] { ("inbox", "Pending"), ("inbox", "Quarantine"), ("outbox", "Pending"), ("outbox", "DeadLetter") }
                .Select(x => result.GetValueOrDefault(x) ?? new(x.Item1, x.Item2, 0, 0)).ToArray();
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    private sealed record QueueReading(string Queue, string Status, long Count, double Age);
}
