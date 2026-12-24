using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Scores.Host;
using Xunit;

namespace Scores.UnitTests;

public sealed class ScoreMigrationTests
{
    [Fact]
    public async Task LegacyGameMigratesWithExactDecimalAndItsOriginalFacts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ScoresDb(new DbContextOptionsBuilder<ScoresDb>().UseSqlite(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync("20261203133338_PersistScoreboard");

        const string projection = """
            {"name":"Cup","teams":[{"id":"a","name":"Alpha"},{"id":"b","name":"Beta"}],"gameIds":["g"],"juryIds":["judge"],"seniorJuryId":"senior"}
            """;
        const string state = """
            {
                "attempts": {
                    "active": {
                        "status":"Activated",
                        "request":{"attemptId":"active","deadline":"2032-05-01T10:00:00Z","teamIds":["a","b"],"taskIds":["task"]}
                    },
                    "released":{"status":"Released","request":null}
                },
                "started":{"attemptId":"active","solutionsDue":"2032-05-01T10:01:00Z","appealsDue":"2032-05-01T10:02:00Z",
                    "tasks":[{"id":"task","correct":7.123456789012345678901234567,"incorrect":2}],"modifiers":{"enhanced":2.5}},
                "cells":{"a":{"task":{"status":"Correct","points":17.808641972530864197253086418}},"b":{"task":{"status":"NotSubmitted","points":0}}},
                "bindings":{"anon":{"anonymousId":"anon","teamId":"a","taskId":"task","formType":"enhanced"}},
                "verdicts":{"anon":{"1":{"eventId":"verdict","value":{"anonymousId":"anon","revision":1,"outcome":"Correct","juryId":"judge","authority":"Jury"}}}},
                "verdictAliases":{"verdict":"verdict","alias":"verdict"},
                "solutionsClosed":true,"appealsClosed":true,"ready":true,
                "teamManifest":{"eventId":"team","ids":["anon"]},"checksManifest":{"eventId":"checks","ids":["alias"]},
                "official":[{"teamId":"a","score":17.808641972530864197253086418,"place":1,"points":100},{"teamId":"b","score":0,"place":2,"points":98}]
            }
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO tournaments (Id, Projection, Completed, SnapshotVersion) VALUES ({"cup"}, {projection}, 0, 0)");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO games (TournamentId, GameId, State) VALUES ({"cup"}, {"g"}, {state})");
        await db.Database.MigrateAsync();

        var storage = new RelationalScoreState(db, "cup");
        var game = storage.Game("g");
        Assert.Equal("Alpha", storage.Projection!.Teams[0].Name);
        Assert.Equal(7.123456789012345678901234567m, game.Started!.Tasks[0].Correct);
        Assert.Equal(17.808641972530864197253086418m, game.Cells["a"]["task"].Points);
        Assert.Equal(2.5m, game.Started.Modifiers["enhanced"]);
        Assert.Equal("Released", game.Attempts["released"].Status);
        Assert.Equal(new[] { "a", "b" }, game.Attempts["active"].Request!.TeamIds.Order());
        Assert.Equal("verdict", game.VerdictAliases["alias"]);
        Assert.Contains("alias", game.ChecksManifest!.Ids);
        Assert.True(game.Ready);
        Assert.Equal(100, game.Official![0].Points);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('games') WHERE name = 'State'";
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }
}
