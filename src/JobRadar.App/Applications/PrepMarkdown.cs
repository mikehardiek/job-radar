using System.Net;
using AngleSharp.Dom;
using Ganss.Xss;
using Markdig;

namespace JobRadar.App.Applications;

/// <summary>
/// Renders a prep document to HTML that is safe to show. Markdig does not sanitize, so its output (raw HTML disabled) is
/// run through the sanitizer, which keeps a fixed set of tags, <c>href</c> only and the schemes http, https and mailto;
/// every kept link then opens in a new tab without opener access.
/// </summary>
public static class PrepMarkdown
{
    private static readonly string[] AllowedTags =
        ["p", "br", "ul", "ol", "li", "strong", "em", "code", "pre", "blockquote", "h1", "h2", "h3", "h4", "hr", "table", "thead", "tbody", "tr", "th", "td", "a"];

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseAutoLinks().DisableHtml().Build();

    /// <summary>
    /// The sanitized HTML of <paramref name="markdown"/>; text Markdig refuses (it limits nesting, e.g. thousands of '>' or
    /// unclosed '[') comes back HTML-encoded in one <c>pre</c> block, so the page still shows it.
    /// </summary>
    public static string ToHtml(string markdown)
    {
        string html;
        try
        {
            html = Markdown.ToHtml(markdown ?? "", Pipeline);
        }
        catch (ArgumentException)
        {
            return "<pre>" + WebUtility.HtmlEncode(markdown) + "</pre>";
        }
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in AllowedTags) sanitizer.AllowedTags.Add(tag);
        sanitizer.AllowedAttributes.Clear();
        sanitizer.AllowedAttributes.Add("href");
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.Add("http");
        sanitizer.AllowedSchemes.Add("https");
        sanitizer.AllowedSchemes.Add("mailto");
        sanitizer.AllowedCssProperties.Clear();
        sanitizer.AllowedClasses.Clear();
        sanitizer.AllowDataAttributes = false;
        sanitizer.KeepChildNodes = true;
        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IElement { LocalName: "a" } a)
            {
                var href = a.GetAttribute("href");
                if (href is null) return;
                if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto"))
                {
                    a.RemoveAttribute("href");
                    return;
                }
                a.SetAttribute("target", "_blank");
                a.SetAttribute("rel", "noopener noreferrer");
            }
        };
        return sanitizer.Sanitize(html);
    }
}
