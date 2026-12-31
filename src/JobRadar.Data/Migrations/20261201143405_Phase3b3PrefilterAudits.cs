using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3b3PrefilterAudits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PrefilterAudits",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    RunId = table.Column<long>(type: "bigint", nullable: true),
                    RemovedBy = table.Column<string>(type: "varchar(20)", nullable: false),
                    SampledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrefilterAudits", x => x.Id);
                    table.CheckConstraint("CK_PrefilterAudits_RemovedBy", "[RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('title', 'location', 'remote_signal', 'remote_state', 'salary')");
                    table.ForeignKey(
                        name: "FK_PrefilterAudits_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PrefilterAudits_JobId",
                table: "PrefilterAudits",
                column: "JobId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrefilterAudits_RemovedBy_SampledAt",
                table: "PrefilterAudits",
                columns: new[] { "RemovedBy", "SampledAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PrefilterAudits");
        }
    }
}
