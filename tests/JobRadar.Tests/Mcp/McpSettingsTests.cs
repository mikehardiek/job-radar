using JobRadar.Mcp;

namespace JobRadar.Tests.Mcp;

/// <summary>
/// Every test builds settings from a temp folder laid out like the app folder (<c>mcp\</c> beside <c>api\</c>) and never
/// reads the real user secrets: either user sources are off, or user secrets point at a file that does not exist.
/// </summary>
public sealed class McpSettingsTests : IDisposable
{
    // Restored after each test that sets it.
    private const string ConnectionVariable = "JOBRADAR_ConnectionStrings__JobRadar";

    private readonly string _appDir = Path.Combine(Path.GetTempPath(), $"jr-mcp-settings-{Guid.NewGuid():N}");

    private string ExeDir => Path.Combine(_appDir, "mcp");

    private string NoSecrets => Path.Combine(_appDir, "no-such-secrets.json");

    public McpSettingsTests() => Directory.CreateDirectory(ExeDir);

    public void Dispose() => Directory.Delete(_appDir, recursive: true);

    private void WriteApiSettings(string json)
    {
        var api = Path.Combine(_appDir, "api");
        Directory.CreateDirectory(api);
        File.WriteAllText(Path.Combine(api, "appsettings.json"), json);
    }

