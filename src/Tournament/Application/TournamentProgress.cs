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

        return inbox.Receive(message, async () =>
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

            var outcome = await db.Outcomes.FindAsync([tournament.Id, key], ct);
            if (outcome is not null)
            {
                Rules.Ensure(standings.SequenceEqual(ReadStandings(outcome.Payload)), "result_already_recorded");
                return;
            }

            outcome = new TournamentOutcome(tournament.Id, key, message.Id,
                JsonSerializer.Serialize(standings, TournamentCommands.Json));
            db.Outcomes.Add(outcome);

            if (game is null)
                CompleteTournament(tournament, outcome);
            else
                await CompleteGame(tournament, game, outcome, ct);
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
        if (outcome.Applied || !game.TryComplete())
            return;

        outcome.Applied = true;
        tournament.Revision++;
        if (tournament.Games.All(item => item.Status == GameStatus.Completed) &&
            await db.Outcomes.FindAsync([tournament.Id, TournamentResultKey], ct) is { } winner)
            CompleteTournament(tournament, winner);
    }

    private void CompleteTournament(Tournament tournament, TournamentOutcome outcome)
    {
        if (outcome.Applied || !tournament.TryComplete())
            return;

        outcome.Applied = true;
        tournament.Revision++;
        if (tournament.IsDemo && configuration.GetValue<bool>("Demo:Enabled"))
            outbox.Enqueue(IntegrationPeers.Simulator, TournamentResultMessage.TournamentCompleted,
                tournament.Id, null, ReadStandings(outcome.Payload), outcome.EventId);
    }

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