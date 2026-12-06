using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.ResultsService.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InboxRetryScheduling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NextAttemptAtUtc",
                table: "InboxMessages",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.CreateIndex(
                name: "IX_InboxMessages_Status_NextAttemptAtUtc_ReceivedAtUtc",
                table: "InboxMessages",
                columns: new[] { "Status", "NextAttemptAtUtc", "ReceivedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InboxMessages_Status_NextAttemptAtUtc_ReceivedAtUtc",
                table: "InboxMessages");

            migrationBuilder.DropColumn(
                name: "NextAttemptAtUtc",
                table: "InboxMessages");
        }
    }
}
