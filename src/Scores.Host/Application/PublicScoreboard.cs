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
    internal static PublicScoreboard Create(IScoreContext context, long version)
    {
        var aggregate = context.Tournament!;
        var tournament = aggregate.Projection;
        var teams = tournament.Teams.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var games = tournament.GameIds.Select(id => BuildGame(context.Game(id), id, teams)).ToArray();
        var standings = aggregate.Standings?.OrderBy(x => x.Place).ThenBy(x => x.TeamId, StringComparer.Ordinal).ToArray();
        return new PublicScoreboard(aggregate.Id, tournament.Name, version, teams, games, aggregate.Completed,
            standings, standings?.Where(x => x.Place == 1).Select(x => x.TeamId).ToArray());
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
