using System.Text.Json;
using MathTournament.Contracts;

namespace Scores.Host;

internal static class ScoreFacts
{
    internal static bool IsFact(string type) => type is ScoresMessage.SolutionBound or ScoresMessage.VerdictRecorded
        or ScoresMessage.TeamSealed or ScoresMessage.ChecksSealed;

    internal static Application Apply(IScoreContext context, GameScoreState game, EventEnvelope<JsonElement> message)
    {
        if (game.Started is null)
            return Application.Pending;

        return message.Type switch
        {
            ScoresMessage.SolutionBound => Bind(game, EventProtocol.Body<SolutionBinding>(message)),
            ScoresMessage.VerdictRecorded => Verdict(context, game, message, EventProtocol.Body<CheckingVerdict>(message)),
            ScoresMessage.TeamSealed => SealTeam(game, message),
            ScoresMessage.ChecksSealed => SealChecks(game, message),
            _ => throw new InvalidOperationException("Unsupported Scores fact.")
        };
    }

    private static Application Bind(GameScoreState game, SolutionBinding binding)
    {
        if (game.Bindings.TryGetValue(binding.AnonymousId, out var prior))
            return prior == binding ? Application.Applied : Conflict(game, "binding_conflict");
        if (game.Ready)
            return Conflict(game, "binding_after_ready");
        if (game.TeamManifest is not null && !game.TeamManifest.Ids.Contains(binding.AnonymousId))
            return Conflict(game, "binding_not_in_team_manifest");
        if (!game.Cells.TryGetValue(binding.TeamId, out var tasks) || !tasks.ContainsKey(binding.TaskId) ||
            !game.Started!.Modifiers.ContainsKey(binding.FormType))
            return Conflict(game, "binding_outside_scoreboard");
        if (game.Bindings.Values.Any(x => x.TeamId == binding.TeamId && x.TaskId == binding.TaskId))
            return Conflict(game, "task_already_bound");

        game.Bindings.Add(binding.AnonymousId, binding);
        return Application.Applied;
    }

    private static Application Verdict(IScoreContext context, GameScoreState game, EventEnvelope<JsonElement> message,
        CheckingVerdict verdict)
    {
        var tournament = context.Projection!;
        if (!ScoringRules.IsAuthorized(tournament, verdict))
            return Conflict(game, "jury_authority_invalid");

        var revisions = game.Verdicts.GetValueOrDefault(verdict.AnonymousId);
        if (revisions is not null && revisions.TryGetValue(verdict.Revision, out var prior))
        {
            if (prior.Value != verdict)
                return context.WasSuperseded(message.GameId!, verdict) ? Application.Skip : Conflict(game, "verdict_conflict");
            if (!game.Ready)
                game.VerdictAliases.Add(message.Id, prior.EventId);
            ScoreMetrics.Duplicates.Add(1, new KeyValuePair<string, object?>("kind", "verdict"));
            return Application.Applied;
        }
        if (game.Ready)
            return Conflict(game, "verdict_after_ready");
        if (!game.Bindings.TryGetValue(verdict.AnonymousId, out var binding))
            return game.TeamManifest is not null && !game.TeamManifest.Ids.Contains(verdict.AnonymousId)
                ? Conflict(game, "verdict_without_manifest_binding") : Application.Pending;

        if (game.ChecksManifest is not null && !game.ChecksManifest.Ids.Contains(message.Id))
        {
            // A listed transport ID might be an identical verdict. Wait for listed facts
            // before deciding that an unlisted semantic key is truly extra.
            var missingListed = game.ChecksManifest.Ids.Any(id => !game.VerdictAliases.ContainsKey(id));
            return missingListed ? Application.Pending : Conflict(game, "verdict_not_in_checks_manifest");
        }

        if (verdict.Revision == 2)
        {
            if (revisions is null || !revisions.TryGetValue(1, out var primary))
                return Application.Pending;
            if (primary.Value.Outcome != "Incorrect")
                return Conflict(game, "appeal_requires_incorrect");
            foreach (var earlierId in tournament.GameIds.TakeWhile(id => id != message.GameId))
            {
                var earlier = context.Game(earlierId);
                if (!earlier.Ready)
                    return Application.Pending;
                if (earlier.Bindings.Values.Any(x => x.TeamId == binding.TeamId && x.TaskId == binding.TaskId &&
                    earlier.Verdicts.GetValueOrDefault(x.AnonymousId)?.ContainsKey(2) == true))
                    return Conflict(game, "appeal_already_used");
            }
        }

        var rule = game.Started!.Tasks.Single(x => x.Id == binding.TaskId);
        var modifier = game.Started.Modifiers[binding.FormType];
        var tasks = game.Cells[binding.TeamId];
        var points = ScoringRules.Points(rule, modifier, verdict.Outcome, tasks[binding.TaskId].Points);
        tasks[binding.TaskId] = new(verdict.Outcome, points);
        if (revisions is null)
            game.Verdicts.Add(verdict.AnonymousId, revisions = []);
        revisions.Add(verdict.Revision, new(message.Id, verdict));
        game.VerdictAliases.Add(message.Id, message.Id);
        ScoreMetrics.Verdicts.Add(1, new KeyValuePair<string, object?>("revision", verdict.Revision));
        return Application.Applied;
    }

