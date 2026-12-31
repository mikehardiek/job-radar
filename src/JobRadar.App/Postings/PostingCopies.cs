using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Postings;

/// <summary>Builds the posting copy captured at Interested, and the safe HTML and plain text a stored description shows as.</summary>
public static class PostingCopies
{
    /// <summary>Above this many characters a description is shown as plain text only, with no highlights.</summary>
    public const int MaxRichLength = 300 * 1024;

    // A real tag: a name of letters, digits and hyphens, then whitespace, '/' or '>' ("<p>", "<li class=x>", "</ul>",
    // "<br/>"), or a comment or doctype. Not an email address or a bracketed word in plain text ("<jobs@example.com>",
    // "<ASP.NET>"), which would otherwise make a plain posting count as HTML and lose its lines.
    private static readonly Regex TagLike = new(
        @"<(?:/?[a-zA-Z][a-zA-Z0-9-]*(?:\s[^>]*)?/?|![^>]*)>", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Blank = new(@"\n[ \t]*(\n[ \t]*)+", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "li", "ul", "ol", "br", "h1", "h2", "h3", "h4", "h5", "h6", "tr", "table", "section", "blockquote", "pre", "hr",
    };

    /// <summary>The stored description text of a job, or "" when it has none or cannot be read.</summary>
    public static string TextOf(JobDescriptionRow? description)
    {
        if (description?.Compressed is not { } bytes) return "";
        try
        {
            return DescriptionCompression.Decompress(bytes);
        }
        catch (InvalidDataException)
        {
            return "";
        }
    }

    /// <summary>
    /// The safe HTML of a stored description. Text up to <see cref="MaxRichLength"/> is sanitized (plain text is first turned into
    /// paragraphs); larger text is shown as escaped plain text. <paramref name="rich"/> is false for the large case.
    /// </summary>
    /// <summary>
    /// The safe HTML of a stored description, using <paramref name="formattedHtml"/> (the posting as its source formats it)
    /// instead when it is given, at most <see cref="MaxRichLength"/> characters, and has text once sanitized; otherwise as
    /// <see cref="SafeHtml(string, out bool)"/>.
    /// </summary>
    public static string SafeHtml(string text, string? formattedHtml, out bool rich)
    {
        if (!string.IsNullOrWhiteSpace(formattedHtml) && formattedHtml.Length <= MaxRichLength)
        {
            try
            {
                var html = PostingHtml.Sanitize(formattedHtml);
                if (!string.IsNullOrWhiteSpace(PlainText(html)))
                {
                    rich = true;
                    return html;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Fall back to the stored text.
            }
        }
        return SafeHtml(text, out rich);
    }

    /// <summary>
    /// The source-formatted posting of a job, when one is stored for <paramref name="descriptionHash"/> (the job's current
    /// description hash); null when there is none, the hash is null, or it was fetched for another description.
    /// </summary>
    public static async Task<string?> FormattedHtmlAsync(JobRadarDbContext db, long jobId, string? descriptionHash, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrEmpty(descriptionHash)) return null;
        var row = await db.PostingFormats.AsNoTracking().SingleOrDefaultAsync(f => f.JobId == jobId, ct);
        return row is not null && string.Equals(row.DescriptionHash, descriptionHash, StringComparison.Ordinal) ? row.Html : null;
    }

    public static string SafeHtml(string text, out bool rich)
    {
        rich = false;
        if (text.Length == 0) return "";
        try
        {
            if (text.Length > MaxRichLength) return PostingHtml.FromPlainText(text);
            rich = true;
            return PostingHtml.Sanitize(TagLike.IsMatch(text) ? text : PostingHtml.FromPlainText(text));
        }
        catch (RegexMatchTimeoutException)
        {
            rich = false;
            return "<p>The description is too large to show.</p>";
        }
    }

    /// <summary>The text of a stored description with paragraph breaks kept (HTML is stripped, plain text is kept as is).</summary>
    public static string PlainText(string text)
    {
        if (text.Length == 0) return "";
        try
        {
            if (!TagLike.IsMatch(text)) return text;
            var doc = new HtmlParser().ParseDocument("<!doctype html><html><body></body></html>");
            var body = doc.Body!;
            foreach (var n in new HtmlParser().ParseFragment(text, body).ToList()) body.AppendChild(n);
            var sb = new StringBuilder();
            Walk(body, sb);
            return Blank.Replace(sb.ToString().Replace("\r", "", StringComparison.Ordinal), "\n\n").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return "";
        }
    }

    private static void Walk(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText t:
                    sb.Append(t.Data);
                    break;
                case IElement e when e.LocalName is "script" or "style":
                    break;
                case IElement e:
                    var block = Blocks.Contains(e.LocalName);
                    if (block) sb.Append('\n');
                    Walk(e, sb);
                    if (block) sb.Append('\n');
                    break;
            }
        }
    }

    /// <summary>
    /// The copy of <paramref name="job"/> as it reads now, with its stored description <paramref name="text"/>; its HTML is the
    /// source-formatted posting when <paramref name="formattedHtml"/> is given (see <see cref="FormattedHtmlAsync"/>).
    /// </summary>
    public static PostingCopyRow Capture(JobRow job, string text, string? descriptionHash, DateTimeOffset now, string? formattedHtml = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        var html = SafeHtml(text, formattedHtml, out _);
        return new PostingCopyRow
        {
            JobId = job.Id, Title = job.Title, Company = job.Company, CompanyNorm = job.CompanyNorm, TitleNorm = job.TitleNorm,
            Location = job.Location, PaySummary = job.SalarySummary, Url = job.Url, ApplyUrl = job.ApplyUrl,
            DescriptionHtml = html.Length == 0 ? null : html, DescriptionText = PlainText(text),
            DescriptionHash = descriptionHash, CapturedAt = now, Source = PostingCopySources.Job,
        };
    }
}
