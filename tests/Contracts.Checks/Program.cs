using System.Text.Json;
using MathTournament.Contracts;

ScoreContractChecks.Run();

PublicTeam[] teams = [new("team-a", "Команда А"), new("team-b", "Команда Б")];
string[] games = ["game-1", "game-2"];

Check(TournamentStartedForScores.MessageType,
    new TournamentStartedForScores("Арена", teams, games, ["jury-a", "jury-b"], "jury-b"),
    "name", "teams", "gameIds", "juryIds", "seniorJuryId");

Check(TournamentStartedForResults.MessageType,
    new TournamentStartedForResults(teams, games, "SharedCompetition"),
    "teams", "gameIds", "tiePolicy");

Check(TournamentStartedForSimulator.MessageType,
    new TournamentStartedForSimulator(["team-a", "team-b"], games),
    "teamIds", "gameIds");

var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
Check(PreparationMessage.ReserveScoreboard, new ReserveScoreboard("attempt", deadline, ["team-a"], ["task"]),
    "attemptId", "deadline", "teamIds", "taskIds");
Check(PreparationMessage.ReleaseForms, new ReleaseReservation("attempt"), "attemptId");
Check(PreparationMessage.FormsPreparationRejected, new PreparationReply("attempt", "unavailable"), "attemptId", "reason");
Check(GameStartedForScores.MessageType,
    new GameStartedForScores("attempt", deadline, deadline.AddSeconds(30), [new("task", 10, 0)],
        new Dictionary<string, decimal> { ["normal"] = 1 }),
    "attemptId", "solutionsDue", "appealsDue", "tasks", "modifiers");

Console.WriteLine("Tournament and game-preparation wire contracts passed.");

static void Check<T>(string messageType, T data, params string[] expectedDataFields)
{
    var message = new EventEnvelope<T>(
        Guid.NewGuid().ToString("N"), 1, messageType, "tournament",
        "cup", null, DateTimeOffset.UtcNow, "cup", null, data);

    var json = JsonSerializer.Serialize(message);
    using var document = JsonDocument.Parse(json);
    var root = document.RootElement;

    CheckFields(root, "id", "version", "type", "producer", "tournamentId",
        "gameId", "occurredAt", "correlationId", "causationId", "data");

    var body = root.GetProperty("data");
    CheckFields(body, expectedDataFields);
    if (body.TryGetProperty("teams", out var teams))
        foreach (var team in teams.EnumerateArray())
            CheckFields(team, "id", "name");

    var restored = JsonSerializer.Deserialize<EventEnvelope<T>>(json);
    if (restored is null || JsonSerializer.Serialize(restored) != json)
        throw new InvalidOperationException($"Round-trip failed for {messageType}.");
}

static void CheckFields(JsonElement element, params string[] expected)
{
    var actual = element.EnumerateObject().Select(property => property.Name);
    if (!actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
        throw new InvalidOperationException($"Unexpected JSON properties: {element}.");
}