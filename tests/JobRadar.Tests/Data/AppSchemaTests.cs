using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Tests.Data;

/// <summary>The action, posting copy and application detail tables and the read isolation migration.</summary>
public sealed class AppSchemaTests : IClassFixture<SqlFixture>
{
    private const string PreviousMigration = "20261201151721_Phase3b3EvalSpend";

    private readonly SqlFixture _f;

    public AppSchemaTests(SqlFixture f) => _f = f;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Col(string TableName, string ColumnName, string DataType, int? Length, string IsNullable);

    private sealed record Fk(string Child, string Parent, string OnDelete);

    private sealed record IndexInfo(bool IsUnique, string? Filter);

    private async Task<List<Col>> ColumnsAsync(string table)
    {
        await using var db = _f.NewContext();
        return await db.Database.SqlQuery<Col>($"""
            SELECT TABLE_NAME AS TableName, COLUMN_NAME AS ColumnName, DATA_TYPE AS DataType,
                   CHARACTER_MAXIMUM_LENGTH AS Length, IS_NULLABLE AS IsNullable
            FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = {table}
            """).ToListAsync(Ct);
    }

    private async Task AssertColumnAsync(string table, string column, string type, int? length, bool nullable)
    {
        var cols = await ColumnsAsync(table);
        var col = Assert.Single(cols, c => c.ColumnName == column);
        Assert.Equal(type, col.DataType);
        Assert.Equal(length, col.Length);
        Assert.Equal(nullable ? "YES" : "NO", col.IsNullable);
    }

    private async Task AssertTimePrecisionAsync(string table, string column, int scale)
    {
        await using var db = _f.NewContext();
        var found = await db.Database.SqlQuery<int>($"""
            SELECT CAST(DATETIME_PRECISION AS int) AS Value FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_NAME = {table} AND COLUMN_NAME = {column}
            """).SingleAsync(Ct);
        Assert.Equal(scale, found);
    }

    private async Task<string?> ForeignKeyActionAsync(string child, string parent)
    {
        await using var db = _f.NewContext();
        var fks = await db.Database.SqlQuery<Fk>($"""
            SELECT OBJECT_NAME(parent_object_id) AS Child, OBJECT_NAME(referenced_object_id) AS Parent,
                   delete_referential_action_desc AS OnDelete
            FROM sys.foreign_keys
            """).ToListAsync(Ct);
        return fks.SingleOrDefault(f => f.Child == child && f.Parent == parent)?.OnDelete;
    }

