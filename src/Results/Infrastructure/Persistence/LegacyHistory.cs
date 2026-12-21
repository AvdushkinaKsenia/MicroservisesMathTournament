using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MathTournament.ResultsService.Application.Events;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Infrastructure.Persistence;

internal static class LegacyHistory
{
    // Also repairs installations that already applied NormalizeResultsPersistence.
    public static async Task RestoreAsync(ResultsDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var ids = await db.Tournaments.Where(t => !t.Teams.Any() || t.Games.Any(g =>
            g.Window == null || (g.ScoresReady && g.ScoresSnapshot == null) ||
            (g.SolutionsClosed && !g.Closures.Any(c => c.WindowType == GameClosureTypes.Solutions)) ||
            (g.AppealsClosed && !g.Closures.Any(c => c.WindowType == GameClosureTypes.Appeals))))
            .Select(t => t.TournamentId).ToListAsync(ct);
        foreach (var id in ids)
        {
            var tournament = await db.Tournaments.Include(t => t.Teams).Include(t => t.Games)
                .ThenInclude(g => g.Window).Include(t => t.Games).ThenInclude(g => g.Closures)
                .Include(t => t.Games).ThenInclude(g => g.ScoresSnapshot).AsSplitQuery()
                .SingleAsync(t => t.TournamentId == id, ct);
            var expected = JsonSerializer.Deserialize<string[]>(tournament.ExpectedTeamIdsJson)!.ToHashSet();
            var games = tournament.Games.ToDictionary(g => g.GameId);
            var history = db.InboxMessages.AsNoTracking()
                .Where(m => m.TournamentId == id && m.Status == InboxStatuses.Processed)
                .OrderBy(m => m.Type == "GameStartedForResults" ? 0 : 1)
                .ThenBy(m => m.ProcessedAtUtc).ThenBy(m => m.ReceivedAtUtc).ThenBy(m => m.Id);
            await foreach (var m in history.AsAsyncEnumerable().WithCancellation(ct))
            {
                using var document = JsonDocument.Parse(m.PayloadJson);
                if (!document.RootElement.TryGetProperty("data", out var data)) continue;
                if (m.Type == "TournamentStartedForResults" && tournament.Teams.Count == 0)
                {
                    foreach (var team in data.GetProperty("teams").EnumerateArray())
                    {
                        var key = team.GetProperty("id").GetString()!;
                        if (expected.Contains(key) && team.TryGetProperty("name", out var name) &&
                            !string.IsNullOrWhiteSpace(name.GetString()))
                            tournament.Teams.Add(new TournamentTeamEntity { TournamentId = id,
                                TeamId = key, Name = name.GetString()! });
                    }
                }
                if (m.GameId is null || !games.TryGetValue(m.GameId, out var game)) continue;
                if (m.Type == "GameStartedForResults" && game.Window == null &&
                    data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("solutionsDue", out var solutions) && EventDeadline.TryRead(solutions, out var solutionsDue) &&
                    data.TryGetProperty("appealsDue", out var appeals) && EventDeadline.TryRead(appeals, out var appealsDue))
                    game.Window = new GameWindowEntity { TournamentId = id, GameId = game.GameId,
                        SolutionsDueUtc = solutionsDue.UtcDateTime,
                        AppealsDueUtc = appealsDue.UtcDateTime,
                        CreatedAtUtc = game.CreatedAtUtc };
                if (m.Type == "ScoresReady" && game.ScoresReady && game.ScoresSnapshot == null
                    && game.ScoresSnapshotJson is string raw)
                {
                    using var saved = JsonDocument.Parse(raw);
                    if (ScoresReadySnapshot.Matches(saved.RootElement, data))
                        game.ScoresSnapshot = new ScoresSnapshotEntity { TournamentId = id, GameId = game.GameId,
                            PayloadJson = raw, Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))),
                            SourceEventId = m.Id, ConfirmedAtUtc = m.ProcessedAtUtc ?? m.ReceivedAtUtc };
                }
                var kind = m.Type switch
                {
                    "SolutionsClosed" when game.SolutionsClosed => GameClosureTypes.Solutions,
                    "AppealsClosed" when game.AppealsClosed => GameClosureTypes.Appeals,
                    _ => null
                };
                if (kind != null && game.Window != null && !game.Closures.Any(x => x.WindowType == kind))
                {
                    var due = kind == GameClosureTypes.Solutions ? game.Window.SolutionsDueUtc : game.Window.AppealsDueUtc;
                    if (EventDeadline.TryRead(data, out var deadline) && deadline.UtcDateTime == due)
                        game.Closures.Add(new GameClosureEntity { TournamentId = id, GameId = game.GameId,
                            WindowType = kind, DeadlineUtc = due, SourceEventId = m.Id, ReceivedAtUtc = m.ReceivedAtUtc });
                }
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        await tx.CommitAsync(ct);
    }
}
