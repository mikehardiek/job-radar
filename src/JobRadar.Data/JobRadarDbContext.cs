using JobRadar.Core.Prefilter;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace JobRadar.Data;

public class JobRadarDbContext(DbContextOptions<JobRadarDbContext> options) : DbContext(options)
{
    public DbSet<ProfileRow> Profiles => Set<ProfileRow>();
    public DbSet<DecisionRow> Decisions => Set<DecisionRow>();
    public DbSet<ApplicationRow> Applications => Set<ApplicationRow>();
    public DbSet<JobRow> Jobs => Set<JobRow>();
    public DbSet<JobDescriptionRow> JobDescriptions => Set<JobDescriptionRow>();
    public DbSet<RunRow> Runs => Set<RunRow>();
    public DbSet<IngestStatusRow> IngestStatus => Set<IngestStatusRow>();
    public DbSet<BackupStatusRow> BackupStatus => Set<BackupStatusRow>();
    public DbSet<VerdictRow> Verdicts => Set<VerdictRow>();
    public DbSet<VerdictChangeRow> VerdictChanges => Set<VerdictChangeRow>();
    public DbSet<JobPayRow> JobPay => Set<JobPayRow>();
    public DbSet<GuardBaselineRow> GuardBaselines => Set<GuardBaselineRow>();
    public DbSet<TenantCountRow> TenantCounts => Set<TenantCountRow>();
    public DbSet<IngestStageJobRow> IngestStageJobs => Set<IngestStageJobRow>();
    public DbSet<IngestStageDescriptionRow> IngestStageDescriptions => Set<IngestStageDescriptionRow>();
    public DbSet<IngestStagePresenceRow> IngestStagePresence => Set<IngestStagePresenceRow>();
    public DbSet<WorkdayDetailRow> WorkdayDetails => Set<WorkdayDetailRow>();
    public DbSet<ListingCheckRow> ListingChecks => Set<ListingCheckRow>();
    public DbSet<PostingFormatRow> PostingFormats => Set<PostingFormatRow>();
    public DbSet<ScreeningRow> Screenings => Set<ScreeningRow>();
    public DbSet<PrefilterAuditRow> PrefilterAudits => Set<PrefilterAuditRow>();
    public DbSet<EvalSpendRow> EvalSpend => Set<EvalSpendRow>();
    public DbSet<JobActionRow> JobActions => Set<JobActionRow>();
    public DbSet<PostingCopyRow> PostingCopies => Set<PostingCopyRow>();
    public DbSet<ApplicationAnswerRow> ApplicationAnswers => Set<ApplicationAnswerRow>();
    public DbSet<ApplicationNoteRow> ApplicationNotes => Set<ApplicationNoteRow>();
    public DbSet<ApplicationFileRow> ApplicationFiles => Set<ApplicationFileRow>();
    public DbSet<ApplicationContactRow> ApplicationContacts => Set<ApplicationContactRow>();
    public DbSet<InterviewRoundRow> InterviewRounds => Set<InterviewRoundRow>();
    public DbSet<InterviewRoundContactRow> InterviewRoundContacts => Set<InterviewRoundContactRow>();
    public DbSet<PrepDocumentRow> PrepDocuments => Set<PrepDocumentRow>();
    public DbSet<ChangeLogRow> ChangeLog => Set<ChangeLogRow>();

    /// <summary>
    /// Binary UTF-8 collation for ATS ids, tenants and tenant keys, on varchar columns. Binary: ids differing only in
    /// case are distinct postings. UTF-8: any Unicode text is stored byte-exactly (a code-page varchar would turn
    /// non-Latin-1 characters into '?' and collapse distinct ids). varchar lengths are bytes, so non-ASCII text fits
    /// fewer characters; over-length values are skipped and counted by the staging overflow rule.
    /// </summary>
    public const string BinaryUtf8Collation = "Latin1_General_100_BIN2_UTF8";

    /// <summary>Binary (code-point) comparison, for check constraints over closed sets of ASCII values.</summary>
    public const string BinaryCollation = "Latin1_General_100_BIN2";

