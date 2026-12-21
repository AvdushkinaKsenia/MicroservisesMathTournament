using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.TournamentService.Application;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace MathTournament.TournamentService.Api;

internal static class TournamentEndpoints
{
    // Up to six JSON bytes per UTF-16 code unit, plus IDs, numbers and JSON structure.
    internal const int GameBodyBytes = Rules.MaxTasks * 2 * Rules.MaxTaskTextLength * 6 + 512 * 1024;

    internal static void MapTournamentEndpoints(this WebApplication app)
    {
        app.MapGet("/session", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            return new
            {
                Id = Actor(http),
                Role = http.User.FindFirstValue(ClaimTypes.Role)
            };
        }).RequireAuthorization().RequireRateLimiting("session");

        app.MapPost("/internal/events", async (EventEnvelope<JsonElement> message, HttpContext http,
            GamePreparation preparation, TournamentProgress progress, CancellationToken ct) =>
        {
            var authorization = http.Request.Headers.Authorization.ToString();
            if (message.Type is TournamentResultMessage.GameFinalized or TournamentResultMessage.WinnerDetermined)
                await progress.Receive(message, authorization, ct);
            else
                await preparation.Receive(message, authorization, ct);
            return Results.Accepted();
        }).WithTags("Integration").Produces(202);

        var group = app.MapGroup("/tournaments").WithTags("Tournament").RequireRateLimiting("public");
        group.MapGet("", List);
        group.MapGet("/{id}", Get);
        group.MapGet("/{id}/teams", GetTeams);
        group.MapGet("/{id}/games/{gameId}/answers", Answers);

