using System.Security.Cryptography;
using System.Text.Json;
using MathTournament.Contracts;
using MathTournament.TournamentService.Domain;
using MathTournament.TournamentService.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Application;

internal sealed class TournamentCommands(
    TournamentDb db, WriteTransaction writes, TournamentOutbox outbox, GamePreparation preparation, IConfiguration configuration)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal Task<CommandResult> Create(CreateTournament request, CommandContext context, CancellationToken ct) =>
        Execute(request.Id, "create", request, context, async () =>
        {
            Rules.Ensure(Rules.Id(request.Id), "invalid_tournament", 400);
            Rules.Ensure((request.TeamSize is null or 4) &&
                (request.TiePolicy is null or "SharedCompetition"), "invalid_tournament", 400);
            Rules.Ensure(!await db.Tournaments.AnyAsync(tournament => tournament.Id == request.Id, ct),
                "tournament_exists");

            Rules.Ensure(!request.IsDemo || configuration.GetValue<bool>("Demo:Enabled"), "demo_disabled", 404);
            var tournament = new Tournament { Id = request.Id!, Organizer = context.Actor, IsDemo = request.IsDemo };
            tournament.Configure(new Settings(request.Name, request.Starts, request.Ends,
                request.Regulation ?? "", request.Jury, request.Senior));
            db.Tournaments.Add(tournament);
            return Success(tournament, 201);
        }, ct);

    internal Task<CommandResult> Update(string id, UpdateTournament patch, CommandContext context, CancellationToken ct) =>
        Change(id, "update", patch, context, tournament => tournament.Configure(new Settings(
            patch.Name ?? tournament.Name, patch.Starts ?? tournament.Starts, patch.Ends ?? tournament.Ends,
            patch.Regulation ?? tournament.Regulation, patch.Jury ?? tournament.Jury.Select(member => member.Id).ToArray(),
            patch.Senior ?? tournament.Senior)), ct);

    internal Task<CommandResult> ConfigureGame(string id, string gameId, GameSettings settings,
        CommandContext context, CancellationToken ct) =>
        Change(id, "configure_game", new { gameId, settings }, context,
            tournament => tournament.ConfigureGame(gameId, settings), ct);

    internal Task<CommandResult> DeleteGame(string id, string gameId, CommandContext context, CancellationToken ct) =>
        Change(id, "delete_game", gameId, context, tournament => tournament.DeleteGame(gameId), ct);

    internal Task<CommandResult> Publish(string id, CommandContext context, CancellationToken ct) =>
        Change(id, "publish", null, context, tournament => tournament.Publish(), ct);

    internal Task<CommandResult> Register(string id, TeamRegistration registration, CommandContext context,
        CancellationToken ct) =>
        Change(id, "register", registration, context, tournament => tournament.Register(registration, context.Actor),
            ct, registration: true);

    internal Task<CommandResult> ReviseTeam(string id, string teamId, TeamRegistration edit,
        CommandContext context, CancellationToken ct) =>
        Change(id, "revise_team", new { teamId, edit }, context, tournament =>
        {
            var team = tournament.Teams.SingleOrDefault(t => t.Id == teamId);
            Rules.Ensure(team is not null, "team_not_found", 404);
            var name = team.Name;
            var captain = team.Captain;
            var members = team.Members.Select(m => m.Id).ToHashSet();
            tournament.ReviseTeam(teamId, edit);
            db.TeamEdits.Add(new TeamEdit(id, tournament.Revision + 1, teamId, context.Actor,
                DateTimeOffset.UtcNow, name != team.Name, captain != team.Captain,
                !members.SetEquals(edit.Members!)));
        }, ct);

    internal Task<CommandResult> Start(string id, CommandContext context, CancellationToken ct) =>
        Change(id, "start", null, context, tournament =>
        {
            Rules.Ensure(Rules.ProjectionName(tournament.Name) &&
                tournament.Teams.All(team => Rules.ProjectionName(team.Name)), "incompatible_projection_name");
            tournament.Start();
            QueueStart(tournament);
        }, ct);

    internal Task<CommandResult> StartGame(string id, string gameId, CommandContext context, CancellationToken ct) =>
        Change(id, "start_game", gameId, context, tournament => preparation.Begin(tournament, gameId), ct);

    private Task<CommandResult> Change(string id, string operation, object? body, CommandContext context,
        Action<Tournament> apply, CancellationToken ct, bool registration = false) =>
        writes.Run(async () =>
        {
            var tournament = await db.Aggregates.SingleOrDefaultAsync(item => item.Id == id, ct);
            Rules.Ensure(tournament is not null, "tournament_not_found", 404);
            if (tournament.Organizer != context.Actor || registration)
                Rules.Ensure(tournament.Status != TournamentStatus.Draft, "not_published", 404);
            if (!registration)
                Rules.Ensure(tournament.Organizer == context.Actor, "organizer_required", 403);

            return await GetOrSave(id, operation, body, context, () =>
            {
                Rules.Ensure(tournament.Revision == context.Revision, "revision_conflict");
                if (registration)
                {
                    try { apply(tournament); }
                    catch (RuleViolation violation)
                    {
                        return Task.FromResult(new CommandResult(violation.Status,
                            JsonSerializer.Serialize(new ApiError(violation.Message), Json)));
                    }
                }
                else
                {
                    apply(tournament);
                }

                tournament.Revision++;
                return Task.FromResult(Success(tournament));
            }, ct);
        }, ct);

    private Task<CommandResult> Execute(string? id, string operation, object? body, CommandContext context,
        Func<Task<CommandResult>> command, CancellationToken ct) =>
        writes.Run(() => GetOrSave(id, operation, body, context, command, ct), ct);

    private async Task<CommandResult> GetOrSave(string? id, string operation, object? body,
        CommandContext context, Func<Task<CommandResult>> command, CancellationToken ct)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { id, operation, body, context.Revision }, Json)));
        var receipt = await db.Receipts.FindAsync([context.Actor, context.Key], ct);
        if (receipt is not null)
        {
            Rules.Ensure(receipt.Fingerprint == fingerprint, "idempotency_key_reused");
            return new CommandResult(receipt.StatusCode, receipt.Response);
        }

        var result = await command();
        db.Receipts.Add(new CommandReceipt(context.Actor, context.Key, fingerprint, result.Status, result.Json));
        return result;
    }

    private void QueueStart(Tournament tournament)
    {
        var gameIds = tournament.Games.OrderBy(game => game.Position).Select(game => game.Id).ToArray();
        var teams = tournament.Teams.OrderBy(team => team.Id, StringComparer.Ordinal)
            .Select(team => new PublicTeam(team.Id, team.Name)).ToArray();
        var cause = Guid.NewGuid().ToString("N");

        Enqueue("scores", TournamentStartedForScores.MessageType, new TournamentStartedForScores(
            tournament.Name, teams, gameIds, tournament.Jury.Select(member => member.Id)
                .Order(StringComparer.Ordinal).ToArray(), tournament.Senior));
        Enqueue("results", TournamentStartedForResults.MessageType,
            new TournamentStartedForResults(teams, gameIds, "SharedCompetition"));
        if (tournament.IsDemo && configuration.GetValue<bool>("Demo:Enabled"))
        {
            Enqueue("simulator", TournamentStartedForSimulator.MessageType,
                new TournamentStartedForSimulator(teams.Select(team => team.Id).ToArray(), gameIds));
            Enqueue("simulator", DemoTournamentOwnership.MessageType, new DemoTournamentOwnership(tournament.Organizer));
        }

        void Enqueue<T>(string destination, string type, T data)
            => outbox.Enqueue(destination, type, tournament.Id, null, data, cause);
    }

    private static CommandResult Success(Tournament tournament, int status = 200) =>
        new(status, JsonSerializer.Serialize(new TournamentCommandResponse(
            tournament.Id, tournament.Status.ToString(), tournament.Revision), Json));
}

internal sealed record CommandContext(string Actor, string Key, long? Revision);
internal sealed record CommandResult(int Status, string Json);

public sealed record CreateTournament(string? Id, string? Name, DateTimeOffset Starts,
    DateTimeOffset Ends, string? Regulation, string[]? Jury, string? Senior, int? TeamSize, string? TiePolicy, bool IsDemo = false);
public sealed record UpdateTournament(string? Name, DateTimeOffset? Starts, DateTimeOffset? Ends,
    string? Regulation, string[]? Jury, string? Senior);
public sealed record TournamentCommandResponse(string Id, string Status, long Revision);
public sealed record ApiError(string Code);