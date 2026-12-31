using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3b2ScreeningChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ChecksJson",
                table: "Screenings",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChecksJson",
                table: "Screenings");
        }
    }
}
