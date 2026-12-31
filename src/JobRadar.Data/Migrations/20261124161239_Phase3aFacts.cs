using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3aFacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FactsJson",
                table: "JobDescriptions",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FactsVersion",
                table: "JobDescriptions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FactsJson",
                table: "IngestStageDescriptions",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FactsVersion",
                table: "IngestStageDescriptions",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FactsJson",
                table: "JobDescriptions");

            migrationBuilder.DropColumn(
                name: "FactsVersion",
                table: "JobDescriptions");

            migrationBuilder.DropColumn(
                name: "FactsJson",
                table: "IngestStageDescriptions");

            migrationBuilder.DropColumn(
                name: "FactsVersion",
                table: "IngestStageDescriptions");
        }
    }
}
