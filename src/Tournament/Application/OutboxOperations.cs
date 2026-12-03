using Microsoft.EntityFrameworkCore;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;

namespace MathTournament.TournamentService.Application;

internal sealed class OutboxOperations(TournamentDb db, WriteTransaction writes, TimeProvider clock)
{
    internal Task<bool> Retry(string messageId, string actor, string key, string reason, CancellationToken ct)
    {
        Rules.Ensure(Guid.TryParseExact(messageId, "N", out _), "outbox_message_not_found", 404);

        return Apply("retry", messageId, actor, key, reason, async () =>
        {
            var message = await db.Outbox.FindAsync([messageId], ct);
            Rules.Ensure(message is not null, "outbox_message_not_found", 404);
            Rules.Ensure(message.DeadLetteredAt is not null && message.SentAt is null, "outbox_message_not_dead_lettered");
            var previousError = message.LastError;
            message.DeadLetteredAt = null;
            message.LastError = null;
            message.Attempts = 0;
            message.NextAttemptUnixMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            return previousError;
        }, ct);
    }

    internal Task<bool> SetPaused(string destination, bool paused, string actor, string key, string reason, CancellationToken ct)
    {
        Rules.Ensure(destination is IntegrationPeers.Scores or IntegrationPeers.Forms or IntegrationPeers.Results or
            IntegrationPeers.Simulator, "unknown_outbox_destination", 404);
        return Apply(paused ? "pause" : "resume", destination, actor, key, reason, async () =>
        {
            var existing = await db.DeliveryPauses.FindAsync([destination], ct);
            if (paused && existing is null)
                db.DeliveryPauses.Add(new DeliveryPause(destination));
            else if (!paused && existing is not null)
                db.DeliveryPauses.Remove(existing);
            return null;
        }, ct);
    }

    private Task<bool> Apply(string action, string target, string actor, string key, string reason,
        Func<Task<string?>> apply, CancellationToken ct)
    {
        Rules.Ensure(Rules.Text(reason, 400), "operation_reason_required", 400);
        return writes.Run(async () =>
        {
            var previous = await db.OutboxOperations.SingleOrDefaultAsync(item => item.Actor == actor && item.Key == key, ct);
            if (previous is not null)
            {
                Rules.Ensure((previous.Action, previous.Target, previous.Reason) == (action, target, reason),
                    "idempotency_key_reused");
                return true;
            }

            var previousError = await apply();
            db.OutboxOperations.Add(new OutboxOperation
            {
                Actor = actor, Key = key, Action = action, Target = target, Reason = reason,
                OccurredAt = clock.GetUtcNow(), PreviousError = previousError
            });
            return true;
        }, ct);
    }
}