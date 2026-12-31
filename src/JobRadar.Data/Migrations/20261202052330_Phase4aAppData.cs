using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase4aAppData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Interested is no longer an application status (it is a JobActions mark). Refuse to guess what to do with
            // existing rows: the user moves them by hand first. The whole migration rolls back.
            migrationBuilder.Sql(
                """
                DECLARE @interested int = (SELECT COUNT(*) FROM [Applications] WHERE [Status] = N'Interested');
                IF @interested > 0
                BEGIN
                    DECLARE @message nvarchar(400) = CONCAT(N'Cannot migrate: ', @interested,
                        N' Applications row(s) have Status Interested, which is no longer an application status. ',
                        N'Export the tracker, delete or change those rows, then run db migrate again.');
                    THROW 50001, @message, 1;
                END
                """);

            // Applications.JobId had no foreign key until now; clear links that point at no job so the key can be added.
            migrationBuilder.Sql("UPDATE [Applications] SET [JobId] = NULL WHERE [JobId] IS NOT NULL AND [JobId] NOT IN (SELECT [Id] FROM [Jobs])");

            migrationBuilder.AddColumn<string>(
                name: "Comp",
                table: "Applications",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NextStep",
                table: "Applications",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PostingCopyId",
                table: "Applications",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WhereItStands",
                table: "Applications",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ApplicationAnswers",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ApplicationId = table.Column<long>(type: "bigint", nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    Question = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Answer = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationAnswers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ApplicationAnswers_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ApplicationFiles",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ApplicationId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "varchar(12)", nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(260)", maxLength: 260, nullable: false),
                    ContentType = table.Column<string>(type: "varchar(100)", nullable: false),
                    SizeBytes = table.Column<int>(type: "int", nullable: false),
                    Sha256 = table.Column<string>(type: "char(64)", nullable: false),
                    Content = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    UploadedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationFiles", x => x.Id);
                    table.CheckConstraint("CK_ApplicationFiles_Kind", "[Kind] COLLATE Latin1_General_100_BIN2 IN ('resume', 'cover_letter', 'other')");
                    table.ForeignKey(
                        name: "FK_ApplicationFiles_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ApplicationNotes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ApplicationId = table.Column<long>(type: "bigint", nullable: false),
                    On = table.Column<DateOnly>(type: "date", nullable: false),
                    Text = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationNotes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ApplicationNotes_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PostingCopies",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    JobId = table.Column<long>(type: "bigint", nullable: true),
                    Title = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Company = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CompanyNorm = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    TitleNorm = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Location = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    PaySummary = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    Url = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    ApplyUrl = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    DescriptionHtml = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DescriptionText = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    DescriptionHash = table.Column<string>(type: "char(64)", nullable: true),
                    CapturedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Source = table.Column<string>(type: "varchar(10)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PostingCopies", x => x.Id);
                    table.CheckConstraint("CK_PostingCopies_Source", "[Source] COLLATE Latin1_General_100_BIN2 IN ('job', 'tracker', 'manual')");
                    table.ForeignKey(
                        name: "FK_PostingCopies_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "JobActions",
                columns: table => new
                {
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    Action = table.Column<string>(type: "varchar(10)", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompanyNorm = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    TitleNorm = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    DescriptionHash = table.Column<string>(type: "char(64)", nullable: true),
                    PostingCopyId = table.Column<long>(type: "bigint", nullable: true),
                    DecisionId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobActions", x => x.JobId);
                    table.CheckConstraint("CK_JobActions_Action", "[Action] COLLATE Latin1_General_100_BIN2 IN ('interested', 'passed')");
                    table.ForeignKey(
                        name: "FK_JobActions_Decisions_DecisionId",
                        column: x => x.DecisionId,
                        principalTable: "Decisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_JobActions_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_JobActions_PostingCopies_PostingCopyId",
                        column: x => x.PostingCopyId,
                        principalTable: "PostingCopies",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Applications_JobId",
                table: "Applications",
                column: "JobId");

            migrationBuilder.CreateIndex(
                name: "IX_Applications_PostingCopyId",
                table: "Applications",
                column: "PostingCopyId",
                unique: true,
                filter: "[PostingCopyId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationAnswers_ApplicationId_Position",
                table: "ApplicationAnswers",
                columns: new[] { "ApplicationId", "Position" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationFiles_ApplicationId",
                table: "ApplicationFiles",
                column: "ApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationNotes_ApplicationId_On",
                table: "ApplicationNotes",
                columns: new[] { "ApplicationId", "On" });

            migrationBuilder.CreateIndex(
                name: "IX_JobActions_CompanyNorm_TitleNorm_DescriptionHash",
                table: "JobActions",
                columns: new[] { "CompanyNorm", "TitleNorm", "DescriptionHash" });

            migrationBuilder.CreateIndex(
                name: "IX_JobActions_DecisionId",
                table: "JobActions",
                column: "DecisionId");

            migrationBuilder.CreateIndex(
                name: "IX_JobActions_PostingCopyId",
                table: "JobActions",
                column: "PostingCopyId");

            migrationBuilder.CreateIndex(
                name: "IX_PostingCopies_JobId",
                table: "PostingCopies",
                column: "JobId");

            migrationBuilder.AddForeignKey(
                name: "FK_Applications_Jobs_JobId",
                table: "Applications",
                column: "JobId",
                principalTable: "Jobs",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Applications_PostingCopies_PostingCopyId",
                table: "Applications",
                column: "PostingCopyId",
                principalTable: "PostingCopies",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Applications_Jobs_JobId",
                table: "Applications");

            migrationBuilder.DropForeignKey(
                name: "FK_Applications_PostingCopies_PostingCopyId",
                table: "Applications");

            migrationBuilder.DropTable(
                name: "ApplicationAnswers");

            migrationBuilder.DropTable(
                name: "ApplicationFiles");

            migrationBuilder.DropTable(
                name: "ApplicationNotes");

            migrationBuilder.DropTable(
                name: "JobActions");

            migrationBuilder.DropTable(
                name: "PostingCopies");

            migrationBuilder.DropIndex(
                name: "IX_Applications_JobId",
                table: "Applications");

            migrationBuilder.DropIndex(
                name: "IX_Applications_PostingCopyId",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "Comp",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "NextStep",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "PostingCopyId",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "WhereItStands",
                table: "Applications");
        }
    }
}
