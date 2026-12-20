using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Api;

internal static class Diagnostics
{
    private static readonly Meter Meter = new("MathTournament.Tournament");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("tournament.http.duration", "s");
    private static readonly Series Http = new(), Registration = new(), Preparation = new();
    private static long errors;

    private sealed class Series
    {
        private long count, ticks;
        internal void Record(TimeSpan duration)
        {
            Interlocked.Increment(ref count);
            Interlocked.Add(ref ticks, duration.Ticks);
        }
        internal void Append(StringBuilder text, string name)
        {
            text.AppendLine($"tournament_{name}_seconds_count {Interlocked.Read(ref count)}");
            text.AppendLine(FormattableString.Invariant(
                $"tournament_{name}_seconds_sum {TimeSpan.FromTicks(Interlocked.Read(ref ticks)).TotalSeconds}"));
        }
    }

    internal static void MapDiagnostics(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var start = Stopwatch.GetTimestamp();
            var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            await next();
            var elapsed = Stopwatch.GetElapsedTime(start);
            Http.Record(elapsed);
            if (http.Response.StatusCode >= 400) Interlocked.Increment(ref errors);
            var operation = "other";
            if (HttpMethods.IsPost(http.Request.Method))
            {
                if (route == "/tournaments/{id}/teams")
                {
                    Registration.Record(elapsed);
                    operation = "register";
                }
                if (route == "/tournaments/{id}/games/{gameId}/start")
                {
                    Preparation.Record(elapsed);
                    operation = "prepare";
                }
            }
            Latency.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("operation", operation));
        });
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", Ready);
        app.MapGet("/metrics", Metrics).RequireAuthorization(TournamentIdentity.Operator);
    }

    private static async Task<IResult> Ready(TournamentDb db, CancellationToken ct)
    {
        try
        {
            if (!(await db.Database.GetPendingMigrationsAsync(ct)).Any())
            {
                await db.Database.ExecuteSqlRawAsync("""
                    SELECT t.Id, g.Id, a.StartedAt, e.Revision, o.Id, i.Id, r.Id, m.Id, s.Reference,
                        f.Id, j.Id, d.Destination, p.Id, c.Actor, x.Id, w.GameKey
                    FROM tournaments t, games g, game_preparations a, team_edits e, outbox o, inbox i,
                        registrations r, teams m, tasks s, form_modifiers f, jury_members j, delivery_pauses d,
                        outbox_operations p, command_receipts c, result_conflicts x, tournament_outcomes w LIMIT 0
                    """, ct);
                return Results.Ok(new { status = "ready" });
            }
        }
        catch (System.Data.Common.DbException) { }
        return Results.StatusCode(503);
    }

    private static async Task<IResult> Metrics(HttpContext http, TournamentDb db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var text = new StringBuilder();
        Http.Append(text, "http");
        Registration.Append(text, "registration");
        Preparation.Append(text, "preparation_request");
        text.AppendLine($"tournament_http_errors_total {Interlocked.Read(ref errors)}");
        await db.Database.OpenConnectionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            SELECT count(*) saga_started_total,
                count(*) FILTER (WHERE Phase='Succeeded') saga_succeeded_total,
                count(*) FILTER (WHERE Phase='Compensated') saga_compensated_total,
                count(*) FILTER (WHERE StartedAt IS NOT NULL AND FinishedAt IS NOT NULL) saga_seconds_count,
                coalesce(sum((julianday(FinishedAt)-julianday(StartedAt))*86400),0) saga_seconds_sum,
                (SELECT count(*) FROM result_conflicts WHERE ResolvedAt IS NULL) quarantine
            FROM game_preparations
            """;
        await AppendRow();
        command.CommandText = """
            SELECT count(*) FILTER (WHERE SentAt IS NULL AND DeadLetteredAt IS NULL) outbox_pending,
                count(*) FILTER (WHERE DeadLetteredAt IS NOT NULL) dead_letter,
                coalesce(sum(max(0,Attempts-1)+CASE WHEN SentAt IS NOT NULL AND Attempts>0 THEN 1 ELSE 0 END),0) outbox_retries_total,
                max(0,coalesce((julianday('now')-min(julianday(OccurredAt))
                    FILTER (WHERE SentAt IS NULL AND DeadLetteredAt IS NULL))*86400,0)) outbox_oldest_seconds
            FROM outbox
            """;
        await AppendRow();
        return Results.Text(text.ToString(), "text/plain; version=0.0.4; charset=utf-8");

        async Task AppendRow()
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            for (var i = 0; i < reader.FieldCount; i++)
                text.AppendLine($"tournament_{reader.GetName(i)} {Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)}");
        }
    }
}
