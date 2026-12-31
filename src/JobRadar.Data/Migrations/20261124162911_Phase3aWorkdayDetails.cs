using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3aWorkdayDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WorkdayDetails",
                columns: table => new
                {
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "varchar(10)", nullable: false),
                    HttpStatus = table.Column<int>(type: "int", nullable: true),
                    LocationsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RemoteType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    PostedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    SourceLocation = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    NotFoundCount = table.Column<int>(type: "int", nullable: false),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkdayDetails", x => x.JobId);
                    table.CheckConstraint("CK_WorkdayDetails_Status", "[Status] COLLATE Latin1_General_100_BIN2 IN ('ok', 'failed', 'gone')");
                    table.ForeignKey(
                        name: "FK_WorkdayDetails_Jobs_JobId",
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
                name: "WorkdayDetails");
        }
    }
}
