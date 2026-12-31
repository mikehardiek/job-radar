using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class TrackerRoundsContactsPrep : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ApplicationContacts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ApplicationId = table.Column<long>(type: "bigint", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Role = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Relationship = table.Column<string>(type: "varchar(20)", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    LinkedInUrl = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    Note = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationContacts", x => x.Id);
                    table.CheckConstraint("CK_ApplicationContacts_Relationship", "[Relationship] COLLATE Latin1_General_100_BIN2 IN ('recruiter', 'hiring_manager', 'interviewer', 'referral', 'other')");
                    table.ForeignKey(
                        name: "FK_ApplicationContacts_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "InterviewRounds",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ApplicationId = table.Column<long>(type: "bigint", nullable: false),
                    On = table.Column<DateOnly>(type: "date", nullable: false),
                    At = table.Column<TimeOnly>(type: "time(0)", nullable: true),
                    Kind = table.Column<string>(type: "varchar(20)", nullable: false),
                    Format = table.Column<string>(type: "varchar(10)", nullable: true),
                    LengthMinutes = table.Column<int>(type: "int", nullable: true),
                    Status = table.Column<string>(type: "varchar(10)", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    PrepNotes = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    QuestionsAsked = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    WentWell = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    WeakSpots = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Read = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Outcome = table.Column<string>(type: "varchar(10)", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InterviewRounds", x => x.Id);
                    table.CheckConstraint("CK_InterviewRounds_Format", "[Format] IS NULL OR [Format] COLLATE Latin1_General_100_BIN2 IN ('phone', 'video', 'onsite')");
                    table.CheckConstraint("CK_InterviewRounds_Kind", "[Kind] COLLATE Latin1_General_100_BIN2 IN ('recruiter_screen', 'hiring_manager', 'technical', 'panel', 'executive', 'other')");
                    table.CheckConstraint("CK_InterviewRounds_Outcome", "[Outcome] IS NULL OR [Outcome] COLLATE Latin1_General_100_BIN2 IN ('moving_on', 'rejected', 'waiting')");
                    table.CheckConstraint("CK_InterviewRounds_Status", "[Status] COLLATE Latin1_General_100_BIN2 IN ('scheduled', 'done', 'cancelled')");
                    table.ForeignKey(
                        name: "FK_InterviewRounds_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PrepDocuments",
                columns: table => new
                {
                    ApplicationId = table.Column<long>(type: "bigint", nullable: false),
                    Text = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    PreviousText = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrepDocuments", x => x.ApplicationId);
                    table.ForeignKey(
                        name: "FK_PrepDocuments_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "InterviewRoundContacts",
                columns: table => new
                {
                    RoundId = table.Column<long>(type: "bigint", nullable: false),
                    ContactId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InterviewRoundContacts", x => new { x.RoundId, x.ContactId });
                    table.ForeignKey(
                        name: "FK_InterviewRoundContacts_ApplicationContacts_ContactId",
                        column: x => x.ContactId,
                        principalTable: "ApplicationContacts",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_InterviewRoundContacts_InterviewRounds_RoundId",
                        column: x => x.RoundId,
                        principalTable: "InterviewRounds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationContacts_ApplicationId",
                table: "ApplicationContacts",
                column: "ApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_InterviewRoundContacts_ContactId",
                table: "InterviewRoundContacts",
                column: "ContactId");

            migrationBuilder.CreateIndex(
                name: "IX_InterviewRounds_ApplicationId",
                table: "InterviewRounds",
                column: "ApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_InterviewRounds_Status_On",
                table: "InterviewRounds",
                columns: new[] { "Status", "On" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InterviewRoundContacts");

            migrationBuilder.DropTable(
                name: "PrepDocuments");

            migrationBuilder.DropTable(
                name: "ApplicationContacts");

            migrationBuilder.DropTable(
                name: "InterviewRounds");
        }
    }
}
