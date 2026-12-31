using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Applications;

public sealed partial class ApplicationService
{
    /// <summary>The longest prep document, in characters.</summary>
    private const int MaxPrepLength = 1_000_000;

    /// <summary>The prep document, or with <paramref name="previous"/> the version before the last change ("" when there is none).</summary>
    public async Task<PrepDocument> GetPrepAsync(long id, bool previous, CancellationToken ct)
    {
        await using var db = NewContext();
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var row = await db.PrepDocuments.AsNoTracking().SingleOrDefaultAsync(p => p.ApplicationId == id, ct);
        if (row is null) return new PrepDocument("", null, false);
        return new PrepDocument(previous ? row.PreviousText ?? "" : row.Text, row.UpdatedAt, row.PreviousText is not null);
    }

    /// <summary>The prep document as sanitized HTML (<see cref="PrepMarkdown"/>), or null when it is empty.</summary>
    public async Task<string?> PrepHtmlAsync(long id, CancellationToken ct)
    {
        var prep = await GetPrepAsync(id, false, ct);
        return prep.Text.Length == 0 ? null : PrepMarkdown.ToHtml(prep.Text);
    }

    /// <summary>The length of the prep document in characters (0 when none).</summary>
    public async Task<int> PrepLengthAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        // Loaded and measured in C#: SQL LEN() ignores trailing spaces, which the append check does not.
        var text = await db.PrepDocuments.Where(p => p.ApplicationId == id).Select(p => p.Text).SingleOrDefaultAsync(ct);
        return text?.Length ?? 0;
    }

    /// <summary>Replaces the document; the old text becomes the previous version. Identical text changes nothing.</summary>
    public async Task<(PrepDocument Doc, bool Changed)> SetPrepAsync(long id, string text, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        CheckPrepLength(text.Length);
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await LoadPrepAsync(db, id, ct);
        if (row is not null && row.Text == text)
        {
            await tx.CommitAsync(ct);
            return (new PrepDocument(row.Text, row.UpdatedAt, row.PreviousText is not null), false);
        }
        var before = row?.Text;
        var doc = await WritePrepAsync(db, id, row, text, before, ct);
        await LogPrepAsync(db, tool, id, $"Replaced the prep document of application {id}", before, ct);
        await tx.CommitAsync(ct);
        return (doc, true);
    }

    /// <summary>
    /// Adds <paramref name="text"/> to the end as given, if the document is still <paramref name="expectedLength"/> characters long.
    /// A previous version already kept stays; otherwise the text before the append becomes it.
    /// </summary>
    public async Task<PrepDocument> AppendPrepAsync(long id, string text, int expectedLength, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await LoadPrepAsync(db, id, ct);
        var current = row?.Text ?? "";
        if (current.Length != expectedLength)
            throw new TrackerRuleException($"The prep document is {current.Length} characters, not {expectedLength}. Read it again before adding to it.");
        if (text.Length == 0)
        {
            await tx.CommitAsync(ct);
            return new PrepDocument(current, row?.UpdatedAt, row?.PreviousText is not null);
        }
        CheckPrepLength(current.Length + text.Length);
        // The saved earlier version is kept, so a rewrite sent as a set plus appends can still be undone in one restore.
        var doc = await WritePrepAsync(db, id, row, current + text, row is null ? null : row.PreviousText ?? current, ct);
        // An append only adds to the end, so the length alone says what was there: the document's first N characters.
        await LogAsync(db, tool, id, null, $"Added {text.Length} characters to the prep document of application {id}",
            $"set_prep_document (to the document's first {current.Length} characters: the append only added to the end)",
            new Dictionary<string, object?> { ["length"] = current.Length }, ct);
        await tx.CommitAsync(ct);
        return doc;
    }

    /// <summary>Swaps the current and the previous version, if the current one is still <paramref name="expectedLength"/> characters long.</summary>
    public async Task<PrepDocument> RestorePrepAsync(long id, int expectedLength, string tool, CancellationToken ct)
    {
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await LoadPrepAsync(db, id, ct);
        if (row?.PreviousText is null) throw new TrackerRuleException("There is no previous version to restore.");
        if (row.Text.Length != expectedLength)
            throw new TrackerRuleException($"The prep document is {row.Text.Length} characters, not {expectedLength}. Read it again before restoring.");
        var current = row.Text;
        var doc = await WritePrepAsync(db, id, row, row.PreviousText, current, ct);
        await LogPrepAsync(db, tool, id, $"Restored the previous prep document of application {id}", current, ct);
        await tx.CommitAsync(ct);
        return doc;
    }

    /// <summary>Logs a prep write with the whole text it replaced ("" when there was none).</summary>
    private Task LogPrepAsync(JobRadarDbContext db, string tool, long id, string summary, string? previousText, CancellationToken ct) =>
        LogAsync(db, tool, id, null, summary, "set_prep_document", new Dictionary<string, object?> { ["text"] = previousText ?? "" }, ct);

    private static void CheckPrepLength(int length)
    {
        if (length > MaxPrepLength) throw new TrackerRuleException($"The prep document would be longer than {MaxPrepLength} characters.");
    }

    private async Task<PrepDocumentRow?> LoadPrepAsync(JobRadarDbContext db, long id, CancellationToken ct)
    {
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        return await db.PrepDocuments.SingleOrDefaultAsync(p => p.ApplicationId == id, ct);
    }

    private async Task<PrepDocument> WritePrepAsync(JobRadarDbContext db, long id, PrepDocumentRow? row, string text, string? previous, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (row is null)
        {
            row = new PrepDocumentRow { ApplicationId = id };
            db.PrepDocuments.Add(row);
        }
        row.Text = text;
        row.PreviousText = previous;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new PrepDocument(text, now, previous is not null);
    }
}
