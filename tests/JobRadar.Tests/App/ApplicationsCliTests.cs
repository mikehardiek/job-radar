using JobRadar.App.Applications;
using JobRadar.Tests.Data;

namespace JobRadar.Tests.App;

public sealed class ApplicationsCliTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    public ApplicationsCliTests(SqlFixture db) : base(db)
    {
    }

    private (int Code, string Out, string Err) Cli(params string[] args) => TestCli.Run([.. args, "--connection", Db.ConnectionString]);

    [Fact]
    public async Task Removed_lists_then_restore_brings_back_and_changes_shows_both()
    {
        var apps = new ApplicationService(Db.ConnectionString, Clock, new ApplicationOptions());
        var id = (await apps.CreateManualAsync(
            new ManualApplicationInput("Invented Labs", "Platform Engineer", null, null, Day, "Plain posting text."), "test", Ct)).Application.Id;
        await apps.DeleteApplicationAsync(id, "test", Ct);

        var removed = Cli("applications", "removed");
        Assert.True(removed.Code == 0, removed.Err);
        var local = TimeZoneInfo.ConvertTime(Clock.GetUtcNow(), TimeProvider.System.LocalTimeZone).ToString("yyyy-MM-dd HH:mm");
        Assert.Contains($"application {id} on application {id}  removed {local}  Invented Labs, Platform Engineer", removed.Out);

        var restored = Cli("applications", "restore", "--kind", "application", "--id", id.ToString());
        Assert.True(restored.Code == 0, restored.Err);
        Assert.Contains($"restored application {id} on application {id}", restored.Out);
        Assert.Contains("none", Cli("applications", "removed").Out);

        var again = Cli("applications", "restore", "--kind", "application", "--id", id.ToString());
        Assert.Equal(0, again.Code);
        Assert.Contains($"application {id} is not removed; nothing changed.", again.Out);

        var changes = Cli("applications", "changes", "--id", id.ToString());
        Assert.True(changes.Code == 0, changes.Err);
        var lines = changes.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var cli = Array.FindIndex(lines, l => l.Contains("  cli  app " + id));
        var test = Array.FindIndex(lines, l => l.Contains("  test  app " + id));
        Assert.True(cli >= 0 && test >= 0 && cli < test, changes.Out);
        Assert.Contains("(undo: ", lines[cli]);
    }

    [Fact]
    public async Task Changes_show_prints_the_header_and_the_whole_previous_values()
    {
        var apps = new ApplicationService(Db.ConnectionString, Clock, new ApplicationOptions());
        var id = (await apps.CreateManualAsync(
            new ManualApplicationInput("Invented Labs", "Platform Engineer", null, null, Day, "Plain posting text."), "test", Ct)).Application.Id;
        await apps.SetPrepAsync(id, "First prep text.", "test", Ct);
        await apps.SetPrepAsync(id, "Second prep text.", "set_prep_document", Ct);
        var list = Cli("applications", "changes", "--id", id.ToString(), "--limit", "1");
        Assert.True(list.Code == 0, list.Err);
        var header = list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].TrimEnd('\r');
        var changeId = header.Split(' ')[0];

        var shown = Cli("applications", "changes", "--show", changeId);

        Assert.True(shown.Code == 0, shown.Err);
        var lines = shown.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(header, lines[0]);
        Assert.Contains("  set_prep_document  app " + id, lines[0]);
        Assert.Contains("\"text\": \"First prep text.\"", shown.Out);
        Assert.Contains(lines, l => l.StartsWith("  \"text\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Changes_show_of_an_unknown_id_exits_1()
    {
        var r = Cli("applications", "changes", "--show", "999999999");
        Assert.Equal(1, r.Code);
        Assert.Contains("Change 999999999 does not exist.", r.Err);
    }

    [Fact]
    public void Restore_of_an_unknown_kind_exits_1_with_the_list()
    {
        var r = Cli("applications", "restore", "--kind", "widget", "--id", "1");
        Assert.Equal(1, r.Code);
        Assert.Contains("kind must be one of: application, note, answer, contact, file.", r.Err);
    }

    [Fact]
    public void Restore_of_a_missing_row_exits_1_with_the_message()
    {
        var r = Cli("applications", "restore", "--kind", "note", "--id", "999999");
        Assert.Equal(1, r.Code);
        Assert.Contains("does not exist", r.Err);
    }

    [Fact]
    public void Import_doc_is_gone()
    {
        var r = Cli("applications", "import-doc", "--file", "x");
        Assert.Equal(1, r.Code);
        Assert.Contains("import-doc", r.Err);
    }
}
