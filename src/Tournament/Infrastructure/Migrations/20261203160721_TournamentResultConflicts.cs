using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.TournamentService.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TournamentResultConflicts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RejectionCode",
                table: "inbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "result_conflicts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    GameKey = table.Column<string>(type: "TEXT", nullable: false),
                    AcceptedEventId = table.Column<string>(type: "TEXT", nullable: false),
                    IncomingEventId = table.Column<string>(type: "TEXT", nullable: false),
                    IncomingPayload = table.Column<string>(type: "TEXT", nullable: false),
                    DetectedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ResolvedBy = table.Column<string>(type: "TEXT", nullable: true),
                    ResolutionReason = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_result_conflicts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_result_conflicts_IncomingEventId",
                table: "result_conflicts",
                column: "IncomingEventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_result_conflicts_TournamentId_GameKey_ResolvedAt",
                table: "result_conflicts",
                columns: new[] { "TournamentId", "GameKey", "ResolvedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "result_conflicts");

            migrationBuilder.DropColumn(
                name: "RejectionCode",
                table: "inbox");
        }
    }
}
