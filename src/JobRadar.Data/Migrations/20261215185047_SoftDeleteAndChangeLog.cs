using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class SoftDeleteAndChangeLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Applications.JobId becomes unique. Refuse to guess which application of a job to keep: the user unlinks or
            // deletes the extra rows first. The whole migration rolls back.
            migrationBuilder.Sql(
                """
                DECLARE @jobs int = (SELECT COUNT(*) FROM (SELECT [JobId] FROM [Applications] WHERE [JobId] IS NOT NULL GROUP BY [JobId] HAVING COUNT(*) > 1) AS d);
                IF @jobs > 0
                BEGIN
                    DECLARE @message nvarchar(400) = CONCAT(N'Cannot migrate: ', @jobs,
                        N' job(s) have more than one application (Applications.JobId). ',
                        N'Unlink or delete the extra rows, then run db migrate again.');
                    THROW 50001, @message, 1;
                END
                """);

            migrationBuilder.DropIndex(
                name: "IX_Applications_JobId",
                table: "Applications");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "Applications",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "ApplicationNotes",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "ApplicationFiles",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "ApplicationContacts",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "ApplicationAnswers",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ChangeLog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Tool = table.Column<string>(type: "varchar(40)", nullable: false),
                    ApplicationId = table.Column<long>(type: "bigint", nullable: true),
                    JobId = table.Column<long>(type: "bigint", nullable: true),
                    Summary = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    UndoWith = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    PreviousJson = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChangeLog", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Applications_JobId",
                table: "Applications",
                column: "JobId",
                unique: true,
                filter: "[JobId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeLog_ApplicationId",
                table: "ChangeLog",
                column: "ApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeLog_At",
                table: "ChangeLog",
                column: "At");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChangeLog");

            migrationBuilder.DropIndex(
                name: "IX_Applications_JobId",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "ApplicationNotes");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "ApplicationFiles");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "ApplicationContacts");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "ApplicationAnswers");

            migrationBuilder.CreateIndex(
                name: "IX_Applications_JobId",
                table: "Applications",
                column: "JobId");
        }
    }
}
