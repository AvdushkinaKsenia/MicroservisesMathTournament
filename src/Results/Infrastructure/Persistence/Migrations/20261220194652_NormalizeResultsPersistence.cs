using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.ResultsService.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NormalizeResultsPersistence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GameClosures",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TournamentId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    GameId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    WindowType = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false),
                    DeadlineUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SourceEventId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ReceivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameClosures", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GameClosures_Games_TournamentId_GameId",
                        columns: x => new { x.TournamentId, x.GameId },
                        principalTable: "Games",
                        principalColumns: new[] { "TournamentId", "GameId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GameWindows",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    GameId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    SolutionsDueUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    AppealsDueUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameWindows", x => new { x.TournamentId, x.GameId });
                    table.ForeignKey(
                        name: "FK_GameWindows_Games_TournamentId_GameId",
                        columns: x => new { x.TournamentId, x.GameId },
                        principalTable: "Games",
                        principalColumns: new[] { "TournamentId", "GameId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ScoresSnapshots",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    GameId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    SourceEventId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ConfirmedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScoresSnapshots", x => new { x.TournamentId, x.GameId });
                    table.ForeignKey(
                        name: "FK_ScoresSnapshots_Games_TournamentId_GameId",
                        columns: x => new { x.TournamentId, x.GameId },
                        principalTable: "Games",
                        principalColumns: new[] { "TournamentId", "GameId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TournamentTeams",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    TeamId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TournamentTeams", x => new { x.TournamentId, x.TeamId });
                    table.ForeignKey(
                        name: "FK_TournamentTeams_Tournaments_TournamentId",
                        column: x => x.TournamentId,
                        principalTable: "Tournaments",
                        principalColumn: "TournamentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GameClosures_SourceEventId",
                table: "GameClosures",
                column: "SourceEventId");

            migrationBuilder.CreateIndex(
                name: "IX_GameClosures_TournamentId_GameId_WindowType",
                table: "GameClosures",
                columns: new[] { "TournamentId", "GameId", "WindowType" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GameWindows_AppealsDueUtc",
                table: "GameWindows",
                column: "AppealsDueUtc");

            migrationBuilder.CreateIndex(
                name: "IX_GameWindows_SolutionsDueUtc",
                table: "GameWindows",
                column: "SolutionsDueUtc");

            migrationBuilder.CreateIndex(
                name: "IX_ScoresSnapshots_ConfirmedAtUtc",
                table: "ScoresSnapshots",
                column: "ConfirmedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_ScoresSnapshots_SourceEventId",
                table: "ScoresSnapshots",
                column: "SourceEventId");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentTeams_TeamId",
                table: "TournamentTeams",
                column: "TeamId");

            migrationBuilder.AddForeignKey(
                name: "FK_Games_Tournaments_TournamentId",
                table: "Games",
                column: "TournamentId",
                principalTable: "Tournaments",
                principalColumn: "TournamentId",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Games_Tournaments_TournamentId",
                table: "Games");

            migrationBuilder.DropTable(
                name: "GameClosures");

            migrationBuilder.DropTable(
                name: "GameWindows");

            migrationBuilder.DropTable(
                name: "ScoresSnapshots");

            migrationBuilder.DropTable(
                name: "TournamentTeams");
        }
    }
}
