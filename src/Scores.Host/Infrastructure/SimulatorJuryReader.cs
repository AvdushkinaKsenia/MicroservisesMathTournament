using Microsoft.EntityFrameworkCore;

namespace Scores.Host;

internal sealed record SimulatorJuryContext(IReadOnlyList<string> JuryIds, string SeniorJuryId);

internal sealed class SimulatorJuryReader(IDbContextFactory<ScoresDb> factory)
{
    internal async Task<SimulatorJuryContext?> ReadAsync(string tournament, string game, string attempt, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var senior = await (from match in db.Games.AsNoTracking()
                            join cup in db.Tournaments.AsNoTracking() on match.TournamentId equals cup.Id
                            where match.TournamentId == tournament && match.GameId == game && match.AttemptId == attempt
                            select cup.SeniorJuryId).SingleOrDefaultAsync(ct);
        if (senior is null)
            return null;

        var ids = await db.Set<JuryRow>().AsNoTracking().Where(x => x.TournamentId == tournament)
            .OrderBy(x => x.JuryId).Select(x => x.JuryId).ToArrayAsync(ct);
        return new(ids, senior);
    }
}
