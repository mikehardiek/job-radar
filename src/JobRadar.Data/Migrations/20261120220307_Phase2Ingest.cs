using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <inheritdoc />
    public partial class Phase2Ingest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GuardBaselines",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Kind = table.Column<string>(type: "varchar(10)", nullable: false),
                    Source = table.Column<string>(type: "varchar(30)", nullable: true),
                    RowCount = table.Column<long>(type: "bigint", nullable: true),
                    SchemaVersion = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    SchemaColumnsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuardBaselines", x => x.Id);
                    table.CheckConstraint("CK_GuardBaselines_Kind", "[Kind] IN ('schema', 'source', 'useng')");
                });

            migrationBuilder.CreateTable(
                name: "IngestStageDescriptions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RunId = table.Column<long>(type: "bigint", nullable: false),
                    AtsType = table.Column<string>(type: "varchar(30)", nullable: false),
                    AtsId = table.Column<string>(type: "varchar(900)", nullable: false, collation: "Latin1_General_100_BIN2_UTF8"),
                    Compressed = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    DescriptionMd5 = table.Column<string>(type: "char(32)", nullable: true),
                    DescriptionHash = table.Column<string>(type: "char(64)", nullable: true),
                    Length = table.Column<int>(type: "int", nullable: false),
                    MinHash = table.Column<byte[]>(type: "binary(512)", nullable: true),
                    RemotePhraseHit = table.Column<bool>(type: "bit", nullable: false),
                    LexiconHash = table.Column<string>(type: "char(64)", nullable: true),
                    FetchFailed = table.Column<bool>(type: "bit", nullable: false),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IngestStageDescriptions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IngestStageJobs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RunId = table.Column<long>(type: "bigint", nullable: false),
                    AtsType = table.Column<string>(type: "varchar(30)", nullable: false),
                    AtsId = table.Column<string>(type: "varchar(900)", nullable: false, collation: "Latin1_General_100_BIN2_UTF8"),
                    Tenant = table.Column<string>(type: "varchar(1600)", nullable: true, collation: "Latin1_General_100_BIN2_UTF8"),
                    Url = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    ApplyUrl = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    Company = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CompanyNorm = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    TitleNorm = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Location = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    LocationLabelsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    LocationCountriesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CountryIso = table.Column<string>(type: "varchar(10)", nullable: true),
                    Workplace = table.Column<string>(type: "varchar(10)", nullable: false),
                    PostedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SourceUpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    IsStale = table.Column<bool>(type: "bit", nullable: false),
                    RequisitionId = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    InternalJobId = table.Column<string>(type: "varchar(50)", nullable: true),
                    SalaryMin = table.Column<double>(type: "float", nullable: true),
                    SalaryMax = table.Column<double>(type: "float", nullable: true),
                    SalaryCurrency = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    SalaryPeriod = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    SalarySummary = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    DescriptionMd5 = table.Column<string>(type: "char(32)", nullable: true),
                    DescriptionLength = table.Column<int>(type: "int", nullable: false),
                    RowHash = table.Column<string>(type: "char(64)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IngestStageJobs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IngestStagePresence",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RunId = table.Column<long>(type: "bigint", nullable: false),
                    AtsType = table.Column<string>(type: "varchar(30)", nullable: false),
                    AtsId = table.Column<string>(type: "varchar(900)", nullable: false, collation: "Latin1_General_100_BIN2_UTF8")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IngestStagePresence", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IngestStatus",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastManifestGeneratedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastStaleFailureFor = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastRefusalFor = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastRefusalReason = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LastRefusalAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IngestStatus", x => x.Id);
                    table.CheckConstraint("CK_IngestStatus_SingleRow", "[Id] = 1");
                });

            migrationBuilder.CreateTable(
                name: "Jobs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AtsType = table.Column<string>(type: "varchar(30)", nullable: false),
                    AtsId = table.Column<string>(type: "varchar(900)", nullable: false, collation: "Latin1_General_100_BIN2_UTF8"),
                    Tenant = table.Column<string>(type: "varchar(1600)", nullable: true, collation: "Latin1_General_100_BIN2_UTF8"),
                    Url = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    ApplyUrl = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    Company = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CompanyNorm = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    TitleNorm = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Location = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    LocationLabelsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    LocationCountriesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CountryIso = table.Column<string>(type: "varchar(10)", nullable: true),
                    Workplace = table.Column<string>(type: "varchar(10)", nullable: false),
                    RequisitionId = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    InternalJobId = table.Column<string>(type: "varchar(50)", nullable: true),
                    SalaryMin = table.Column<double>(type: "float", nullable: true),
                    SalaryMax = table.Column<double>(type: "float", nullable: true),
                    SalaryCurrency = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    SalaryPeriod = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    SalarySummary = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    PostedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SourceUpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    IsStale = table.Column<bool>(type: "bit", nullable: false),
                    FirstSeen = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    AgeUnknown = table.Column<bool>(type: "bit", nullable: false),
                    PredecessorJobId = table.Column<long>(type: "bigint", nullable: true),
                    StapplyLastSeen = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    StapplyLastSeenSnapshot = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    StapplyMisses = table.Column<int>(type: "int", nullable: false),
                    LastMissSnapshot = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Status = table.Column<string>(type: "varchar(10)", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClosedReason = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    PostingGroupId = table.Column<long>(type: "bigint", nullable: true),
                    IsGroupKeeper = table.Column<bool>(type: "bit", nullable: false),
                    RepostOfId = table.Column<long>(type: "bigint", nullable: true),
                    RowHash = table.Column<string>(type: "char(64)", nullable: false),
                    DescriptionMd5 = table.Column<string>(type: "char(32)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Jobs", x => x.Id);
                    table.CheckConstraint("CK_Jobs_Status", "[Status] IN ('open', 'closed')");
                    table.CheckConstraint("CK_Jobs_Workplace", "[Workplace] IN ('Unknown', 'Onsite', 'Hybrid', 'Remote')");
                });

            migrationBuilder.CreateTable(
                name: "Runs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Kind = table.Column<string>(type: "varchar(20)", nullable: false),
                    Trigger = table.Column<string>(type: "varchar(20)", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    State = table.Column<string>(type: "varchar(30)", nullable: false),
                    SnapshotGeneratedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SliceETagsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ManifestCountsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SchemaVersion = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    SchemaColumnsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SourcesWarnedJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CountsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    FilterSamplesJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SkippedRowsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ArchivePending = table.Column<bool>(type: "bit", nullable: false),
                    DataSizeMb = table.Column<decimal>(type: "decimal(12,2)", precision: 12, scale: 2, nullable: true),
                    Error = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Runs", x => x.Id);
                    table.CheckConstraint("CK_Runs_Kind", "[Kind] IN ('nightly', 'on_demand')");
                    table.CheckConstraint("CK_Runs_State", "[State] IN ('running', 'succeeded', 'failed', 'already_processed', 'no_new_snapshot')");
                    table.CheckConstraint("CK_Runs_Trigger", "[Trigger] IN ('schedule', 'on_demand')");
                });

            migrationBuilder.CreateTable(
                name: "TenantCounts",
                columns: table => new
                {
                    AtsType = table.Column<string>(type: "varchar(30)", nullable: false),
                    TenantKey = table.Column<string>(type: "varchar(1600)", nullable: false, collation: "Latin1_General_100_BIN2_UTF8"),
                    SnapshotGeneratedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    JobCount = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantCounts", x => new { x.AtsType, x.TenantKey, x.SnapshotGeneratedAt })
                        .Annotation("SqlServer:Clustered", false);
                });

            migrationBuilder.CreateTable(
                name: "JobDescriptions",
                columns: table => new
                {
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    Compressed = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    DescriptionHash = table.Column<string>(type: "char(64)", nullable: true),
                    Length = table.Column<int>(type: "int", nullable: false),
                    MinHash = table.Column<byte[]>(type: "binary(512)", nullable: true),
                    RemotePhraseHit = table.Column<bool>(type: "bit", nullable: false),
                    LexiconHash = table.Column<string>(type: "char(64)", nullable: true),
                    SourceMd5 = table.Column<string>(type: "char(32)", nullable: true),
                    FetchFailed = table.Column<bool>(type: "bit", nullable: false),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobDescriptions", x => x.JobId);
                    table.ForeignKey(
                        name: "FK_JobDescriptions_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VerdictChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    RunId = table.Column<long>(type: "bigint", nullable: true),
                    ChangedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FromState = table.Column<string>(type: "varchar(20)", nullable: true),
                    FromRemovedBy = table.Column<string>(type: "varchar(20)", nullable: true),
                    FromReason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    ToState = table.Column<string>(type: "varchar(20)", nullable: false),
                    ToRemovedBy = table.Column<string>(type: "varchar(20)", nullable: true),
                    ToReason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VerdictChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VerdictChanges_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Verdicts",
                columns: table => new
                {
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<string>(type: "varchar(20)", nullable: false),
                    NotScreenedReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    PrefilterRemovedBy = table.Column<string>(type: "varchar(20)", nullable: true),
                    PrefilterReason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    PrefilterFlagsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    OverrideState = table.Column<string>(type: "varchar(20)", nullable: true),
                    OverrideReason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    RemovedBy = table.Column<string>(type: "varchar(20)", nullable: true),
                    RemovedReason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Verdicts", x => x.JobId);
                    table.CheckConstraint("CK_Verdicts_PrefilterRemovedBy", "[PrefilterRemovedBy] IS NULL OR [PrefilterRemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'dedupe', 'decision', 'salary', 'unconfirmed_gone')");
                    table.CheckConstraint("CK_Verdicts_Removed", "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL AND [RemovedBy] COLLATE Latin1_General_100_BIN2 IN ('ingest_filter', 'title', 'stale_posting', 'location', 'remote_signal', 'dedupe', 'decision', 'salary', 'unconfirmed_gone') AND LEN(REPLACE(REPLACE(REPLACE(REPLACE([RemovedReason], CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0)");
                    table.CheckConstraint("CK_Verdicts_State", "[State] IN ('not_screened', 'removed')");
                    table.ForeignKey(
                        name: "FK_Verdicts_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuardBaselines_Kind_Source",
                table: "GuardBaselines",
                columns: new[] { "Kind", "Source" });

            migrationBuilder.CreateIndex(
                name: "IX_IngestStageDescriptions_RunId_AtsType_AtsId",
                table: "IngestStageDescriptions",
                columns: new[] { "RunId", "AtsType", "AtsId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IngestStageJobs_RunId_AtsType_AtsId",
                table: "IngestStageJobs",
                columns: new[] { "RunId", "AtsType", "AtsId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IngestStagePresence_RunId_AtsType_AtsId",
                table: "IngestStagePresence",
                columns: new[] { "RunId", "AtsType", "AtsId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_AtsType_AtsId",
                table: "Jobs",
                columns: new[] { "AtsType", "AtsId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_PostingGroupId",
                table: "Jobs",
                column: "PostingGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_Status",
                table: "Jobs",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_Runs_StartedAt",
                table: "Runs",
                column: "StartedAt");

            migrationBuilder.CreateIndex(
                name: "IX_TenantCounts_SnapshotGeneratedAt",
                table: "TenantCounts",
                column: "SnapshotGeneratedAt");

            migrationBuilder.CreateIndex(
                name: "IX_VerdictChanges_JobId",
                table: "VerdictChanges",
                column: "JobId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GuardBaselines");

            migrationBuilder.DropTable(
                name: "IngestStageDescriptions");

            migrationBuilder.DropTable(
                name: "IngestStageJobs");

            migrationBuilder.DropTable(
                name: "IngestStagePresence");

            migrationBuilder.DropTable(
                name: "IngestStatus");

            migrationBuilder.DropTable(
                name: "JobDescriptions");

            migrationBuilder.DropTable(
                name: "Runs");

            migrationBuilder.DropTable(
                name: "TenantCounts");

            migrationBuilder.DropTable(
                name: "VerdictChanges");

            migrationBuilder.DropTable(
                name: "Verdicts");

            migrationBuilder.DropTable(
                name: "Jobs");
        }
    }
}
