namespace Scores.Host.Infrastructure.Migrations;

internal static class LegacyScoreData
{
    // The JSON -> operator preserves the exact text of decimal values for EF's SQLite TEXT columns.
    internal const string Copy = """
        UPDATE tournaments SET
            Name = json_extract(Projection, '$.name'),
            SeniorJuryId = json_extract(Projection, '$.seniorJuryId');
        INSERT INTO tournament_teams (TournamentId, TeamId, Name)
            SELECT t.Id, json_extract(j.value, '$.id'), json_extract(j.value, '$.name')
            FROM tournaments t, json_each(t.Projection, '$.teams') j;
        INSERT INTO tournament_jury (TournamentId, JuryId)
            SELECT t.Id, j.value FROM tournaments t, json_each(t.Projection, '$.juryIds') j;
        INSERT INTO tournament_standings (TournamentId, TeamId, Score, Place, Points)
            SELECT t.Id, json_extract(j.value, '$.teamId'), j.value -> '$.score',
                json_extract(j.value, '$.place'), json_extract(j.value, '$.points')
            FROM tournaments t, json_each(t.Standings) j;

        INSERT OR IGNORE INTO games (TournamentId, GameId, State)
            SELECT t.Id, j.value, '{}' FROM tournaments t, json_each(t.Projection, '$.gameIds') j;
        UPDATE games AS g SET
            Position = (SELECT j.key FROM tournaments t, json_each(t.Projection, '$.gameIds') j
                WHERE t.Id = g.TournamentId AND j.value = g.GameId),
            AttemptId = json_extract(State, '$.started.attemptId'),
            SolutionsDue = json_extract(State, '$.started.solutionsDue'),
            AppealsDue = json_extract(State, '$.started.appealsDue'),
            SolutionsClosed = coalesce(json_extract(State, '$.solutionsClosed'), 0),
            AppealsClosed = coalesce(json_extract(State, '$.appealsClosed'), 0),
            Ready = coalesce(json_extract(State, '$.ready'), 0),
            HasOfficial = CASE WHEN json_type(State, '$.official') = 'array' THEN 1 ELSE 0 END;
        INSERT INTO game_task_rules (TournamentId, GameId, TaskId, Position, Correct, Incorrect)
            SELECT g.TournamentId, g.GameId, json_extract(j.value, '$.id'), j.key,
                j.value -> '$.correct', j.value -> '$.incorrect'
            FROM games g, json_each(g.State, '$.started.tasks') j;
        INSERT INTO game_modifiers (TournamentId, GameId, FormType, Factor)
            SELECT g.TournamentId, g.GameId, j.key, j.json -> j.fullkey
            FROM games g, json_each(g.State, '$.started.modifiers') j;

        INSERT INTO scoreboard_reservations (TournamentId, GameId, AttemptId, Status, Reason, Deadline)
            SELECT g.TournamentId, g.GameId, a.key, json_extract(a.value, '$.status'),
                json_extract(a.value, '$.reason'), json_extract(a.value, '$.request.deadline')
            FROM games g, json_each(g.State, '$.attempts') a;
        INSERT INTO scoreboard_reservation_items (TournamentId, GameId, AttemptId, Kind, Value)
            SELECT g.TournamentId, g.GameId, a.key, 'team', j.value
                FROM games g, json_each(g.State, '$.attempts') a, json_each(a.value, '$.request.teamIds') j
            UNION ALL
            SELECT g.TournamentId, g.GameId, a.key, 'task', j.value
                FROM games g, json_each(g.State, '$.attempts') a, json_each(a.value, '$.request.taskIds') j;
        INSERT INTO score_cells (TournamentId, GameId, TeamId, TaskId, Status, Points)
            SELECT g.TournamentId, g.GameId, team.key, task.key, json_extract(task.value, '$.status'), task.value -> '$.points'
            FROM games g, json_each(g.State, '$.cells') team, json_each(team.value) task;
        INSERT INTO solution_bindings (TournamentId, GameId, AnonymousId, TeamId, TaskId, FormType)
            SELECT g.TournamentId, g.GameId, b.key, json_extract(b.value, '$.teamId'), json_extract(b.value, '$.taskId'),
                json_extract(b.value, '$.formType')
            FROM games g, json_each(g.State, '$.bindings') b;
        INSERT INTO verdicts (TournamentId, GameId, AnonymousId, Revision, EventId, Outcome, JuryId, Authority)
            SELECT g.TournamentId, g.GameId, a.key, v.key, json_extract(v.value, '$.eventId'),
                json_extract(v.value, '$.value.outcome'), json_extract(v.value, '$.value.juryId'),
                json_extract(v.value, '$.value.authority')
            FROM games g, json_each(g.State, '$.verdicts') a, json_each(a.value) v;
        INSERT INTO verdict_aliases (TournamentId, GameId, EventId, CanonicalId)
            SELECT g.TournamentId, g.GameId, a.key, a.value FROM games g, json_each(g.State, '$.verdictAliases') a;
        INSERT INTO manifests (TournamentId, GameId, Kind, EventId)
            SELECT TournamentId, GameId, 'team', json_extract(State, '$.teamManifest.eventId')
                FROM games WHERE json_extract(State, '$.teamManifest.eventId') IS NOT NULL
            UNION ALL
            SELECT TournamentId, GameId, 'checks', json_extract(State, '$.checksManifest.eventId')
                FROM games WHERE json_extract(State, '$.checksManifest.eventId') IS NOT NULL;
        INSERT INTO manifest_items (TournamentId, GameId, Kind, Value)
            SELECT g.TournamentId, g.GameId, 'team', j.value
                FROM games g, json_each(g.State, '$.teamManifest.ids') j
            UNION ALL
            SELECT g.TournamentId, g.GameId, 'checks', j.value
                FROM games g, json_each(g.State, '$.checksManifest.ids') j;
        INSERT INTO game_standings (TournamentId, GameId, TeamId, Score, Place, Points)
            SELECT g.TournamentId, g.GameId, json_extract(j.value, '$.teamId'), j.value -> '$.score',
                json_extract(j.value, '$.place'), json_extract(j.value, '$.points')
            FROM games g, json_each(g.State, '$.official') j
            WHERE json_type(g.State, '$.official') = 'array';

        ALTER TABLE tournaments DROP COLUMN Projection;
        ALTER TABLE tournaments DROP COLUMN Standings;
        ALTER TABLE games DROP COLUMN State;
        """;
}
