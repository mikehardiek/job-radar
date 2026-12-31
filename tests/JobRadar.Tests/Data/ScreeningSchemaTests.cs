using JobRadar.Data;
using JobRadar.Data.Backup;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Tests.Data;

public sealed class ScreeningSchemaTests : IClassFixture<SqlFixture>
{
    private readonly SqlFixture _a;

    public ScreeningSchemaTests(SqlFixture a) => _a = a;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<long> NewJobAsync(string atsId)
    {
        await using var db = _a.NewContext();
        var job = JobSeed.Job(atsId + "-" + Guid.NewGuid().ToString("N"));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private static ScreeningRow Screening(long jobId) => new()
    {
        JobId = jobId,
        Kind = ScreeningKinds.Role,
        Rule = null,
        DescriptionHash = new string('c', 64),
        Model = "model-x",
        PromptVersion = "role-v1",
        State = ScreeningStates.Ok,
        Reason = "fine",
        CountsAsAttempt = true,
        StopReason = "end_turn",
        ResultJson = "{\"role\":\"software\"}",
        QuoteVerified = true,
        Transport = "sync",
        RunId = null,
        Attempt = 2,
        InputTokens = 1200,
        OutputTokens = 80,
        CacheWriteTokens = 10,
        CacheReadTokens = 900,
        CostUsd = 0.000321m,
        CreatedAt = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero),
    };

