using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Screening;
using JobRadar.Screening.Eval;

namespace JobRadar.Tests.Screening.Eval;

public sealed class EvalCacheTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("jobradar-evalcache-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string CachePath => Path.Combine(_dir, "cache.jsonl");

    private static ModelRequest Request() => new(ScreeningKinds.Role, "system", false, "user", "{}", "low", 100);

    [Fact]
    public void Key_changes_with_each_part()
    {
        var k = EvalCache.Key("role", null, "m", "role-v1", "text");
        Assert.Equal(64, k.Length);
        Assert.Equal(k, EvalCache.Key("role", null, "m", "role-v1", "text"));
        Assert.NotEqual(k, EvalCache.Key("verify", null, "m", "role-v1", "text"));
        Assert.NotEqual(k, EvalCache.Key("role", "language", "m", "role-v1", "text"));
        Assert.NotEqual(k, EvalCache.Key("role", null, "n", "role-v1", "text"));
        Assert.NotEqual(k, EvalCache.Key("role", null, "m", "role-v2", "text"));
        Assert.NotEqual(k, EvalCache.Key("role", null, "m", "role-v1", "text "));
    }

    [Fact]
    public void Missing_file_is_an_empty_cache()
    {
        var cache = EvalCache.Load(CachePath);
        Assert.False(cache.TryGet("abc", out _));
    }

    [Fact]
    public void Cache_file_appends_one_line_per_answer()
    {
        var cache = EvalCache.Load(CachePath);
        cache.Append("k1", Request(), FakeScreeningModel.Ok("{\"a\":1}"));
        cache.Append("k2", Request(), FakeScreeningModel.Ok("{\"a\":2}"));
        Assert.Equal(2, File.ReadAllLines(CachePath).Length);

        var again = EvalCache.Load(CachePath);
        Assert.True(again.TryGet("k2", out var text));
        Assert.Equal("{\"a\":2}", text);
    }

    [Fact]
    public void Only_ok_answers_are_cached()
    {
        var cache = EvalCache.Load(CachePath);
        cache.Append("k1", Request(), FakeScreeningModel.Failed());
        Assert.False(File.Exists(CachePath) && File.ReadAllLines(CachePath).Length > 0);
        Assert.False(cache.TryGet("k1", out _));
    }

    [Fact]
    public void Corrupt_cache_line_is_reported_with_line()
    {
        File.WriteAllLines(CachePath, ["""{"key":"k1","kind":"role","rule":null,"model":"m","promptVersion":"v","text":"{}"}""", "{not json"]);
        var ex = Assert.Throws<FormatException>(() => EvalCache.Load(CachePath));
        Assert.Contains("line 2", ex.Message);
    }

    [Fact]
    public async Task Cached_answer_makes_no_call()
    {
        var c = EvalCase.Read(EvalFixtures.SampleLines()).Single(x => x.Id == "syn-01");
        var first = EvalFixtures.Model();
        var cache = EvalCache.Load(CachePath);
        var o1 = await EvalPipeline.RunAsync(c, first, EvalFixtures.Profile(), EvalFixtures.Options(), new SpendCap(1m), cache, Ct);
        Assert.Equal(3, first.Requests.Count);
        Assert.Equal("called", o1.AnswerSource);

        var second = EvalFixtures.Model();
        var o2 = await EvalPipeline.RunAsync(c, second, EvalFixtures.Profile(), EvalFixtures.Options(), new SpendCap(1m), EvalCache.Load(CachePath), Ct);

        Assert.Empty(second.Requests);
        Assert.Equal("cache", o2.AnswerSource);
        Assert.Equal((o1.Outcome, o1.PrunedBy), (o2.Outcome, o2.PrunedBy));
    }

    [Fact]
    public async Task Prompt_version_change_misses_cache()
    {
        var c = EvalCase.Read(EvalFixtures.SampleLines()).Single(x => x.Id == "syn-01");
        var cache = EvalCache.Load(CachePath);
        await EvalPipeline.RunAsync(c, EvalFixtures.Model(), EvalFixtures.Profile(), EvalFixtures.Options(), new SpendCap(1m), cache, Ct);

        // A renamed stack item changes request B's prompt version: only B is asked again.
        var renamed = EvalFixtures.Profile() with { Stack = new Core.Profiles.StackSettings([new Core.Profiles.StackItem("Ada", [])]) };
        Assert.NotEqual(ScreeningKey.ScreenBPromptVersion(EvalFixtures.Profile().Stack), ScreeningKey.ScreenBPromptVersion(renamed.Stack));
        var model = EvalFixtures.Model();
        var o = await EvalPipeline.RunAsync(c, model, renamed, EvalFixtures.Options(), new SpendCap(1m), EvalCache.Load(CachePath), Ct);

        Assert.Equal([ScreeningKinds.ScreenB], model.Requests.Select(r => r.Kind));
        Assert.Equal("mixed", o.AnswerSource);
    }
}
