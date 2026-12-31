using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase4aYearlyPay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PayYearMax",
                table: "Verdicts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PayYearMin",
                table: "Verdicts",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PayYearMax",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "PayYearMin",
                table: "Verdicts");
        }
    }
}
