using System.Text.Json;
using MathTournament.Contracts;

internal static class ScoreContractChecks
{
    internal static void Run()
    {
        Check(ScoresMessage.SolutionBound, ScoresMessage.FactsVersion,
            new SolutionBinding("anonymous", "team-a", "task", "normal"),
            "anonymousId", "teamId", "taskId", "formType");
        Check(ScoresMessage.VerdictRecorded, ScoresMessage.FactsVersion,
            new CheckingVerdict("anonymous", 2, "AppealUpheld", "jury", "Senior"),
            "anonymousId", "revision", "outcome", "juryId", "authority");
        Check(ScoresMessage.TeamSealed, ScoresMessage.FactsVersion,
            new TeamManifest(["anonymous"]), "anonymousIds");
        Check(ScoresMessage.ChecksSealed, ScoresMessage.FactsVersion,
            new ChecksManifest(["verdict"]), "verdictEventIds");
        Check(ScoresMessage.ScoresReady, ScoresMessage.ReadyVersion,
            new ScoresReady([new("team-a", 15), new("team-b", 0)], ["verdict"]),
            "rows", "appliedVerdicts");

        Console.WriteLine("Scores fact and ScoresReady contracts passed.");
    }

    private static void Check<T>(string type, int version, T data, params string[] expectedFields)
    {
        var envelope = new EventEnvelope<T>(
            Guid.NewGuid().ToString("N"), version, type, "test",
            "cup", "g1", DateTimeOffset.UtcNow, "cup", null, data);
        var json = JsonSerializer.Serialize(envelope);
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("data");

        CheckFields(payload, expectedFields);
        if (type == ScoresMessage.ScoresReady)
        {
            if (document.RootElement.GetProperty("version").GetInt32() != 2)
                throw new InvalidOperationException("ScoresReady requires version 2.");
            foreach (var row in payload.GetProperty("rows").EnumerateArray())
                CheckFields(row, "teamId", "score");
        }

        if (JsonSerializer.Serialize(JsonSerializer.Deserialize<EventEnvelope<T>>(json)) != json)
            throw new InvalidOperationException($"Round-trip failed for {type}.");
    }

    private static void CheckFields(JsonElement objectValue, params string[] expectedFields)
    {
        var actualFields = objectValue.EnumerateObject().Select(property => property.Name);
        if (!actualFields.Order(StringComparer.Ordinal).SequenceEqual(expectedFields.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException($"Unexpected JSON properties: {objectValue}.");
    }
}