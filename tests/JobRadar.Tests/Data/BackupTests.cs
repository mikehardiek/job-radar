using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobRadar.Data;
using JobRadar.Data.Backup;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JobRadar.Tests.Data;

public sealed class BackupTests : IClassFixture<SqlFixture>, IDisposable
{
    private readonly SqlFixture _a;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jobradar-bk-" + Guid.NewGuid().ToString("N"));

    public BackupTests(SqlFixture a) => _a = a;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private FolderFileStore Store => new(_root);

    private static BackupService ServiceFor(SqlFixture f) => new(f.NewContext);

    private async Task SeedAsync(SqlFixture f)
    {
        await using (var clean = f.NewContext())
        {
            await clean.Applications.ExecuteDeleteAsync(Ct);
            await clean.JobActions.ExecuteDeleteAsync(Ct);
            await clean.PostingCopies.ExecuteDeleteAsync(Ct);
            await clean.Decisions.ExecuteDeleteAsync(Ct);
            await clean.Profiles.ExecuteDeleteAsync(Ct);
        }

        await using var db = f.NewContext();
        db.Profiles.Add(new ProfileRow { Id = 1, Json = "{\"name\":\"Synthetic \\\"Q\\\" é\"}", UpdatedAtUtc = new DateTime(2026, 11, 1, 12, 30, 45, 123, DateTimeKind.Utc).AddTicks(4567) });
        db.Decisions.AddRange(
            new DecisionRow { Scope = DecisionScope.Company, Company = "Acme Widgets", CompanyNorm = "acme widgets", Title = null, TitleNorm = null, Kind = DecisionKind.Exclude, Reason = "synthetic, reason", Date = new DateOnly(2026, 11, 2), Revisit = "after Q2" },
            new DecisionRow { Scope = DecisionScope.Req, Company = "Globex", CompanyNorm = "globex", Title = "Senior Engineer", TitleNorm = "senior engineer", Kind = DecisionKind.Fit, Reason = "fit", Date = null, Revisit = null });
        db.Applications.AddRange(
            new ApplicationRow { JobId = null, Company = "Acme Widgets", CompanyNorm = "acme widgets", Title = "Engineer", TitleNorm = "engineer", Status = ApplicationStatus.Applied, ResumeVariant = "Backend", AppliedOn = new DateOnly(2026, 10, 1), StatusChangedOn = new DateOnly(2026, 10, 5), Url = "https://example.test/1", Notes = "note ü", Source = "ui" },
            new ApplicationRow { JobId = null, Company = "Globex", CompanyNorm = "globex", Title = "Lead", TitleNorm = "lead", Status = ApplicationStatus.Withdrawn, ResumeVariant = null, AppliedOn = null, StatusChangedOn = null, Url = null, Notes = null, Source = "tracker-import" },
            new ApplicationRow { JobId = null, Company = "Initech", CompanyNorm = "initech", Title = "Dev", TitleNorm = "dev", Status = ApplicationStatus.JobFilled, ResumeVariant = "AI", AppliedOn = new DateOnly(2026, 9, 9), StatusChangedOn = null, Url = null, Notes = "", Source = "ui" });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<byte[]> ReadAsync(string path)
    {
        await using var s = await Store.OpenReadAsync(path, Ct);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, Ct);
        return ms.ToArray();
    }

    private async Task<(int Profiles, int Decisions, int Applications)> CountsAsync(SqlFixture f)
    {
        await using var db = f.NewContext();
        return (await db.Profiles.CountAsync(Ct), await db.Decisions.CountAsync(Ct), await db.Applications.CountAsync(Ct));
    }

    /// <summary>
    /// Every problem that would make a backup incomplete or unrestorable: an entity in neither or
    /// both lists, a shadow property (not on the CLR type, so not serialized), a navigation the
    /// serializer would write, or a foreign key whose principal is not backed up earlier.
    /// </summary>
    private static List<string> BackupModelProblems(IModel model, IReadOnlyList<Type> ordered, IReadOnlyList<Type> notBackedUp)
    {
        var problems = new List<string>();
        foreach (var entity in model.GetEntityTypes())
        {
            var count = ordered.Count(t => t == entity.ClrType) + notBackedUp.Count(t => t == entity.ClrType);
            if (count != 1)
            {
                problems.Add($"{entity.ClrType.Name} must be in exactly one of Ordered/NotBackedUp (found {count}).");
            }

            var position = ordered.ToList().IndexOf(entity.ClrType);
            if (position < 0)
            {
                continue;
            }

            foreach (var shadow in entity.GetProperties().Where(p => p.IsShadowProperty()))
            {
                problems.Add($"{entity.ClrType.Name}.{shadow.Name} is a shadow property and would not be backed up.");
            }

            var navigations = entity.GetNavigations().Cast<INavigationBase>().Concat(entity.GetSkipNavigations());
            foreach (var nav in navigations.Where(n => n.PropertyInfo is { GetMethod.IsPublic: true } pi
                         && pi.GetCustomAttribute<JsonIgnoreAttribute>() is null))
            {
                problems.Add($"{entity.ClrType.Name}.{nav.Name} is a navigation that would be serialized.");
            }

            foreach (var fk in entity.GetForeignKeys())
            {
                var principal = ordered.ToList().IndexOf(fk.PrincipalEntityType.ClrType);
                if (principal < 0)
                {
                    problems.Add($"{entity.ClrType.Name} references {fk.PrincipalEntityType.ClrType.Name}, which is not backed up.");
                }
                else if (principal >= position)
                {
                    problems.Add($"{entity.ClrType.Name} references {fk.PrincipalEntityType.ClrType.Name}, which must come before it in Ordered.");
                }
            }
        }

        if (ordered.Distinct().Count() != ordered.Count)
        {
            problems.Add("Ordered lists an entity type more than once.");
        }

        return problems;
    }

