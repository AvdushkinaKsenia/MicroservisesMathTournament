using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scores.Host.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class NormalizeScoreFacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SeniorJuryId",
                table: "tournaments",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "tournaments",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "AppealsClosed",
                table: "games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AppealsDue",
                table: "games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AttemptId",
                table: "games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasOfficial",
                table: "games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Position",
                table: "games",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Ready",
                table: "games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "SolutionsClosed",
                table: "games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SolutionsDue",
                table: "games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "game_modifiers",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    FormType = table.Column<string>(type: "TEXT", nullable: false),
                    Factor = table.Column<decimal>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_game_modifiers", x => new { x.TournamentId, x.GameId, x.FormType });
                });

            migrationBuilder.CreateTable(
                name: "game_standings",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    TeamId = table.Column<string>(type: "TEXT", nullable: false),
                    Score = table.Column<decimal>(type: "TEXT", nullable: false),
                    Place = table.Column<int>(type: "INTEGER", nullable: false),
                    Points = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_game_standings", x => new { x.TournamentId, x.GameId, x.TeamId });
                });

            migrationBuilder.CreateTable(
                name: "game_task_rules",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    Position = table.Column<int>(type: "INTEGER", nullable: false),
                    Correct = table.Column<decimal>(type: "TEXT", nullable: false),
                    Incorrect = table.Column<decimal>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_game_task_rules", x => new { x.TournamentId, x.GameId, x.TaskId });
                });

            migrationBuilder.CreateTable(
                name: "manifest_items",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_manifest_items", x => new { x.TournamentId, x.GameId, x.Kind, x.Value });
                });

            migrationBuilder.CreateTable(
                name: "manifests",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    EventId = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_manifests", x => new { x.TournamentId, x.GameId, x.Kind });
                });

            migrationBuilder.CreateTable(
                name: "score_cells",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    TeamId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Points = table.Column<decimal>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_score_cells", x => new { x.TournamentId, x.GameId, x.TeamId, x.TaskId });
                });

            migrationBuilder.CreateTable(
                name: "scoreboard_reservation_items",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    AttemptId = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scoreboard_reservation_items", x => new { x.TournamentId, x.GameId, x.AttemptId, x.Kind, x.Value });
                });

            migrationBuilder.CreateTable(
                name: "scoreboard_reservations",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    AttemptId = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: true),
                    Deadline = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scoreboard_reservations", x => new { x.TournamentId, x.GameId, x.AttemptId });
                });

            migrationBuilder.CreateTable(
                name: "solution_bindings",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    AnonymousId = table.Column<string>(type: "TEXT", nullable: false),
                    TeamId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    FormType = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_solution_bindings", x => new { x.TournamentId, x.GameId, x.AnonymousId });
                });

            migrationBuilder.CreateTable(
                name: "tournament_jury",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    JuryId = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tournament_jury", x => new { x.TournamentId, x.JuryId });
                });

            migrationBuilder.CreateTable(
                name: "tournament_standings",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    TeamId = table.Column<string>(type: "TEXT", nullable: false),
                    Score = table.Column<decimal>(type: "TEXT", nullable: false),
                    Place = table.Column<int>(type: "INTEGER", nullable: false),
                    Points = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tournament_standings", x => new { x.TournamentId, x.TeamId });
                });

            migrationBuilder.CreateTable(
                name: "tournament_teams",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    TeamId = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tournament_teams", x => new { x.TournamentId, x.TeamId });
                });

            migrationBuilder.CreateTable(
                name: "verdict_aliases",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    CanonicalId = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_verdict_aliases", x => new { x.TournamentId, x.GameId, x.EventId });
                });

            migrationBuilder.CreateTable(
                name: "verdicts",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    AnonymousId = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<int>(type: "INTEGER", nullable: false),
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    Outcome = table.Column<string>(type: "TEXT", nullable: false),
                    JuryId = table.Column<string>(type: "TEXT", nullable: false),
                    Authority = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_verdicts", x => new { x.TournamentId, x.GameId, x.AnonymousId, x.Revision });
                });

            migrationBuilder.CreateIndex(
                name: "IX_solution_bindings_TournamentId_GameId_TeamId_TaskId",
                table: "solution_bindings",
                columns: new[] { "TournamentId", "GameId", "TeamId", "TaskId" },
                unique: true);

            migrationBuilder.Sql(LegacyScoreData.Copy);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Restore a pre-migration SQLite backup to downgrade Scores.");
    }
}
