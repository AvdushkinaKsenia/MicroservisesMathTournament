using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.TournamentService.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OperationalAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FinishedAt",
                table: "game_preparations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StartedAt",
                table: "game_preparations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "team_edits",
                columns: table => new
                {
                    TournamentId = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    TeamId = table.Column<string>(type: "TEXT", nullable: false),
                    Actor = table.Column<string>(type: "TEXT", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Renamed = table.Column<bool>(type: "INTEGER", nullable: false),
                    CaptainChanged = table.Column<bool>(type: "INTEGER", nullable: false),
                    RosterChanged = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_team_edits", x => new { x.TournamentId, x.Revision });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "team_edits");

            migrationBuilder.DropColumn(
                name: "FinishedAt",
                table: "game_preparations");

            migrationBuilder.DropColumn(
                name: "StartedAt",
                table: "game_preparations");
        }
    }
}
