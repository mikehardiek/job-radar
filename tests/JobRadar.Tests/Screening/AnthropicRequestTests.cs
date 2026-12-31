using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class AnthropicRequestTests
{
    private static ModelRequest Request(bool cache) =>
        new("role", ScreeningPrompts.Role, cache, "<posting>\nTitle: Engineer\n</posting>", ScreeningPrompts.RoleSchema, "low", 4000);

    [Fact]
    public void Build_params_sets_model_effort_schema_and_cache()
    {
        var p = AnthropicScreeningModel.BuildParams(Request(cache: true), "claude-haiku-5-5");

        Assert.Equal("claude-haiku-5-5", p.Model.Raw());
        Assert.Equal(4000, p.MaxTokens);
        Assert.NotNull(p.OutputConfig);
        Assert.Equal("low", p.OutputConfig!.Effort!.Raw());
        Assert.True(p.OutputConfig.Format!.Schema.ContainsKey("properties"));
        Assert.True(p.System!.TryPickTextBlockParams(out var blocks));
        var block = Assert.Single(blocks!);
        Assert.Equal(ScreeningPrompts.Role, block.Text);
        Assert.Equal("1h", block.CacheControl!.Ttl!.Raw());
    }

    [Fact]
    public void Build_params_has_no_cache_control_when_not_cached()
    {
        var p = AnthropicScreeningModel.BuildParams(Request(cache: false) with { Effort = "medium" }, "claude-haiku-5-5");

        Assert.Equal("medium", p.OutputConfig!.Effort!.Raw());
        Assert.True(p.System!.TryPickTextBlockParams(out var blocks));
        Assert.Null(Assert.Single(blocks!).CacheControl);
    }
}
