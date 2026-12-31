using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3b3VerdictScore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Score",
                table: "Verdicts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScoreReasonsJson",
                table: "Verdicts",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Verdicts_Score",
                table: "Verdicts",
                column: "Score",
                descending: new bool[0],
                filter: "[Score] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Verdicts_Score",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "Score",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "ScoreReasonsJson",
                table: "Verdicts");
        }
    }
}