    [Fact, Trait("Category", "Integration")]
    public async Task Screening_row_round_trips()
    {
        var jobId = await NewJobAsync("rt");
        long id;
        await using (var db = _a.NewContext())
        {
            var row = Screening(jobId);
            row.Kind = ScreeningKinds.Verify;
            row.Rule = "role";
            db.Screenings.Add(row);
            await db.SaveChangesAsync(Ct);
            id = row.Id;
        }

        await using (var db = _a.NewContext())
        {
            var got = await db.Screenings.AsNoTracking().SingleAsync(x => x.Id == id, Ct);
            var expected = Screening(jobId);
            Assert.Equal(jobId, got.JobId);
            Assert.Equal(ScreeningKinds.Verify, got.Kind);
            Assert.Equal("role", got.Rule);
            Assert.Equal(expected.DescriptionHash, got.DescriptionHash);
            Assert.Equal(expected.Model, got.Model);
            Assert.Equal(expected.PromptVersion, got.PromptVersion);
            Assert.Equal(ScreeningStates.Ok, got.State);
            Assert.Equal(expected.Reason, got.Reason);
            Assert.True(got.CountsAsAttempt);
            Assert.Equal(expected.StopReason, got.StopReason);
            Assert.Equal(expected.ResultJson, got.ResultJson);
            Assert.True(got.QuoteVerified);
            Assert.Equal("sync", got.Transport);
            Assert.Null(got.RunId);
            Assert.Equal(2, got.Attempt);
            Assert.Equal(1200, got.InputTokens);
            Assert.Equal(80, got.OutputTokens);
            Assert.Equal(10, got.CacheWriteTokens);
            Assert.Equal(900, got.CacheReadTokens);
            Assert.Equal(0.000321m, got.CostUsd);
            Assert.Equal(expected.CreatedAt, got.CreatedAt);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Migration_down_resets_verdicts_the_old_constraints_reject()
    {
        using var f = new SqlFixture();
        var ids = new List<long>();
        await using (var db = f.NewContext())
        {
            for (var i = 0; i < 5; i++) db.Jobs.Add(JobSeed.Job($"down-{i}"));
            await db.SaveChangesAsync(Ct);
            ids.AddRange(await db.Jobs.OrderBy(j => j.Id).Select(j => j.Id).ToListAsync(Ct));
            var now = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
            db.Verdicts.AddRange(
                new VerdictRow
                {
                    JobId = ids[0], State = VerdictValues.StateFlagged, OverrideState = VerdictValues.StateFlagged,
                    OverrideReason = "role unsure", OverrideFlagsJson = "[\"role unsure, read it\"]", UpdatedAt = now,
                },
                new VerdictRow { JobId = ids[1], State = VerdictValues.StatePendingRecheck, OverrideState = VerdictValues.StatePendingRecheck, UpdatedAt = now },
                new VerdictRow
                {
                    JobId = ids[2], State = VerdictValues.StateRemoved, RemovedBy = "role", RemovedReason = "not a software role: sales",
                    OverrideState = VerdictValues.StateRemoved, OverrideRemovedBy = "role", OverrideReason = "not a software role: sales", UpdatedAt = now,
                },
                new VerdictRow
                {
                    JobId = ids[3], State = VerdictValues.StateRemoved, PrefilterRemovedBy = "title", PrefilterReason = "title rule",
                    RemovedBy = "title", RemovedReason = "title rule", OverrideState = VerdictValues.StateRemoved, OverrideRemovedBy = "role",
                    OverrideReason = "not a software role: sales", UpdatedAt = now,
                },
                new VerdictRow { JobId = ids[4], State = "kept", UpdatedAt = now });
            await db.SaveChangesAsync(Ct);

            await db.GetService<IMigrator>().MigrateAsync("20261124162911_Phase3aWorkdayDetails", Ct);
        }

        await using var check = f.NewContext();
        var rows = await check.Database
            .SqlQueryRaw<DownVerdict>("SELECT JobId, State, NotScreenedReason, RemovedBy, RemovedReason, OverrideState, OverrideReason FROM Verdicts ORDER BY JobId")
            .ToListAsync(Ct);
        Assert.Equal(5, rows.Count);
        foreach (var id in new[] { ids[0], ids[1], ids[2], ids[4] })
            Assert.Equal(new DownVerdict(id, VerdictValues.StateNotScreened, "awaiting_screen", null, null, null, null), rows.Single(r => r.JobId == id));
        Assert.Equal(new DownVerdict(ids[3], VerdictValues.StateRemoved, null, "title", "title rule", null, null), rows.Single(r => r.JobId == ids[3]));
    }

    private sealed record DownVerdict(
        long JobId, string State, string? NotScreenedReason, string? RemovedBy, string? RemovedReason, string? OverrideState, string? OverrideReason);

    [Fact, Trait("Category", "Integration")]
    public async Task Screening_state_outside_set_is_rejected()
    {
        var jobId = await NewJobAsync("st");
        await using var db = _a.NewContext();
        var row = Screening(jobId);
        row.State = "maybe";
        db.Screenings.Add(row);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screening_kind_outside_set_is_rejected()
    {
        var jobId = await NewJobAsync("kd");
        await using var db = _a.NewContext();
        var row = Screening(jobId);
        row.Kind = "role_verify";
        db.Screenings.Add(row);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verdict_accepts_new_states()
    {
        foreach (var state in new[] { VerdictValues.StateKept, VerdictValues.StateFlagged, VerdictValues.StatePendingRecheck })
        {
            var jobId = await NewJobAsync("vs");
            await using var db = _a.NewContext();
            db.Verdicts.Add(new VerdictRow { JobId = jobId, State = state, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Override_removed_requires_known_by_and_reason()
    {
        var bad = await NewJobAsync("ov1");
        await using (var db = _a.NewContext())
        {
            db.Verdicts.Add(new VerdictRow
            {
                JobId = bad, State = VerdictValues.StateKept, OverrideState = VerdictValues.StateRemoved,
                OverrideReason = "not a software role: sales or presales", OverrideRemovedBy = null, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        var good = await NewJobAsync("ov2");
        await using (var db = _a.NewContext())
        {
            db.Verdicts.Add(new VerdictRow
            {
                JobId = good, State = VerdictValues.StateKept, OverrideState = VerdictValues.StateRemoved,
                OverrideReason = "not a software role: sales or presales", OverrideRemovedBy = "role", UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_by_constraint_accepts_each_rule_name()
    {
        foreach (var rule in VerdictValues.AiRemovedBy)
        {
            var jobId = await NewJobAsync("rn-" + rule);
            await using var db = _a.NewContext();
            db.Verdicts.Add(new VerdictRow
            {
                JobId = jobId, State = VerdictValues.StateRemoved, RemovedBy = rule, RemovedReason = "requires Fortran",
                OverrideState = VerdictValues.StateRemoved, OverrideRemovedBy = rule, OverrideReason = "requires Fortran",
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }

        var bad = await NewJobAsync("rn-bad");
        await using var db2 = _a.NewContext();
        db2.Verdicts.Add(new VerdictRow
        {
            JobId = bad, State = VerdictValues.StateKept, OverrideState = VerdictValues.StateRemoved,
            OverrideRemovedBy = "aws_only", OverrideReason = "requires ExampleCloud", UpdatedAt = DateTimeOffset.UtcNow,
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Prefilter_removed_by_rejects_role()
    {
        var jobId = await NewJobAsync("pf");
        await using var db = _a.NewContext();
        db.Verdicts.Add(new VerdictRow { JobId = jobId, State = VerdictValues.StateNotScreened, PrefilterRemovedBy = "role", UpdatedAt = DateTimeOffset.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public void Screenings_are_backed_up()
    {
        var names = BackupTables.Ordered.Select(t => t.Name).ToList();
        Assert.Contains("Screenings", names);
        Assert.True(names.IndexOf("Screenings") > names.IndexOf("Jobs"));
    }

    [Fact]
    public void Removed_by_is_the_union_of_prefilter_and_ai_values()
    {
        Assert.Equal(10, VerdictValues.PrefilterRemovedBy.Count);
        Assert.Equal(21, VerdictValues.RemovedBy.Count);
        Assert.Equal(VerdictValues.RemovedBy.Count, VerdictValues.RemovedBy.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(VerdictValues.PrefilterRemovedBy.Union(VerdictValues.AiRemovedBy, StringComparer.Ordinal), VerdictValues.RemovedBy);
    }

    [Fact]
    public void Ai_removed_by_lists_every_rule()
    {
        Assert.Equal(
            ["role", "language", "iac_years", "cloud", "clearance", "agents_product", "security_domain", "enterprise_platform", "seniority", "location", "location_unstated", "salary", "travel"],
            VerdictValues.AiRemovedBy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_by_constraint_accepts_location_and_salary_as_override()
    {
        foreach (var rule in new[] { "location", "salary" })
        {
            var jobId = await NewJobAsync("ls-" + rule);
            await using var db = _a.NewContext();
            db.Verdicts.Add(new VerdictRow
            {
                JobId = jobId, State = VerdictValues.StateRemoved, RemovedBy = rule, RemovedReason = "location not eligible",
                OverrideState = VerdictValues.StateRemoved, OverrideRemovedBy = rule, OverrideReason = "location not eligible",
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Group_location_constraint_rejects_other_values()
    {
        foreach (var value in new[] { "eligible", "ambiguous", "ineligible" })
        {
            var ok = await NewJobAsync("gl");
            await using var db = _a.NewContext();
            db.Verdicts.Add(new VerdictRow { JobId = ok, State = VerdictValues.StateKept, GroupLocation = value, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        foreach (var value in new[] { "Eligible", "remote", "" })
        {
            var bad = await NewJobAsync("gl-bad");
            await using var db = _a.NewContext();
            db.Verdicts.Add(new VerdictRow { JobId = bad, State = VerdictValues.StateKept, GroupLocation = value, UpdatedAt = DateTimeOffset.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Pay_basis_constraint_rejects_other_values()
    {
        foreach (var value in new[] { "decided", "multiple", "open" })
        {
            var ok = await NewJobAsync("pb");
            await using var db = _a.NewContext();
            db.Verdicts.Add(new VerdictRow { JobId = ok, State = VerdictValues.StateKept, PayBasis = value, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        foreach (var value in new[] { "Open", "closed", "" })
        {
            var bad = await NewJobAsync("pb-bad");
            await using var db = _a.NewContext();
            db.Verdicts.Add(new VerdictRow { JobId = bad, State = VerdictValues.StateKept, PayBasis = value, UpdatedAt = DateTimeOffset.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Fields_hash_round_trips()
    {
        var jobId = await NewJobAsync("fh");
        long id;
        await using (var db = _a.NewContext())
        {
            var row = Screening(jobId);
            row.FieldsHash = "0123456789abcdef";
            db.Screenings.Add(row);
            await db.SaveChangesAsync(Ct);
            id = row.Id;
        }
        await using var check = _a.NewContext();
        Assert.Equal("0123456789abcdef", (await check.Screenings.AsNoTracking().SingleAsync(x => x.Id == id, Ct)).FieldsHash);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Migration_down_clears_location_and_salary_overrides()
    {
        using var f = new SqlFixture();
        long id;
        await using (var db = f.NewContext())
        {
            var job = JobSeed.Job("down-ls");
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            id = job.Id;
            db.Verdicts.Add(new VerdictRow
            {
                JobId = id, State = VerdictValues.StateRemoved, RemovedBy = "location", RemovedReason = "location not eligible",
                OverrideState = VerdictValues.StateRemoved, OverrideRemovedBy = "location", OverrideReason = "location not eligible",
                GroupLocation = "ineligible", PayBasis = "open", UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
            await db.GetService<IMigrator>().MigrateAsync("20261129153613_Phase3b2bRuleRemovedBy", Ct);
        }

        await using var check = f.NewContext();
        var row = (await check.Database
            .SqlQueryRaw<DownVerdict>("SELECT JobId, State, NotScreenedReason, RemovedBy, RemovedReason, OverrideState, OverrideReason FROM Verdicts WHERE JobId = {0}", id)
            .ToListAsync(Ct)).Single();
        Assert.Equal(new DownVerdict(id, VerdictValues.StateNotScreened, "awaiting_screen", null, null, null, null), row);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verdict_score_columns_and_filtered_index()
    {
        await using var db = _a.NewContext();
        var columns = await db.Database.SqlQuery<string>(
            $"""
            SELECT CONCAT(c.name, ' ', ty.name, ' ', c.is_nullable, ' ', c.max_length) AS Value
            FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID('Verdicts') AND c.name IN ('Score', 'ScoreReasonsJson')
            """).ToListAsync(Ct);
        Assert.Equal(["Score int 1 4", "ScoreReasonsJson nvarchar 1 -1"], columns.Order(StringComparer.Ordinal));
        var index = await db.Database.SqlQuery<string>(
            $"""
            SELECT CONCAT(c.name, ' ', ic.is_descending_key, ' ', i.has_filter, ' ', i.filter_definition) AS Value
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID('Verdicts') AND i.name = 'IX_Verdicts_Score'
            """).ToListAsync(Ct);
        Assert.Equal("Score 1 1 ([Score] IS NOT NULL)", Assert.Single(index));
    }
}
