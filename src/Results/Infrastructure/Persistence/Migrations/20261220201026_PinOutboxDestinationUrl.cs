using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MathTournament.ResultsService.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PinOutboxDestinationUrl : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DestinationUrl",
                table: "OutboxDeliveries",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DestinationUrl",
                table: "OutboxDeliveries");
        }
    }
}