        var organizer = group.MapGroup("").RequireAuthorization(TournamentIdentity.Organizer).RequireRateLimiting("organizer");
        organizer.MapPost("", async (CreateTournament request, TournamentCommands commands, HttpContext http, CancellationToken ct) =>
            Result(await commands.Create(request, Context(http, requireRevision: false), ct)))
            .Produces<TournamentCommandResponse>(201);
        organizer.MapPut("/{id}/teams/{teamId}", async (string id, string teamId, TeamRegistration request,
            TournamentCommands commands, HttpContext http, CancellationToken ct) =>
            Result(await commands.ReviseTeam(id, teamId, request, Context(http), ct)))
            .Produces<TournamentCommandResponse>();
        organizer.MapPatch("/{id}", async (string id, UpdateTournament request, TournamentCommands commands,
            HttpContext http, CancellationToken ct) => Result(await commands.Update(id, request, Context(http), ct)))
            .Produces<TournamentCommandResponse>();
        organizer.MapPut("/{id}/games/{gameId}", async (string id, string gameId, GameSettings request,
            TournamentCommands commands, HttpContext http, CancellationToken ct) =>
            Result(await commands.ConfigureGame(id, gameId, request, Context(http), ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(GameBodyBytes))
            .WithDescription("До 32 задач, по 4096 единиц UTF-16 на условие и эталон. JSON UTF-8 до 2 МиБ.")
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces<TournamentCommandResponse>();
        organizer.MapDelete("/{id}/games/{gameId}", async (string id, string gameId, TournamentCommands commands,
            HttpContext http, CancellationToken ct) => Result(await commands.DeleteGame(id, gameId, Context(http), ct)))
            .Produces<TournamentCommandResponse>();
        organizer.MapPost("/{id}/games/{gameId}/start", async (string id, string gameId, TournamentCommands commands,
            HttpContext http, CancellationToken ct) =>
            Result(await commands.StartGame(id, gameId, Context(http), ct)))
            .Produces<TournamentCommandResponse>();
        organizer.MapGet("/{id}/games/{gameId}/preparation", GetPreparation);
        organizer.MapPost("/{id}/publish", async (string id, TournamentCommands commands,
            HttpContext http, CancellationToken ct) => Result(await commands.Publish(id, Context(http), ct)))
            .Produces<TournamentCommandResponse>();
        organizer.MapPost("/{id}/start", async (string id, TournamentCommands commands,
            HttpContext http, CancellationToken ct) => Result(await commands.Start(id, Context(http), ct)))
            .Produces<TournamentCommandResponse>();

        group.MapPost("/{id}/teams", async (string id, TeamRegistration request, TournamentCommands commands,
            HttpContext http, CancellationToken ct) => Result(await commands.Register(id, request, Context(http), ct)))
            .RequireAuthorization(TournamentIdentity.Captain).RequireRateLimiting("registration").Produces<TournamentCommandResponse>();
    }

    private static async Task<IResult> Answers(string id, string gameId, HttpContext http,
        TournamentDb db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        RequireValidAuthentication(http);
        var answers = await db.Set<Game>().AsNoTracking()
            .Where(g => g.TournamentId == id && g.Id == gameId && g.SolutionsClosed)
            .Select(g => g.Tasks.OrderBy(t => t.Position)
                .Select(t => new { t.Id, t.Statement, t.Reference }).ToArray())
            .SingleOrDefaultAsync(ct);
        if (answers is null) return Results.NotFound(new ApiError("answers_unavailable"));
        http.Response.Headers.CacheControl = "public, max-age=3600, immutable";
        return Results.Ok(answers);
    }

    private static async Task<IResult> List(HttpContext http, TournamentDb db, CancellationToken ct,
        int limit = 50, string? after = null)
    {
        RequireValidAuthentication(http);
        http.Response.Headers.CacheControl = "private, no-store";
        Rules.Ensure(limit is >= 1 and <= 100 && (after is null || Rules.Id(after)), "invalid_page", 400);
        var organizer = http.User.IsInRole(TournamentIdentity.Organizer) ? Actor(http) : null;
        var query = db.Tournaments.AsNoTracking()
            .Where(item => item.Status != TournamentStatus.Draft || item.Organizer == organizer);
        if (after is not null)
            query = query.Where(item => string.Compare(item.Id, after) > 0);
        return Results.Ok(await query.OrderBy(item => item.Id).Take(limit).Select(item => new
        {
            item.Id, item.Name, Status = item.Status.ToString(), item.Starts, item.Ends,
            Teams = item.Teams.Count, Games = item.Games.Count
        }).ToListAsync(ct));
    }

    private static async Task<IResult> Get(string id, HttpContext http, TournamentDb db, CancellationToken ct)
    {
        var (item, owner) = await VisibleTournament(id, http, db, ct);
        http.Response.Headers.ETag = $"\"{item.Revision.ToString(CultureInfo.InvariantCulture)}\"";
        if (!owner)
            return Results.Ok(new
            {
                item.Id, item.Name, item.Starts, item.Ends, item.Regulation, item.Revision,
                Status = item.Status.ToString(), TeamSize = 4, TiePolicy = "SharedCompetition",
                Games = item.Games.OrderBy(game => game.Position).Select(game => new
                {
                    game.Id, game.Type, Status = game.Status.ToString(),
                    PreparationStatus = game.CurrentAttempt()?.Status(), game.SolutionsDue, game.AppealsDue, game.SolutionsClosed, game.AppealsClosed
                }),
                Teams = item.Teams.Select(team => new { team.Id, team.Name })
            });

        return Results.Ok(new
        {
            item.Id, item.Name, item.Organizer, item.IsDemo, item.Starts, item.Ends, item.Regulation, item.Revision,
            Status = item.Status.ToString(), TeamSize = 4, TiePolicy = "SharedCompetition", item.Senior,
            Jury = item.Jury.Select(member => member.Id),
            Games = item.Games.OrderBy(game => game.Position).Select(game => new
            {
                Status = game.Status.ToString(),
                PreparationStatus = game.CurrentAttempt()?.Status(),
                PreparationFailure = game.CurrentAttempt()?.Failure,
                game.SolutionsDue, game.AppealsDue, game.SolutionsClosed, game.AppealsClosed,
                Config = new
                {
                    game.Id, game.Type, game.SolutionSeconds, game.AppealSeconds,
                    Tasks = game.Tasks.OrderBy(task => task.Position).Select(task =>
                        new { task.Id, task.Statement, task.Reference, task.Correct, task.Incorrect }),
                    Modifiers = game.Modifiers.ToDictionary(modifier => modifier.Id, modifier => modifier.Value)
                }
            }),
            Teams = item.Teams.Select(team => new
            {
                team.Id, team.Name, team.Captain, Members = team.Members.Select(member => member.Id)
            })
        });
    }

    private static async Task<IResult> GetPreparation(string id, string gameId, HttpContext http, TournamentDb db, CancellationToken ct)
    {
        var (item, owner) = await VisibleTournament(id, http, db, ct);
        Rules.Ensure(owner, "organizer_required", 403);
        var game = item.Games.SingleOrDefault(value => value.Id == gameId);
        Rules.Ensure(game is not null, "game_not_found", 404);
        var attempt = game.CurrentAttempt();
        return Results.Ok(new
        {
            GameStatus = game.Status.ToString(),
            AttemptId = attempt?.Id,
            Status = attempt?.Status(),
            Phase = attempt?.Phase.ToString(),
            Deadline = attempt?.Deadline(),
            Failure = attempt?.Failure,
            ScoreboardReleased = attempt?.ScoreboardReleased ?? false,
            FormsReleased = attempt?.FormsReleased ?? false,
            game.SolutionsDue, game.AppealsDue, game.SolutionsClosed, game.AppealsClosed
        });
    }

    private static async Task<IResult> GetTeams(string id, HttpContext http, TournamentDb db, CancellationToken ct)
    {
        var (item, _) = await VisibleTournament(id, http, db, ct);
        return Results.Ok(item.Teams.Select(team => new { team.Id, team.Name }));
    }

    private static async Task<(Tournament Item, bool Owner)> VisibleTournament(
        string id, HttpContext http, TournamentDb db, CancellationToken ct)
    {
        RequireValidAuthentication(http);
        http.Response.Headers.CacheControl = "private, no-store";
        var item = await db.Aggregates.AsNoTracking().SingleOrDefaultAsync(tournament => tournament.Id == id, ct);
        Rules.Ensure(item is not null, "tournament_not_found", 404);
        var owner = http.User.IsInRole(TournamentIdentity.Organizer) && item.Organizer == Actor(http);
        Rules.Ensure(item.Status != TournamentStatus.Draft || owner, "not_published", 404);
        return (item, owner);
    }

    private static CommandContext Context(HttpContext http, bool requireRevision = true)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        Rules.Ensure(Rules.Text(key, 128), "idempotency_key_required", 400);
        if (!requireRevision)
            return new CommandContext(Actor(http)!, key, null);

        StringValues header = http.Request.Headers.IfMatch;
        var raw = header.ToString();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            raw = raw[1..^1];
        Rules.Ensure(long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) &&
            revision > 0, "if_match_revision_required", 428);
        return new CommandContext(Actor(http)!, key, revision);
    }

    private static void RequireValidAuthentication(HttpContext http) =>
        Rules.Ensure(!http.Request.Headers.ContainsKey("Authorization") || http.User.Identity?.IsAuthenticated == true,
            "authentication_or_role_required", 401);

    private static string? Actor(HttpContext http) => http.User.FindFirstValue(ClaimTypes.NameIdentifier);

    private static IResult Result(CommandResult result) =>
        Results.Content(result.Json, "application/json", statusCode: result.Status);
}