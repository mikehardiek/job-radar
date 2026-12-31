using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class RoleAnswersTests
{
    [Fact]
    public void Valid_role_json_parses()
    {
        var ok = RoleAnswer.TryParse(
            """{"role_family":"sales_or_presales","writes_code_share":"little","confidence":"high","quote":"drive revenue"}""", out var a);
        Assert.True(ok);
        Assert.Equal(new RoleAnswer("sales_or_presales", "little", "high", "drive revenue"), a);
    }

    [Fact]
    public void Unknown_family_is_rejected()
    {
        Assert.False(RoleAnswer.TryParse(
            """{"role_family":"wizard","writes_code_share":"little","confidence":"high","quote":"q"}""", out var a));
        Assert.Null(a);
    }

    [Fact]
    public void Unknown_share_or_missing_field_is_rejected()
    {
        Assert.False(RoleAnswer.TryParse(
            """{"role_family":"other","writes_code_share":"lots","confidence":"high","quote":"q"}""", out _));
        Assert.False(RoleAnswer.TryParse("""{"role_family":"other","writes_code_share":"most","confidence":"high"}""", out _));
    }

    [Fact]
    public void Verifier_unclear_parses()
    {
        Assert.True(RoleVerifierAnswer.TryParse("""{"mostly_writes_code":"unclear","quote":""}""", out var a));
        Assert.Equal(new RoleVerifierAnswer("unclear", ""), a);
        Assert.False(RoleVerifierAnswer.TryParse("""{"mostly_writes_code":"maybe","quote":""}""", out _));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    public void Garbage_is_rejected(string json)
    {
        Assert.False(RoleAnswer.TryParse(json, out var a));
        Assert.Null(a);
        Assert.False(RoleVerifierAnswer.TryParse(json, out var v));
        Assert.Null(v);
    }

    [Fact]
    public void Family_table_is_complete_and_labels_are_pinned()
    {
        Assert.Equal(20, RoleFamilies.All.Count);
        Assert.Equal("sales or presales", RoleFamilies.Label("sales_or_presales"));
        Assert.Equal("it admin support", RoleFamilies.Label("it_admin_support"));
        Assert.Equal("non technical", RoleFamilies.Label("non_technical"));
        foreach (var f in RoleFamilies.All) Assert.Equal(f.Replace('_', ' '), RoleFamilies.Label(f));
        Assert.All(RoleFamilies.SampleRemove, f => Assert.Contains(f, RoleFamilies.All));
        Assert.Equal(8, RoleFamilies.SampleRemove.Count);
    }
}