    /// <summary>Tenant and tenant-key length in bytes: 400 characters of up to 4 UTF-8 bytes each.</summary>
    private const string TenantColumnType = "varchar(1600)";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProfileRow>(e =>
        {
            e.ToTable("Profiles", t => t.HasCheckConstraint("CK_Profiles_SingleRow", "[Id] = 1"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Json).IsRequired();
        });

        modelBuilder.Entity<DecisionRow>(e =>
        {
            e.ToTable("Decisions", t => t.HasCheckConstraint("CK_Decisions_CompanyNorm", "LEN([CompanyNorm]) > 0"));
            e.Property(x => x.Scope).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Company).HasMaxLength(200).IsRequired();
            e.Property(x => x.CompanyNorm).HasMaxLength(200).IsRequired();
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.TitleNorm).HasMaxLength(300);
            e.Property(x => x.Reason).IsRequired();
            e.Property(x => x.Revisit).HasMaxLength(200);
            e.HasIndex(x => new { x.Scope, x.CompanyNorm, x.TitleNorm, x.Kind }).IsUnique().HasFilter(null);
        });

        modelBuilder.Entity<ApplicationRow>(e =>
        {
            e.ToTable("Applications");
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Company).HasMaxLength(200).IsRequired();
            e.Property(x => x.CompanyNorm).HasMaxLength(200).IsRequired();
            e.Property(x => x.Title).HasMaxLength(300).IsRequired();
            e.Property(x => x.TitleNorm).HasMaxLength(300).IsRequired();
            e.Property(x => x.ResumeVariant).HasMaxLength(50);
            e.Property(x => x.Url).HasMaxLength(2000);
            e.Property(x => x.Source).HasMaxLength(30).IsRequired();
            e.Property(x => x.WhereItStands).HasMaxLength(500);
            e.Property(x => x.Comp).HasMaxLength(200);
            e.Property(x => x.NextStep).HasMaxLength(500);
            e.HasIndex(x => x.CompanyNorm);
            // One application per job, removed ones included: restore brings a removed application back rather than a second one.
            e.HasIndex(x => x.JobId).IsUnique().HasFilter("[JobId] IS NOT NULL");
            e.HasIndex(x => x.PostingCopyId).IsUnique().HasFilter("[PostingCopyId] IS NOT NULL");
        });

        ConfigureIngest(modelBuilder);
        ConfigureApp(modelBuilder);
        ConfigureRemovedFilters(modelBuilder);
    }

    /// <summary>
    /// Removed rows (DeletedAt set) are hidden everywhere, and so is everything under a removed application; only the row the
    /// user removed is stamped. Paths that must see every row (backups, import, renormalize, posting-copy clean-up, the
    /// one-application-per-job check) use IgnoreQueryFilters. An instance method so the filters can use <see cref="DbContext.Set{T}()"/>.
    /// </summary>
    private void ConfigureRemovedFilters(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ApplicationRow>().HasQueryFilter(a => a.DeletedAt == null);
        modelBuilder.Entity<ApplicationNoteRow>().HasQueryFilter(x => x.DeletedAt == null && Set<ApplicationRow>().Any(a => a.Id == x.ApplicationId));
        modelBuilder.Entity<ApplicationAnswerRow>().HasQueryFilter(x => x.DeletedAt == null && Set<ApplicationRow>().Any(a => a.Id == x.ApplicationId));
        modelBuilder.Entity<ApplicationContactRow>().HasQueryFilter(x => x.DeletedAt == null && Set<ApplicationRow>().Any(a => a.Id == x.ApplicationId));
        modelBuilder.Entity<ApplicationFileRow>().HasQueryFilter(x => x.DeletedAt == null && Set<ApplicationRow>().Any(a => a.Id == x.ApplicationId));
        modelBuilder.Entity<InterviewRoundRow>().HasQueryFilter(x => Set<ApplicationRow>().Any(a => a.Id == x.ApplicationId));
        modelBuilder.Entity<PrepDocumentRow>().HasQueryFilter(x => Set<ApplicationRow>().Any(a => a.Id == x.ApplicationId));
        modelBuilder.Entity<InterviewRoundContactRow>().HasQueryFilter(l =>
            Set<InterviewRoundRow>().Any(r => r.Id == l.RoundId) && Set<ApplicationContactRow>().Any(c => c.Id == l.ContactId));
    }

    private static void ConfigureIngest(ModelBuilder modelBuilder)
    {
        var removedBySet = string.Join(", ", VerdictValues.RemovedBy.Select(v => $"'{v}'"));
        var prefilterBySet = string.Join(", ", VerdictValues.PrefilterRemovedBy.Select(v => $"'{v}'"));
        var aiBySet = string.Join(", ", VerdictValues.AiRemovedBy.Select(v => $"'{v}'"));

        modelBuilder.Entity<JobRow>(e =>
        {
            e.ToTable("Jobs", t =>
            {
                t.HasCheckConstraint("CK_Jobs_Status", "[Status] IN ('open', 'closed')");
                t.HasCheckConstraint("CK_Jobs_Workplace", "[Workplace] IN ('Unknown', 'Onsite', 'Hybrid', 'Remote')");
            });
            ConfigureAtsKey(e.Property(x => x.AtsType), e.Property(x => x.AtsId));
            e.HasIndex(x => new { x.AtsType, x.AtsId }).IsUnique();
            ConfigureTenant(e.Property(x => x.Tenant));
            e.Property(x => x.Url).HasMaxLength(2000).IsRequired();
            e.Property(x => x.ApplyUrl).HasMaxLength(2000);
            e.Property(x => x.Company).HasMaxLength(500).IsRequired();
            e.Property(x => x.CompanyNorm).HasMaxLength(500).IsRequired();
            e.Property(x => x.Title).HasMaxLength(1000).IsRequired();
            e.Property(x => x.TitleNorm).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Location).HasMaxLength(2000);
            e.Property(x => x.LocationLabelsJson).IsRequired();
            e.Property(x => x.LocationCountriesJson).IsRequired();
            e.Property(x => x.CountryIso).HasColumnType("varchar(10)");
            e.Property(x => x.Workplace).HasConversion<string>().HasColumnType("varchar(10)");
            e.Property(x => x.RequisitionId).HasMaxLength(300);
            e.Property(x => x.InternalJobId).HasColumnType("varchar(50)");
            e.Property(x => x.SalaryCurrency).HasMaxLength(20);
            e.Property(x => x.SalaryPeriod).HasMaxLength(20);
            e.Property(x => x.SalarySummary).HasMaxLength(1000);
            e.Property(x => x.Status).HasColumnType("varchar(10)").IsRequired();
            e.Property(x => x.ClosedReason).HasMaxLength(300);
            e.Property(x => x.RowHash).HasColumnType("char(64)").IsRequired();
            e.Property(x => x.DescriptionMd5).HasColumnType("char(32)");
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.PostingGroupId);
        });

        modelBuilder.Entity<JobDescriptionRow>(e =>
        {
            e.ToTable("JobDescriptions");
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).ValueGeneratedNever();
            e.HasOne<JobRow>().WithOne().HasForeignKey<JobDescriptionRow>(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Compressed).HasColumnType("varbinary(max)");
            e.Property(x => x.DescriptionHash).HasColumnType("char(64)");
            e.Property(x => x.MinHash).HasColumnType("binary(512)");
            e.Property(x => x.LexiconHash).HasColumnType("char(64)");
            e.Property(x => x.SourceMd5).HasColumnType("char(32)");
        });

        modelBuilder.Entity<WorkdayDetailRow>(e =>
        {
            e.ToTable("WorkdayDetails", t => t.HasCheckConstraint(
                "CK_WorkdayDetails_Status", $"[Status] COLLATE {BinaryCollation} IN ('ok', 'failed', 'gone')"));
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).ValueGeneratedNever();
            e.HasOne<JobRow>().WithOne().HasForeignKey<WorkdayDetailRow>(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Status).HasColumnType("varchar(10)").IsRequired();
            e.Property(x => x.LocationsJson).IsRequired();
            e.Property(x => x.RemoteType).HasMaxLength(100);
            e.Property(x => x.PostedOn).HasColumnType("date");
            e.Property(x => x.SourceLocation).HasMaxLength(450);
        });

        modelBuilder.Entity<ListingCheckRow>(e =>
        {
            e.ToTable("ListingChecks");
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).ValueGeneratedNever();
            e.HasOne<JobRow>().WithOne().HasForeignKey<ListingCheckRow>(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PostingFormatRow>(e =>
        {
            e.ToTable("PostingFormats");
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).ValueGeneratedNever();
            e.Property(x => x.Html).HasColumnType("nvarchar(max)").IsRequired();
            e.Property(x => x.DescriptionHash).HasColumnType("char(64)");
            e.HasOne<JobRow>().WithOne().HasForeignKey<PostingFormatRow>(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RunRow>(e =>
        {
            e.ToTable("Runs", t =>
            {
                t.HasCheckConstraint("CK_Runs_Kind", "[Kind] IN ('nightly', 'on_demand')");
                t.HasCheckConstraint("CK_Runs_Trigger", "[Trigger] IN ('schedule', 'on_demand')");
                t.HasCheckConstraint("CK_Runs_State", "[State] IN ('running', 'succeeded', 'failed', 'already_processed', 'no_new_snapshot')");
            });
            e.Property(x => x.Kind).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.Trigger).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.State).HasColumnType("varchar(30)").IsRequired();
            e.Property(x => x.ManifestCountsJson).IsRequired();
            e.Property(x => x.SchemaVersion).HasMaxLength(50).IsRequired();
            e.Property(x => x.SchemaColumnsJson).IsRequired();
            e.Property(x => x.DataSizeMb).HasPrecision(12, 2);
            e.HasIndex(x => x.StartedAt);
        });

        modelBuilder.Entity<IngestStatusRow>(e =>
        {
            e.ToTable("IngestStatus", t => t.HasCheckConstraint("CK_IngestStatus_SingleRow", "[Id] = 1"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<BackupStatusRow>(e =>
        {
            e.ToTable("BackupStatus", t => t.HasCheckConstraint("CK_BackupStatus_SingleRow", "[Id] = 1"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.LastBackupFolder).HasMaxLength(1000).IsRequired();
        });

        modelBuilder.Entity<VerdictRow>(e =>
        {
            e.ToTable("Verdicts", t =>
            {
                t.HasCheckConstraint("CK_Verdicts_State", "[State] IN ('not_screened', 'kept', 'flagged', 'pending_recheck', 'removed')");
                // A check constraint only rejects FALSE, so the IS NOT NULL tests keep a NULL (UNKNOWN) from passing.
                t.HasCheckConstraint(
                    "CK_Verdicts_Removed",
                    "[State] <> 'removed' OR ([RemovedBy] IS NOT NULL AND [RemovedReason] IS NOT NULL " +
                    $"AND [RemovedBy] COLLATE {BinaryCollation} IN ({removedBySet}) AND {NonBlank("[RemovedReason]")})");
                t.HasCheckConstraint(
                    "CK_Verdicts_PrefilterRemovedBy",
                    $"[PrefilterRemovedBy] IS NULL OR [PrefilterRemovedBy] COLLATE {BinaryCollation} IN ({prefilterBySet})");
                t.HasCheckConstraint(
                    "CK_Verdicts_Override",
                    "[OverrideState] IS NULL OR ([OverrideState] IN ('kept', 'flagged', 'pending_recheck', 'removed') " +
                    "AND ([OverrideState] <> 'removed' OR ([OverrideRemovedBy] IS NOT NULL AND [OverrideReason] IS NOT NULL " +
                    $"AND [OverrideRemovedBy] COLLATE {BinaryCollation} IN ({aiBySet}) AND {NonBlank("[OverrideReason]")})))");
                t.HasCheckConstraint(
                    "CK_Verdicts_GroupLocation",
                    $"[GroupLocation] IS NULL OR [GroupLocation] COLLATE {BinaryCollation} IN ({string.Join(", ", GroupLocations.All.Select(v => $"'{v}'"))})");
                t.HasCheckConstraint(
                    "CK_Verdicts_PayBasis",
                    $"[PayBasis] IS NULL OR [PayBasis] COLLATE {BinaryCollation} IN ({string.Join(", ", PayBases.All.Select(v => $"'{v}'"))})");
            });
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).ValueGeneratedNever();
            e.HasOne<JobRow>().WithOne().HasForeignKey<VerdictRow>(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.State).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.NotScreenedReason).HasMaxLength(200);
            e.Property(x => x.PrefilterRemovedBy).HasColumnType("varchar(20)");
            e.Property(x => x.PrefilterReason).HasMaxLength(2000);
            e.Property(x => x.OverrideState).HasColumnType("varchar(20)");
            e.Property(x => x.OverrideReason).HasMaxLength(2000);
            e.Property(x => x.OverrideRemovedBy).HasColumnType("varchar(20)");
            e.Property(x => x.RemovedBy).HasColumnType("varchar(20)");
            e.Property(x => x.RemovedReason).HasMaxLength(2000);
            e.Property(x => x.GroupLocation).HasColumnType("varchar(12)");
            e.Property(x => x.PayBasis).HasColumnType("varchar(12)");
            e.HasIndex(x => x.Score).IsDescending().HasFilter("[Score] IS NOT NULL").HasDatabaseName("IX_Verdicts_Score");
        });

        modelBuilder.Entity<JobPayRow>(e =>
        {
            e.ToTable("JobPay", t =>
            {
                t.HasCheckConstraint("CK_JobPay_Status", "[Status] IN ('ok', 'none', 'unreadable')");
                // A check constraint only rejects FALSE, so the IS NOT NULL tests keep a NULL (UNKNOWN) from passing.
                t.HasCheckConstraint(
                    "CK_JobPay_Ok",
                    "[Status] <> 'ok' OR ([YearMin] IS NOT NULL AND [YearMax] IS NOT NULL AND [YearMin] <= [YearMax] " +
                    "AND [Currency] IS NOT NULL AND [Shape] IS NOT NULL AND [Kind] IS NOT NULL AND [Source] IS NOT NULL AND [Choice] IS NOT NULL)");
                t.HasCheckConstraint("CK_JobPay_Shape", "[Shape] IS NULL OR [Shape] IN ('range', 'single', 'from', 'up_to')");
                t.HasCheckConstraint("CK_JobPay_Kind", "[Kind] IS NULL OR [Kind] IN ('base', 'ote')");
                t.HasCheckConstraint("CK_JobPay_Source", "[Source] IS NULL OR [Source] IN ('board', 'text', 'ai')");
                t.HasCheckConstraint(
                    "CK_JobPay_Choice", "[Choice] IS NULL OR [Choice] IN ('only', 'metro', 'state', 'catch_all', 'full_span', 'board')");
            });
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).ValueGeneratedNever();
            e.HasOne<JobRow>().WithOne().HasForeignKey<JobPayRow>(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Status).HasColumnType("varchar(12)").IsRequired();
            e.Property(x => x.UnreadableWhy).HasColumnType("varchar(20)");
            e.Property(x => x.Currency).HasColumnType("char(3)");
            e.Property(x => x.Shape).HasColumnType("varchar(8)");
            e.Property(x => x.Kind).HasColumnType("varchar(4)");
            e.Property(x => x.Source).HasColumnType("varchar(8)");
            e.Property(x => x.Choice).HasColumnType("varchar(12)");
            e.Property(x => x.ChoiceDetail).HasMaxLength(200);
            e.Property(x => x.StatedMin).HasColumnType("decimal(14,2)");
            e.Property(x => x.StatedMax).HasColumnType("decimal(14,2)");
            e.Property(x => x.StatedPeriod).HasColumnType("varchar(10)");
        });

        modelBuilder.Entity<PrefilterAuditRow>(e =>
        {
            e.ToTable("PrefilterAudits", t => t.HasCheckConstraint(
                "CK_PrefilterAudits_RemovedBy",
                $"[RemovedBy] COLLATE {BinaryCollation} IN ({string.Join(", ", JobRadar.Core.Screening.AuditOutcome.Reasons.Select(r => $"'{r}'"))})"));
            e.HasKey(x => x.Id);
            e.HasOne<JobRow>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.RemovedBy).HasColumnType("varchar(20)").IsRequired();
            e.HasIndex(x => x.JobId).IsUnique();
            e.HasIndex(x => new { x.RemovedBy, x.SampledAt });
        });

        modelBuilder.Entity<EvalSpendRow>(e =>
        {
            e.ToTable("EvalSpend");
            e.HasKey(x => x.Id);
            e.Property(x => x.Command).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.CostUsd).HasPrecision(10, 6);
            e.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<ScreeningRow>(e =>
        {
            var kindSet = string.Join(", ", ScreeningKinds.All.Select(v => $"'{v}'"));
            var stateSet = string.Join(", ", ScreeningStates.All.Select(v => $"'{v}'"));
            e.ToTable("Screenings", t =>
            {
                t.HasCheckConstraint("CK_Screenings_Kind", $"[Kind] COLLATE {BinaryCollation} IN ({kindSet})");
                t.HasCheckConstraint("CK_Screenings_State", $"[State] COLLATE {BinaryCollation} IN ({stateSet})");
            });
            e.HasOne<JobRow>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Kind).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.Rule).HasColumnType("varchar(40)");
            e.Property(x => x.DescriptionHash).HasColumnType("varchar(64)").IsRequired();
            e.Property(x => x.Model).HasColumnType("varchar(50)").IsRequired();
            e.Property(x => x.PromptVersion).HasColumnType("varchar(30)").IsRequired();
            e.Property(x => x.State).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.Reason).HasMaxLength(400);
            e.Property(x => x.ChecksJson).HasColumnType("nvarchar(max)");
            e.Property(x => x.FieldsHash).HasColumnType("varchar(16)");
            e.Property(x => x.StopReason).HasColumnType("varchar(30)").IsRequired();
            e.Property(x => x.Transport).HasColumnType("varchar(10)").IsRequired();
            e.Property(x => x.CostUsd).HasPrecision(10, 6);
            e.HasIndex(x => new { x.JobId, x.Kind, x.Rule, x.DescriptionHash, x.Model, x.PromptVersion });
        });

        modelBuilder.Entity<VerdictChangeRow>(e =>
        {
            e.ToTable("VerdictChanges");
            e.HasOne<JobRow>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.FromState).HasColumnType("varchar(20)");
            e.Property(x => x.FromRemovedBy).HasColumnType("varchar(20)");
            e.Property(x => x.FromReason).HasMaxLength(2000);
            e.Property(x => x.ToState).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.ToRemovedBy).HasColumnType("varchar(20)");
            e.Property(x => x.ToReason).HasMaxLength(2000);
            e.HasIndex(x => x.JobId);
        });

        modelBuilder.Entity<GuardBaselineRow>(e =>
        {
            e.ToTable("GuardBaselines", t => t.HasCheckConstraint("CK_GuardBaselines_Kind", "[Kind] IN ('schema', 'source', 'useng')"));
            e.Property(x => x.Kind).HasColumnType("varchar(10)").IsRequired();
            e.Property(x => x.Source).HasColumnType("varchar(30)");
            e.Property(x => x.SchemaVersion).HasMaxLength(50);
            e.HasIndex(x => new { x.Kind, x.Source });
        });

        modelBuilder.Entity<TenantCountRow>(e =>
        {
            e.ToTable("TenantCounts");
            // Nonclustered: the key can exceed the 900-byte clustered limit (1,700 for nonclustered).
            e.HasKey(x => new { x.AtsType, x.TenantKey, x.SnapshotGeneratedAt }).IsClustered(false);
            e.Property(x => x.AtsType).HasColumnType("varchar(30)");
            // A tenant or "company:" plus a company norm; same type and collation as Jobs.Tenant, so they join directly.
            // Key: 30 + 1,600 + 10 = 1,640 bytes, under the 1,700-byte nonclustered limit.
            ConfigureTenant(e.Property(x => x.TenantKey));
            e.HasIndex(x => x.SnapshotGeneratedAt);
        });

        // Staging: an identity key, plus a unique (RunId, AtsType, AtsId) index (938 bytes, over the clustered limit).
        modelBuilder.Entity<IngestStageJobRow>(e =>
        {
            e.ToTable("IngestStageJobs");
            ConfigureAtsKey(e.Property(x => x.AtsType), e.Property(x => x.AtsId));
            e.HasIndex(x => new { x.RunId, x.AtsType, x.AtsId }).IsUnique();
            ConfigureTenant(e.Property(x => x.Tenant));
            e.Property(x => x.Url).HasMaxLength(2000).IsRequired();
            e.Property(x => x.ApplyUrl).HasMaxLength(2000);
            e.Property(x => x.Company).HasMaxLength(500).IsRequired();
            e.Property(x => x.CompanyNorm).HasMaxLength(500).IsRequired();
            e.Property(x => x.Title).HasMaxLength(1000).IsRequired();
            e.Property(x => x.TitleNorm).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Location).HasMaxLength(2000);
            e.Property(x => x.LocationLabelsJson).IsRequired();
            e.Property(x => x.LocationCountriesJson).IsRequired();
            e.Property(x => x.CountryIso).HasColumnType("varchar(10)");
            e.Property(x => x.Workplace).HasConversion<string>().HasColumnType("varchar(10)");
            e.Property(x => x.RequisitionId).HasMaxLength(300);
            e.Property(x => x.InternalJobId).HasColumnType("varchar(50)");
            e.Property(x => x.SalaryCurrency).HasMaxLength(20);
            e.Property(x => x.SalaryPeriod).HasMaxLength(20);
            e.Property(x => x.SalarySummary).HasMaxLength(1000);
            e.Property(x => x.DescriptionMd5).HasColumnType("char(32)");
            e.Property(x => x.RowHash).HasColumnType("char(64)").IsRequired();
        });

        modelBuilder.Entity<IngestStageDescriptionRow>(e =>
        {
            e.ToTable("IngestStageDescriptions");
            ConfigureAtsKey(e.Property(x => x.AtsType), e.Property(x => x.AtsId));
            e.HasIndex(x => new { x.RunId, x.AtsType, x.AtsId }).IsUnique();
            e.Property(x => x.Compressed).HasColumnType("varbinary(max)");
            e.Property(x => x.DescriptionMd5).HasColumnType("char(32)");
            e.Property(x => x.DescriptionHash).HasColumnType("char(64)");
            e.Property(x => x.MinHash).HasColumnType("binary(512)");
            e.Property(x => x.LexiconHash).HasColumnType("char(64)");
        });

        modelBuilder.Entity<IngestStagePresenceRow>(e =>
        {
            e.ToTable("IngestStagePresence");
            ConfigureAtsKey(e.Property(x => x.AtsType), e.Property(x => x.AtsId));
            e.HasIndex(x => new { x.RunId, x.AtsType, x.AtsId }).IsUnique();
        });
    }

    private static void ConfigureApp(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ApplicationRow>(e =>
        {
            e.HasOne<JobRow>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<PostingCopyRow>().WithMany().HasForeignKey(x => x.PostingCopyId).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<PostingCopyRow>(e =>
        {
            var sourceSet = string.Join(", ", PostingCopySources.All.Select(v => $"'{v}'"));
            e.ToTable("PostingCopies", t => t.HasCheckConstraint("CK_PostingCopies_Source", $"[Source] COLLATE {BinaryCollation} IN ({sourceSet})"));
            // The copy outlives its job: deleting the job only clears the link.
            e.HasOne<JobRow>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Title).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Company).HasMaxLength(500).IsRequired();
            e.Property(x => x.CompanyNorm).HasMaxLength(500).IsRequired();
            e.Property(x => x.TitleNorm).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Location).HasMaxLength(2000);
            e.Property(x => x.PaySummary).HasMaxLength(1000);
            e.Property(x => x.Url).HasMaxLength(2000).IsRequired();
            e.Property(x => x.ApplyUrl).HasMaxLength(2000);
            e.Property(x => x.DescriptionHtml).HasColumnType("nvarchar(max)");
            e.Property(x => x.DescriptionText).HasColumnType("nvarchar(max)").IsRequired();
            e.Property(x => x.DescriptionHash).HasColumnType("char(64)");
            e.Property(x => x.Source).HasColumnType("varchar(10)").IsRequired();
            e.HasIndex(x => x.JobId);
        });

        modelBuilder.Entity<JobActionRow>(e =>
        {
            var actionSet = string.Join(", ", JobActionKinds.All.Select(v => $"'{v}'"));
            e.ToTable("JobActions", t => t.HasCheckConstraint("CK_JobActions_Action", $"[Action] COLLATE {BinaryCollation} IN ({actionSet})"));
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).ValueGeneratedNever();
            e.HasOne<JobRow>().WithOne().HasForeignKey<JobActionRow>(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<PostingCopyRow>().WithMany().HasForeignKey(x => x.PostingCopyId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<DecisionRow>().WithMany().HasForeignKey(x => x.DecisionId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Action).HasColumnType("varchar(10)").IsRequired();
            e.Property(x => x.CompanyNorm).HasMaxLength(500).IsRequired();
            e.Property(x => x.TitleNorm).HasMaxLength(1000).IsRequired();
            e.Property(x => x.DescriptionHash).HasColumnType("char(64)");
            // Covers the copy-key lookup that hides true copies of a marked job.
            e.HasIndex(x => new { x.CompanyNorm, x.TitleNorm, x.DescriptionHash });
            e.HasIndex(x => x.UndoToken).HasFilter("[UndoToken] IS NOT NULL");
        });

        modelBuilder.Entity<ApplicationAnswerRow>(e =>
        {
            e.ToTable("ApplicationAnswers");
            e.HasOne<ApplicationRow>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Question).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Answer).HasColumnType("nvarchar(max)").IsRequired();
            e.HasIndex(x => new { x.ApplicationId, x.Position });
        });

        modelBuilder.Entity<ApplicationNoteRow>(e =>
        {
            e.ToTable("ApplicationNotes");
            e.HasOne<ApplicationRow>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.On).HasColumnType("date");
            e.Property(x => x.Text).HasColumnType("nvarchar(max)").IsRequired();
            e.HasIndex(x => new { x.ApplicationId, x.On });
        });

        modelBuilder.Entity<ApplicationFileRow>(e =>
        {
            var kindSet = string.Join(", ", ApplicationFileKinds.All.Select(v => $"'{v}'"));
            e.ToTable("ApplicationFiles", t => t.HasCheckConstraint("CK_ApplicationFiles_Kind", $"[Kind] COLLATE {BinaryCollation} IN ({kindSet})"));
            e.HasOne<ApplicationRow>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Kind).HasColumnType("varchar(12)").IsRequired();
            e.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            e.Property(x => x.ContentType).HasColumnType("varchar(100)").IsRequired();
            e.Property(x => x.Sha256).HasColumnType("char(64)").IsRequired();
            e.Property(x => x.Content).HasColumnType("varbinary(max)").IsRequired();
            e.HasIndex(x => x.ApplicationId);
        });

        modelBuilder.Entity<ApplicationContactRow>(e =>
        {
            var relSet = string.Join(", ", ContactRelationships.All.Select(v => $"'{v}'"));
            e.ToTable("ApplicationContacts", t => t.HasCheckConstraint("CK_ApplicationContacts_Relationship", $"[Relationship] COLLATE {BinaryCollation} IN ({relSet})"));
            e.HasOne<ApplicationRow>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Role).HasMaxLength(200);
            e.Property(x => x.Relationship).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.Email).HasMaxLength(320);
            e.Property(x => x.LinkedInUrl).HasMaxLength(2000);
            e.Property(x => x.Note).HasMaxLength(2000);
            e.HasIndex(x => x.ApplicationId);
        });

        modelBuilder.Entity<InterviewRoundRow>(e =>
        {
            static string Set(IReadOnlyList<string> all) => string.Join(", ", all.Select(v => $"'{v}'"));
            e.ToTable("InterviewRounds", t =>
            {
                t.HasCheckConstraint("CK_InterviewRounds_Kind", $"[Kind] COLLATE {BinaryCollation} IN ({Set(RoundKinds.All)})");
                t.HasCheckConstraint("CK_InterviewRounds_Format", $"[Format] IS NULL OR [Format] COLLATE {BinaryCollation} IN ({Set(RoundFormats.All)})");
                t.HasCheckConstraint("CK_InterviewRounds_Status", $"[Status] COLLATE {BinaryCollation} IN ({Set(RoundStatuses.All)})");
                t.HasCheckConstraint("CK_InterviewRounds_Outcome", $"[Outcome] IS NULL OR [Outcome] COLLATE {BinaryCollation} IN ({Set(RoundOutcomes.All)})");
            });
            e.HasOne<ApplicationRow>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.On).HasColumnType("date");
            e.Property(x => x.At).HasColumnType("time(0)");
            e.Property(x => x.Kind).HasColumnType("varchar(20)").IsRequired();
            e.Property(x => x.Format).HasColumnType("varchar(10)");
            e.Property(x => x.Status).HasColumnType("varchar(10)").IsRequired();
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.PrepNotes).HasColumnType("nvarchar(max)");
            e.Property(x => x.QuestionsAsked).HasColumnType("nvarchar(max)");
            e.Property(x => x.WentWell).HasColumnType("nvarchar(max)");
            e.Property(x => x.WeakSpots).HasColumnType("nvarchar(max)");
            e.Property(x => x.Read).HasColumnType("nvarchar(max)");
            e.Property(x => x.Outcome).HasColumnType("varchar(10)");
            e.HasIndex(x => x.ApplicationId);
            e.HasIndex(x => new { x.Status, x.On });
        });

        modelBuilder.Entity<InterviewRoundContactRow>(e =>
        {
            e.ToTable("InterviewRoundContacts");
            e.HasKey(x => new { x.RoundId, x.ContactId });
            e.HasOne<InterviewRoundRow>().WithMany().HasForeignKey(x => x.RoundId).OnDelete(DeleteBehavior.Cascade);
            // One cascade path only (the application cascades to both sides): removing a contact deletes its links itself.
            e.HasOne<ApplicationContactRow>().WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => x.ContactId);
        });

        modelBuilder.Entity<PrepDocumentRow>(e =>
        {
            e.ToTable("PrepDocuments");
            e.HasKey(x => x.ApplicationId);
            e.Property(x => x.ApplicationId).ValueGeneratedNever();
            e.HasOne<ApplicationRow>().WithOne().HasForeignKey<PrepDocumentRow>(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Text).HasColumnType("nvarchar(max)").IsRequired();
            e.Property(x => x.PreviousText).HasColumnType("nvarchar(max)");
        });

        // One row per connector write. No foreign keys: a row outlives the application or job it names.
        modelBuilder.Entity<ChangeLogRow>(e =>
        {
            e.ToTable("ChangeLog");
            e.Property(x => x.Tool).HasColumnType("varchar(40)").IsRequired();
            e.Property(x => x.Summary).HasMaxLength(500).IsRequired();
            e.Property(x => x.UndoWith).HasMaxLength(300);
            e.Property(x => x.PreviousJson).HasColumnType("nvarchar(max)");
            e.HasIndex(x => x.At);
            e.HasIndex(x => x.ApplicationId);
        });
    }

    private static void ConfigureAtsKey(PropertyBuilder<string> atsType, PropertyBuilder<string> atsId)
    {
        atsType.HasColumnType("varchar(30)").IsRequired();
        // 900 bytes, not characters: the unique key limit. Unicode parameters so nothing is code-page converted client-side.
        atsId.HasColumnType("varchar(900)").IsUnicode().UseCollation(BinaryUtf8Collation).IsRequired();
    }

    private static void ConfigureTenant(PropertyBuilder tenant)
        => tenant.HasColumnType(TenantColumnType).IsUnicode().UseCollation(BinaryUtf8Collation);

    /// <summary>True when the text has a character other than space, tab, CR or LF.</summary>
    private static string NonBlank(string column)
        => $"LEN(REPLACE(REPLACE(REPLACE(REPLACE({column}, CHAR(9), ''), CHAR(13), ''), CHAR(10), ''), ' ', '')) > 0";
}
