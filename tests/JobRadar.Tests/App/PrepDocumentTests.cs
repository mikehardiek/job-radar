using JobRadar.App.Applications;
using JobRadar.Tests.Data;

namespace JobRadar.Tests.App;

public sealed class PrepDocumentTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    public PrepDocumentTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps() => new(Db.ConnectionString, Clock, new ApplicationOptions());

    private async Task<long> ManualAsync() =>
        (await Apps().CreateManualAsync(new ManualApplicationInput("Invented Labs", "Platform Engineer", "https://example.test/p", "AI", Day, "Plain posting text."), "test", Ct)).Application.Id;

    [Fact, Trait("Category", "Integration")]
    public async Task A_new_application_has_an_empty_prep_document()
    {
        var app = await ManualAsync();

        var doc = await Apps().GetPrepAsync(app, false, Ct);

        Assert.Equal("", doc.Text);
        Assert.Null(doc.UpdatedAt);
        Assert.False(doc.HasPrevious);
        Assert.Equal(0, await Apps().PrepLengthAsync(app, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Set_replaces_and_keeps_the_previous_version()
    {
        var app = await ManualAsync();

        var (first, changed1) = await Apps().SetPrepAsync(app, "# One", "test", Ct);
        var (second, changed2) = await Apps().SetPrepAsync(app, "# Two", "test", Ct);

        Assert.True(changed1);
        Assert.True(changed2);
        Assert.False(first.HasPrevious);
        Assert.Equal("# Two", second.Text);
        Assert.True(second.HasPrevious);
        Assert.Equal(Now, second.UpdatedAt);
        Assert.Equal("# One", (await Apps().GetPrepAsync(app, true, Ct)).Text);
        Assert.Equal("# Two", (await Apps().GetPrepAsync(app, false, Ct)).Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Set_with_identical_text_changes_nothing()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "A", "test", Ct);
        await Apps().SetPrepAsync(app, "B", "test", Ct);

        var (doc, changed) = await Apps().SetPrepAsync(app, "B", "test", Ct);

        Assert.False(changed);
        Assert.Equal("B", doc.Text);
        Assert.Equal("A", (await Apps().GetPrepAsync(app, true, Ct)).Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Append_adds_text_as_given_when_the_length_matches()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "Line", "test", Ct);

        var doc = await Apps().AppendPrepAsync(app, "\nMore", 4, "test", Ct);

        Assert.Equal("Line\nMore", doc.Text);
        Assert.True(doc.HasPrevious);
        Assert.Equal("Line", (await Apps().GetPrepAsync(app, true, Ct)).Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Append_logs_the_previous_length_not_the_whole_document()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "Secret prep words", "test", Ct);

        await Apps().AppendPrepAsync(app, "\nMore", 17, "append_prep_document", Ct);

        JobRadar.Data.Entities.ChangeLogRow log;
        await using (var db = Db.NewContext())
            log = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.ChangeLog, r => r.Tool == "append_prep_document", Ct);
        Assert.Equal("""{"length":17}""", log.PreviousJson);
        Assert.DoesNotContain("Secret", log.PreviousJson);
        Assert.Equal("set_prep_document (to the document's first 17 characters: the append only added to the end)", log.UndoWith);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Append_with_a_stale_length_is_refused_and_changes_nothing()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, new string('x', 120), "test", Ct);

        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().AppendPrepAsync(app, "more", 100, "test", Ct));

        Assert.Equal("The prep document is 120 characters, not 100. Read it again before adding to it.", ex.Message);
        Assert.Equal(120, await Apps().PrepLengthAsync(app, Ct));
        Assert.False((await Apps().GetPrepAsync(app, false, Ct)).HasPrevious);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_swaps_current_and_previous()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "A", "test", Ct);
        await Apps().SetPrepAsync(app, "B", "test", Ct);

        var restored = await Apps().RestorePrepAsync(app, 1, "test", Ct);
        Assert.Equal("B", (await Apps().GetPrepAsync(app, true, Ct)).Text);
        var again = await Apps().RestorePrepAsync(app, 1, "test", Ct);

        Assert.Equal("A", restored.Text);
        Assert.True(restored.HasPrevious);
        Assert.Equal("B", again.Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_without_a_previous_version_is_refused()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "A", "test", Ct);

        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().RestorePrepAsync(app, 1, "test", Ct));

        Assert.Equal("There is no previous version to restore.", ex.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_document_longer_than_the_limit_is_refused_by_set_and_by_append()
    {
        var app = await ManualAsync();
        var big = new string('x', 1_000_000);

        var (doc, _) = await Apps().SetPrepAsync(app, big, "test", Ct);
        var tooBig = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().SetPrepAsync(app, big + "x", "test", Ct));
        var append = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().AppendPrepAsync(app, "x", 1_000_000, "test", Ct));

        Assert.Equal(1_000_000, doc.Text.Length);
        Assert.Equal("The prep document would be longer than 1000000 characters.", tooBig.Message);
        Assert.Equal("The prep document would be longer than 1000000 characters.", append.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_unknown_application_is_not_found()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().GetPrepAsync(9999, false, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().SetPrepAsync(9999, "x", "test", Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Length_counts_trailing_spaces_so_an_append_with_it_succeeds()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "Line   ", "test", Ct);

        var length = await Apps().PrepLengthAsync(app, Ct);
        var doc = await Apps().AppendPrepAsync(app, "x", length, "test", Ct);

        Assert.Equal(7, length);
        Assert.Equal("Line   x", doc.Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_empty_append_changes_nothing_and_keeps_the_previous_version()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "A", "test", Ct);
        var (before, _) = await Apps().SetPrepAsync(app, "B", "test", Ct);

        var doc = await Apps().AppendPrepAsync(app, "", 1, "test", Ct);

        Assert.Equal("B", doc.Text);
        Assert.Equal(before.UpdatedAt, doc.UpdatedAt);
        Assert.Equal("A", (await Apps().GetPrepAsync(app, true, Ct)).Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Append_keeps_the_version_before_the_last_set_so_a_chunked_rewrite_can_be_undone()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "Original", "test", Ct);
        await Apps().SetPrepAsync(app, "New part one", "test", Ct);

        await Apps().AppendPrepAsync(app, " and two", 12, "test", Ct);
        var doc = await Apps().AppendPrepAsync(app, " and three", 20, "test", Ct);

        Assert.Equal("New part one and two and three", doc.Text);
        Assert.Equal("Original", (await Apps().GetPrepAsync(app, true, Ct)).Text);
        Assert.Equal("Original", (await Apps().RestorePrepAsync(app, doc.Text.Length, "test", Ct)).Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_retried_restore_with_the_old_length_is_refused_and_changes_nothing()
    {
        var app = await ManualAsync();
        await Apps().SetPrepAsync(app, "Good", "test", Ct);
        await Apps().SetPrepAsync(app, "Bad version", "test", Ct);

        await Apps().RestorePrepAsync(app, 11, "test", Ct);
        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().RestorePrepAsync(app, 11, "test", Ct));

        Assert.Equal("The prep document is 4 characters, not 11. Read it again before restoring.", ex.Message);
        Assert.Equal("Good", (await Apps().GetPrepAsync(app, false, Ct)).Text);
    }
}
