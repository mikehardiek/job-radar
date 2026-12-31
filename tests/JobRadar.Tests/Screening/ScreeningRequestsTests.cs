using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class ScreeningRequestsTests
{
    private static readonly PostingFields Fields = new(
        "Platform Engineer", "Example Co", "Remote - US", [], [], null, "Remote", null, null, null, null, null,
        "You will build internal services in Go.");

    private static readonly ScreeningOptions Options = new() { RoleMaxTokens = 1234 };

    [Fact]
    public void Role_request_uses_role_prompt_schema_low_effort_and_cache()
    {
        var r = ScreeningRequests.Role(Fields, Options);

        Assert.Equal(("role", ScreeningPrompts.Role, true, ScreeningPrompts.RoleSchema, "low", 1234),
            (r.Kind, r.SystemPrompt, r.CacheSystem, r.SchemaJson, r.Effort, r.MaxTokens));
        Assert.Equal($"<posting>\n{PostingBlock.Build(Fields)}\n</posting>", r.UserContent);
    }

    [Fact]
    public void Verify_request_uses_verifier_prompt_question_medium_effort_and_no_cache()
    {
        var r = ScreeningRequests.Verify(Fields, Options);

        Assert.Equal(("verify", ScreeningPrompts.RoleVerify, false, ScreeningPrompts.RoleVerifySchema, "medium", 1234),
            (r.Kind, r.SystemPrompt, r.CacheSystem, r.SchemaJson, r.Effort, r.MaxTokens));
        Assert.Equal($"<posting>\n{PostingBlock.Build(Fields)}\n</posting>\n\nQuestion: {ScreeningPrompts.RoleVerifyQuestion}", r.UserContent);
    }

    [Fact]
    public void Posting_block_is_the_quote_evidence()
    {
        Assert.Equal(PostingBlock.Build(Fields), ScreeningRequests.Evidence(Fields));
    }

    private static readonly StackSettings Stack = new([new("Python", []), new("PostgreSQL", ["postgres"]), new("Go", ["golang"])]);

    [Fact]
    public void Screen_a_request_uses_facts_prompt_schema_a_low_effort_and_cache()
    {
        var r = ScreeningRequests.ScreenA(Fields, new ScreeningOptions { FactsMaxTokens = 777 });

        Assert.Equal(("screen_a", ScreeningPrompts.Facts, true, ScreeningPrompts.FactsASchema, "low", 777),
            (r.Kind, r.SystemPrompt, r.CacheSystem, r.SchemaJson, r.Effort, r.MaxTokens));
        Assert.Equal($"<posting>\n{PostingBlock.Build(Fields)}\n</posting>", r.UserContent);
    }

    [Fact]
    public void Screen_b_request_carries_sorted_stack_names()
    {
        var r = ScreeningRequests.ScreenB(Fields, Stack, new ScreeningOptions { FactsMaxTokens = 777 });

        Assert.Equal(("screen_b", ScreeningPrompts.Facts, true, ScreeningPrompts.FactsBSchema, "low", 777),
            (r.Kind, r.SystemPrompt, r.CacheSystem, r.SchemaJson, r.Effort, r.MaxTokens));
        Assert.Equal($"<posting>\n{PostingBlock.Build(Fields)}\n</posting>\n\nStack list: Go, PostgreSQL, Python", r.UserContent);
        Assert.DoesNotContain("postgres,", r.UserContent);
        Assert.DoesNotContain("golang", r.UserContent);
    }

    [Fact]
    public void Screen_b_request_without_stack_says_none()
    {
        var r = ScreeningRequests.ScreenB(Fields, StackSettings.Default, new ScreeningOptions());

        Assert.EndsWith("\n\nStack list: (none)", r.UserContent);
    }
}
