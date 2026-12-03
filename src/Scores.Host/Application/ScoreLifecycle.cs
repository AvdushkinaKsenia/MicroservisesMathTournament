using System.Text.Json;
using MathTournament.Contracts;

namespace Scores.Host;

internal readonly record struct Application(bool Waiting, string? Conflict = null, bool Blocking = true)
{
    internal static readonly Application Applied = new(false);
    internal static readonly Application Pending = new(true);
    internal static Application Quarantine(string code, bool blocking = true) => new(false, code, blocking);
}

internal static class ScoreLifecycle
{
    internal static Application Apply(
        ScoresDb db, ScoreContext context, EventEnvelope<JsonElement> message, TimeProvider time)
    {
        if (message.Type == TournamentStartedForScores.MessageType)
        {
            var projection = EventProtocol.Body<TournamentStartedForScores>(message);
            if (context.Projection is { } existing)
                return SameTournament(existing, projection)
                    ? Application.Applied
                    : Application.Quarantine("tournament_projection_conflict");

            context.Tournament = new TournamentRecord
            {
                Id = message.TournamentId,
                Projection = JsonSerializer.Serialize(projection, EventProtocol.Json)
            };
            db.Tournaments.Add(context.Tournament);
            return Application.Applied;
        }

        if (ScoreResults.IsResult(message.Type))
            return ScoreResults.Apply(context, message);

        var tournament = context.Projection;
        if (tournament is null && message.Type != PreparationMessage.ReleaseScoreboard)
            return Application.Pending;
        if (tournament is not null && !tournament.GameIds.Contains(message.GameId!, StringComparer.Ordinal))
            return Application.Quarantine("unknown_game");

        var game = context.Game(message.GameId!);
        if (ScoreFacts.IsFact(message.Type))
            return ScoreFacts.Apply(context, game, message);
        switch (message.Type)
        {
            case PreparationMessage.ReserveScoreboard:
                return Reserve(db, message, tournament!, game, time);
            case PreparationMessage.ReleaseScoreboard:
                var id = EventProtocol.Body<ReleaseReservation>(message).AttemptId;
                if (game.Started?.AttemptId == id)
                    return Application.Quarantine("active_reservation_cannot_be_released", false);
                game.Attempts[id] = new("Released", null);
                Reply(db, message, PreparationMessage.ScoreboardReleased, id, null, time);
                return Application.Applied;
            case GameStartedForScores.MessageType:
                return Start(message, tournament!, game);
            case TournamentResultMessage.SolutionsClosed:
                return Close(message, game, solutions: true);
            case TournamentResultMessage.AppealsClosed:
                return Close(message, game, solutions: false);
            default:
                throw new InvalidOperationException("The event passed protocol validation without a handler.");
        }
    }

    private static Application Reserve(ScoresDb db, EventEnvelope<JsonElement> message,
        TournamentStartedForScores tournament, GameScoreState game, TimeProvider time)
    {
        var request = EventProtocol.Body<ReserveScoreboard>(message);
        if (game.Attempts.TryGetValue(request.AttemptId, out var previous))
        {
            if (previous.Status == "Released")
                return Application.Applied;

            if (!SameRequest(previous.Request!, request))
                return Application.Quarantine("reservation_conflict", game.Started is null);

            var reply = previous.Status == "Rejected"
                ? PreparationMessage.ScoreboardPreparationRejected
                : PreparationMessage.ScoreboardReserved;
            Reply(db, message, reply, request.AttemptId, previous.Reason, time);
            return Application.Applied;
        }

        string? reason = null;
        if (game.Started is not null)
            reason = "game_already_started";
        else if (request.Deadline <= time.GetUtcNow())
            reason = "preparation_expired";
        else if (!SameSet(request.TeamIds, tournament.Teams.Select(x => x.Id)))
            reason = "team_set_mismatch";
        else if (game.Attempts.Values.Any(x => x.Status == "Reserved"))
            return Application.Pending; // An earlier attempt may be awaiting a reordered release.

        game.Attempts.Add(request.AttemptId, new(reason is null ? "Reserved" : "Rejected", request, reason));
        Reply(db, message, reason is null ? PreparationMessage.ScoreboardReserved : PreparationMessage.ScoreboardPreparationRejected,
            request.AttemptId, reason, time);
        return Application.Applied;
    }

    private static Application Start(EventEnvelope<JsonElement> message, TournamentStartedForScores tournament, GameScoreState game)
    {
        var started = EventProtocol.Body<GameStartedForScores>(message);
        if (game.Attempts.TryGetValue(started.AttemptId, out var prior) && prior.Status == "Released")
            return Application.Applied;

        if (game.Started is not null)
            return SameStart(game.Started, started) ? Application.Applied : Application.Quarantine("game_start_conflict", false);
        if (prior is null)
            return Application.Pending;
        if (prior.Status != "Reserved" || !SameSet(prior.Request!.TaskIds, started.Tasks.Select(x => x.Id)))
            return Application.Quarantine("start_does_not_match_reservation");

        game.Started = started;
        game.Attempts[started.AttemptId] = prior with { Status = "Activated" };
        foreach (var team in tournament.Teams)
            game.Cells.Add(team.Id, started.Tasks.ToDictionary(task => task.Id, _ => new ScoreCell(), StringComparer.Ordinal));
        return Application.Applied;
    }

    private static Application Close(EventEnvelope<JsonElement> message, GameScoreState game, bool solutions)
    {
        if (game.Started is null)
            return Application.Pending;

        var due = solutions ? game.Started.SolutionsDue : game.Started.AppealsDue;
        if (EventProtocol.Body<DateTimeOffset>(message) != due)
            return ScoreFacts.Conflict(game, "closure_deadline_mismatch");

        if (solutions)
            game.SolutionsClosed = true;
        else
            game.AppealsClosed = true;
        return Application.Applied;
    }

    internal static bool SameSet(IEnumerable<string> left, IEnumerable<string> right) =>
        left.ToHashSet(StringComparer.Ordinal).SetEquals(right);

    private static bool SameRequest(ReserveScoreboard left, ReserveScoreboard right) =>
        left.Deadline == right.Deadline && SameSet(left.TeamIds, right.TeamIds) && SameSet(left.TaskIds, right.TaskIds);

    private static bool SameStart(GameStartedForScores left, GameStartedForScores right) =>
        left.AttemptId == right.AttemptId && left.SolutionsDue == right.SolutionsDue && left.AppealsDue == right.AppealsDue &&
        left.Tasks.ToHashSet().SetEquals(right.Tasks) && left.Modifiers.Count == right.Modifiers.Count &&
        left.Modifiers.All(x => right.Modifiers.TryGetValue(x.Key, out var value) && x.Value == value);

    private static bool SameTournament(TournamentStartedForScores left, TournamentStartedForScores right) =>
        left.Name == right.Name && left.SeniorJuryId == right.SeniorJuryId &&
        left.GameIds.SequenceEqual(right.GameIds, StringComparer.Ordinal) &&
        SameSet(left.JuryIds, right.JuryIds) && left.Teams.ToHashSet().SetEquals(right.Teams);

    private static void Reply(ScoresDb db, EventEnvelope<JsonElement> cause, string type, string attempt, string? reason, TimeProvider time) =>
        ScoreOutbox.Enqueue(db, "tournament", cause.TournamentId, cause.GameId, cause.Id, type, 1,
            new PreparationReply(attempt, reason), time);
}
