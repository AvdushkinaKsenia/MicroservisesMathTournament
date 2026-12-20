using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Application;

internal sealed class GamePreparation(
    TournamentDb db, WriteTransaction writes, TournamentInbox inbox, TournamentOutbox outbox,
    IntegrationPeers peers, TimeProvider clock, IConfiguration configuration)
{
    internal void Begin(Tournament tournament, string gameId)
    {
        Rules.Ensure(tournament.Status == TournamentStatus.Running, "tournament_not_running");
        var game = tournament.Games.OrderBy(item => item.Position).FirstOrDefault(item => item.Status != GameStatus.Completed);
        Rules.Ensure(game is not null && game.Id == gameId && game.Status == GameStatus.Configured,
            "previous_game_not_completed_or_wrong_order");
        var previous = game.CurrentAttempt();
        Rules.Ensure(previous is null || previous.Phase == PreparationPhase.Compensated,
            "game_preparation_in_progress");
        Rules.Ensure(HasCompatibleScoring(game), "incompatible_game_scoring");
        Rules.Ensure(peers.Find(IntegrationPeers.Scores) is not null && peers.Find(IntegrationPeers.Forms) is not null,
            "game_preparation_peers_required", 503);

        Rules.Ensure(peers.Find(IntegrationPeers.Simulator) is null || tournament.IsDemo,
            "demo_provider_requires_demo_tournament");

        var deadline = clock.GetUtcNow().AddSeconds(Math.Clamp(
            configuration.GetValue("TournamentIntegration:PreparationTimeoutSeconds", 15), 1, 120));
        var attempt = new PreparationAttempt
        {
            Id = Guid.NewGuid().ToString("N"),
            TournamentId = tournament.Id,
            GameId = game.Id,
            Number = (previous?.Number ?? 0) + 1,
            StartedAt = clock.GetUtcNow(),
            DeadlineUnixMs = deadline.ToUnixTimeMilliseconds()
        };
        game.Attempts.Add(attempt);
        Send(attempt, IntegrationPeers.Scores, PreparationMessage.ReserveScoreboard,
            new ReserveScoreboard(attempt.Id, attempt.Deadline(), TeamIds(tournament), TaskIds(game)), attempt.Id, version: 2);
    }

    internal Task Receive(EventEnvelope<JsonElement> message, string authorization, CancellationToken ct)
    {
        var (resource, kind) = Decode(message.Type);
        var destination = resource == PreparationResource.Scoreboard ? IntegrationPeers.Scores : IntegrationPeers.Forms;
        Rules.Ensure(peers.Find(destination)?.Accepts(message.Producer, authorization) == true,
            "integration_authentication_required", 401);
        Rules.Ensure(message.Version == 1 && Guid.TryParseExact(message.Id, "N", out _) &&
            Rules.Id(message.TournamentId) && Rules.Id(message.GameId) &&
            message.CorrelationId == message.TournamentId && message.OccurredAt != default,
            "invalid_preparation_envelope", 400);
        var reply = ReadReply(message.Data);
        return inbox.Receive(message, async () =>
        {
            var tournament = await db.Aggregates.SingleOrDefaultAsync(item => item.Id == message.TournamentId, ct);
            var game = tournament?.Games.SingleOrDefault(item => item.Id == message.GameId);
            var attempt = game?.CurrentAttempt();
            if (tournament is not null && game is not null && attempt?.Id == reply.AttemptId)
                Apply(tournament, game, attempt, resource, kind, message.Id);
        }, ct);
    }

    internal async Task Expire(CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var due = await db.Preparations.AsNoTracking()
            .Where(item => (item.Phase == PreparationPhase.Scoreboard || item.Phase == PreparationPhase.Forms) &&
                item.DeadlineUnixMs <= now)
            .OrderBy(item => item.DeadlineUnixMs).Take(32)
            .Select(item => new { item.TournamentId, item.GameId, item.Id }).ToListAsync(ct);
        if (due.Count == 0) return;

        await writes.Run(async () =>
        {
            foreach (var item in due)
            {
                var tournament = await db.Aggregates.SingleOrDefaultAsync(value => value.Id == item.TournamentId, ct);
                var attempt = tournament?.Games.SingleOrDefault(game => game.Id == item.GameId)?.CurrentAttempt();
                if (tournament is not null && attempt?.Id == item.Id && attempt.HasExpired(clock.GetUtcNow()))
                    Compensate(tournament, attempt, "preparation_timeout", attempt.Id);
            }

            return true;
        }, ct);
    }

    private void Apply(Tournament tournament, Game game, PreparationAttempt attempt,
        PreparationResource resource, ReplyKind kind, string cause)
    {
        if (attempt.HasExpired(clock.GetUtcNow()))
            Compensate(tournament, attempt, "preparation_timeout", cause);

        if (kind == ReplyKind.Released)
        {
            if (attempt.ReceiveRelease(resource))
            {
                if (attempt.Phase == PreparationPhase.Compensated)
                    attempt.FinishedAt = clock.GetUtcNow();
                tournament.Revision++;
            }
            return;
        }

        var expectedPhase = resource == PreparationResource.Scoreboard ? PreparationPhase.Scoreboard : PreparationPhase.Forms;
        if (attempt.Phase != expectedPhase)
            return;

        if (kind == ReplyKind.Rejected)
        {
            Compensate(tournament, attempt,
                resource == PreparationResource.Scoreboard ? "scoreboard_preparation_rejected" : "forms_preparation_rejected", cause);
            return;
        }

        if (resource == PreparationResource.Scoreboard)
        {
            attempt.WaitForForms();
            tournament.Revision++;
            Send(attempt, IntegrationPeers.Forms, PreparationMessage.ReserveForms,
                new ReserveForms(attempt.Id, attempt.Deadline(), TeamIds(tournament), TaskIds(game), FormTypes(game)), cause, version: 2);
            return;
        }

        if (!HasCompatibleScoring(game))
        {
            Compensate(tournament, attempt, "incompatible_game_scoring", cause);
            return;
        }

        attempt.Succeed();
        attempt.FinishedAt = clock.GetUtcNow();
        game.Start(clock.GetUtcNow());
        tournament.Revision++;
        EmitStarted(game, attempt, cause);
    }

    private void Compensate(Tournament tournament, PreparationAttempt attempt, string reason, string cause)
    {
        attempt.BeginCompensation(reason);
        tournament.Revision++;
        var release = new ReleaseReservation(attempt.Id);
        Send(attempt, IntegrationPeers.Scores, PreparationMessage.ReleaseScoreboard, release, cause);
        Send(attempt, IntegrationPeers.Forms, PreparationMessage.ReleaseForms, release, cause);
    }

    private void EmitStarted(Game game, PreparationAttempt attempt, string cause)
    {
        var solutions = game.SolutionsDue!.Value;
        var appeals = game.AppealsDue!.Value;
        Send(attempt, IntegrationPeers.Scores, GameStartedForScores.MessageType,
            new GameStartedForScores(attempt.Id, solutions, appeals,
                game.Tasks.OrderBy(task => task.Position)
                    .Select(task => new TaskScoreRule(task.Id, task.Correct, task.Incorrect)).ToArray(),
                game.Modifiers.ToDictionary(form => form.Id, form => form.Value)), cause);
        Send(attempt, IntegrationPeers.Results, GameStartedForResults.MessageType,
            new GameStartedForResults(solutions, appeals), cause);

        if (configuration.GetValue<bool>("Demo:Enabled") && peers.Find(IntegrationPeers.Simulator) is not null)
            Send(attempt, IntegrationPeers.Forms, GameStartedForSimulator.MessageType,
                new GameStartedForSimulator(attempt.Id, solutions, appeals, TaskIds(game), FormTypes(game)), cause);
        else
            Send(attempt, IntegrationPeers.Forms, GameStartedForForms.MessageType,
                new GameStartedForForms(attempt.Id, solutions, appeals), cause);
    }

    private void Send<T>(PreparationAttempt attempt, string destination, string type, T data, string cause, int version = 1) =>
        outbox.Enqueue(destination, type, attempt.TournamentId, attempt.GameId, data, cause, version);

    private static bool HasCompatibleScoring(Game game) =>
        game.Tasks.All(task => Rules.AnswerValue(task.Correct) && Rules.AnswerValue(task.Incorrect)) &&
        game.Modifiers.All(modifier => Rules.FormMultiplier(modifier.Value));

    private static string[] TeamIds(Tournament tournament) =>
        tournament.Teams.Select(team => team.Id).Order(StringComparer.Ordinal).ToArray();

    private static string[] TaskIds(Game game) =>
        game.Tasks.OrderBy(task => task.Position).Select(task => task.Id).ToArray();

    private static string[] FormTypes(Game game) =>
        game.Modifiers.Select(form => form.Id).Order(StringComparer.Ordinal).ToArray();

    private static PreparationReply ReadReply(JsonElement data)
    {
        try
        {
            var reply = data.Deserialize<PreparationReply>(TournamentCommands.Json);
            Rules.Ensure(reply is not null && Guid.TryParseExact(reply.AttemptId, "N", out _) &&
                (reply.Reason?.Length ?? 0) <= 120, "invalid_preparation_reply", 400);
            return reply;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new RuleViolation("invalid_preparation_reply", 400);
        }
    }

    private static (PreparationResource Resource, ReplyKind Kind) Decode(string? type) => type switch
    {
        PreparationMessage.ScoreboardReserved => (PreparationResource.Scoreboard, ReplyKind.Reserved),
        PreparationMessage.ScoreboardPreparationRejected => (PreparationResource.Scoreboard, ReplyKind.Rejected),
        PreparationMessage.ScoreboardReleased => (PreparationResource.Scoreboard, ReplyKind.Released),
        PreparationMessage.FormsReserved => (PreparationResource.Forms, ReplyKind.Reserved),
        PreparationMessage.FormsPreparationRejected => (PreparationResource.Forms, ReplyKind.Rejected),
        PreparationMessage.FormsReleased => (PreparationResource.Forms, ReplyKind.Released),
        _ => throw new RuleViolation("unsupported_preparation_reply", 400)
    };

    private enum ReplyKind { Reserved, Rejected, Released }
}