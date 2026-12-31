using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3b2cLocationSalary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts");

            migrationBuilder.AddColumn<string>(
                name: "GroupLocation",
                table: "Verdicts",
                type: "varchar(12)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayBasis",
                table: "Verdicts",
                type: "varchar(12)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FieldsHash",
                table: "Screenings",
                type: "varchar(16)",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_GroupLocation",
                table: "Verdicts",
                sql: "[GroupLocation] IS NULL OR [GroupLocation] COLLATE Latin1_General_100_BIN2 IN ('eligible', 'ambiguous', 'ineligible')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts",
                sql: "[OverrideState] IS NULL OR ([OverrideState] IN ('kept', 'flagged', 'pending_recheck', 'removed') AND ([OverrideState] <> 'removed' OR ([OverrideRemovedBy] IS NOT NULL AND [OverrideReason] IS NOT NULL AND [OverrideRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('role', 'language', 'iac_years', 'cloud', 'clearance', 'agents_product', 'security_domain', 'enterprise_platform', 'seniority', 'location', 'salary') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([OverrideReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_PayBasis",
                table: "Verdicts",
                sql: "[PayBasis] IS NULL OR [PayBasis] COLLATE Latin1_General_100_BIN2 IN ('decided', 'multiple', 'open')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_GroupLocation",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_PayBasis",
                table: "Verdicts");

            // Verdicts are recomputable by the next prefilter pass. Clear an AI override by the location or salary rule, and
            // send an AI removal by one (no prefilter removal) back to awaiting the screen, so the old constraint can be added.
            migrationBuilder.Sql("""
                UPDATE Verdicts SET OverrideState = NULL, OverrideReason = NULL, OverrideRemovedBy = NULL, OverrideFlagsJson = NULL
                WHERE OverrideRemovedBy COLLATE Latin1_General_100_BIN2 IN ('location', 'salary');
                UPDATE Verdicts SET State = 'not_screened', NotScreenedReason = 'awaiting_screen', RemovedBy = NULL, RemovedReason = NULL
                WHERE State = 'removed' AND PrefilterRemovedBy IS NULL AND RemovedBy COLLATE Latin1_General_100_BIN2 IN ('location', 'salary');
                """);

            migrationBuilder.DropColumn(
                name: "GroupLocation",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "PayBasis",
                table: "Verdicts");

            migrationBuilder.DropColumn(
                name: "FieldsHash",
                table: "Screenings");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Override",
                table: "Verdicts",
                sql: "[OverrideState] IS NULL OR ([OverrideState] IN ('kept', 'flagged', 'pending_recheck', 'removed') AND ([OverrideState] <> 'removed' OR ([OverrideRemovedBy] IS NOT NULL AND [OverrideReason] IS NOT NULL AND [OverrideRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('role', 'language', 'iac_years', 'cloud', 'clearance', 'agents_product', 'security_domain', 'enterprise_platform', 'seniority') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([OverrideReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)))");
        }
    }
}