    private const string ApiSettingsJson = """
        { "ConnectionStrings": { "JobRadar": "Server=api-server;Database=ApiDb" }, "Applications": { "DeadAfterDays": 30 } }
        """;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("${user_config.connection_string}")]
    [InlineData("${anything}")]
    public void IsGiven_rejects_null_blank_and_placeholders(string? value)
        => Assert.False(McpSettings.IsGiven(value));

    [Fact]
    public void IsGiven_accepts_a_real_value()
        => Assert.True(McpSettings.IsGiven("Server=x;Database=y"));

    [Fact]
    public void Later_sources_win()
    {
        WriteApiSettings(ApiSettingsJson);

        var fromApi = McpSettings.Build([], ExeDir, includeUserSources: false);
        Assert.Equal("Server=api-server;Database=ApiDb", fromApi.ConnectionString);
        Assert.Equal("api-settings", fromApi.ConnectionSource);

        var fromArgument = McpSettings.Build(["--connection", "Server=arg;Database=ArgDb"], ExeDir, includeUserSources: false);
        Assert.Equal("Server=arg;Database=ArgDb", fromArgument.ConnectionString);
        Assert.Equal("argument", fromArgument.ConnectionSource);
    }

    [Fact]
    public void Placeholder_argument_falls_back_to_api_settings()
    {
        WriteApiSettings(ApiSettingsJson);

        var settings = McpSettings.Build(["--connection", "${user_config.connection_string}"], ExeDir, includeUserSources: false);

        Assert.Equal("Server=api-server;Database=ApiDb", settings.ConnectionString);
        Assert.Equal("api-settings", settings.ConnectionSource);
    }

    [Fact]
    public void Nothing_configured_is_none()
    {
        var settings = McpSettings.Build(["--connection", "  "], ExeDir, includeUserSources: false);

        Assert.Null(settings.ConnectionString);
        Assert.Equal("none", settings.ConnectionSource);
        Assert.Equal(21, settings.DeadAfterDays);
    }

    [Fact]
    public void No_user_config_skips_environment()
    {
        WriteApiSettings(ApiSettingsJson);
        var saved = Environment.GetEnvironmentVariable(ConnectionVariable);
        Environment.SetEnvironmentVariable(ConnectionVariable, "Server=env;Database=EnvDb");
        try
        {
            var skipped = McpSettings.Build([], ExeDir, includeUserSources: false);
            Assert.Equal("api-settings", skipped.ConnectionSource);
            Assert.Equal("Server=api-server;Database=ApiDb", skipped.ConnectionString);

            // With user sources on (secrets pointed at nothing), the variable beats the API's settings.
            var included = McpSettings.Build([], ExeDir, includeUserSources: true, userSecretsPath: NoSecrets);
            Assert.Equal("environment", included.ConnectionSource);
            Assert.Equal("Server=env;Database=EnvDb", included.ConnectionString);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConnectionVariable, saved);
        }
    }

    [Fact]
    public void User_secrets_sit_between_api_settings_and_environment()
    {
        WriteApiSettings(ApiSettingsJson);
        var secrets = Path.Combine(_appDir, "secrets.json");
        File.WriteAllText(secrets, """{ "ConnectionStrings:JobRadar": "Server=secret;Database=SecretDb" }""");
        var saved = Environment.GetEnvironmentVariable(ConnectionVariable);
        Environment.SetEnvironmentVariable(ConnectionVariable, null);
        try
        {
            var settings = McpSettings.Build([], ExeDir, includeUserSources: true, userSecretsPath: secrets);

            Assert.Equal("user-secrets", settings.ConnectionSource);
            Assert.Equal("Server=secret;Database=SecretDb", settings.ConnectionString);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConnectionVariable, saved);
        }
    }

    [Fact]
    public void DeadAfterDays_read_from_api_settings()
    {
        WriteApiSettings(ApiSettingsJson);

        Assert.Equal(30, McpSettings.Build([], ExeDir, includeUserSources: false).DeadAfterDays);
    }

    [Fact]
    public void AppDir_is_exe_folder_parent()
    {
        Assert.Equal(Path.GetFullPath(_appDir), McpSettings.Build([], ExeDir, includeUserSources: false).AppDir);
        // AppContext.BaseDirectory ends with a separator; the parent is still the app folder.
        Assert.Equal(Path.GetFullPath(_appDir), McpSettings.Build([], ExeDir + Path.DirectorySeparatorChar, includeUserSources: false).AppDir);
    }

    [Fact]
    public void Connection_option_with_equals_sign_is_read()
    {
        var settings = McpSettings.Build(["--connection=Server=arg;Database=ArgDb"], ExeDir, includeUserSources: false);

        Assert.Equal("Server=arg;Database=ArgDb", settings.ConnectionString);
        Assert.Equal("argument", settings.ConnectionSource);
    }

    [Fact]
    public void Folder_args_are_everything_after_the_switch()
    {
        Assert.Equal(
            ["C:\\A", "D:\\B c"],
            McpSettings.FileFolderArgs(["--connection", "x", "--file-folders", "C:\\A", "D:\\B c"]));
        Assert.Empty(McpSettings.FileFolderArgs(["--connection", "x"]));
        Assert.Empty(McpSettings.FileFolderArgs(["--file-folders"]));
        Assert.Empty(McpSettings.FileFolderArgs([]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Connection_option_never_takes_the_next_switch(bool blankFirst)
    {
        string[] args = blankFirst
            ? ["--connection", "", "--file-folders", "C:\\A"]
            : ["--connection", "--file-folders", "C:\\A"];
        WriteApiSettings(ApiSettingsJson);

        var settings = McpSettings.Build(args, ExeDir, includeUserSources: false);

        Assert.Equal("Server=api-server;Database=ApiDb", settings.ConnectionString);
        Assert.Equal("api-settings", settings.ConnectionSource);
        Assert.Equal(["C:\\A"], McpSettings.FileFolderArgs(args));
    }
    [Fact]
    public void Worker_connection_comes_from_the_worker_settings_then_secrets_then_environment()
    {
        WriteApiSettings(ApiSettingsJson);
        var worker = Path.Combine(_appDir, "worker");
        Directory.CreateDirectory(worker);
        var secrets = Path.Combine(_appDir, "secrets.json");
        var saved = Environment.GetEnvironmentVariable(ConnectionVariable);
        Environment.SetEnvironmentVariable(ConnectionVariable, null);
        try
        {
            // Nothing set: none, and the API's settings are not the worker's.
            Assert.Null(McpSettings.WorkerConnection(_appDir, includeUserSources: true, NoSecrets));

            File.WriteAllText(Path.Combine(worker, "appsettings.json"), """{ "ConnectionStrings": { "JobRadar": "Server=worker;Database=WorkerDb" } }""");
            Assert.Equal("Server=worker;Database=WorkerDb", McpSettings.WorkerConnection(_appDir, includeUserSources: true, NoSecrets));

            // A placeholder in a later source falls through; a real value wins.
            File.WriteAllText(secrets, """{ "ConnectionStrings:JobRadar": "${user_config.connection_string}" }""");
            Assert.Equal("Server=worker;Database=WorkerDb", McpSettings.WorkerConnection(_appDir, includeUserSources: true, secrets));
            File.WriteAllText(secrets, """{ "ConnectionStrings:JobRadar": "Server=secret;Database=SecretDb" }""");
            Assert.Equal("Server=secret;Database=SecretDb", McpSettings.WorkerConnection(_appDir, includeUserSources: true, secrets));

            Environment.SetEnvironmentVariable(ConnectionVariable, "Server=env;Database=EnvDb");
            Assert.Equal("Server=env;Database=EnvDb", McpSettings.WorkerConnection(_appDir, includeUserSources: true, secrets));

            // Without user sources only the worker's own settings count.
            Assert.Equal("Server=worker;Database=WorkerDb", McpSettings.WorkerConnection(_appDir, includeUserSources: false, secrets));

            // Read at each call: a changed file is seen at once.
            File.WriteAllText(Path.Combine(worker, "appsettings.json"), """{ "ConnectionStrings": { "JobRadar": "Server=worker2;Database=OtherDb" } }""");
            Assert.Equal("Server=worker2;Database=OtherDb", McpSettings.WorkerConnection(_appDir, includeUserSources: false, secrets));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConnectionVariable, saved);
        }
    }
}