    private static Application SealTeam(GameScoreState game, EventEnvelope<JsonElement> message)
    {
        if (!game.SolutionsClosed)
            return Application.Pending;
        var ids = EventProtocol.Body<TeamManifest>(message).AnonymousIds;
        if (game.TeamManifest is not null)
            return ScoreLifecycle.SameSet(game.TeamManifest.Ids, ids)
                ? Application.Applied : Conflict(game, "team_manifest_conflict");
        if (game.Bindings.Keys.Except(ids, StringComparer.Ordinal).Any())
            return Conflict(game, "team_manifest_omits_applied_binding");
        game.TeamManifest = new(message.Id, ids.ToHashSet(StringComparer.Ordinal));
        return Application.Applied;
    }

    private static Application SealChecks(GameScoreState game, EventEnvelope<JsonElement> message)
    {
        if (!game.SolutionsClosed || !game.AppealsClosed)
            return Application.Pending;
        var ids = EventProtocol.Body<ChecksManifest>(message).VerdictEventIds;
        if (game.ChecksManifest is not null)
            return ScoreLifecycle.SameSet(game.ChecksManifest.Ids, ids)
                ? Application.Applied : Conflict(game, "checks_manifest_conflict");
        game.ChecksManifest = new(message.Id, ids.ToHashSet(StringComparer.Ordinal));
        return Application.Applied;
    }

    internal static bool CheckReady(IScoreContext context, string id, TimeProvider time)
    {
        var game = context.Game(id);
        if (game.Ready || game.Started is null || !game.SolutionsClosed || !game.AppealsClosed ||
            game.TeamManifest is null || game.ChecksManifest is null)
            return false;

        if (!game.TeamManifest.Ids.SetEquals(game.Bindings.Keys) ||
            game.Bindings.Keys.Any(key => game.Verdicts.GetValueOrDefault(key)?.ContainsKey(1) != true) ||
            game.ChecksManifest.Ids.Any(key => !game.VerdictAliases.ContainsKey(key)) ||
            !game.ChecksManifest.Ids.Select(key => game.VerdictAliases[key]).ToHashSet(StringComparer.Ordinal)
                .SetEquals(game.Verdicts.Values.SelectMany(x => x.Values).Select(x => x.EventId)))
            return false;

        if (context.HasBlockingFacts(id))
            return false;

        var rows = game.Cells.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new TeamScore(x.Key, x.Value.Values.Sum(cell => cell.Points))).ToArray();
        var body = new ScoresReady(rows, game.ChecksManifest.Ids.Order(StringComparer.Ordinal).ToArray());
        game.Ready = true;
        context.Send("results", ScoresMessage.ScoresReady, id, game.ChecksManifest.EventId,
            ScoresMessage.ReadyVersion, body, time);
        return true;
    }

    internal static Application Conflict(GameScoreState game, string code) => Application.Quarantine(code, !game.Ready);

    // The operator selects a conflicting fact already authenticated and received from checking.
    // A manifest referencing replaced IDs must still be corrected by its own producer.
    internal static IReadOnlyList<string> AdoptVerdict(IScoreContext context, string gameId, string transportId, CheckingVerdict candidate)
    {
        var game = context.Game(gameId);
        if (game.Ready)
            throw new ScoreRequestException(409, "score_snapshot_immutable");
        if (context.Projection is not { } projection || !ScoringRules.IsAuthorized(projection, candidate) ||
            !game.Bindings.TryGetValue(candidate.AnonymousId, out var binding) ||
            !game.Verdicts.TryGetValue(candidate.AnonymousId, out var revisions) ||
            !revisions.TryGetValue(candidate.Revision, out var previous) || previous.Value == candidate)
            throw new ScoreRequestException(409, "verdict_replacement_not_applicable");

        if (!ScoringRules.KeepsAppealValid(candidate, revisions.ContainsKey(2)))
            throw new ScoreRequestException(409, "replacement_invalidates_applied_appeal");

        var primary = candidate.Revision == 1 ? candidate : revisions[1].Value;
        if (candidate.Revision == 2 && primary.Outcome != "Incorrect")
            throw new ScoreRequestException(409, "appeal_requires_incorrect");

        var aliases = game.VerdictAliases.Where(x => x.Value == previous.EventId).Select(x => x.Key).ToArray();
        foreach (var id in aliases)
            game.VerdictAliases.Remove(id);
        game.VerdictAliases.Add(transportId, transportId);
        revisions[candidate.Revision] = new(transportId, candidate);

        var rule = game.Started!.Tasks.Single(x => x.Id == binding.TaskId);
        var modifier = game.Started.Modifiers[binding.FormType];
        var effective = revisions.GetValueOrDefault(2)?.Value ?? primary;
        var primaryPoints = ScoringRules.Points(rule, modifier, primary.Outcome, 0);
        var points = ScoringRules.Points(rule, modifier, effective.Outcome, primaryPoints);
        game.Cells[binding.TeamId][binding.TaskId] = new(effective.Outcome, points);
        return aliases;
    }
}
