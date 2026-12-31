using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class PayRedesignJobPay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PayYearMax",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "PayYearMin",
                table: "Verdicts");

            migrationBuilder.CreateTable(
                name: "JobPay",
                columns: table => new
                {
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "varchar(12)", nullable: false),
                    UnreadableWhy = table.Column<string>(type: "varchar(20)", nullable: true),
                    YearMin = table.Column<int>(type: "int", nullable: true),
                    YearMax = table.Column<int>(type: "int", nullable: true),
                    Currency = table.Column<string>(type: "char(3)", nullable: true),
                    Shape = table.Column<string>(type: "varchar(8)", nullable: true),
                    Kind = table.Column<string>(type: "varchar(4)", nullable: true),
                    Source = table.Column<string>(type: "varchar(8)", nullable: true),
                    Choice = table.Column<string>(type: "varchar(12)", nullable: true),
                    ChoiceDetail = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    StatedMin = table.Column<decimal>(type: "decimal(14,2)", nullable: true),
                    StatedMax = table.Column<decimal>(type: "decimal(14,2)", nullable: true),
                    StatedPeriod = table.Column<string>(type: "varchar(10)", nullable: true),
                    HasBonus = table.Column<bool>(type: "bit", nullable: false),
                    HasEquity = table.Column<bool>(type: "bit", nullable: false),
                    ExtrasJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Conflict = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobPay", x => x.JobId);
                    table.CheckConstraint("CK_JobPay_Choice", "[Choice] IS NULL OR [Choice] IN ('only', 'metro', 'state', 'catch_all', 'full_span', 'board')");
                    table.CheckConstraint("CK_JobPay_Kind", "[Kind] IS NULL OR [Kind] IN ('base', 'ote')");
                    table.CheckConstraint("CK_JobPay_Ok", "[Status] <> 'ok' OR ([YearMin] IS NOT NULL AND [YearMax] IS NOT NULL AND [YearMin] <= [YearMax] AND [Currency] IS NOT NULL AND [Shape] IS NOT NULL AND [Kind] IS NOT NULL AND [Source] IS NOT NULL AND [Choice] IS NOT NULL)");
                    table.CheckConstraint("CK_JobPay_Shape", "[Shape] IS NULL OR [Shape] IN ('range', 'single', 'from', 'up_to')");
                    table.CheckConstraint("CK_JobPay_Source", "[Source] IS NULL OR [Source] IN ('board', 'text', 'ai')");
                    table.CheckConstraint("CK_JobPay_Status", "[Status] IN ('ok', 'none', 'unreadable')");
                    table.ForeignKey(
                        name: "FK_JobPay_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "JobPay");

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
    }
}
