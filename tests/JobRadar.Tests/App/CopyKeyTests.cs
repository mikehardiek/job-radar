using JobRadar.App.Copies;

namespace JobRadar.Tests.App;

public class CopyKeyTests
{
    [Fact]
    public void Of_normalizes_company_and_title()
    {
        var a = CopyKey.Of("Example Co.", "Senior  Software Engineer", "h1");
        var b = CopyKey.Of("example co", "senior software engineer", "h1");
        Assert.Equal(a.CompanyNorm, b.CompanyNorm);
        Assert.Equal(a.TitleNorm, b.TitleNorm);
        Assert.True(CopyKey.Covers(a, b));
    }

    [Fact]
    public void Covers_needs_all_three_parts_equal()
    {
        var mark = CopyKey.Of("Example Co", "Engineer", "h1");
        Assert.True(CopyKey.Covers(mark, CopyKey.Of("Example Co", "Engineer", "h1")));
        Assert.False(CopyKey.Covers(mark, CopyKey.Of("Example Co", "Engineer", "h2")));
        Assert.False(CopyKey.Covers(mark, CopyKey.Of("Example Co", "Staff Engineer", "h1")));
        Assert.False(CopyKey.Covers(mark, CopyKey.Of("Other Co", "Engineer", "h1")));
    }

    [Fact]
    public void Hashes_compare_ordinally()
    {
        Assert.False(CopyKey.Covers(CopyKey.Of("Example Co", "Engineer", "abc"), CopyKey.Of("Example Co", "Engineer", "ABC")));
    }

    [Fact]
    public void A_mark_without_a_hash_covers_no_other_key()
    {
        var mark = CopyKey.Of("Example Co", "Engineer", null);
        Assert.False(CopyKey.Covers(mark, CopyKey.Of("Example Co", "Engineer", null)));
        Assert.False(CopyKey.Covers(mark, CopyKey.Of("Example Co", "Engineer", "h1")));
        Assert.False(CopyKey.Covers(CopyKey.Of("Example Co", "Engineer", "h1"), CopyKey.Of("Example Co", "Engineer", null)));
    }
}
