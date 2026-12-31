using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3b2bRuleRemovedBy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts",
                sql: "[OverrideState] IS NULL OR ([OverrideState] IN ('kept', 'flagged', 'pending_recheck', 'removed') AND ([OverrideState] <> 'removed' OR ([OverrideRemovedBy] IS NOT NULL AND [OverrideReason] IS NOT NULL AND [OverrideRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('role', 'language', 'iac_years', 'cloud', 'clearance', 'agents_product', 'security_domain', 'enterprise_platform', 'seniority') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([OverrideReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts",
                sql: "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL AND [RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'remote_state', 'dedupe', 'decision', 'salary', 'unconfirmed_gone', 'role', 'language', 'iac_years', 'cloud', 'clearance', 'agents_product', 'security_domain', 'enterprise_platform', 'seniority') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([RemovedReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts");

            // Verdicts are recomputable by the next prefilter pass. Clear the AI override on rows that carry one of the
            // eight rule names, and send a removal by one back to awaiting the screen, so the old constraints can be added.
            migrationBuilder.Sql("""
                UPDATE Verdicts SET OverrideState = NULL, OverrideReason = NULL, OverrideRemovedBy = NULL, OverrideFlagsJson = NULL
                WHERE OverrideRemovedBy COLLATE Latin1_General_100_BIN2 IN
                    ('language', 'iac_years', 'cloud', 'clearance', 'agents_product', 'security_domain', 'enterprise_platform', 'seniority');
                UPDATE Verdicts SET State = 'not_screened', NotScreenedReason = 'awaiting_screen', RemovedBy = NULL, RemovedReason = NULL
                WHERE State = 'removed' AND RemovedBy COLLATE Latin1_General_100_BIN2 IN
                    ('language', 'iac_years', 'cloud', 'clearance', 'agents_product', 'security_domain', 'enterprise_platform', 'seniority');
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts",
                sql: "[OverrideState] IS NULL OR ([OverrideState] IN ('kept', 'flagged', 'pending_recheck', 'removed') AND ([OverrideState] <> 'removed' OR ([OverrideRemovedBy] IS NOT NULL AND [OverrideReason] IS NOT NULL AND [OverrideRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('role') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([OverrideReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts",
                sql: "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL AND [RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'remote_state', 'dedupe', 'decision', 'salary', 'unconfirmed_gone', 'role') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([RemovedReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)");
        }
    }
}
