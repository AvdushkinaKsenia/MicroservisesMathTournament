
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

    private static async Task<IResult> GetStandings(
        string tournamentId,
        ResultsDbContext db,
        CancellationToken cancellationToken)
    {
        var tournament = await db.Tournaments
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.TournamentId == tournamentId,
                cancellationToken);

        if (tournament is null)
        {
            return Results.NotFound(new
            {
                error = "tournament_not_found"
            });
        }

        var completed = tournament.Status == "Completed";
        var standings = await db.TournamentStandings
            .AsNoTracking()
            .Where(x => x.TournamentId == tournamentId)
            .OrderBy(x => x.Place)
            .ThenBy(x => x.TeamId)
            .Select(x => new
            {
                x.TeamId,
                x.TotalScore,
                x.TotalPoints,
                x.Place,
                IsWinner = completed && x.IsWinner
            })
            .ToListAsync(cancellationToken);

        return Results.Ok(new
        {
            tournamentId,
            tournament.Status,
            standings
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
