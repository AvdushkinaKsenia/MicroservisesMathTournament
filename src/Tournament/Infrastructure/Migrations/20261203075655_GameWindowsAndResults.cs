using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.TournamentService.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GameWindowsAndResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AppealsClosed",
                table: "games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "AppealsDueUnixMs",
                table: "games",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SolutionsClosed",
                table: "games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "SolutionsDueUnixMs",
                table: "games",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "games"
                SET "SolutionsDueUnixMs" = CAST(ROUND(unixepoch("SolutionsDue", 'subsec') * 1000) AS INTEGER),
                    "AppealsDueUnixMs" = CAST(ROUND(unixepoch("AppealsDue", 'subsec') * 1000) AS INTEGER)
                WHERE "SolutionsDue" IS NOT NULL OR "AppealsDue" IS NOT NULL
                """);

            migrationBuilder.CreateTable(
                name: "tournament_outcomes",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameKey = table.Column<string>(type: "TEXT", nullable: false),
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    Payload = table.Column<string>(type: "TEXT", nullable: false),
                    Applied = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tournament_outcomes", x => new { x.TournamentId, x.GameKey });
                });

            migrationBuilder.CreateIndex(
                name: "IX_games_Status_AppealsClosed_AppealsDueUnixMs",
                table: "games",
                columns: new[] { "Status", "AppealsClosed", "AppealsDueUnixMs" });

            migrationBuilder.CreateIndex(
                name: "IX_games_Status_SolutionsClosed_SolutionsDueUnixMs",
                table: "games",
                columns: new[] { "Status", "SolutionsClosed", "SolutionsDueUnixMs" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "tournament_outcomes");

            migrationBuilder.DropIndex(
                name: "IX_games_Status_AppealsClosed_AppealsDueUnixMs",
                table: "games");

            migrationBuilder.DropIndex(
                name: "IX_games_Status_SolutionsClosed_SolutionsDueUnixMs",
                table: "games");

            migrationBuilder.DropColumn(
                name: "AppealsClosed",
                table: "games");

            migrationBuilder.DropColumn(
                name: "AppealsDueUnixMs",
                table: "games");

            migrationBuilder.DropColumn(
                name: "SolutionsClosed",
                table: "games");

            migrationBuilder.DropColumn(
                name: "SolutionsDueUnixMs",
                table: "games");
        }
    }
}
