
using System.Text.Json;
using MathTournament.ResultsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.ResultsService.Api;

public static class ResultsEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapResultsEndpoints(
        this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/tournaments")
            .WithTags("Tournament results");

        group.MapGet("/{tournamentId}/standings", GetStandings)
            .WithName("GetTournamentStandings")
            .WithSummary("Returns cumulative tournament standings");

        group.MapGet("/{tournamentId}/games/{gameId}/results", GetGameResults)
            .WithName("GetGameResults")
            .WithSummary("Returns finalized results of a game");

        return app;
    }

    public static async Task<IResult> GetStandings(
        string tournamentId,
        ResultsDbContext db,
        CancellationToken cancellationToken)
    {
        var rows = await (
            from tournament in db.Tournaments.AsNoTracking()
            where tournament.TournamentId == tournamentId
            join standing in db.TournamentStandings.AsNoTracking()
                on tournament.TournamentId equals standing.TournamentId into standings
            from row in standings.DefaultIfEmpty()
            orderby row.Place, row.TeamId
            select new { tournament.Status, Row = row })
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
            return Results.NotFound(new { error = "tournament_not_found" });

        var status = rows[0].Status;
        return Results.Ok(new
        {
            tournamentId,
            status,
            standings = rows.Select(x => x.Row).OfType<TournamentStandingEntity>().Select(x => new
            {
                x.TeamId,
                x.TotalScore,
                x.TotalPoints,
                x.Place,
                IsWinner = status == "Completed" && x.IsWinner
            })
        });
    }

    private static async Task<IResult> GetGameResults(
        string tournamentId,
        string gameId,
        ResultsDbContext db,
        CancellationToken cancellationToken)
    {
        var game = await db.Games
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.GameId == gameId
                     && x.TournamentId == tournamentId,
                cancellationToken);

        if (game is null)
        {
            return Results.NotFound(new
            {
                error = "game_not_found"
            });
        }

        if (!game.Finalized)
        {
            return Results.Conflict(new
            {
                error = "game_not_finalized"
            });
        }

        var results = await db.GameResults
            .AsNoTracking()
            .Where(x =>
                x.TournamentId == tournamentId
                && x.GameId == gameId)
            .OrderBy(x => x.Place)
            .ThenBy(x => x.TeamId)
            .Select(x => new
            {
                x.TeamId,
                x.Score,
                x.Place,
                x.Points
            })
            .ToListAsync(cancellationToken);

        return Results.Ok(new
        {
            tournamentId,
            gameId,
            status = game.Status,
            finalizedAtUtc = game.FinalizedAtUtc,
            results
        });
    }
}
