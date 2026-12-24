using System.Text.Json;
using MathTournament.Contracts;

namespace Scores.Host;

internal static class ScoreResults
{
    internal static bool IsResult(string type) => type is TournamentResultMessage.GameFinalized or TournamentResultMessage.WinnerDetermined;

    internal static Application Apply(IScoreContext context, EventEnvelope<JsonElement> message)
    {
        var projection = context.Projection;
        if (projection is null)
            return Application.Pending;
        var rows = EventProtocol.Body<Standing[]>(message).OrderBy(x => x.TeamId, StringComparer.Ordinal).ToArray();
        if (!ScoreLifecycle.SameSet(rows.Select(x => x.TeamId), projection.Teams.Select(x => x.Id)))
            return Application.Quarantine("official_team_set_mismatch", false);

        if (message.Type == TournamentResultMessage.GameFinalized)
        {
            if (!projection.GameIds.Contains(message.GameId!, StringComparer.Ordinal))
                return Application.Quarantine("unknown_game", false);
            var game = context.Game(message.GameId!);
            if (!game.Ready)
                return Application.Pending;
            if (game.Official is not null)
                return game.Official.SequenceEqual(rows) ? Application.Applied :
                    Application.Quarantine("official_game_conflict", false);
            if (rows.Any(row => row.Score != game.Cells[row.TeamId].Values.Sum(cell => cell.Points)))
                return Application.Quarantine("official_score_mismatch", false);
            if (!WinnerPoints.HasPlacePoints(rows))
                return Application.Quarantine("official_game_points_mismatch", false);
            if (!WinnerPoints.HasConsistentPlaces(rows))
                return Application.Quarantine("official_place_mismatch", false);
            game.Official = rows;
            return Application.Applied;
        }

        var games = projection.GameIds.Select(context.Game).ToArray();
        if (games.Any(game => game.Official is null))
            return Application.Pending;

        // WinnerDetermined v1 used cumulative points before the place scale was introduced.
        var tournament = context.Tournament!;
        if (tournament.Standings is { } stored)
        {
            return WinnerPoints.Normalize(rows).SequenceEqual(WinnerPoints.Normalize(stored)) ? Application.Applied : Application.Quarantine("official_winner_conflict", false);
        }
        if (!WinnerPoints.TryNormalize(rows, out var normalized))
            return Application.Quarantine("official_winner_points_mismatch", false);
        if (!WinnerPoints.HasConsistentPlaces(normalized))
            return Application.Quarantine("official_place_mismatch", false);
        if (rows.Any(row => row.Score != games.Sum(game => (decimal)game.Official!.Single(x => x.TeamId == row.TeamId).Points)))
            return Application.Quarantine("official_total_mismatch", false);
        tournament.Standings = normalized;
        tournament.Completed = true;
        return Application.Applied;
    }
}
