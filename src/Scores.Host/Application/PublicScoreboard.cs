using System.Text.Json;
using MathTournament.Contracts;

namespace Scores.Host;

internal sealed record PublicScoreboard(string TournamentId, string Name, long Version, IReadOnlyList<PublicTeam> Teams,
    IReadOnlyList<GameScoresView> Games, bool Complete, IReadOnlyList<Standing>? Standings, IReadOnlyList<string>? WinnerTeamIds);

internal sealed record GameScoresView(string GameId, string Status, IReadOnlyList<string> TaskIds,
    DateTimeOffset? SolutionsDue, DateTimeOffset? AppealsDue, bool SolutionsClosed, bool AppealsClosed,
    IReadOnlyList<TeamGameView> Rows);

internal sealed record TeamGameView(string TeamId, decimal Score, int? Place, int? Points, IReadOnlyList<TaskCellView> Tasks);
internal sealed record TaskCellView(string TaskId, string Status, decimal Points);
internal sealed record ScoreboardSnapshot(PublicScoreboard Board, string Json);

internal static class ScoreboardProjection
{
    internal static ScoreboardSnapshot? Store(ScoreContext context)
    {
        if (context.Tournament is not { } row || context.Projection is not { } tournament)
            return null;

        var teams = tournament.Teams.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var games = tournament.GameIds.Select(id => BuildGame(context.Game(id), id, teams)).ToArray();
        var standings = row.Completed && row.Standings is not null
            ? JsonSerializer.Deserialize<Standing[]>(row.Standings, EventProtocol.Json)!
                .OrderBy(x => x.Place).ThenBy(x => x.TeamId, StringComparer.Ordinal).ToArray()
            : null;
        var board = new PublicScoreboard(row.Id, tournament.Name, row.SnapshotVersion, teams, games, row.Completed,
            standings, standings?.Where(x => x.Place == 1).Select(x => x.TeamId).ToArray());

        if (JsonSerializer.Serialize(board, EventProtocol.Json) == row.SnapshotJson)
            return null;

        board = board with { Version = ++row.SnapshotVersion };
        row.SnapshotJson = JsonSerializer.Serialize(board, EventProtocol.Json);
        return new(board, row.SnapshotJson);
    }

    private static GameScoresView BuildGame(GameScoreState game, string gameId, IReadOnlyList<PublicTeam> teams)
    {
        var taskIds = game.Started?.Tasks.Select(t => t.Id).ToArray() ?? [];
        var official = game.Official?.ToDictionary(x => x.TeamId, StringComparer.Ordinal);
        var rows = teams.Select(team =>
        {
            var cells = game.Cells.GetValueOrDefault(team.Id);
            var tasks = taskIds.Select(id =>
            {
                var cell = cells![id];
                return new TaskCellView(id, cell.Status, cell.Points);
            }).ToArray();
            var rank = official?.GetValueOrDefault(team.Id);
            return new TeamGameView(team.Id, tasks.Sum(t => t.Points), rank?.Place, rank?.Points, tasks);
        }).ToArray();
        var status = game.Official is not null ? "Finalized" : game.Ready ? "Scored" : game.Started is not null ? "Running" : "Configured";
        return new(gameId, status, taskIds, game.Started?.SolutionsDue, game.Started?.AppealsDue,
            game.SolutionsClosed, game.AppealsClosed, rows);
    }
}
