using System.Diagnostics.Metrics;
using Microsoft.Data.Sqlite;
using Prometheus;

namespace MathTournament.Simulation;

internal static class SimulatorOperationsEndpoints
{
    private static readonly string[] RequiredColumns =
    [
        "tournaments.id", "tournaments.owner", "tournaments.has_projection",
        "teams.tournament", "teams.id", "games.tournament", "games.game", "games.listed", "games.attempt",
        "games.solutions_due", "games.appeals_due", "games.demo_started", "games.solutions_closed",
        "games.appeals_closed", "games.team_sealed", "games.checks_sealed",
        "reservations.tournament", "reservations.game", "reservations.attempt", "reservations.status",
        "reservations.deadline", "reservations.reason",
        "reservation_items.tournament", "reservation_items.game", "reservation_items.attempt",
        "reservation_items.kind", "reservation_items.value",
        "receipts.id", "receipts.tournament", "receipts.envelope", "receipts.status", "receipts.reason",
        "fixtures.tournament", "fixtures.game", "fixtures.attempt", "fixture_facts.tournament", "fixture_facts.game",
        "fixture_facts.attempt", "fixture_facts.anonymous", "fixture_facts.verdict", "fixture_facts.appeal_verdict",
        "fixture_appeals.tournament", "fixture_appeals.team", "fixture_appeals.task",
        "outbox.id", "outbox.destination", "outbox.producer", "outbox.envelope", "outbox.status", "outbox.attempts", "outbox.due",
        "demo_delivery_items.batch", "demo_delivery_items.position", "demo_delivery_items.event_id",
        "demo_delivery_items.status", "demo_delivery_items.attempts", "demo_delivery_items.due",
        "demo_delivery_batches.id", "demo_delivery_batches.tournament", "demo_delivery_batches.game", "demo_delivery_batches.attempt",
        "load_fixtures.tournament", "load_fixtures.game", "load_fixtures.attempt", "load_fixtures.request", "load_fixtures.expectation"
    ];

    internal static void Map(WebApplication app, CollectorRegistry registry)
    {
        var options = app.Services.GetRequiredService<SimulatorSettings>();
        var connectionString = new SqliteConnectionStringBuilder(options.ConnectionString)
        {
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        if (options.Enabled)
        {
            SimulatorMetrics.Meter.CreateObservableGauge("simulator.queue.depth", () =>
                Queues(connectionString).Select(q => new Measurement<long>(q.Count, new KeyValuePair<string, object?>("state", q.Status))));
            SimulatorMetrics.Meter.CreateObservableGauge("simulator.queue.age.seconds", () =>
                Queues(connectionString).Select(q => new Measurement<double>(q.Age, new KeyValuePair<string, object?>("state", q.Status))),
                unit: "s");
        }
        app.MapGet("/health/live", () => TypedResults.Ok(new { status = "live" }));
        app.MapGet("/health/ready", () => Ready(options, connectionString)).Produces(200).Produces(503);
        app.MapGet("/metrics", (HttpRequest request) =>
        {
            if (options.MetricsToken is null)
                return Results.StatusCode(403);
            if (request.Headers.Authorization.Count != 1)
                return Results.Unauthorized();
            try { SimWire.Authorize(request, options.MetricsToken); }
            catch (SimRejection) { return Results.Unauthorized(); }
            return Results.Stream(stream => registry.CollectAndExportAsTextAsync(stream),
                "text/plain; version=0.0.4; charset=utf-8");
        }).Produces(200, contentType: "text/plain").Produces(401).Produces(403);
    }

    private static IResult Ready(SimulatorSettings options, string connectionString)
    {
        if (!options.Enabled)
            return Results.Ok(new { status = "ready", enabled = false });
        try
        {
            using var session = new SimSession(connectionString, write: false);
            if (session.One("PRAGMA user_version", row => row.GetInt32(0)) != SimulatorDb.SchemaVersion)
                return Unready("migrations_pending");
            var columns = session.List("""
                SELECT s.name || '.' || p.name FROM sqlite_schema s JOIN pragma_table_info(s.name) p WHERE s.type='table'
                """, row => row.GetString(0)).ToHashSet(StringComparer.Ordinal);
            if (!RequiredColumns.All(columns.Contains))
                return Unready("schema_incomplete");
            return Results.Ok(new { status = "ready", enabled = true });
        }
        catch (SqliteException)
        {
            return Unready("database_unavailable");
        }
    }

    private static IResult Unready(string reason) => Results.Json(new { status = "unready", reason }, statusCode: 503);

    private static QueueReading[] Queues(string connectionString)
    {
        try
        {
            using var session = new SimSession(connectionString, write: false);
            var queues = session.List("""
                SELECT o.status,count(*),coalesce(max(0,(julianday('now')-min(julianday(json_extract(o.envelope,'$.occurredAt'))))*86400),0)
                FROM outbox o WHERE o.status IN ('pending','dead') GROUP BY o.status
                UNION ALL
                SELECT 'replay_' || i.status,count(*),coalesce(max(0,(julianday('now')-min(julianday(json_extract(o.envelope,'$.occurredAt'))))*86400),0)
                FROM demo_delivery_items i JOIN outbox o ON i.event_id=o.id WHERE i.status IN ('pending','dead') GROUP BY i.status
                UNION ALL
                SELECT 'inbox_' || r.status,count(*),coalesce(max(0,(julianday('now')-min(julianday(json_extract(r.envelope,'$.occurredAt'))))*86400),0)
                FROM receipts r WHERE r.status IN ('pending','quarantine') GROUP BY r.status
                """, row => new QueueReading(row.GetString(0), row.GetInt64(1), row.GetDouble(2)))
                .ToDictionary(x => x.Status, StringComparer.Ordinal);
            return new[] { "pending", "dead", "replay_pending", "replay_dead", "inbox_pending", "inbox_quarantine" }
                .Select(status => queues.GetValueOrDefault(status) ?? new(status, 0, 0)).ToArray();
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    private sealed record QueueReading(string Status, long Count, double Age);
}
