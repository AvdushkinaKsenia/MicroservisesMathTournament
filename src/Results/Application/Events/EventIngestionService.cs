using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MathTournament.ResultsService.Infrastructure.Persistence;

namespace MathTournament.ResultsService.Application.Events;

public sealed record EventIngestionResult(
    string Disposition,
    string EventId,
    string? Reason = null);

public sealed class EventIngestionService(
    ResultsDbContext db,
    TimeProvider timeProvider)
{
    private const string Accepted = "accepted";
    private const string Duplicate = "duplicate";
    private const string Conflict = "conflict";
    private const string Quarantined = "quarantined";
    private const string Invalid = "invalid";

    public async Task<EventIngestionResult> AcceptAsync(
        JsonElement body,
        CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return new EventIngestionResult(
                Invalid,
                string.Empty,
                "Event envelope must be a JSON object.");
        }

        var id = ReadString(body, "id");
        var type = ReadString(body, "type");
        var producer = ReadString(body, "producer");
        var tournamentId = ReadString(body, "tournamentId");
        var correlationId = ReadString(body, "correlationId");

        if (string.IsNullOrWhiteSpace(id)
            || string.IsNullOrWhiteSpace(type)
            || string.IsNullOrWhiteSpace(producer)
            || string.IsNullOrWhiteSpace(tournamentId)
            || string.IsNullOrWhiteSpace(correlationId))
        {
            return new EventIngestionResult(
                Invalid,
                id ?? string.Empty,
                "Required envelope fields are missing.");
        }

        if (id.Length > 200
            || type.Length > 150
            || producer.Length > 100
            || tournamentId.Length > 200
            || correlationId.Length > 200)
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "One or more envelope fields exceed the allowed length.");
        }

        if (!body.TryGetProperty("version", out var versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out var version)
            || version <= 0)
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "Event version must be a positive integer.");
        }

        if (!body.TryGetProperty("occurredAt", out var occurredAtElement)
            || occurredAtElement.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(
                occurredAtElement.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var occurredAt))
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "occurredAt must contain a valid ISO 8601 date.");
        }

        if (occurredAt.Offset != TimeSpan.Zero)
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "occurredAt must be specified in UTC.");
        }

        if (!body.TryGetProperty("gameId", out var gameIdElement))
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "gameId field is required. Use null for tournament events.");
        }

        var gameId = gameIdElement.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => gameIdElement.GetString(),
            _ => InvalidGameId()
        };

        if (gameId == InvalidGameId())
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "gameId must be a string or null.");
        }

        if (gameId is { Length: > 200 })
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "gameId exceeds the allowed length.");
        }

        var causationId = ReadNullableString(body, "causationId");

        if (body.TryGetProperty("causationId", out var causationElement)
            && causationElement.ValueKind != JsonValueKind.Null
            && causationElement.ValueKind != JsonValueKind.String)
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "causationId must be a string or null.");
        }

        if (causationId == InvalidGameId())
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "causationId must be a string or null.");
        }

        if (causationId is { Length: > 200 })
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "causationId exceeds the allowed length.");
        }

        if (!body.TryGetProperty("data", out var data))
        {
            return new EventIngestionResult(
                Invalid,
                id,
                "Event data is required.");
        }

        var fingerprint = CalculateFingerprint(body);

        var existing = await db.InboxMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(
                message => message.Id == id,
                cancellationToken);

        if (existing is not null)
        {
            if (IsDuplicate(existing, body, fingerprint))
            {
                return new EventIngestionResult(Duplicate, id);
            }

            return await SaveConflictAsync(
                id,
                type,
                version,
                producer,
                tournamentId,
                gameId,
                correlationId,
                causationId,
                occurredAt,
                body,
                fingerprint,
                cancellationToken);
        }

        var validationError = ValidateEvent(
            type,
            version,
            producer,
            tournamentId,
            correlationId,
            gameId,
            data);

        var status = validationError is null
            ? InboxStatuses.Pending
            : InboxStatuses.Quarantined;

        var message = new InboxMessageEntity
        {
            Id = id,
            Type = type,
            Version = version,
            Producer = producer,
            TournamentId = tournamentId,
            GameId = gameId,
            CorrelationId = correlationId,
            CausationId = causationId,
            OccurredAtUtc = occurredAt.UtcDateTime,
            ReceivedAtUtc = timeProvider.GetUtcNow().UtcDateTime,
            PayloadJson = body.GetRawText(),
            Fingerprint = fingerprint,
            Status = status,
            Attempts = 0,
            NextAttemptAtUtc = timeProvider.GetUtcNow().UtcDateTime,
            LastError = validationError
        };

        db.InboxMessages.Add(message);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Защита от одновременной доставки одного ID.
            db.ChangeTracker.Clear();

            existing = await db.InboxMessages
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    item => item.Id == id,
                    cancellationToken);

            if (existing is not null
                && IsDuplicate(existing, body, fingerprint))
            {
                return new EventIngestionResult(Duplicate, id);
            }

            if (existing is not null)
            {
                return await SaveConflictAsync(
                    id,
                    type,
                    version,
                    producer,
                    tournamentId,
                    gameId,
                    correlationId,
                    causationId,
                    occurredAt,
                    body,
                    fingerprint,
                    cancellationToken);
            }

            throw;
        }

        return validationError is null
            ? new EventIngestionResult(Accepted, id)
            : new EventIngestionResult(Quarantined, id, validationError);
    }

    private async Task<EventIngestionResult> SaveConflictAsync(
        string originalId,
        string type,
        int version,
        string producer,
        string tournamentId,
        string? gameId,
        string correlationId,
        string? causationId,
        DateTimeOffset occurredAt,
        JsonElement body,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        var conflictKey = CalculateHash(
            $"{originalId}:{fingerprint}");

        var conflictId = $"conflict-{conflictKey}";

        var conflicts = db.InboxMessages.Where(message => message.Id == conflictId);
        var alreadyStored = await conflicts.AnyAsync(cancellationToken);

        if (!alreadyStored)
        {
            db.InboxMessages.Add(new InboxMessageEntity
            {
                Id = conflictId,
                Type = type,
                Version = version,
                Producer = producer,
                TournamentId = tournamentId,
                GameId = gameId,
                CorrelationId = correlationId,
                CausationId = causationId,
                OccurredAtUtc = occurredAt.UtcDateTime,
                ReceivedAtUtc = timeProvider.GetUtcNow().UtcDateTime,
                PayloadJson = body.GetRawText(),
                Fingerprint = fingerprint,
                Status = InboxStatuses.Quarantined,
                Attempts = 0,
                NextAttemptAtUtc = timeProvider.GetUtcNow().UtcDateTime,
                LastError = $"Conflicting payload for event ID '{originalId}'."
            });

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                if (!await conflicts.AnyAsync(cancellationToken))
                {
                    throw;
                }
            }
        }

        return new EventIngestionResult(
            Conflict,
            originalId,
            "An event with this ID was already received with different content.");
    }

    private static string? ValidateEvent(
        string type,
        int version,
        string producer,
        string tournamentId,
        string correlationId,
        string? gameId,
        JsonElement data)
    {
        if (correlationId != tournamentId)
        {
            return "correlationId must match tournamentId.";
        }

        if (type == "TournamentStartedForResults")
        {
            if (version != 1 || producer != "tournament")
            {
                return "Unsupported version or producer for TournamentStartedForResults.";
            }

            if (gameId is not null)
            {
                return "TournamentStartedForResults must have null gameId.";
            }

            return ValidateTournamentStarted(data);
        }

        if (type == "GameStartedForResults")
        {
            if (version != 1 || producer != "tournament")
            {
                return "Unsupported version or producer for GameStartedForResults.";
            }

            if (string.IsNullOrWhiteSpace(gameId))
            {
                return "GameStartedForResults requires gameId.";
            }

            return ValidateGameStarted(data);
        }

        if (type == "SolutionsClosed" || type == "AppealsClosed")
        {
            if (version != 1 || producer != "tournament")
            {
                return $"Unsupported version or producer for {type}.";
            }

            if (string.IsNullOrWhiteSpace(gameId))
            {
                return $"{type} requires gameId.";
            }

            if (data.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(
                    data.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var deadline)
                || deadline.Offset != TimeSpan.Zero)
            {
                return $"{type} data must be an ISO 8601 UTC deadline string.";
            }

            return null;
        }

        if (type == "ScoresReady")
        {
            if (version != 2 || producer != "scores")
            {
                return "ScoresReady must use version 2 and producer 'scores'.";
            }

            if (string.IsNullOrWhiteSpace(gameId))
            {
                return "ScoresReady requires gameId.";
            }

            return ValidateScoresReady(data);
        }

        return $"Unsupported event type: {type}.";
    }

    private static string? ValidateTournamentStarted(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return "TournamentStartedForResults data must be an object.";
        }

        if (!data.TryGetProperty("teams", out var teams)
            || teams.ValueKind != JsonValueKind.Array
            || teams.GetArrayLength() == 0)
        {
            return "Tournament must contain at least one team.";
        }

        var teamIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var team in teams.EnumerateArray())
        {
            if (team.ValueKind != JsonValueKind.Object
                || string.IsNullOrWhiteSpace(ReadString(team, "id"))
                || string.IsNullOrWhiteSpace(ReadString(team, "name")))
            {
                return "Every team must contain a non-empty id and name.";
            }

            if (!teamIds.Add(ReadString(team, "id")!))
            {
                return "Tournament contains duplicate team IDs.";
            }
        }

        if (!data.TryGetProperty("gameIds", out var gameIds)
            || gameIds.ValueKind != JsonValueKind.Array
            || gameIds.GetArrayLength() == 0)
        {
            return "Tournament must contain at least one game.";
        }

        var uniqueGameIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var gameId in gameIds.EnumerateArray())
        {
            if (gameId.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(gameId.GetString()))
            {
                return "Every game ID must be a non-empty string.";
            }

            if (!uniqueGameIds.Add(gameId.GetString()!))
            {
                return "Tournament contains duplicate game IDs.";
            }
        }

        if (ReadString(data, "tiePolicy") != "SharedCompetition")
        {
            return "Unsupported tiePolicy. Expected SharedCompetition.";
        }

        return null;
    }

    private static string? ValidateGameStarted(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object
            || !TryReadUtcDate(data, "solutionsDue")
            || !TryReadUtcDate(data, "appealsDue"))
        {
            return "GameStartedForResults requires valid UTC solutionsDue and appealsDue.";
        }

        return null;
    }

    private static string? ValidateScoresReady(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return "ScoresReady data must be an object.";
        }

        if (!data.TryGetProperty("rows", out var rows)
            || rows.ValueKind != JsonValueKind.Array)
        {
            return "ScoresReady rows must be an array.";
        }

        var teamIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
            {
                return "Every ScoresReady row must be an object.";
            }

            var teamId = ReadString(row, "teamId");

            if (string.IsNullOrWhiteSpace(teamId)
                || !row.TryGetProperty("score", out var score)
                || score.ValueKind != JsonValueKind.Number
                || !score.TryGetDecimal(out _))
            {
                return "Every ScoresReady row requires teamId and numeric score.";
            }

            if (!teamIds.Add(teamId))
            {
                return "ScoresReady contains duplicate team IDs.";
            }
        }

        if (!data.TryGetProperty("appliedVerdicts", out var verdicts)
            || verdicts.ValueKind != JsonValueKind.Array)
        {
            return "ScoresReady appliedVerdicts must be an array.";
        }

        foreach (var verdict in verdicts.EnumerateArray())
        {
            if (verdict.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(verdict.GetString()))
            {
                return "Every applied verdict ID must be a non-empty string.";
            }
        }

        return null;
    }

    private static bool TryReadUtcDate(
        JsonElement element,
        string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var date)
            && date.Offset == TimeSpan.Zero;
    }

    private static string? ReadString(
        JsonElement element,
        string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static string? ReadNullableString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : InvalidGameId();
    }

    private static string InvalidGameId() => "\0INVALID\0";

    private static bool IsDuplicate(InboxMessageEntity existing, JsonElement body, string fingerprint)
    {
        if (existing.Fingerprint == fingerprint)
        {
            return true;
        }

        if (existing is not { Type: "ScoresReady", Version: 2, Producer: "scores" }
            || !body.TryGetProperty("data", out var data) || ValidateScoresReady(data) is not null)
        {
            return false;
        }

        using var original = JsonDocument.Parse(existing.PayloadJson);
        return original.RootElement.TryGetProperty("data", out var originalData)
            && CalculateFingerprint(original.RootElement, omitData: true) == CalculateFingerprint(body, omitData: true)
            && ScoresReadySnapshot.Matches(originalData, data);
    }

    private static string CalculateFingerprint(JsonElement body, bool omitData = false)
    {
        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonicalJson(body, writer, omitData);
        }

        return Convert.ToHexString(
            SHA256.HashData(stream.ToArray()));
    }

    private static string CalculateHash(string value)
    {
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static void WriteCanonicalJson(
        JsonElement element,
        Utf8JsonWriter writer, bool omitData = false)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                foreach (var property in element
                    .EnumerateObject()
                    .OrderBy(
                        property => property.Name,
                        StringComparer.Ordinal))
                {
                    if (omitData && property.NameEquals("data"))
                    {
                        continue;
                    }
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalJson(property.Value, writer);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJson(item, writer);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}