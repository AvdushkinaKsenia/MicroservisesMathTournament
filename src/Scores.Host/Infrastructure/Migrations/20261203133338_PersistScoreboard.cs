using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scores.Host.Migrations
{
    /// <inheritdoc />
    public partial class PersistScoreboard : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SnapshotJson",
                table: "tournaments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SnapshotVersion",
                table: "tournaments",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SnapshotJson",
                table: "tournaments");

            migrationBuilder.DropColumn(
                name: "SnapshotVersion",
                table: "tournaments");
        }
    }
}
