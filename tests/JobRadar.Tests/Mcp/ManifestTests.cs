using System.Reflection;
using System.Text.Json;
using JobRadar.Mcp;
using ModelContextProtocol.Server;

namespace JobRadar.Tests.Mcp;

public sealed class ManifestTests
{
    public const string Placeholder = "__JOBRADAR_MCP_EXE__";

    /// <summary>The template as copied to the test output by the Mcp project's csproj.</summary>
    public static string TemplatePath => Path.Combine(AppContext.BaseDirectory, "mcpb", "manifest.template.json");

    /// <summary>Every tool of every <see cref="McpServerToolTypeAttribute"/> class in the MCP assembly, so a new class cannot be missed.</summary>
    public static string[] RegisteredToolNames() =>
        [.. typeof(TrackerTools).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .Where(n => n is not null)
            .Select(n => n!)];

    [Fact]
    public void Manifest_tools_match_registered_tools()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(TemplatePath));
        var manifest = doc.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!)
            .Order(StringComparer.Ordinal).ToArray();
        var registered = RegisteredToolNames().Order(StringComparer.Ordinal).ToArray();

        Assert.True(
            registered.SequenceEqual(manifest),
            $"The manifest tool list differs from the registered tools: bump the manifest version and reinstall the extension. "
            + $"Registered: {string.Join(", ", registered)}. Manifest: {string.Join(", ", manifest)}.");
    }

    [Fact]
    public void Registered_tools_include_the_tracker_restore_change_log_and_run_tools()
    {
        string[] added =
        [
            "add_round", "update_round", "get_round", "list_rounds", "list_upcoming_rounds", "add_contact", "update_contact", "remove_contact",
            "get_prep_document", "set_prep_document", "append_prep_document", "restore_prep_document",
            "mark_applied", "add_answers", "list_answers", "get_answer", "update_answer", "remove_answer", "reorder_answers",
            "find_files", "attach_file", "attach_text", "list_files", "remove_file",
            "update_note", "remove_note", "link_job", "unlink_job", "delete_application", "list_removed", "restore_removed", "list_changes",
            "get_change", "start_run", "run_status",
        ];

        var registered = RegisteredToolNames();

        Assert.All(added, name => Assert.Contains(name, registered));
        Assert.Equal(48, registered.Length);
    }

    [Fact]
    public void Manifest_version_is_1_4_0_and_describes_restore_and_runs()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(TemplatePath));
        Assert.Equal("1.4.0", doc.RootElement.GetProperty("version").GetString());
        var description = doc.RootElement.GetProperty("description").GetString()!;
        Assert.Contains("answers", description, StringComparison.Ordinal);
        Assert.Contains("files", description, StringComparison.Ordinal);
        Assert.Contains("restore removed items, read the change log, link jobs and start a run", description, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_file_folders_setting_is_an_optional_list_of_directories_passed_last()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(TemplatePath));
        var root = doc.RootElement;

        Assert.Equal(
            ["--connection", "${user_config.connection_string}", "--file-folders", "${user_config.file_folders}"],
            root.GetProperty("server").GetProperty("mcp_config").GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray());
        var setting = root.GetProperty("user_config").GetProperty("file_folders");
        Assert.Equal("directory", setting.GetProperty("type").GetString());
        Assert.Equal("File folders", setting.GetProperty("title").GetString());
        Assert.Equal(
            "Folders Claude may attach resumes and cover letters from (PDF, DOCX, TXT, MD). Subfolders are included.",
            setting.GetProperty("description").GetString());
        Assert.True(setting.GetProperty("multiple").GetBoolean());
        Assert.False(setting.GetProperty("required").GetBoolean());
        Assert.False(setting.TryGetProperty("default", out _));
        Assert.False(setting.TryGetProperty("sensitive", out _));
    }

    [Fact]
    public void Manifest_tools_have_descriptions_without_em_dashes()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(TemplatePath));
        foreach (var tool in doc.RootElement.GetProperty("tools").EnumerateArray())
        {
            var description = tool.GetProperty("description").GetString();
            Assert.False(string.IsNullOrWhiteSpace(description), tool.GetProperty("name").GetString());
            Assert.DoesNotContain('—', description!);
        }
    }

    [Fact]
    public void Manifest_has_no_paths_or_personal_fields()
    {
        var text = File.ReadAllText(TemplatePath);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        Assert.Equal("0.3", root.GetProperty("manifest_version").GetString());
        Assert.Equal("job-radar-tracker", root.GetProperty("name").GetString());
        Assert.Equal("Job Radar", root.GetProperty("author").GetProperty("name").GetString());
        var server = root.GetProperty("server");
        Assert.Equal("binary", server.GetProperty("type").GetString());
        var config = server.GetProperty("mcp_config");
        Assert.Equal(Placeholder, config.GetProperty("command").GetString());
        Assert.Equal(["--connection", "${user_config.connection_string}", "--file-folders", "${user_config.file_folders}"],
            config.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray());
        Assert.Equal(["win32"],
            root.GetProperty("compatibility").GetProperty("platforms").EnumerateArray().Select(p => p.GetString()).ToArray());
        var setting = root.GetProperty("user_config").GetProperty("connection_string");
        Assert.True(setting.GetProperty("sensitive").GetBoolean());
        Assert.False(setting.GetProperty("required").GetBoolean());
        Assert.Equal("", setting.GetProperty("default").GetString());

        Assert.DoesNotContain(":\\\\", text);
        Assert.DoesNotContain(":/", text.Replace("https://", ""));
        Assert.DoesNotContain("—", text);
    }
}
