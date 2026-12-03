using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.TournamentService.Application;

namespace MathTournament.TournamentService.Infrastructure;

internal sealed class TournamentOutbox(TournamentDb db, TimeProvider clock)
{
    internal void Enqueue<T>(string destination, string type, string tournamentId, string? gameId,
        T data, string causationId, int version = 1)
    {
        var now = clock.GetUtcNow();
        var id = Guid.NewGuid().ToString("N");
        var envelope = new EventEnvelope<T>(id, version, type, "tournament", tournamentId, gameId,
            now, tournamentId, causationId, data);
        db.Outbox.Add(new OutboxMessage(id, tournamentId, destination,
            JsonSerializer.Serialize(envelope, TournamentCommands.Json), now));
    }
}