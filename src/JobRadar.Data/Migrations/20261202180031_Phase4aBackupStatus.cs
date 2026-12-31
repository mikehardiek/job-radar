using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase4aBackupStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BackupStatus",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    LastBackupAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastBackupFolder = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupStatus", x => x.Id);
                    table.CheckConstraint("CK_BackupStatus_SingleRow", "[Id] = 1");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BackupStatus");
        }
    }
}
