using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Application;

internal sealed class TournamentProgress(
    TournamentDb db, WriteTransaction writes, TournamentInbox inbox,
    TournamentOutbox outbox, IntegrationPeers peers, TimeProvider clock, IConfiguration configuration)
{
    private const string TournamentResultKey = "";

    internal Task Receive(EventEnvelope<JsonElement> message, string authorization, CancellationToken ct)
    {
        Rules.Ensure(peers.Find(IntegrationPeers.Results)?.Accepts(message.Producer, authorization) == true,
            "integration_authentication_required", 401);
        var isGame = message.Type == TournamentResultMessage.GameFinalized;
        Rules.Ensure((isGame || message.Type == TournamentResultMessage.WinnerDetermined) && message.Version == 1 &&
            Guid.TryParseExact(message.Id, "N", out _) && Rules.Id(message.TournamentId) &&
            (isGame ? Rules.Id(message.GameId) : message.GameId is null) &&
            message.CorrelationId == message.TournamentId && message.OccurredAt != default,
            "invalid_result_envelope", 400);
        var standings = ReadStandings(message.Data);

        return inbox.ReceiveWithDecision(message, async receipt =>
        {
            var tournament = await db.Aggregates.SingleOrDefaultAsync(item => item.Id == message.TournamentId, ct);
            Rules.Ensure(tournament is not null, "tournament_not_found", 404);
            Rules.Ensure(tournament.Status is TournamentStatus.Running or TournamentStatus.Completed,
                "tournament_not_running");
            Rules.Ensure(standings.Length == tournament.Teams.Count &&
                standings.Select(row => row.TeamId).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(tournament.Teams.Select(team => team.Id)),
                "incomplete_result_teams");
            var key = message.GameId ?? TournamentResultKey;
            var game = isGame ? tournament.Games.SingleOrDefault(item => item.Id == key) : null;

            if (isGame)
            {
                Rules.Ensure(game is not null, "game_not_found", 404);
                Rules.Ensure(game.Status != GameStatus.Configured, "game_not_started");
            }

            if (isGame && !WinnerPoints.HasPlacePoints(standings))
                return "official_game_points_mismatch";
            if (!isGame && !WinnerPoints.TryNormalize(standings, out standings))
                return "official_winner_points_mismatch";
            if (!WinnerPoints.HasConsistentPlaces(standings))
                return "official_place_mismatch";
            if (!isGame && AllGamesCompleted(tournament) && !await MatchesGameTotals(tournament, standings, ct))
                return "official_total_mismatch";

            var outcome = await db.Outcomes.FindAsync([tournament.Id, key], ct);
            if (outcome is not null)
            {
                var accepted = ReadStandings(outcome.Payload);
                if (isGame ? standings.SequenceEqual(accepted)
                    : standings.SequenceEqual(WinnerPoints.Normalize(accepted)))
                {
                    if (!isGame && !outcome.Applied)
                        receipt.OriginalEventId = outcome.EventId;
                    return null;
                }

                db.ResultConflicts.Add(new ResultConflict
                {
                    TournamentId = tournament.Id, GameKey = key, AcceptedEventId = outcome.EventId,
                    IncomingEventId = message.Id, IncomingPayload = message.Data.GetRawText(),
                    DetectedAt = clock.GetUtcNow()
                });
                return "result_already_recorded";
            }

            outcome = new TournamentOutcome(tournament.Id, key, message.Id,
                JsonSerializer.Serialize(standings, TournamentCommands.Json));
            db.Outcomes.Add(outcome);

            if (game is null)
                await CompleteTournament(tournament, outcome, ct);
            else
                await CompleteGame(tournament, game, outcome, ct);
            return null;
        }, ct);
    }

    internal Task<bool> KeepAcceptedResult(long id, string actor, string reason, CancellationToken ct)
    {
        Rules.Ensure(Rules.Text(reason, 400), "operation_reason_required", 400);
        return writes.Run(async () =>
        {
            var conflict = await db.ResultConflicts.FindAsync([id], ct);
            Rules.Ensure(conflict is not null, "result_conflict_not_found", 404);
            if (conflict.ResolvedAt is not null)
            {
                Rules.Ensure(conflict.ResolvedBy == actor && conflict.ResolutionReason == reason,
                    "result_conflict_already_resolved");
                return true;
            }

            conflict.ResolvedAt = clock.GetUtcNow();
            conflict.ResolvedBy = actor;
            conflict.ResolutionReason = reason;
            // Keep the audit and all resulting state transitions in the same transaction.
            await db.SaveChangesAsync(ct);
            var outcome = await db.Outcomes.FindAsync([conflict.TournamentId, conflict.GameKey], ct);
            // A rejected deferred winner may already have been replaced. Resolving its
            // historical conflict must not apply a different accepted event.
            if (outcome is null || outcome.EventId != conflict.AcceptedEventId)
                return true;
            var tournament = await db.Aggregates.SingleAsync(item => item.Id == conflict.TournamentId, ct);
            if (conflict.GameKey == TournamentResultKey)
                await CompleteTournament(tournament, outcome, ct);
            else
                await CompleteGame(tournament, tournament.Games.Single(game => game.Id == conflict.GameKey), outcome, ct);
            return true;
        }, ct);
    }

    internal async Task CloseDueWindows(CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var due = await db.Set<Game>().AsNoTracking()
            .Where(item => item.Status == GameStatus.Running &&
                (!item.SolutionsClosed && item.SolutionsDueUnixMs <= now ||
                 !item.AppealsClosed && item.AppealsDueUnixMs <= now))
            .OrderBy(item => item.TournamentId).ThenBy(item => item.Position).Take(32)
            .Select(item => new { item.TournamentId, item.Id }).ToListAsync(ct);
        if (due.Count == 0) return;

        await writes.Run(async () =>
        {
            foreach (var item in due)
            {
                var tournament = await db.Aggregates.SingleAsync(value => value.Id == item.TournamentId, ct);
                var game = tournament.Games.Single(value => value.Id == item.Id);
                if (game.Status != GameStatus.Running) continue;

                var attempt = game.CurrentAttempt();
                var cause = attempt?.Id ?? Guid.NewGuid().ToString("N");
                if (game.CloseSolutions(now))
                    EmitWindowClosed(tournament, game, TournamentResultMessage.SolutionsClosed, game.SolutionsDue!.Value, cause);
                if (game.CloseAppeals(now))
                    EmitWindowClosed(tournament, game, TournamentResultMessage.AppealsClosed, game.AppealsDue!.Value, cause);

                if (game.SolutionsClosed && game.AppealsClosed &&
                    await db.Outcomes.FindAsync([tournament.Id, game.Id], ct) is { } outcome)
                    await CompleteGame(tournament, game, outcome, ct);
            }

            return true;
        }, ct);
    }

    private void EmitWindowClosed(Tournament tournament, Game game, string type, DateTimeOffset deadline, string cause)
    {
        tournament.Revision++;
        outbox.Enqueue(IntegrationPeers.Scores, type, tournament.Id, game.Id, deadline, cause);
        outbox.Enqueue(IntegrationPeers.Results, type, tournament.Id, game.Id, deadline, cause);
        if (tournament.IsDemo && configuration.GetValue<bool>("Demo:Enabled"))
            outbox.Enqueue(IntegrationPeers.Simulator, type, tournament.Id, game.Id, deadline, cause);
    }

    private async Task CompleteGame(Tournament tournament, Game game, TournamentOutcome outcome, CancellationToken ct)
    {
        if (outcome.Applied || await HasUnresolvedConflict(outcome, ct) || !game.TryComplete())
            return;

        outcome.Applied = true;
        tournament.Revision++;
        if (tournament.Games.All(item => item.Status == GameStatus.Completed) &&
            await db.Outcomes.FindAsync([tournament.Id, TournamentResultKey], ct) is { } winner)
            await CompleteTournament(tournament, winner, ct);
    }

    private async Task CompleteTournament(Tournament tournament, TournamentOutcome outcome, CancellationToken ct)
    {
        if (outcome.Applied || !AllGamesCompleted(tournament))
            return;

        // A winner may arrive before the last official game. Do not trust its totals
        // until every accepted game result is available, including tracked changes.
        var rows = ReadStandings(outcome.Payload);
        var rejection = !WinnerPoints.TryNormalize(rows, out rows) ? "official_winner_points_mismatch"
            : !WinnerPoints.HasConsistentPlaces(rows) ? "official_place_mismatch"
            : !await MatchesGameTotals(tournament, rows, ct) ? "official_total_mismatch" : null;
        if (rejection is not null)
        {
            var receipt = await db.Inbox.FindAsync([outcome.EventId], ct);
            if (receipt is not null)
                receipt.RejectionCode = rejection;
            db.Outcomes.Remove(outcome);
            var replacement = await FindConfirmedWinner(tournament, outcome.EventId, ct);
            if (replacement is null)
                return;

            // Free the aggregate key inside the same write transaction.
            await db.SaveChangesAsync(ct);
            db.Outcomes.Add(replacement);
            outcome = replacement;
        }

        // With all games confirmed the totals, places and points uniquely determine
        // the winner table. Discard only alternatives disproved by those facts.
        var alternatives = await db.ResultConflicts.Where(c => c.TournamentId == tournament.Id &&
            c.GameKey == TournamentResultKey && c.AcceptedEventId == outcome.EventId && c.ResolvedAt == null)
            .ToListAsync(ct);
        var confirmed = WinnerPoints.Normalize(ReadStandings(outcome.Payload));
        foreach (var alternative in alternatives)
        {
            var other = ReadStandings(alternative.IncomingPayload);
            if (WinnerPoints.TryNormalize(other, out other) && WinnerPoints.HasConsistentPlaces(other) &&
                other.SequenceEqual(confirmed))
                continue;

            alternative.ResolvedAt = clock.GetUtcNow();
            alternative.ResolvedBy = "system";
            alternative.ResolutionReason = "Accepted winner confirmed against all official games.";
        }
        if (alternatives.Any(c => c.ResolvedAt == null) || !tournament.TryComplete())
            return;

        outcome.Applied = true;
        tournament.Revision++;
        if (tournament.IsDemo && configuration.GetValue<bool>("Demo:Enabled"))
            outbox.Enqueue(IntegrationPeers.Simulator, TournamentResultMessage.TournamentCompleted,
                tournament.Id, null, ReadStandings(outcome.Payload), outcome.EventId);
    }

    private async Task<TournamentOutcome?> FindConfirmedWinner(Tournament tournament, string rejectedId, CancellationToken ct)
    {
        var candidates = await db.ResultConflicts.Where(c => c.TournamentId == tournament.Id &&
            c.GameKey == TournamentResultKey && c.AcceptedEventId == rejectedId && c.ResolvedAt == null)
            .OrderBy(c => c.Id).ToListAsync(ct);
        TournamentOutcome? replacement = null;
        Standing[]? confirmed = null;
        foreach (var candidate in candidates)
        {
            var rows = ReadStandings(candidate.IncomingPayload);
            if (!WinnerPoints.TryNormalize(rows, out rows) || !WinnerPoints.HasConsistentPlaces(rows) ||
                (confirmed is null ? !await MatchesGameTotals(tournament, rows, ct) : !rows.SequenceEqual(confirmed)))
                continue;

            var receipt = await db.Inbox.FindAsync([candidate.IncomingEventId], ct);
            if (receipt?.RejectionCode != "result_already_recorded")
                continue;

            receipt.RejectionCode = null;
            candidate.ResolvedAt = clock.GetUtcNow();
            candidate.ResolvedBy = "system";
            candidate.ResolutionReason = "Deferred winner confirmed against all official games.";
            confirmed ??= rows;
            replacement ??= new TournamentOutcome(tournament.Id, TournamentResultKey, candidate.IncomingEventId,
                JsonSerializer.Serialize(rows, TournamentCommands.Json));
        }
        return replacement;
    }

    private static bool AllGamesCompleted(Tournament tournament) =>
        tournament.Games.Count > 0 && tournament.Games.All(game => game.Status == GameStatus.Completed);

    private async Task<bool> MatchesGameTotals(Tournament tournament, Standing[] standings, CancellationToken ct)
    {
        var totals = tournament.Teams.ToDictionary(team => team.Id, _ => 0m, StringComparer.Ordinal);
        foreach (var game in tournament.Games)
        {
            var outcome = await db.Outcomes.FindAsync([tournament.Id, game.Id], ct);
            if (outcome is not { Applied: true })
                return false;
            foreach (var row in ReadStandings(outcome.Payload))
                totals[row.TeamId] += row.Points;
        }
        return standings.All(row => totals[row.TeamId] == row.Score);
    }

    private Task<bool> HasUnresolvedConflict(TournamentOutcome outcome, CancellationToken ct) =>
        db.ResultConflicts.AnyAsync(item => item.TournamentId == outcome.TournamentId &&
            item.GameKey == outcome.GameKey && item.AcceptedEventId == outcome.EventId && item.ResolvedAt == null, ct);

    private static Standing[] ReadStandings(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return ReadStandings(document.RootElement);
    }

    private static Standing[] ReadStandings(JsonElement data)
    {
        try
        {
            var standings = data.Deserialize<Standing?[]>(TournamentCommands.Json);
            Rules.Ensure(standings is { Length: >= 2 and <= 128 } &&
                standings.All(row => row is not null && Rules.Id(row.TeamId) && row.Place >= 1 && row.Place <= standings.Length) &&
                standings.Any(row => row!.Place == 1) &&
                standings.Select(row => row!.TeamId).Distinct(StringComparer.Ordinal).Count() == standings.Length,
                "invalid_standings", 400);
            return standings.Select(row => row!).OrderBy(row => row.TeamId, StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new RuleViolation("invalid_standings", 400);
        }
    }
}
