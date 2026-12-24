namespace MathTournament.Simulation;

internal sealed record DemoDeliveryRequest(string CommandId, string[] EventIds);
internal sealed record DemoDeliveryEvent(string Id, string Type, int? Revision, string Status);
internal sealed record DemoBatchItem(string Id, string Status, int Attempts);

internal sealed class DemoDeliveryQueue(SimulatorDb db, SimulatorSettings settings)
{
    private const string EventQuery = """
        SELECT id, json_extract(envelope,'$.type'), json_extract(envelope,'$.data.revision'), status
        FROM outbox
        WHERE destination='scores' AND json_extract(envelope,'$.tournamentId')=$t AND json_extract(envelope,'$.gameId')=$g
        ORDER BY rowid
        """;

    internal IReadOnlyList<DemoDeliveryEvent> Events(string tournament, string game, string attempt)
    {
        using var session = db.Open();
        return ReadEvents(session, RequireScope(session, tournament, game, attempt));
    }

    internal void Enqueue(string tournament, string game, string attempt, DemoDeliveryRequest request)
    {
        SimWire.Require(EventId(request.CommandId) && SimWire.Keys(request.EventIds, 1, 1024) &&
            request.EventIds.All(EventId), "invalid_delivery_command");
        using var session = db.Open(write: true);
        var scope = RequireScope(session, tournament, game, attempt);
        var commandArgs = new[] { ("id", (object?)request.CommandId) };
        var current = session.One("""
            SELECT tournament,game,attempt FROM demo_delivery_batches WHERE id=$id
            """, r => new BatchScope(r.GetString(0), r.GetString(1), r.GetString(2)), commandArgs);
        if (current is not null)
        {
            SimWire.Require(current == new BatchScope(tournament, game, attempt) &&
                ReadBatch(session, request.CommandId).Select(e => e.Id).SequenceEqual(request.EventIds, StringComparer.Ordinal),
                "delivery_command_conflict", 409);
            return;
        }

        var available = ReadEvents(session, scope).Where(e =>
            e.Status == "sent" || (settings.ManualScoresDelivery && e.Status == "pending"))
            .Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        SimWire.Require(request.EventIds.All(available.Contains), "event_not_eligible_for_demo_delivery", 409);
        session.Exec("""
            INSERT INTO demo_delivery_batches(id,tournament,game,attempt) VALUES($id,$t,$g,$a)
            """, [..scope, ("id", request.CommandId)]);
        foreach (var (eventId, position) in request.EventIds.Select((id, position) => (id, position)))
            session.Exec("""
                INSERT INTO demo_delivery_items(batch,position,event_id) VALUES($id,$position,$event)
                """, ("id", request.CommandId), ("position", position), ("event", eventId));
        session.Commit();
    }

    internal IReadOnlyList<DemoBatchItem> Batch(string tournament, string game, string attempt, string command)
    {
        SimWire.Require(EventId(command), "invalid_delivery_command");
        using var session = db.Open();
        var scope = RequireScope(session, tournament, game, attempt);
        SimWire.Require(session.One("""
            SELECT COUNT(*) FROM demo_delivery_batches WHERE id=$id AND tournament=$t AND game=$g AND attempt=$a
            """, r => r.GetInt64(0), [..scope, ("id", command)]) == 1, "delivery_command_not_found", 404);
        return ReadBatch(session, command);
    }

    private static DemoDeliveryEvent[] ReadEvents(SimSession session, (string Key, object? Value)[] scope) =>
        session.List(EventQuery, r => new DemoDeliveryEvent(r.GetString(0), r.GetString(1),
            r.IsDBNull(2) ? null : r.GetInt32(2), r.GetString(3)), scope.Where(x => x.Key != "a").ToArray());

    private static DemoBatchItem[] ReadBatch(SimSession session, string command) => session.List("""
        SELECT event_id,status,attempts FROM demo_delivery_items WHERE batch=$id ORDER BY position
        """, r => new DemoBatchItem(r.GetString(0), r.GetString(1), r.GetInt32(2)), ("id", command));

    private static (string Key, object? Value)[] RequireScope(SimSession session, string tournament, string game, string attempt)
    {
        SimWire.Require(SimWire.Key(tournament) && SimWire.Key(game) && SimWire.Key(attempt), "invalid_delivery_scope");
        (string Key, object? Value)[] scope = [("t", tournament), ("g", game), ("a", attempt)];
        SimWire.Require(session.One("""
            SELECT COUNT(*) FROM games WHERE tournament=$t AND game=$g AND attempt=$a AND demo_started=1
            """, r => r.GetInt64(0), scope) == 1, "demo_attempt_not_found", 404);
        return scope;
    }

    private static bool EventId(string? value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty;

    private sealed record BatchScope(string Tournament, string Game, string Attempt);
}
