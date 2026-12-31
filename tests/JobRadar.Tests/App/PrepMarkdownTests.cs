using JobRadar.App.Applications;

namespace JobRadar.Tests.App;

public sealed class PrepMarkdownTests
{
    [Fact]
    public void Headings_lists_emphasis_tables_and_code_render()
    {
        var html = PrepMarkdown.ToHtml("# Title\n\n- one\n- two\n\n1. a\n2. b\n\n**bold** and *it* and `code`\n\n| h1 | h2 |\n|----|----|\n| c1 | c2 |\n\n```\nblock\n```\n");

        Assert.Contains("<h1>Title</h1>", html);
        Assert.Contains("<ul>", html);
        Assert.Contains("<ol>", html);
        Assert.Contains("<strong>bold</strong>", html);
        Assert.Contains("<em>it</em>", html);
        Assert.Contains("<code>code</code>", html);
        Assert.Contains("<table>", html);
        Assert.Contains("<th>h1</th>", html);
        Assert.Contains("<pre>", html);
    }

    [Fact]
    public void Raw_html_is_escaped_or_removed()
    {
        var html = PrepMarkdown.ToHtml("<script>alert(1)</script>\n\ntext <b onclick=x>hi</b>");

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b ", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick=x>", html);
    }

    [Fact]
    public void A_javascript_link_has_no_href()
    {
        var html = PrepMarkdown.ToHtml("[x](javascript:alert(1))");

        Assert.DoesNotContain("href", html);
        Assert.DoesNotContain("javascript", html);
    }

    [Fact]
    public void Images_are_not_rendered()
    {
        Assert.DoesNotContain("<img", PrepMarkdown.ToHtml("![i](https://e.test/a.png)"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Links_open_in_a_new_tab_without_opener_access()
    {
        var html = PrepMarkdown.ToHtml("[x](https://e.test)");

        Assert.Contains("<a href=\"https://e.test\" target=\"_blank\" rel=\"noopener noreferrer\">x</a>", html);
    }

    [Fact]
    public void Mailto_links_are_kept()
    {
        var html = PrepMarkdown.ToHtml("[mail](mailto:dana@example.test)");

        Assert.Contains("href=\"mailto:dana@example.test\"", html);
    }

    [Fact]
    public void Bare_urls_become_links()
    {
        Assert.Contains("<a href=\"https://e.test/x\"", PrepMarkdown.ToHtml("see https://e.test/x now"));
    }

    [Theory]
    [InlineData("[x](//evil.test)")]
    [InlineData("[x](/path)")]
    [InlineData("[x](data:text/html,x)")]
    [InlineData("[x](JaVaScRiPt:alert(1))")]
    [InlineData("[x](&#106;avascript:alert(1))")]
    public void Links_that_are_not_absolute_http_https_or_mailto_lose_their_href(string markdown)
    {
        var html = PrepMarkdown.ToHtml(markdown);

        Assert.DoesNotContain("href", html);
        Assert.Contains("x", html);
    }

    [Fact]
    public void A_kept_link_has_one_target_and_one_rel()
    {
        var html = PrepMarkdown.ToHtml("[x](https://e.test)");

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "target="));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "rel="));
    }

    [Fact]
    public void Text_the_renderer_cannot_handle_is_shown_as_escaped_plain_text()
    {
        var unclosed = string.Concat(Enumerable.Repeat("x = arr[i <b>\n", 128));
        var nested = new string('>', 5000) + " x";

        var html = PrepMarkdown.ToHtml(unclosed);

        Assert.StartsWith("<pre>", html, StringComparison.Ordinal);
        Assert.Contains("x = arr[i &lt;b&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.StartsWith("<pre>", PrepMarkdown.ToHtml(nested), StringComparison.Ordinal);
    }
}
