using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.TournamentService.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LinkDeferredWinnerReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OriginalEventId",
                table: "inbox",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OriginalEventId",
                table: "inbox");
        }
    }
}
