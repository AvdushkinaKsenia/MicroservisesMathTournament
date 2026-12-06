using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.ResultsService.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScopeGamesToTournament : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_Games",
                table: "Games");

            migrationBuilder.DropIndex(
                name: "IX_GameResults_GameId_TeamId",
                table: "GameResults");

            migrationBuilder.AddPrimaryKey(
                name: "PK_Games",
                table: "Games",
                columns: new[] { "TournamentId", "GameId" });

            migrationBuilder.CreateIndex(
                name: "IX_GameResults_TournamentId_GameId_TeamId",
                table: "GameResults",
                columns: new[] { "TournamentId", "GameId", "TeamId" },
                unique: true);

            migrationBuilder.Sql("""
                UPDATE TournamentStandings
                SET IsWinner = 0
                WHERE TournamentId IN (SELECT TournamentId FROM Tournaments WHERE Status <> 'Completed')
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_Games",
                table: "Games");

            migrationBuilder.DropIndex(
                name: "IX_GameResults_TournamentId_GameId_TeamId",
                table: "GameResults");

            migrationBuilder.AddPrimaryKey(
                name: "PK_Games",
                table: "Games",
                column: "GameId");

            migrationBuilder.CreateIndex(
                name: "IX_GameResults_GameId_TeamId",
                table: "GameResults",
                columns: new[] { "GameId", "TeamId" },
                unique: true);
        }
    }
}