    private async Task<long> NewJobAsync()
    {
        await using var db = _f.NewContext();
        var job = JobSeed.Job("app-" + Guid.NewGuid().ToString("N"));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private static PostingCopyRow Copy(long? jobId = null, string source = "job") => new()
    {
        JobId = jobId, Title = "Engineer", Company = "Acme", CompanyNorm = "acme", TitleNorm = "engineer",
        Url = "https://example.test/p", DescriptionText = "text", CapturedAt = DateTimeOffset.UtcNow, Source = source,
    };

    private static ApplicationRow App(long? jobId = null, long? copyId = null) => new()
    {
        JobId = jobId, PostingCopyId = copyId, Company = "Acme", CompanyNorm = "acme", Title = "Engineer", TitleNorm = "engineer",
        Status = ApplicationStatus.Applied, Source = "ui",
    };

    [Fact, Trait("Category", "Integration")]
    public async Task Tables_have_the_documented_column_types_and_lengths()
    {
        await AssertColumnAsync("Applications", "WhereItStands", "nvarchar", 500, true);
        await AssertColumnAsync("Applications", "Comp", "nvarchar", 200, true);
        await AssertColumnAsync("Applications", "NextStep", "nvarchar", 500, true);
        await AssertColumnAsync("Applications", "PostingCopyId", "bigint", null, true);

        await AssertColumnAsync("JobActions", "JobId", "bigint", null, false);
        await AssertColumnAsync("JobActions", "Action", "varchar", 10, false);
        await AssertColumnAsync("JobActions", "At", "datetimeoffset", null, false);
        await AssertColumnAsync("JobActions", "CompanyNorm", "nvarchar", 500, false);
        await AssertColumnAsync("JobActions", "TitleNorm", "nvarchar", 1000, false);
        await AssertColumnAsync("JobActions", "DescriptionHash", "char", 64, true);
        await AssertColumnAsync("JobActions", "PostingCopyId", "bigint", null, true);
        await AssertColumnAsync("JobActions", "DecisionId", "bigint", null, true);

        await AssertColumnAsync("PostingCopies", "JobId", "bigint", null, true);
        await AssertColumnAsync("PostingCopies", "Title", "nvarchar", 1000, false);
        await AssertColumnAsync("PostingCopies", "Company", "nvarchar", 500, false);
        await AssertColumnAsync("PostingCopies", "CompanyNorm", "nvarchar", 500, false);
        await AssertColumnAsync("PostingCopies", "TitleNorm", "nvarchar", 1000, false);
        await AssertColumnAsync("PostingCopies", "Location", "nvarchar", 2000, true);
        await AssertColumnAsync("PostingCopies", "PaySummary", "nvarchar", 1000, true);
        await AssertColumnAsync("PostingCopies", "Url", "nvarchar", 2000, false);
        await AssertColumnAsync("PostingCopies", "ApplyUrl", "nvarchar", 2000, true);
        await AssertColumnAsync("PostingCopies", "DescriptionHtml", "nvarchar", -1, true);
        await AssertColumnAsync("PostingCopies", "DescriptionText", "nvarchar", -1, false);
        await AssertColumnAsync("PostingCopies", "DescriptionHash", "char", 64, true);
        await AssertColumnAsync("PostingCopies", "CapturedAt", "datetimeoffset", null, false);
        await AssertColumnAsync("PostingCopies", "Source", "varchar", 10, false);

        await AssertColumnAsync("ApplicationAnswers", "ApplicationId", "bigint", null, false);
        await AssertColumnAsync("ApplicationAnswers", "Position", "int", null, false);
        await AssertColumnAsync("ApplicationAnswers", "Question", "nvarchar", 1000, false);
        await AssertColumnAsync("ApplicationAnswers", "Answer", "nvarchar", -1, false);
        await AssertColumnAsync("ApplicationAnswers", "CreatedAt", "datetimeoffset", null, false);
        await AssertColumnAsync("ApplicationAnswers", "UpdatedAt", "datetimeoffset", null, false);

        await AssertColumnAsync("ApplicationNotes", "ApplicationId", "bigint", null, false);
        await AssertColumnAsync("ApplicationNotes", "On", "date", null, false);
        await AssertColumnAsync("ApplicationNotes", "Text", "nvarchar", -1, false);
        await AssertColumnAsync("ApplicationNotes", "CreatedAt", "datetimeoffset", null, false);
        await AssertColumnAsync("ApplicationNotes", "UpdatedAt", "datetimeoffset", null, false);

        await AssertColumnAsync("ApplicationFiles", "ApplicationId", "bigint", null, false);
        await AssertColumnAsync("ApplicationFiles", "Kind", "varchar", 12, false);
        await AssertColumnAsync("ApplicationFiles", "FileName", "nvarchar", 260, false);
        await AssertColumnAsync("ApplicationFiles", "ContentType", "varchar", 100, false);
        await AssertColumnAsync("ApplicationFiles", "SizeBytes", "int", null, false);
        await AssertColumnAsync("ApplicationFiles", "Sha256", "char", 64, false);
        await AssertColumnAsync("ApplicationFiles", "Content", "varbinary", -1, false);
        await AssertColumnAsync("ApplicationFiles", "UploadedAt", "datetimeoffset", null, false);

        await AssertColumnAsync("ApplicationContacts", "ApplicationId", "bigint", null, false);
        await AssertColumnAsync("ApplicationContacts", "Name", "nvarchar", 200, false);
        await AssertColumnAsync("ApplicationContacts", "Role", "nvarchar", 200, true);
        await AssertColumnAsync("ApplicationContacts", "Relationship", "varchar", 20, false);
        await AssertColumnAsync("ApplicationContacts", "Email", "nvarchar", 320, true);
        await AssertColumnAsync("ApplicationContacts", "LinkedInUrl", "nvarchar", 2000, true);
        await AssertColumnAsync("ApplicationContacts", "Note", "nvarchar", 2000, true);
        await AssertColumnAsync("ApplicationContacts", "CreatedAt", "datetimeoffset", null, false);
        await AssertColumnAsync("ApplicationContacts", "UpdatedAt", "datetimeoffset", null, false);

        await AssertColumnAsync("InterviewRounds", "ApplicationId", "bigint", null, false);
        await AssertColumnAsync("InterviewRounds", "On", "date", null, false);
        await AssertColumnAsync("InterviewRounds", "At", "time", null, true);
        await AssertColumnAsync("InterviewRounds", "Kind", "varchar", 20, false);
        await AssertColumnAsync("InterviewRounds", "Format", "varchar", 10, true);
        await AssertColumnAsync("InterviewRounds", "LengthMinutes", "int", null, true);
        await AssertColumnAsync("InterviewRounds", "Status", "varchar", 10, false);
        await AssertColumnAsync("InterviewRounds", "Title", "nvarchar", 300, true);
        foreach (var text in new[] { "PrepNotes", "QuestionsAsked", "WentWell", "WeakSpots", "Read" })
        {
            await AssertColumnAsync("InterviewRounds", text, "nvarchar", -1, true);
        }

        await AssertColumnAsync("InterviewRounds", "Outcome", "varchar", 10, true);
        await AssertColumnAsync("InterviewRounds", "CreatedAt", "datetimeoffset", null, false);
        await AssertColumnAsync("InterviewRounds", "UpdatedAt", "datetimeoffset", null, false);
        await AssertTimePrecisionAsync("InterviewRounds", "At", 0);

        await AssertColumnAsync("InterviewRoundContacts", "RoundId", "bigint", null, false);
        await AssertColumnAsync("InterviewRoundContacts", "ContactId", "bigint", null, false);

        await AssertColumnAsync("PrepDocuments", "ApplicationId", "bigint", null, false);
        await AssertColumnAsync("PrepDocuments", "Text", "nvarchar", -1, false);
        await AssertColumnAsync("PrepDocuments", "PreviousText", "nvarchar", -1, true);
        await AssertColumnAsync("PrepDocuments", "UpdatedAt", "datetimeoffset", null, false);

        foreach (var table in new[] { "Applications", "ApplicationNotes", "ApplicationAnswers", "ApplicationContacts", "ApplicationFiles" })
        {
            await AssertColumnAsync(table, "DeletedAt", "datetimeoffset", null, true);
        }

        await AssertColumnAsync("ChangeLog", "Id", "bigint", null, false);
        await AssertColumnAsync("ChangeLog", "At", "datetimeoffset", null, false);
        await AssertColumnAsync("ChangeLog", "Tool", "varchar", 40, false);
        await AssertColumnAsync("ChangeLog", "ApplicationId", "bigint", null, true);
        await AssertColumnAsync("ChangeLog", "JobId", "bigint", null, true);
        await AssertColumnAsync("ChangeLog", "Summary", "nvarchar", 500, false);
        await AssertColumnAsync("ChangeLog", "UndoWith", "nvarchar", 300, true);
        await AssertColumnAsync("ChangeLog", "PreviousJson", "nvarchar", -1, true);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Foreign_keys_have_the_documented_delete_behavior()
    {
        Assert.Equal("NO_ACTION", await ForeignKeyActionAsync("Applications", "Jobs"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("JobActions", "Jobs"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("ApplicationAnswers", "Applications"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("ApplicationNotes", "Applications"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("ApplicationFiles", "Applications"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("ApplicationContacts", "Applications"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("InterviewRounds", "Applications"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("PrepDocuments", "Applications"));
        Assert.Equal("CASCADE", await ForeignKeyActionAsync("InterviewRoundContacts", "InterviewRounds"));
        Assert.Equal("NO_ACTION", await ForeignKeyActionAsync("InterviewRoundContacts", "ApplicationContacts"));
        Assert.Equal("NO_ACTION", await ForeignKeyActionAsync("Applications", "PostingCopies"));
        Assert.Equal("NO_ACTION", await ForeignKeyActionAsync("JobActions", "PostingCopies"));
        Assert.Equal("SET_NULL", await ForeignKeyActionAsync("JobActions", "Decisions"));
        Assert.Equal("SET_NULL", await ForeignKeyActionAsync("PostingCopies", "Jobs"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Deleting_a_job_with_an_application_is_refused_but_its_action_goes_with_it()
    {
        var jobId = await NewJobAsync();
        await using (var db = _f.NewContext())
        {
            db.Applications.Add(App(jobId));
            await db.SaveChangesAsync(Ct);
            await Assert.ThrowsAsync<SqlException>(() => db.Jobs.Where(j => j.Id == jobId).ExecuteDeleteAsync(Ct));
        }

        var other = await NewJobAsync();
        await using (var db = _f.NewContext())
        {
            db.JobActions.Add(new JobActionRow { JobId = other, Action = "passed", At = DateTimeOffset.UtcNow, CompanyNorm = "acme", TitleNorm = "engineer" });
            await db.SaveChangesAsync(Ct);
            await db.Jobs.Where(j => j.Id == other).ExecuteDeleteAsync(Ct);
            Assert.False(await db.JobActions.AnyAsync(a => a.JobId == other, Ct));
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Deleting_an_application_deletes_its_answers_notes_and_files()
    {
        long appId;
        await using (var db = _f.NewContext())
        {
            var app = App();
            db.Applications.Add(app);
            await db.SaveChangesAsync(Ct);
            appId = app.Id;
            var now = DateTimeOffset.UtcNow;
            db.ApplicationAnswers.Add(new ApplicationAnswerRow { ApplicationId = appId, Position = 0, Question = "Why?", Answer = "Because.", CreatedAt = now, UpdatedAt = now });
            db.ApplicationNotes.Add(new ApplicationNoteRow { ApplicationId = appId, On = new DateOnly(2026, 11, 3), Text = "Status: applied", CreatedAt = now, UpdatedAt = now });
            db.ApplicationFiles.Add(new ApplicationFileRow
            {
                ApplicationId = appId, Kind = "resume", FileName = "r.pdf", ContentType = "application/pdf", SizeBytes = 5,
                Sha256 = new string('a', 64), Content = [1, 2, 3, 4, 5], UploadedAt = now,
            });
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = _f.NewContext())
        {
            await db.Applications.Where(a => a.Id == appId).ExecuteDeleteAsync(Ct);
            Assert.False(await db.ApplicationAnswers.AnyAsync(x => x.ApplicationId == appId, Ct));
            Assert.False(await db.ApplicationNotes.AnyAsync(x => x.ApplicationId == appId, Ct));
            Assert.False(await db.ApplicationFiles.AnyAsync(x => x.ApplicationId == appId, Ct));
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Deleting_a_job_nulls_its_posting_copy_link_and_keeps_the_copy()
    {
        var jobId = await NewJobAsync();
        long copyId;
        await using (var db = _f.NewContext())
        {
            var copy = Copy(jobId);
            db.PostingCopies.Add(copy);
            await db.SaveChangesAsync(Ct);
            copyId = copy.Id;
            await db.Jobs.Where(j => j.Id == jobId).ExecuteDeleteAsync(Ct);
        }

        await using var check = _f.NewContext();
        var kept = await check.PostingCopies.AsNoTracking().SingleAsync(c => c.Id == copyId, Ct);
        Assert.Null(kept.JobId);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("job", true)]
    [InlineData("tracker", true)]
    [InlineData("manual", true)]
    [InlineData("other", false)]
    public async Task Posting_copy_source_is_a_closed_set(string source, bool accepted)
    {
        await using var db = _f.NewContext();
        db.PostingCopies.Add(Copy(source: source));
        if (accepted)
        {
            await db.SaveChangesAsync(Ct);
        }
        else
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("interested", true)]
    [InlineData("passed", true)]
    [InlineData("applied", false)]
    public async Task Job_action_is_a_closed_set(string action, bool accepted)
    {
        var jobId = await NewJobAsync();
        await using var db = _f.NewContext();
        db.JobActions.Add(new JobActionRow { JobId = jobId, Action = action, At = DateTimeOffset.UtcNow, CompanyNorm = "acme", TitleNorm = "engineer" });
        if (accepted)
        {
            await db.SaveChangesAsync(Ct);
        }
        else
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("resume", true)]
    [InlineData("cover_letter", true)]
    [InlineData("other", true)]
    [InlineData("photo", false)]
    public async Task Application_file_kind_is_a_closed_set(string kind, bool accepted)
    {
        await using var db = _f.NewContext();
        var app = App();
        db.Applications.Add(app);
        await db.SaveChangesAsync(Ct);
        db.ApplicationFiles.Add(new ApplicationFileRow
        {
            ApplicationId = app.Id, Kind = kind, FileName = "f.pdf", ContentType = "application/pdf", SizeBytes = 1,
            Sha256 = new string('b', 64), Content = [1], UploadedAt = DateTimeOffset.UtcNow,
        });
        if (accepted)
        {
            await db.SaveChangesAsync(Ct);
        }
        else
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    private async Task<long> NewAppAsync()
    {
        await using var db = _f.NewContext();
        var app = App();
        db.Applications.Add(app);
        await db.SaveChangesAsync(Ct);
        return app.Id;
    }

    private async Task AssertSaveAsync(Func<JobRadarDbContext, Task> add, bool accepted)
    {
        await using var db = _f.NewContext();
        await add(db);
        if (accepted)
        {
            await db.SaveChangesAsync(Ct);
        }
        else
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    private static InterviewRoundRow Round(long appId) => new()
    {
        ApplicationId = appId, On = new DateOnly(2026, 12, 20), Kind = "technical", Status = "scheduled",
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Theory, Trait("Category", "Integration")]
    [InlineData("kind", "technical", true)]
    [InlineData("kind", "coding", false)]
    [InlineData("status", "done", true)]
    [InlineData("status", "finished", false)]
    [InlineData("format", "video", true)]
    [InlineData("format", "chat", false)]
    [InlineData("outcome", "waiting", true)]
    [InlineData("outcome", "passed", false)]
    public async Task Round_kind_status_format_and_outcome_are_closed_sets(string column, string value, bool accepted)
    {
        var appId = await NewAppAsync();
        var round = Round(appId);
        switch (column)
        {
            case "kind": round.Kind = value; break;
            case "status": round.Status = value; break;
            case "format": round.Format = value; break;
            default: round.Outcome = value; break;
        }

        await AssertSaveAsync(db => { db.InterviewRounds.Add(round); return Task.CompletedTask; }, accepted);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("recruiter", true)]
    [InlineData("hiring_manager", true)]
    [InlineData("friend", false)]
    public async Task Contact_relationship_is_a_closed_set(string relationship, bool accepted)
    {
        var appId = await NewAppAsync();
        await AssertSaveAsync(db =>
        {
            db.ApplicationContacts.Add(new ApplicationContactRow
            {
                ApplicationId = appId, Name = "Dana Example", Relationship = relationship,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        }, accepted);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Round_date_and_time_of_day_round_trip_as_date_and_time()
    {
        var appId = await NewAppAsync();
        long id;
        await using (var db = _f.NewContext())
        {
            var round = Round(appId);
            round.At = new TimeOnly(14, 30);
            db.InterviewRounds.Add(round);
            await db.SaveChangesAsync(Ct);
            id = round.Id;
        }

        await using var check = _f.NewContext();
        var back = await check.InterviewRounds.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
        Assert.Equal(new DateOnly(2026, 12, 20), back.On);
        Assert.Equal(new TimeOnly(14, 30), back.At);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Applications_posting_copy_is_unique_when_set_and_repeatable_when_null()
    {
        await using var db = _f.NewContext();
        var copy = Copy();
        db.PostingCopies.Add(copy);
        await db.SaveChangesAsync(Ct);

        db.Applications.AddRange(App(), App(), App(copyId: copy.Id));
        await db.SaveChangesAsync(Ct);

        db.Applications.Add(App(copyId: copy.Id));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));

        await using var check = _f.NewContext();
        var index = await check.Database.SqlQuery<IndexInfo>($"""
            SELECT i.is_unique AS IsUnique, i.filter_definition AS Filter
            FROM sys.indexes i WHERE i.object_id = OBJECT_ID('Applications') AND i.name = 'IX_Applications_PostingCopyId'
            """).SingleAsync(Ct);
        Assert.True(index.IsUnique);
        Assert.Contains("PostingCopyId", index.Filter);
        Assert.Contains("NOT NULL", index.Filter, StringComparison.OrdinalIgnoreCase);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Read_committed_snapshot_is_on()
    {
        await using var db = _f.NewContext();
        var on = await db.Database
            .SqlQuery<int>($"SELECT CAST(is_read_committed_snapshot_on AS int) AS Value FROM sys.databases WHERE name = DB_NAME()")
            .SingleAsync(Ct);
        Assert.Equal(1, on);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Reads_do_not_block_behind_an_open_run_transaction()
    {
        var jobId = await NewJobAsync();
        await using (var seed = _f.NewContext())
        {
            seed.Verdicts.Add(new VerdictRow { JobId = jobId, State = VerdictValues.StateKept, UpdatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync(Ct);
        }

        await using var a = new SqlConnection(_f.ConnectionString);
        await a.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await a.BeginTransactionAsync(Ct);
        await using (var cmd = new SqlCommand(
            "UPDATE Verdicts SET State = 'flagged' WHERE JobId = @id; UPDATE Jobs SET Title = 'Changed in the run' WHERE Id = @id", a, tx))
        {
            cmd.Parameters.AddWithValue("@id", jobId);
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        await using var b = new SqlConnection(_f.ConnectionString);
        await b.OpenAsync(Ct);
        await using var read = new SqlCommand(
            "SELECT (SELECT State FROM Verdicts WHERE JobId = @id) AS S, (SELECT Title FROM Jobs WHERE Id = @id) AS T", b)
        {
            CommandTimeout = 5,
        };
        read.Parameters.AddWithValue("@id", jobId);
        await using var reader = await read.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal("kept", reader.GetString(0)); // the committed value, not the open transaction's
        Assert.NotEqual("Changed in the run", reader.GetString(1));
        await reader.CloseAsync();
        await tx.RollbackAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Interested_rows_stop_the_migration()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration, Ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO Applications (Company, CompanyNorm, Title, TitleNorm, Status, Source) VALUES " +
                "(N'Acme', N'acme', N'A', N'a', N'Interested', N'ui'), (N'Globex', N'globex', N'B', N'b', N'Interested', N'ui'), " +
                "(N'Initech', N'initech', N'C', N'c', N'Applied', N'ui')", Ct);
        }

        await using var again = f.NewContext();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => again.GetService<IMigrator>().MigrateAsync(null, Ct));
        Assert.Contains("2", ex.Message);
        Assert.Contains("Interested", ex.Message);
        var applied = await again.Database.GetAppliedMigrationsAsync(Ct);
        Assert.Equal(PreviousMigration, applied.Last());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Migration_clears_application_job_ids_that_point_nowhere()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration, Ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO Applications (JobId, Company, CompanyNorm, Title, TitleNorm, Status, Source) VALUES " +
                "(987654, N'Acme', N'acme', N'A', N'a', N'Applied', N'ui')", Ct);
            await db.GetService<IMigrator>().MigrateAsync(null, Ct);
        }

        await using var check = f.NewContext();
        Assert.Null((await check.Applications.AsNoTracking().SingleAsync(Ct)).JobId);
    }
    [Fact, Trait("Category", "Integration")]
    public async Task Two_applications_on_one_job_stop_the_migration()
    {
        const string before = "20261214171845_TrackerRoundsContactsPrep";
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(before, Ct);
            var job = JobSeed.Job("dup-" + Guid.NewGuid().ToString("N"));
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO Applications (JobId, Company, CompanyNorm, Title, TitleNorm, Status, Source) VALUES ({job.Id}, N'Invented Labs', N'invented labs', N'A', N'a', N'Applied', N'ui'), ({job.Id}, N'Invented Labs', N'invented labs', N'B', N'b', N'Applied', N'ui')",
                Ct);
        }

        await using var again = f.NewContext();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => again.GetService<IMigrator>().MigrateAsync(null, Ct));
        Assert.Contains("1 job(s) have more than one application", ex.Message);
        var applied = await again.Database.GetAppliedMigrationsAsync(Ct);
        Assert.Equal(before, applied.Last());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_second_application_on_a_job_is_refused_even_when_the_first_is_removed()
    {
        var jobId = await NewJobAsync();
        await using var db = _f.NewContext();
        var first = App(jobId);
        db.Applications.Add(first);
        await db.SaveChangesAsync(Ct);
        await db.Database.ExecuteSqlAsync($"UPDATE Applications SET DeletedAt = SYSUTCDATETIME() WHERE Id = {first.Id}", Ct);

        await using var second = _f.NewContext();
        second.Applications.Add(App(jobId));
        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync(Ct));
    }
}
