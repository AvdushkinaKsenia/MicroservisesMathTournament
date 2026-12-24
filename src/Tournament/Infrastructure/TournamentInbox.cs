using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.TournamentService.Application;
using MathTournament.TournamentService.Domain;

namespace MathTournament.TournamentService.Infrastructure;

internal sealed class TournamentInbox(TournamentDb db, WriteTransaction writes)
{
    internal Task Receive(EventEnvelope<JsonElement> message, Func<Task> apply, CancellationToken ct) =>
        ReceiveWithDecision(message, async _ =>
        {
            await apply();
            return null;
        }, ct);

    internal async Task ReceiveWithDecision(EventEnvelope<JsonElement> message, Func<InboxMessage, Task<string?>> apply, CancellationToken ct)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(message, TournamentCommands.Json)));

        var rejection = await writes.Run(async () =>
        {
            var receipt = await db.Inbox.FindAsync([message.Id], ct);
            if (receipt is not null)
            {
                Rules.Ensure(receipt.Fingerprint == fingerprint, "event_id_payload_conflict");
                if (receipt.OriginalEventId is { } original)
                    return (await db.Inbox.SingleAsync(x => x.Id == original, ct)).RejectionCode;
                return receipt.RejectionCode;
            }

            receipt = new InboxMessage(message.Id, fingerprint);
            var decision = await apply(receipt);
            receipt.RejectionCode = decision;
            db.Inbox.Add(receipt);
            return decision;
        }, ct);

        if (rejection is not null)
            throw new RuleViolation(rejection, 409);
    }
}
