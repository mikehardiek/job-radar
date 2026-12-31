using JobRadar.App.Postings;

namespace JobRadar.Tests.App;

/// <summary>The safe HTML a stored description shows as, with and without the source's formatted posting.</summary>
public sealed class PostingCopiesTests
{
    private const string Flat = "Flat text with no line breaks at all, which is how one source delivers its postings to us.";

    [Fact]
    public void SafeHtml_uses_formatted_html_when_given()
    {
        var html = PostingCopies.SafeHtml(Flat,
            "<div><body><p style=\"x\">A</p><ul><li>B</li></ul><script>z()</script></body></div>", out var rich);

        Assert.Equal("<p>A</p><ul><li>B</li></ul>", html);
        Assert.True(rich);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<script>z()</script>")]
    public void SafeHtml_without_usable_formatted_html_is_the_text(string? formatted)
    {
        var expected = PostingCopies.SafeHtml(Flat, out var expectedRich);

        Assert.Equal(expected, PostingCopies.SafeHtml(Flat, formatted, out var rich));
        Assert.Equal(expectedRich, rich);
    }

    [Fact]
    public void SafeHtml_ignores_formatted_html_over_the_rich_limit()
    {
        var huge = "<p>" + new string('a', PostingCopies.MaxRichLength + 1) + "</p>";
        var expected = PostingCopies.SafeHtml(Flat, out _);

        Assert.Equal(expected, PostingCopies.SafeHtml(Flat, huge, out var rich));
        Assert.True(rich);
    }
}
