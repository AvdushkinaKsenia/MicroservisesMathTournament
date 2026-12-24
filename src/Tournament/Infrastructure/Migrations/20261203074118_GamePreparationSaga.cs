using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.TournamentService.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GamePreparationSaga : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Attempts",
                table: "outbox",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeadLetteredAt",
                table: "outbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastError",
                table: "outbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "NextAttemptUnixMs",
                table: "outbox",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SentAt",
                table: "outbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AppealsDue",
                table: "games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SolutionsDue",
                table: "games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Status",
                table: "games",
                type: "TEXT",
                nullable: false,
                defaultValue: "Configured");

            migrationBuilder.CreateTable(
                name: "game_preparations",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameId = table.Column<string>(type: "TEXT", nullable: false),
                    Number = table.Column<int>(type: "INTEGER", nullable: false),
                    DeadlineUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Phase = table.Column<string>(type: "TEXT", nullable: false),
                    Failure = table.Column<string>(type: "TEXT", nullable: true),
                    ScoreboardReleased = table.Column<bool>(type: "INTEGER", nullable: false),
                    FormsReleased = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_game_preparations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_game_preparations_games_TournamentId_GameId",
                        columns: x => new { x.TournamentId, x.GameId },
                        principalTable: "games",
                        principalColumns: new[] { "TournamentId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "inbox",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_inbox", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_outbox_Destination_SentAt_DeadLetteredAt_NextAttemptUnixMs",
                table: "outbox",
                columns: new[] { "Destination", "SentAt", "DeadLetteredAt", "NextAttemptUnixMs" });

            migrationBuilder.CreateIndex(
                name: "IX_game_preparations_Phase_DeadlineUnixMs",
                table: "game_preparations",
                columns: new[] { "Phase", "DeadlineUnixMs" });

            migrationBuilder.CreateIndex(
                name: "IX_game_preparations_TournamentId_GameId_Number",
                table: "game_preparations",
                columns: new[] { "TournamentId", "GameId", "Number" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "game_preparations");

            migrationBuilder.DropTable(
                name: "inbox");

            migrationBuilder.DropIndex(
                name: "IX_outbox_Destination_SentAt_DeadLetteredAt_NextAttemptUnixMs",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "Attempts",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "DeadLetteredAt",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "LastError",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "NextAttemptUnixMs",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "SentAt",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "AppealsDue",
                table: "games");

            migrationBuilder.DropColumn(
                name: "SolutionsDue",
                table: "games");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "games");
        }
    }
}
