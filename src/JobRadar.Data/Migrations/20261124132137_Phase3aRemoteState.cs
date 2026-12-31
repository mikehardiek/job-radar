using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase3aRemoteState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_PrefilterRemovedBy",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_PrefilterRemovedBy",
                table: "Verdicts",
                sql: "[PrefilterRemovedBy] IS NULL OR [PrefilterRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'remote_state', 'dedupe', 'decision', 'salary', 'unconfirmed_gone')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts",
                sql: "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL AND [RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'remote_state', 'dedupe', 'decision', 'salary', 'unconfirmed_gone') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([RemovedReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_PrefilterRemovedBy",
                table: "Verdicts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_PrefilterRemovedBy",
                table: "Verdicts",
                sql: "[PrefilterRemovedBy] IS NULL OR [PrefilterRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'dedupe', 'decision', 'salary', 'unconfirmed_gone')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Verdicts_Removed",
                table: "Verdicts",
                sql: "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL AND [RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'dedupe', 'decision', 'salary', 'unconfirmed_gone') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([RemovedReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)");
        }
    }
}
