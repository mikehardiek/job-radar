using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3bScreenings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_State",
                table: "Verdicts");

            migrationBuilder.AddColumn<string>(
                name: "OverrideFlagsJson",
                table: "Verdicts",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OverrideRemovedBy",
                table: "Verdicts",
                type: "varchar(20)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Screenings",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "varchar(20)", nullable: false),
                    Rule = table.Column<string>(type: "varchar(40)", nullable: true),
                    DescriptionHash = table.Column<string>(type: "varchar(64)", nullable: false),
                    Model = table.Column<string>(type: "varchar(50)", nullable: false),
                    PromptVersion = table.Column<string>(type: "varchar(30)", nullable: false),
                    State = table.Column<string>(type: "varchar(20)", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    CountsAsAttempt = table.Column<bool>(type: "bit", nullable: false),
                    StopReason = table.Column<string>(type: "varchar(30)", nullable: false),
                    ResultJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    QuoteVerified = table.Column<bool>(type: "bit", nullable: true),
                    Transport = table.Column<string>(type: "varchar(10)", nullable: false),
                    RunId = table.Column<long>(type: "bigint", nullable: true),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    InputTokens = table.Column<long>(type: "bigint", nullable: false),
                    OutputTokens = table.Column<long>(type: "bigint", nullable: false),
                    CacheWriteTokens = table.Column<long>(type: "bigint", nullable: false),
                    CacheReadTokens = table.Column<long>(type: "bigint", nullable: false),
                    CostUsd = table.Column<decimal>(type: "decimal(10,6)", precision: 10, scale: 6, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Screenings", x => x.Id);
                    table.CheckConstraint("CK_Screenings_Kind", "[Kind] COLLATE Latin1_General_100_BIN2 IN ('role', 'screen_a', 'screen_b', 'verify', 'audit')");
                    table.CheckConstraint("CK_Screenings_State", "[State] COLLATE Latin1_General_100_BIN2 IN ('ok', 'not_screened_retry')");
                    table.ForeignKey(
                        name: "FK_Screenings_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts",
                sql: "[OverrideState] IS NULL OR ([OverrideState] IN ('kept', 'flagged', 'pending_recheck', 'removed') AND ([OverrideState] <> 'removed' OR ([OverrideRemovedBy] IS NOT NULL AND [OverrideReason] IS NOT NULL AND [OverrideRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('role') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([OverrideReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts",
                sql: "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL AND [RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'remote_state', 'dedupe', 'decision', 'salary', 'unconfirmed_gone', 'role') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([RemovedReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_State",
                table: "Verdicts",
                sql: "[State] IN ('not_screened', 'kept', 'flagged', 'pending_recheck', 'removed')");

            migrationBuilder.CreateIndex(
                name: "IX_Screenings_JobId_Kind_Rule_DescriptionHash_Model_PromptVersion",
                table: "Screenings",
                columns: new[] { "JobId", "Kind", "Rule", "DescriptionHash", "Model", "PromptVersion" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Screenings");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_State",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "OverrideFlagsJson",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "OverrideRemovedBy",
                table: "Verdicts");

            // Verdicts are recomputable by the next prefilter pass. Reset the AI overrides and every row the old
            // constraints would reject (a state only newer builds write, or a removal by an AI rule) back to awaiting the
            // screen, so the old constraints can be added on real data.
            migrationBuilder.Sql("""
                UPDATE Verdicts SET OverrideState = NULL, OverrideReason = NULL
                WHERE OverrideState IS NOT NULL OR OverrideReason IS NOT NULL;
                UPDATE Verdicts SET State = 'not_screened', NotScreenedReason = 'awaiting_screen', RemovedBy = NULL, RemovedReason = NULL
                WHERE State NOT IN ('not_screened', 'removed')
                   OR (State = 'removed' AND (RemovedBy IS NULL OR RemovedBy COLLATE Latin1_General_100_BIN2 NOT IN
                       ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'remote_state', 'dedupe', 'decision', 'salary', 'unconfirmed_gone')));
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts",
                sql: "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL AND [RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'remote_state', 'dedupe', 'decision', 'salary', 'unconfirmed_gone') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([RemovedReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_State",
                table: "Verdicts",
                sql: "[State] IN ('not_screened', 'removed')");
        }
    }
}
