using HotChocolate.Execution;
using JobRadar.Api.GraphQL;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Tests.Api;

/// <summary>
/// The schema the API serves, printed as SDL, must equal the committed <c>web/schema.graphql</c> (the front end generates its types
/// from that file). A schema change is a deliberate diff: run this class with <c>JOBRADAR_UPDATE_SCHEMA=1</c> to rewrite the file.
/// </summary>
public sealed class SchemaSnapshotTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static async Task<string> PrintSchemaAsync()
    {
        var services = new ServiceCollection();
        GraphQLSetup.Add(services);
        await using var provider = services.BuildServiceProvider();
        var schema = await provider.GetSchemaAsync(cancellationToken: TestContext.Current.CancellationToken);
        return GraphQLSetup.PrintSdl(schema);
    }

    private static string SchemaFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "web", "schema.graphql");
    }

    [Fact]
    public async Task Schema_matches_web_schema_graphql()
    {
        var live = await PrintSchemaAsync();
        var path = SchemaFile();
        if (Environment.GetEnvironmentVariable("JOBRADAR_UPDATE_SCHEMA") == "1")
        {
            await File.WriteAllTextAsync(path, live, Ct);
        }

        Assert.True(File.Exists(path), $"{path} is missing; run this test with JOBRADAR_UPDATE_SCHEMA=1 to export it.");
        var committed = (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings("\n");
        Assert.Equal(committed, live);
    }

    [Fact]
    public async Task Printing_is_deterministic()
    {
        Assert.Equal(await PrintSchemaAsync(), await PrintSchemaAsync());
    }

    [Fact]
    public async Task Schema_has_no_subscriptions_or_uploads()
    {
        var sdl = await PrintSchemaAsync();
        Assert.DoesNotContain("type Subscription", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("Upload", sdl, StringComparison.Ordinal);
    }
}