    [Fact]
    public void Every_entity_is_backed_up_or_explicitly_excluded()
    {
        using var db = new JobRadarDbContext(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer("Server=unused").Options);
        var problems = BackupModelProblems(db.Model, [.. BackupTables.Ordered.Select(t => t.EntityType)], BackupTables.NotBackedUp);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Model_guard_reports_shadow_properties_navigations_and_misordered_keys()
    {
        using var db = new BadModelContext();
        var problems = BackupModelProblems(db.Model,
            [typeof(BadChild), typeof(BadParent), typeof(BadShadow), typeof(BadOrphanChild)],
            [typeof(BadOrphan)]);

        Assert.Contains(problems, p => p.Contains("BadShadow.Secret") && p.Contains("shadow"));
        Assert.Contains(problems, p => p.Contains("BadParent.Children") && p.Contains("navigation"));
        Assert.Contains(problems, p => p.Contains("BadChild.Parent") && p.Contains("navigation"));
        Assert.Contains(problems, p => p.Contains("BadChild references BadParent") && p.Contains("before"));
        Assert.Contains(problems, p => p.Contains("BadOrphanChild references BadOrphan") && p.Contains("not backed up"));
    }

    private sealed class BadParent
    {
        public long Id { get; set; }
        public List<BadChild> Children { get; set; } = [];
    }

    private sealed class BadChild
    {
        public long Id { get; set; }
        public long ParentId { get; set; }
        public BadParent? Parent { get; set; }
    }

    private sealed class BadShadow
    {
        public long Id { get; set; }
    }

    private sealed class BadOrphan
    {
        public long Id { get; set; }
    }

    private sealed class BadOrphanChild
    {
        public long Id { get; set; }
        public long OrphanId { get; set; }
    }

    private sealed class BadModelContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSqlServer("Server=unused");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<BadParent>().HasMany(p => p.Children).WithOne(c => c.Parent).HasForeignKey(c => c.ParentId);
            modelBuilder.Entity<BadShadow>().Property<string>("Secret");
            modelBuilder.Entity<BadOrphan>();
            modelBuilder.Entity<BadOrphanChild>().HasOne<BadOrphan>().WithMany().HasForeignKey(c => c.OrphanId);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Export_then_restore_reproduces_every_row_exactly()
    {
        await SeedAsync(_a);
        // Delete the middle application so the exported Ids have a gap that renumbering would close.
        List<long> sourceAppIds, sourceDecisionIds;
        await using (var src = _a.NewContext())
        {
            await src.Applications.Where(x => x.CompanyNorm == "globex").ExecuteDeleteAsync(Ct);
            sourceAppIds = await src.Applications.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(Ct);
            sourceDecisionIds = await src.Decisions.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(Ct);
        }

        Assert.Equal(2, sourceAppIds.Count);
        Assert.Equal(sourceAppIds[0] + 2, sourceAppIds[1]);
        using var b = new SqlFixture();

        await ServiceFor(_a).ExportAsync(Store, "first", Ct);
        await ServiceFor(b).RestoreAsync(Store, "first", Ct);
        await ServiceFor(b).ExportAsync(Store, "second", Ct);

        Assert.Equal((1, 2, 2), await CountsAsync(b));
        await using (var restored = b.NewContext())
        {
            Assert.Equal(sourceAppIds, await restored.Applications.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(Ct));
            Assert.Equal(sourceDecisionIds, await restored.Decisions.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(Ct));
            Assert.Equal(1, await restored.Profiles.Select(x => x.Id).SingleAsync(Ct));
        }
        foreach (var def in BackupTables.Ordered)
        {
            var one = await ReadAsync($"first/{def.FileName}");
            var two = await ReadAsync($"second/{def.FileName}");
            Assert.Equal(one, two);
            Assert.NotEqual(0xEF, one[0]); // no BOM
        }

        // Determinism: a second export of the same database is byte-identical too.
        await ServiceFor(_a).ExportAsync(Store, "third", Ct);
        foreach (var def in BackupTables.Ordered)
        {
            Assert.Equal(await ReadAsync($"first/{def.FileName}"), await ReadAsync($"third/{def.FileName}"));
        }

        // Identity values are preserved and the next insert continues after them.
        await using var db = b.NewContext();
        var ids = await db.Decisions.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(Ct);
        Assert.Equal(2, ids.Count);
        var added = new DecisionRow { Scope = DecisionScope.Company, Company = "New", CompanyNorm = "new", Kind = DecisionKind.Note, Reason = "r" };
        db.Decisions.Add(added);
        await db.SaveChangesAsync(Ct);
        Assert.True(added.Id > ids.Max());
    }

    [Fact]
    public void WorkdayDetails_is_backed_up_after_Jobs()
    {
        var names = BackupTables.Ordered.Select(t => t.Name).ToList();
        Assert.True(names.IndexOf("WorkdayDetails") > names.IndexOf("Jobs"));
        Assert.DoesNotContain(typeof(WorkdayDetailRow), BackupTables.NotBackedUp);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backup_and_restore_keep_workday_details()
    {
        using var a = new SqlFixture();
        using var b = new SqlFixture();
        await using (var db = a.NewContext())
        {
            var job1 = JobSeed.Job("wd-1");
            var job2 = JobSeed.Job("wd-2");
            db.Jobs.AddRange(job1, job2);
            await db.SaveChangesAsync(Ct);
            db.WorkdayDetails.AddRange(
                new WorkdayDetailRow
                {
                    JobId = job1.Id, Status = "ok", HttpStatus = 200, LocationsJson = "[\"Plano, TX\",\"Zürich, Switzerland\"]",
                    RemoteType = "Hybrid", PostedOn = new DateOnly(2026, 11, 3), SourceLocation = "2 Locations",
                    Attempts = 1, NotFoundCount = 0, FetchedAt = new DateTimeOffset(2026, 11, 20, 3, 4, 5, 678, TimeSpan.FromHours(-6)),
                },
                new WorkdayDetailRow
                {
                    JobId = job2.Id, Status = "gone", HttpStatus = 404, LocationsJson = "[]", RemoteType = null, PostedOn = null,
                    SourceLocation = null, Attempts = 2, NotFoundCount = 2, FetchedAt = new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero),
                });
            await db.SaveChangesAsync(Ct);
        }

        await ServiceFor(a).ExportAsync(Store, "wd", Ct);
        await ServiceFor(b).RestoreAsync(Store, "wd", Ct);

        await using var src = a.NewContext();
        await using var dst = b.NewContext();
        var before = await src.WorkdayDetails.AsNoTracking().OrderBy(x => x.JobId).ToListAsync(Ct);
        var after = await dst.WorkdayDetails.AsNoTracking().OrderBy(x => x.JobId).ToListAsync(Ct);
        Assert.Equal(2, after.Count);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backup_and_restore_keep_screenings()
    {
        using var a = new SqlFixture();
        using var b = new SqlFixture();
        await using (var db = a.NewContext())
        {
            var job = JobSeed.Job("sc-1");
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            db.Screenings.Add(new ScreeningRow
            {
                JobId = job.Id, Kind = ScreeningKinds.Verify, Rule = "role", DescriptionHash = new string('d', 64),
                Model = "model-x", PromptVersion = "role-verify-v1", State = ScreeningStates.Ok, Reason = null,
                CountsAsAttempt = true, StopReason = "end_turn",
                ResultJson = "{\"mostly_writes_code\":\"no\",\"quote\":\"run product demos, Zürich\"}", QuoteVerified = true,
                ChecksJson = "{\"version\":1,\"note\":\"Zürich\"}",
                Transport = "sync", RunId = 12, Attempt = 2, InputTokens = 1234, OutputTokens = 56, CacheWriteTokens = 7,
                CacheReadTokens = 890, CostUsd = 0.012345m, CreatedAt = new DateTimeOffset(2026, 11, 25, 9, 8, 7, 654, TimeSpan.FromHours(-6)),
            });
            await db.SaveChangesAsync(Ct);
        }

        await ServiceFor(a).ExportAsync(Store, "sc", Ct);
        await ServiceFor(b).RestoreAsync(Store, "sc", Ct);

        await using var src = a.NewContext();
        await using var dst = b.NewContext();
        var before = await src.Screenings.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        var after = await dst.Screenings.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        var row = Assert.Single(after);
        Assert.Equal(0.012345m, row.CostUsd);
        Assert.NotNull(row.ResultJson);
        Assert.Equal("{\"version\":1,\"note\":\"Zürich\"}", row.ChecksJson);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task PrefilterAudits_round_trip()
    {
        using var a = new SqlFixture();
        using var b = new SqlFixture();
        await using (var db = a.NewContext())
        {
            var job = JobSeed.Job("pa-1");
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            db.PrefilterAudits.Add(new PrefilterAuditRow
            {
                JobId = job.Id, RunId = 7, RemovedBy = "remote_state", SampledAt = new DateTimeOffset(2026, 11, 25, 9, 8, 7, 654, TimeSpan.FromHours(-6)),
            });
            await db.SaveChangesAsync(Ct);
        }

        await ServiceFor(a).ExportAsync(Store, "pa", Ct);
        await ServiceFor(b).RestoreAsync(Store, "pa", Ct);

        await using var src = a.NewContext();
        await using var dst = b.NewContext();
        var before = await src.PrefilterAudits.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        var after = await dst.PrefilterAudits.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        Assert.Equal("remote_state", Assert.Single(after).RemovedBy);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
    }

    [Fact]
    public void Posting_copies_and_actions_come_before_applications_and_application_children_after()
    {
        var names = BackupTables.Ordered.Select(t => t.Name).ToList();
        Assert.True(names.IndexOf("PostingCopies") > names.IndexOf("Jobs"));
        Assert.True(names.IndexOf("PostingCopies") < names.IndexOf("Applications"));
        Assert.True(names.IndexOf("PostingCopies") < names.IndexOf("JobActions"));
        Assert.True(names.IndexOf("JobActions") > names.IndexOf("Decisions"));
        foreach (var child in new[] { "ApplicationAnswers", "ApplicationNotes", "ApplicationFiles" })
        {
            Assert.True(names.IndexOf(child) > names.IndexOf("Applications"), child);
        }
    }

    [Fact]
    public void Restore_batches_are_bounded_by_rows_and_by_bytes()
    {
        Assert.Equal(50 * 1024 * 1024, BackupTables.RestoreBatchBytes);
        // Rows: 5,000 per batch for ordinary tables.
        Assert.False(BackupTables.RestoreBatchIsFull(rows: 4_999, bytes: 0, nextRowBytes: 0));
        Assert.True(BackupTables.RestoreBatchIsFull(rows: 5_000, bytes: 0, nextRowBytes: 0));
        // Bytes: adding a 12 MB file to 48 MB would pass 50 MB, so the batch is closed first.
        const long mb = 1024 * 1024;
        Assert.False(BackupTables.RestoreBatchIsFull(rows: 3, bytes: 36 * mb, nextRowBytes: 12 * mb));
        Assert.True(BackupTables.RestoreBatchIsFull(rows: 4, bytes: 48 * mb, nextRowBytes: 12 * mb));
        // A single file over the limit still goes through, alone.
        Assert.False(BackupTables.RestoreBatchIsFull(rows: 0, bytes: 0, nextRowBytes: 60 * mb));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backup_and_restore_keep_actions_posting_copies_and_application_details()
    {
        using var a = new SqlFixture();
        using var b = new SqlFixture();
        var when = new DateTimeOffset(2026, 11, 25, 9, 8, 7, 654, TimeSpan.FromHours(-6));
        var files = new List<byte[]>();
        await using (var db = a.NewContext())
        {
            var job = JobSeed.Job("app-rt");
            db.Jobs.Add(job);
            var decision = new DecisionRow { Scope = DecisionScope.Company, Company = "Acme", CompanyNorm = "acme", Kind = DecisionKind.Exclude, Reason = "r" };
            db.Decisions.Add(decision);
            await db.SaveChangesAsync(Ct);

            var copy = new PostingCopyRow
            {
                JobId = job.Id, Title = "Engineer é", Company = "Acme", CompanyNorm = "acme", TitleNorm = "engineer", Location = "Springfield, IL",
                PaySummary = "pay summary text", Url = "https://example.test/p", ApplyUrl = "https://example.test/apply",
                DescriptionHtml = "<p>Hello <b>there</b></p>", DescriptionText = "Hello there", DescriptionHash = new string('c', 64),
                CapturedAt = when, Source = "job",
            };
            var trackerCopy = new PostingCopyRow
            {
                JobId = null, Title = "Lead", Company = "Globex", CompanyNorm = "globex", TitleNorm = "lead", Url = "https://example.test/q",
                DescriptionText = "Lead text", CapturedAt = when, Source = "tracker",
            };
            db.PostingCopies.AddRange(copy, trackerCopy);
            await db.SaveChangesAsync(Ct);

            db.JobActions.Add(new JobActionRow
            {
                JobId = job.Id, Action = "interested", At = when, CompanyNorm = "acme", TitleNorm = "engineer",
                DescriptionHash = new string('c', 64), PostingCopyId = copy.Id, DecisionId = decision.Id,
            });
            var app = new ApplicationRow
            {
                JobId = job.Id, PostingCopyId = copy.Id, Company = "Acme", CompanyNorm = "acme", Title = "Engineer", TitleNorm = "engineer",
                Status = ApplicationStatus.Applied, Source = "ui", WhereItStands = "waiting", Comp = "to be discussed", NextStep = "call",
            };
            db.Applications.Add(app);
            await db.SaveChangesAsync(Ct);

            db.ApplicationAnswers.AddRange(
                new ApplicationAnswerRow { ApplicationId = app.Id, Position = 0, Question = "Why us?", Answer = "Answer ü", CreatedAt = when, UpdatedAt = when },
                new ApplicationAnswerRow { ApplicationId = app.Id, Position = 1, Question = "Start date?", Answer = "Soon", CreatedAt = when, UpdatedAt = when });
            db.ApplicationNotes.Add(new ApplicationNoteRow { ApplicationId = app.Id, On = new DateOnly(2026, 11, 3), Text = "Status: applied", CreatedAt = when, UpdatedAt = when });

            // Five 12 MB files: more than one restore batch (bounded at 50 MB).
            for (var i = 0; i < 5; i++)
            {
                var content = new byte[12 * 1024 * 1024];
                new Random(i).NextBytes(content);
                files.Add(content);
                db.ApplicationFiles.Add(new ApplicationFileRow
                {
                    ApplicationId = app.Id, Kind = i == 0 ? "resume" : "other", FileName = $"file-{i}.pdf", ContentType = "application/pdf",
                    SizeBytes = content.Length, Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)),
                    Content = content, UploadedAt = when,
                });
            }

            await db.SaveChangesAsync(Ct);
        }

        await ServiceFor(a).ExportAsync(Store, "app", Ct);
        await ServiceFor(b).RestoreAsync(Store, "app", Ct);
        await ServiceFor(b).ExportAsync(Store, "app2", Ct);

        foreach (var name in new[] { "PostingCopies", "JobActions", "Applications", "ApplicationAnswers", "ApplicationNotes", "ApplicationFiles" })
        {
            Assert.Equal(await ReadAsync($"app/{name}.json"), await ReadAsync($"app2/{name}.json"));
        }

        await using var src = a.NewContext();
        await using var dst = b.NewContext();
        Assert.Equal(
            JsonSerializer.Serialize(await src.PostingCopies.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)),
            JsonSerializer.Serialize(await dst.PostingCopies.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)));
        Assert.Equal(
            JsonSerializer.Serialize(await src.JobActions.AsNoTracking().ToListAsync(Ct)),
            JsonSerializer.Serialize(await dst.JobActions.AsNoTracking().ToListAsync(Ct)));
        Assert.Equal(
            JsonSerializer.Serialize(await src.ApplicationAnswers.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)),
            JsonSerializer.Serialize(await dst.ApplicationAnswers.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)));
        Assert.Equal(
            JsonSerializer.Serialize(await src.ApplicationNotes.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)),
            JsonSerializer.Serialize(await dst.ApplicationNotes.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)));
        var restoredApp = await dst.Applications.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("waiting", restoredApp.WhereItStands);
        Assert.Equal("to be discussed", restoredApp.Comp);
        Assert.Equal("call", restoredApp.NextStep);
        Assert.NotNull(restoredApp.PostingCopyId);

        var restoredFiles = await dst.ApplicationFiles.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        Assert.Equal(5, restoredFiles.Count);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(files[i].AsSpan().SequenceEqual(restoredFiles[i].Content), $"file {i} content differs");
            Assert.Equal(files[i].Length, restoredFiles[i].SizeBytes);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backup_and_restore_keep_rounds_contacts_and_the_prep_document()
    {
        using var a = new SqlFixture();
        using var b = new SqlFixture();
        var when = new DateTimeOffset(2026, 12, 14, 15, 4, 3, 210, TimeSpan.Zero);
        var longText = string.Concat(Enumerable.Range(0, 1500).Select(i => $"Line {i} é;"));
        Assert.True(longText.Length > 4000);
        await using (var db = a.NewContext())
        {
            var app = new ApplicationRow
            {
                Company = "Invented Labs", CompanyNorm = "invented labs", Title = "Platform Engineer", TitleNorm = "platform engineer",
                Status = ApplicationStatus.Interviewing, Source = "ui",
            };
            db.Applications.Add(app);
            await db.SaveChangesAsync(Ct);

            // Three contacts, the first removed, so restored ids must keep the gap.
            var gone = new ApplicationContactRow { ApplicationId = app.Id, Name = "Gone Example", Relationship = ContactRelationships.Other, CreatedAt = when, UpdatedAt = when };
            var dana = new ApplicationContactRow
            {
                ApplicationId = app.Id, Name = "Dana Example", Role = "Recruiter", Relationship = ContactRelationships.Recruiter, Email = "dana@example.test",
                LinkedInUrl = "https://www.linkedin.com/in/dana-example", Note = "Met on a call ü.", CreatedAt = when, UpdatedAt = when.AddMinutes(5),
            };
            var sam = new ApplicationContactRow { ApplicationId = app.Id, Name = "Sam Example", Relationship = ContactRelationships.Interviewer, CreatedAt = when, UpdatedAt = when };
            db.ApplicationContacts.AddRange(gone, dana, sam);
            await db.SaveChangesAsync(Ct);
            db.ApplicationContacts.Remove(gone);

            var round = new InterviewRoundRow
            {
                ApplicationId = app.Id, On = new DateOnly(2026, 12, 18), At = new TimeOnly(14, 30), Kind = RoundKinds.Technical, Format = RoundFormats.Video,
                LengthMinutes = 60, Status = RoundStatuses.Done, Title = "Coding", PrepNotes = longText, QuestionsAsked = "Design a rate limiter.",
                WentWell = "Clear trade-offs.", WeakSpots = "Ran short on time.", Read = "Positive.", Outcome = RoundOutcomes.Waiting, CreatedAt = when, UpdatedAt = when,
            };
            var later = new InterviewRoundRow { ApplicationId = app.Id, On = new DateOnly(2026, 12, 22), Kind = RoundKinds.Panel, CreatedAt = when, UpdatedAt = when };
            db.InterviewRounds.AddRange(round, later);
            await db.SaveChangesAsync(Ct);

            db.InterviewRoundContacts.AddRange(
                new InterviewRoundContactRow { RoundId = round.Id, ContactId = sam.Id },
                new InterviewRoundContactRow { RoundId = round.Id, ContactId = dana.Id },
                new InterviewRoundContactRow { RoundId = later.Id, ContactId = dana.Id });
            db.PrepDocuments.Add(new PrepDocumentRow { ApplicationId = app.Id, Text = "# Plan\n\n" + longText, PreviousText = "# Earlier plan", UpdatedAt = when });
            await db.SaveChangesAsync(Ct);
        }

        await ServiceFor(a).ExportAsync(Store, "tracker", Ct);
        await ServiceFor(b).RestoreAsync(Store, "tracker", Ct);
        await ServiceFor(b).ExportAsync(Store, "tracker2", Ct);

        foreach (var name in new[] { "ApplicationContacts", "InterviewRounds", "InterviewRoundContacts", "PrepDocuments" })
        {
            Assert.Equal(await ReadAsync($"tracker/{name}.json"), await ReadAsync($"tracker2/{name}.json"));
        }

        await using var src = a.NewContext();
        await using var dst = b.NewContext();
        var contacts = await dst.ApplicationContacts.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        Assert.Equal(2, contacts.Count);
        Assert.Equal(
            JsonSerializer.Serialize(await src.ApplicationContacts.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)),
            JsonSerializer.Serialize(contacts));
        var rounds = await dst.InterviewRounds.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        Assert.Equal(
            JsonSerializer.Serialize(await src.InterviewRounds.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct)),
            JsonSerializer.Serialize(rounds));
        Assert.Equal(new DateOnly(2026, 12, 18), rounds[0].On);
        Assert.Equal(new TimeOnly(14, 30), rounds[0].At);
        Assert.Null(rounds[1].At);
        Assert.Equal(longText, rounds[0].PrepNotes);
        Assert.Equal(
            ["Design a rate limiter.", "Clear trade-offs.", "Ran short on time.", "Positive."],
            [rounds[0].QuestionsAsked, rounds[0].WentWell, rounds[0].WeakSpots, rounds[0].Read]);
        Assert.Equal(
            await src.InterviewRoundContacts.AsNoTracking().OrderBy(x => x.RoundId).ThenBy(x => x.ContactId).Select(x => new { x.RoundId, x.ContactId }).ToListAsync(Ct),
            await dst.InterviewRoundContacts.AsNoTracking().OrderBy(x => x.RoundId).ThenBy(x => x.ContactId).Select(x => new { x.RoundId, x.ContactId }).ToListAsync(Ct));
        Assert.Equal(3, await dst.InterviewRoundContacts.CountAsync(Ct));
        var prep = await dst.PrepDocuments.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((await dst.Applications.AsNoTracking().SingleAsync(Ct)).Id, prep.ApplicationId);
        Assert.Equal(
            JsonSerializer.Serialize(await src.PrepDocuments.AsNoTracking().SingleAsync(Ct)),
            JsonSerializer.Serialize(prep));
        Assert.Equal("# Plan\n\n" + longText, prep.Text);
        Assert.Equal("# Earlier plan", prep.PreviousText);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backup_keeps_removed_rows_and_the_change_log()
    {
        using var a = new SqlFixture();
        using var b = new SqlFixture();
        var when = new DateTimeOffset(2026, 12, 15, 9, 8, 7, 654, TimeSpan.Zero);
        static ApplicationRow NewApp(string company) => new()
        {
            Company = company, CompanyNorm = company.ToLowerInvariant(), Title = "Platform Engineer", TitleNorm = "platform engineer",
            Status = ApplicationStatus.Applied, Source = "ui",
        };
        await using (var db = a.NewContext())
        {
            var kept = NewApp("Invented Labs");
            var removed = NewApp("Northwind Lattice");
            removed.DeletedAt = when;
            db.Applications.AddRange(kept, removed);
            await db.SaveChangesAsync(Ct);
            db.ApplicationNotes.AddRange(
                new ApplicationNoteRow { ApplicationId = kept.Id, On = new DateOnly(2026, 12, 1), Text = "Removed note.", CreatedAt = when, UpdatedAt = when, DeletedAt = when.AddHours(1) },
                new ApplicationNoteRow { ApplicationId = removed.Id, On = new DateOnly(2026, 12, 2), Text = "Under a removed application.", CreatedAt = when, UpdatedAt = when });
            db.ChangeLog.Add(new ChangeLogRow
            {
                At = when, Tool = "delete_application", ApplicationId = removed.Id, JobId = null, Summary = "Removed application " + removed.Id + ".",
                UndoWith = "restore_removed", PreviousJson = "{\"status\":\"Applied\"}",
            });
            await db.SaveChangesAsync(Ct);
        }

        await ServiceFor(a).ExportAsync(Store, "removed", Ct);
        await ServiceFor(b).RestoreAsync(Store, "removed", Ct);

        await using (var src = a.NewContext())
        await using (var dst = b.NewContext())
        {
            Assert.Equal(2, await dst.Applications.IgnoreQueryFilters().CountAsync(Ct));
            Assert.Equal(2, await dst.ApplicationNotes.IgnoreQueryFilters().CountAsync(Ct));
            Assert.Equal(
                await src.Applications.IgnoreQueryFilters().OrderBy(x => x.Id).Select(x => new { x.Id, x.DeletedAt }).ToListAsync(Ct),
                await dst.Applications.IgnoreQueryFilters().OrderBy(x => x.Id).Select(x => new { x.Id, x.DeletedAt }).ToListAsync(Ct));
            Assert.Equal(
                await src.ApplicationNotes.IgnoreQueryFilters().OrderBy(x => x.Id).Select(x => new { x.Id, x.DeletedAt }).ToListAsync(Ct),
                await dst.ApplicationNotes.IgnoreQueryFilters().OrderBy(x => x.Id).Select(x => new { x.Id, x.DeletedAt }).ToListAsync(Ct));
            var log = await src.ChangeLog.AsNoTracking().SingleAsync(Ct);
            var back = await dst.ChangeLog.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(
                (log.Id, log.At, log.Tool, log.ApplicationId, log.JobId, log.Summary, log.UndoWith, log.PreviousJson),
                (back.Id, back.At, back.Tool, back.ApplicationId, back.JobId, back.Summary, back.UndoWith, back.PreviousJson));
        }

        // A database whose only row is removed is still not empty.
        using var c = new SqlFixture();
        await using (var db = c.NewContext())
        {
            var only = NewApp("Invented Labs");
            only.DeletedAt = when;
            db.Applications.Add(only);
            await db.SaveChangesAsync(Ct);
        }

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(c).RestoreAsync(Store, "removed", Ct));
        Assert.Contains("Applications", ex.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_into_non_empty_database_refuses_and_changes_nothing()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);

        // Only the LAST table (Applications) has a row: earlier tables are empty.
        await using (var db = b.NewContext())
        {
            db.Applications.Add(new ApplicationRow { Company = "Pre", CompanyNorm = "pre", Title = "T", TitleNorm = "t", Status = ApplicationStatus.Applied, Source = "ui" });
            await db.SaveChangesAsync(Ct);
        }

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Applications", ex.Message);
        Assert.Equal((0, 0, 1), await CountsAsync(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_detects_a_tampered_file()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);

        var path = Path.Combine(_root, "bk", "Decisions.json");
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path, Ct)).Replace("Acme", "Evil"), new UTF8Encoding(false), Ct);

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Checksum mismatch", ex.Message);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_fails_loudly_on_an_unknown_field_even_with_a_matching_checksum()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);

        // A field this code does not know (for example from a newer version) must not be dropped silently.
        var tablePath = Path.Combine(_root, "bk", "Decisions.json");
        var text = (await File.ReadAllTextAsync(tablePath, Ct)).Replace("{\"Id\":", "{\"FutureColumn\":\"x\",\"Id\":");
        var bytes = new UTF8Encoding(false).GetBytes(text);
        await File.WriteAllBytesAsync(tablePath, bytes, Ct);

        var manifestPath = Path.Combine(_root, "bk", "manifest.json");
        var manifest = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(manifestPath, Ct))!;
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var changed = manifest with { Tables = [.. manifest.Tables.Select(t => t.Name == "Decisions" ? t with { Sha256 = hash } : t)] };
        await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(changed), Ct);

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Decisions.json is not valid", ex.Message);
        Assert.Contains("FutureColumn", ex.Message);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_fails_loudly_on_an_unknown_manifest_field()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);

        var manifestPath = Path.Combine(_root, "bk", "manifest.json");
        var text = (await File.ReadAllTextAsync(manifestPath, Ct)).Replace("{\"CreatedAtUtc\":", "{\"FutureFlag\":true,\"CreatedAtUtc\":");
        await File.WriteAllTextAsync(manifestPath, text, new UTF8Encoding(false), Ct);

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Manifest is not valid", ex.Message);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    private static string ExpectedAppVersion
        => typeof(BackupService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    [Fact, Trait("Category", "Integration")]
    public async Task Manifest_records_the_app_version_and_restore_returns_it()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();

        var written = await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        Assert.False(string.IsNullOrWhiteSpace(ExpectedAppVersion));
        Assert.Equal(ExpectedAppVersion, written.AppVersion);
        using (var doc = JsonDocument.Parse(await ReadAsync("bk/manifest.json")))
        {
            Assert.Equal(ExpectedAppVersion, doc.RootElement.GetProperty("AppVersion").GetString());
        }

        var read = await ServiceFor(b).RestoreAsync(Store, "bk", Ct);
        Assert.Equal(ExpectedAppVersion, read.AppVersion);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_accepts_a_manifest_without_an_app_version()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);

        var manifestPath = Path.Combine(_root, "bk", "manifest.json");
        var manifest = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(manifestPath, Ct))!;
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(manifest))!.AsObject();
        node.Remove("AppVersion");
        await File.WriteAllTextAsync(manifestPath, node.ToJsonString(), new UTF8Encoding(false), Ct);

        var read = await ServiceFor(b).RestoreAsync(Store, "bk", Ct);
        Assert.Null(read.AppVersion);
        Assert.Equal((1, 2, 3), await CountsAsync(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_restore_prints_the_app_version_from_the_manifest()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(0, TestCli.Run(["backup", "export", "--to", _root, "--name", "bk", "--connection", _a.ConnectionString], o, e));

        var (o2, e2) = (new StringWriter(), new StringWriter());
        var code = TestCli.Run(["backup", "restore", "--from", _root, "--name", "bk", "--connection", b.ConnectionString], o2, e2);

        Assert.True(code == 0, e2.ToString());
        Assert.Contains(ExpectedAppVersion, o2.ToString());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_refuses_a_schema_mismatch()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);

        var path = Path.Combine(_root, "bk", "manifest.json");
        var manifest = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(path, Ct))!;
        var changed = manifest with { SchemaMigration = "20200101000000_Other" };
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(changed), Ct);

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Schema mismatch", ex.Message);
        Assert.Contains("NEW empty database", ex.Message);
        Assert.Contains("--connection", ex.Message);
        Assert.Contains("db migrate --to 20200101000000_Other", ex.Message);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    // SqlClient already substitutes U+FFFD for an unpaired surrogate when writing to the database,
    // so such a value cannot be stored via EF. The export guard is defense in depth and is tested
    // directly; ExportAsync runs it on every row it streams and deletes the partial files on failure.
    [Fact]
    public void Validation_rejects_an_unpaired_surrogate_naming_table_id_and_column()
    {
        var rows = new[] { new ApplicationRow { Id = 42, Company = "Acme", Notes = "a\uD800b" } };

        var ex = Assert.Throws<BackupException>(() => BackupTables.ValidateStrings("Applications", rows));

        Assert.Contains("Applications", ex.Message);
        Assert.Contains("Id 42", ex.Message);
        Assert.Contains("Notes", ex.Message);
    }

    [Fact]
    public void Validation_accepts_valid_surrogate_pairs_and_nulls()
    {
        var rows = new[] { new ApplicationRow { Id = 1, Company = "Acme", Notes = "ok \U0001F600", Url = null } };
        BackupTables.ValidateStrings("Applications", rows);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Export_to_an_existing_name_refuses()
    {
        await SeedAsync(_a);
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        var before = await ReadAsync("bk/manifest.json");

        await Assert.ThrowsAsync<BackupException>(() => ServiceFor(_a).ExportAsync(Store, "bk", Ct));
        Assert.Equal(before, await ReadAsync("bk/manifest.json"));
    }

    /// <summary>Rewrites a table file and puts its new hash in the manifest, as a deliberate edit would.</summary>
    private async Task RewriteTableAsync(string backup, string table, Func<string, string> change)
    {
        var tablePath = Path.Combine(_root, backup, table + ".json");
        var bytes = new UTF8Encoding(false).GetBytes(change(await File.ReadAllTextAsync(tablePath, Ct)));
        await File.WriteAllBytesAsync(tablePath, bytes, Ct);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        await RewriteManifestAsync(backup, node =>
        {
            foreach (var t in node["Tables"]!.AsArray())
            {
                if ((string?)t!["Name"] == table)
                {
                    t["Sha256"] = hash;
                }
            }
        });
    }

    private async Task RewriteManifestAsync(string backup, Action<System.Text.Json.Nodes.JsonObject> change)
    {
        var path = Path.Combine(_root, backup, "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!.AsObject();
        change(node);
        await File.WriteAllTextAsync(path, node.ToJsonString(), new UTF8Encoding(false), Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_rejects_an_integer_enum_token()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        await RewriteTableAsync("bk", "Applications", text =>
        {
            Assert.Contains("\"Status\":\"Applied\"", text);
            return text.Replace("\"Status\":\"Applied\"", "\"Status\":7");
        });

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Applications.json is not valid", ex.Message);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("remove", "Tables")]
    [InlineData("null", "Tables")]
    [InlineData("remove", "SchemaMigration")]
    [InlineData("remove", "CreatedAtUtc")]
    public async Task Restore_names_a_missing_manifest_member(string how, string member)
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        await RewriteManifestAsync("bk", node =>
        {
            if (how == "null")
            {
                node[member] = null;
            }
            else
            {
                node.Remove(member);
            }
        });

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains($"missing required member '{member}'", ex.Message);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_rejects_a_duplicate_table_entry()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        await RewriteManifestAsync("bk", node =>
        {
            var tables = node["Tables"]!.AsArray();
            var copy = tables.Single(t => (string?)t!["Name"] == "Applications")!.DeepClone();
            copy["Rows"] = 99;
            copy["Sha256"] = new string('0', 64);
            tables.Add(copy);
        });

        var ex = await Assert.ThrowsAsync<BackupException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Applications more than once", ex.Message);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_rejects_a_null_row_with_exit_1()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        await RewriteTableAsync("bk", "Decisions", text => "[null," + text[1..]);

        var (code, _, err) = TestCli.Run("backup", "restore", "--from", _root, "--name", "bk", "--connection", b.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains("Decisions.json is not valid", err);
        Assert.Contains("row 0 is null", err);
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_where_the_last_table_fails_leaves_earlier_tables_empty()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        // Passes every file check, but the database rejects it (Company is nvarchar(200)) while writing
        // Applications, the last table, after Profiles and Decisions were already inserted.
        await RewriteTableAsync("bk", "Applications", text => text.Replace("\"Company\":\"Initech\"", $"\"Company\":\"{new string('x', 250)}\""));
        var order = BackupTables.Ordered.Select(t => t.Name).ToList();
        Assert.True(order.IndexOf("Applications") > order.IndexOf("PostingCopies"));

        await Assert.ThrowsAsync<DbUpdateException>(() => ServiceFor(b).RestoreAsync(Store, "bk", Ct));
        Assert.Equal((0, 0, 0), await CountsAsync(b));
    }

    [Fact]
    public void Database_and_code_migration_check_refuses_any_difference()
    {
        BackupService.EnsureDatabaseMatchesCode("20261119205137_Initial", "20261119205137_Initial");

        var newer = Assert.Throws<BackupException>(() => BackupService.EnsureDatabaseMatchesCode("20270101000000_Next", "20261119205137_Initial"));
        Assert.Contains("20270101000000_Next", newer.Message);
        Assert.Contains("20261119205137_Initial", newer.Message);
        var older = Assert.Throws<BackupException>(() => BackupService.EnsureDatabaseMatchesCode("20261119205137_Initial", "20270101000000_Next"));
        Assert.Contains("20270101000000_Next", older.Message);
        Assert.Throws<BackupException>(() => BackupService.EnsureDatabaseMatchesCode(null, "20261119205137_Initial"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_export_and_restore_accept_a_root_with_a_trailing_separator()
    {
        await SeedAsync(_a);
        using var b = new SqlFixture();
        var root = _root + Path.DirectorySeparatorChar;

        var export = TestCli.Run("backup", "export", "--to", root, "--name", "bk", "--connection", _a.ConnectionString);
        Assert.True(export.Code == 0, export.Err);
        var restore = TestCli.Run("backup", "restore", "--from", root, "--name", "bk", "--connection", b.ConnectionString);
        Assert.True(restore.Code == 0, restore.Err);
        Assert.Equal((1, 2, 3), await CountsAsync(b));
    }

    private async Task<List<(DateTimeOffset At, string Folder)>> LastBackupRowsAsync(SqlFixture f)
    {
        await using var db = f.NewContext();
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT LastBackupAt, LastBackupFolder FROM BackupStatus;";
        var rows = new List<(DateTimeOffset, string)>();
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        while (await r.ReadAsync(Ct))
        {
            rows.Add((r.GetFieldValue<DateTimeOffset>(0), r.GetString(1)));
        }

        return rows;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_export_records_the_last_successful_backup_and_a_failed_export_does_not()
    {
        await SeedAsync(_a);
        await using (var clean = _a.NewContext())
        {
            await clean.Database.ExecuteSqlRawAsync("DELETE FROM BackupStatus;", Ct);
        }

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var first = TestCli.Run("backup", "export", "--to", _root, "--name", "day1", "--connection", _a.ConnectionString);
        Assert.True(first.Code == 0, first.Err);
        var row = Assert.Single(await LastBackupRowsAsync(_a));
        Assert.Equal(Path.Combine(_root, "day1"), row.Folder);
        Assert.InRange(row.At, before, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.True(File.Exists(Path.Combine(_root, "day1", "manifest.json")));

        // An export that fails (the name exists) leaves the record alone.
        var again = TestCli.Run("backup", "export", "--to", _root, "--name", "day1", "--connection", _a.ConnectionString);
        Assert.Equal(1, again.Code);
        Assert.Equal(row, Assert.Single(await LastBackupRowsAsync(_a)));

        // The next success replaces it: there is one row.
        var second = TestCli.Run("backup", "export", "--to", _root, "--name", "day2", "--connection", _a.ConnectionString);
        Assert.True(second.Code == 0, second.Err);
        Assert.Equal(Path.Combine(_root, "day2"), Assert.Single(await LastBackupRowsAsync(_a)).Folder);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_restore_into_a_missing_database_exits_1_with_the_migrate_instruction()
    {
        await SeedAsync(_a);
        await ServiceFor(_a).ExportAsync(Store, "bk", Ct);
        var missing = SqlFixture.NewDatabaseConnectionString();
        try
        {
            var (code, _, err) = TestCli.Run("backup", "restore", "--from", _root, "--name", "bk", "--connection", missing);
            Assert.Equal(1, code);
            Assert.Contains("db migrate --to", err);
            Assert.DoesNotContain("Unexpected failure", err);
        }
        finally
        {
            SqlFixture.Drop(missing);
        }
    }
}
