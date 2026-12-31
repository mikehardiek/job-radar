using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using JobRadar.Core.Screening;

namespace JobRadar.App.Postings;

/// <summary>
/// Makes third-party posting HTML safe to show and marks verified quotes in it. The sanitizer keeps a small set of text
/// tags and no attributes at all; the highlight pass only splits text nodes and wraps pieces of them in new
/// <c>mark</c> elements, so a quote can never add other markup.
/// </summary>
public static class PostingHtml
{
    private static readonly string[] AllowedTags = ["p", "br", "ul", "ol", "li", "strong", "b", "em", "i", "h1", "h2", "h3", "h4"];

    /// <summary>Tags that count as a line break between two text nodes when matching quotes.</summary>
    private static readonly HashSet<string> RunBreaks = new(StringComparer.OrdinalIgnoreCase)
        { "p", "br", "ul", "ol", "li", "h1", "h2", "h3", "h4" };

    /// <summary>Elements whose content is code or hidden, not posting text: dropped whole, content included.</summary>
    private static readonly HashSet<string> CodeContainers = new(StringComparer.OrdinalIgnoreCase)
        { "script", "style", "noscript", "template", "iframe", "object", "embed", "textarea", "title", "svg", "math", "select", "head" };

    /// <summary>Block elements that are not kept: their content is kept, with a line break on each side.</summary>
    private static readonly HashSet<string> DroppedBlocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "section", "article", "header", "footer", "main", "aside", "nav", "blockquote", "pre", "address", "figure",
        "figcaption", "table", "thead", "tbody", "tfoot", "caption", "colgroup", "tr", "td", "th", "dl", "dt", "dd", "h5", "h6",
        "form", "fieldset", "details", "summary", "hr"
    };

    /// <summary>Kept elements that are blocks: a line break next to one of them is not needed.</summary>
    private static readonly HashSet<string> BlockEdges = new(StringComparer.OrdinalIgnoreCase)
        { "p", "ul", "ol", "li", "h1", "h2", "h3", "h4" };

    /// <summary>
    /// Top-level nodes sanitized per call: the sanitizer slows down sharply with very many siblings, so a long flat
    /// posting is cut into pieces of whole top-level nodes.
    /// </summary>
    private const int ChunkSize = 256;

    public static string Sanitize(string html)
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in AllowedTags) sanitizer.AllowedTags.Add(tag);
        sanitizer.AllowedAttributes.Clear();
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedCssProperties.Clear();
        sanitizer.AllowedClasses.Clear();
        sanitizer.AllowDataAttributes = false;
        sanitizer.KeepChildNodes = true;

        var parser = new HtmlParser();
        var source = parser.ParseDocument(html);
        var target = parser.ParseDocument("<!doctype html><html><body></body></html>");
        if (source.Body is null) return "";
        new Rebuilder(target).Copy(source.Body, target.Body!);

        // Serialize and sanitize in pieces; the serialization shares one writer and formatter.
        var result = new System.Text.StringBuilder();
        var piece = new System.Text.StringBuilder();
        var count = 0;
        foreach (var node in target.Body!.ChildNodes)
        {
            Write(node, piece);
            if (++count % ChunkSize == 0) Flush();
        }
        Flush();
        return result.ToString();

        void Flush()
        {
            if (piece.Length > 0) result.Append(sanitizer.Sanitize(piece.ToString()));
            piece.Clear();
        }
    }

    /// <summary>
    /// Writes a rebuilt node: the copy has only text and attribute-less elements, so this is the escaped text and the tags.
    /// (The tree's own serializer is slow on very many siblings.)
    /// </summary>
    private static void Write(INode node, System.Text.StringBuilder to)
    {
        if (node is IText text)
        {
            to.Append(text.Data.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal).Replace(" ", "&nbsp;", StringComparison.Ordinal));
        }
        else if (node is IElement e)
        {
            to.Append('<').Append(e.LocalName).Append('>');
            if (e is IHtmlBreakRowElement) return;
            foreach (var child in e.ChildNodes) Write(child, to);
            to.Append("</").Append(e.LocalName).Append('>');
        }
    }

    /// <summary>
    /// Copies the posting into a new document in one pass: code containers are dropped with their content, kept elements are
    /// copied without attributes, every other element is replaced by its content, and a dropped block gets a line break on each
    /// side so words never run together. A break is kept only between two pieces of text (whitespace-only text between does
    /// not count): never at the start or end of the text or of a block (<c>p</c>, <c>li</c>, <c>h1</c> to <c>h4</c>,
    /// <c>ul</c>, <c>ol</c>), and one at most per run. Inline elements are transparent, so a break at their edge stays.
    /// </summary>
    private sealed class Rebuilder(IDocument target)
    {
        private enum Flow { Text, Edge }

        private Flow _previous = Flow.Edge;
        private bool _pending;
        private INode? _pendingParent;

        public void Copy(INode source, INode into)
        {
            foreach (var child in source.ChildNodes)
            {
                if (child is IText text)
                {
                    var meaningful = !string.IsNullOrWhiteSpace(text.Data);
                    if (meaningful) FlushBreak();
                    into.AppendChild(target.CreateTextNode(text.Data));
                    if (meaningful) _previous = Flow.Text;
                }
                else if (child is IElement e)
                {
                    var name = e.LocalName;
                    if (CodeContainers.Contains(name)) continue;
                    if (e is IHtmlBreakRowElement)
                    {
                        Break(into);
                    }
                    else if (DroppedBlocks.Contains(name))
                    {
                        Break(into);
                        Copy(e, into);
                        Break(into);
                    }
                    else if (Array.IndexOf(AllowedTags, name) >= 0)
                    {
                        var block = BlockEdges.Contains(name);
                        var copy = target.CreateElement(name);
                        // An inline element opened where a break is pending is filled before it is attached: if its text
                        // keeps the break, the break is appended first and so sits before the element, not after it.
                        var later = !block && _pending && ReferenceEquals(into, _pendingParent);
                        if (!later) into.AppendChild(copy);
                        if (block) Edge();
                        Copy(e, copy);
                        if (block) Edge();
                        if (later) into.AppendChild(copy);
                    }
                    else
                    {
                        Copy(e, into);
                    }
                }
            }
        }

        private void Edge()
        {
            _pending = false;
            _previous = Flow.Edge;
        }

        private void Break(INode into)
        {
            if (_pending || _previous != Flow.Text) return;
            _pending = true;
            _pendingParent = into;
        }

        /// <summary>
        /// Text follows a pending break: the break is kept, where its run began (after whitespace-only text there, before any
        /// inline element opened since, which is still detached).
        /// </summary>
        private void FlushBreak()
        {
            if (!_pending) return;
            _pending = false;
            if (_previous == Flow.Text) _pendingParent!.AppendChild(target.CreateElement("br"));
        }
    }

    /// <summary>
    /// Wraps every occurrence of every quote in <c>mark</c>, found as <see cref="QuoteCheck.Find"/> finds it over the
    /// concatenated text of adjacent text nodes (a quote may cross an inline tag such as <c>strong</c>); each matched span is
    /// wrapped once per text node it touches. Overlapping and touching spans merge. A quote that is not found changes nothing.
    /// </summary>
    public static string Highlight(string sanitizedHtml, IReadOnlyList<string> quotes)
    {
        var useful = quotes.Where(q => !string.IsNullOrWhiteSpace(q)).ToList();
        return Mark(sanitizedHtml, text => useful.SelectMany(q => QuoteCheck.Find(q, text)));
    }

    /// <summary>
    /// Wraps every occurrence of every term in <c>mark</c>: the term on its own (no letter or digit before it and none, nor
    /// <c>#</c> or <c>+</c>, after it; not the dotted end of another name), with any run of whitespace for a space. A term made
    /// only of letters and at most three long matches its case exactly ("Go", not "go"), as stack terms do; any other ignores
    /// case. Blank terms are skipped.
    /// </summary>
    public static string HighlightTerms(string sanitizedHtml, IReadOnlyList<string> terms)
    {
        var patterns = terms.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal)
            .Select(t => new Regex(
                @"(?<![\p{L}\p{N}]|[\p{L}\p{N}]\.)" + Regex.Escape(t).Replace(@"\ ", @"\s+") + @"(?![\p{L}\p{N}#+])",
                RegexOptions.CultureInvariant | (t.Length <= 3 && t.All(char.IsLetter) ? RegexOptions.None : RegexOptions.IgnoreCase),
                TimeSpan.FromMilliseconds(100)))
            .ToList();
        return Mark(sanitizedHtml, text => patterns.SelectMany(p => Matches(p, text)));
    }

    private static IEnumerable<(int Start, int Length)> Matches(Regex pattern, string text)
    {
        try
        {
            return [.. pattern.Matches(text).Select(m => (m.Index, m.Length))];
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    /// <summary>
    /// Wraps the spans <paramref name="find"/> gives over the concatenated text of the text nodes (with a newline where a block
    /// tag or break sits between them) in <c>mark</c>; each span is wrapped once per text node it touches, and overlapping and
    /// touching spans merge.
    /// </summary>
    private static string Mark(string sanitizedHtml, Func<string, IEnumerable<(int Start, int Length)>> find)
    {
        var parser = new HtmlParser();
        var doc = parser.ParseDocument("<!doctype html><html><body></body></html>");
        var body = doc.Body!;
        var nodes = parser.ParseFragment(sanitizedHtml, body).ToList();
        foreach (var n in nodes) body.AppendChild(n);

        var run = TextRun(body);
        var text = string.Concat(run.Select(t => t.Text));
        var spans = find(text)
            .Where(s => s.Length > 0)
            .Select(s => (s.Start, End: s.Start + s.Length))
            .OrderBy(s => s.Start)
            .ToList();
        if (spans.Count == 0) return body.InnerHtml;
        var merged = new List<(int Start, int End)>();
        foreach (var s in spans)
        {
            if (merged.Count > 0 && s.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, s.End));
            else
                merged.Add(s);
        }
        var offset = 0;
        foreach (var (node, segment) in run)
        {
            if (node is not null) Wrap(doc, node, merged, offset);
            offset += segment.Length;
        }
        return body.InnerHtml;
    }

    public static string FromPlainText(string text)
    {
        var parser = new HtmlParser();
        var doc = parser.ParseDocument("<!doctype html><html><body></body></html>");
        var body = doc.Body!;
        text = ExpandInlineLists(text);
        if (TidyFlat(text) is { } tidied)
        {
            AppendTidied(doc, body, tidied);
            return body.InnerHtml;
        }

        // Flat paragraphs separated only by blank lines (a long run with a short closing paragraph, say): each long one
        // is tidied on its own, the rest shown as paragraphs.
        var blocks = System.Text.RegularExpressions.Regex.Split(
            text.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n'), @"\n[ \t]*\n+",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (blocks.All(b => !b.Trim().Contains('\n', StringComparison.Ordinal)) && blocks.Any(b => TidyFlat(b) is not null))
        {
            foreach (var block in blocks.Select(b => b.Trim()).Where(b => b.Length > 0))
            {
                if (TidyFlat(block) is { } part)
                {
                    AppendTidied(doc, body, part);
                }
                else
                {
                    var para = doc.CreateElement("p");
                    para.AppendChild(doc.CreateTextNode(block));
                    body.AppendChild(para);
                }
            }

            return body.InnerHtml;
        }

        var paragraphs = System.Text.RegularExpressions.Regex.Split(
            text.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n'), @"\n[ \t]*\n+",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        foreach (var paragraph in paragraphs)
        {
            if (string.IsNullOrWhiteSpace(paragraph)) continue;
            var lines = paragraph.Split('\n');
            if (lines.Any(l => BulletMark.IsMatch(l) || MarkdownHeading.IsMatch(l.Trim()))
                || lines.Count(l => l.Trim().Length > 0) >= StructuredMinLines)
            {
                AppendStructured(doc, body, lines);
                continue;
            }

            var p = doc.CreateElement("p");
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) p.AppendChild(doc.CreateElement("br"));
                AppendInline(doc, p, lines[i].TrimEnd());
            }
            body.AppendChild(p);
        }
        return body.InnerHtml;
    }

    /// <summary>At least this many inline separators make a line a list ("A · B · C · D", "Lead -X -Y -Z").</summary>
    private const int InlineListMin = 3;

    // Also an invisible zero-width space, word joiner or BOM between spaces: what is left of a list whose bullets a source
    // stripped ("... we do: ​ Custom web development ​ Cloud-native backend ...").
    private static readonly System.Text.RegularExpressions.Regex InlineDot = new(
        @"\s+[·•​⁠﻿]\s+", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>A dash that starts an item inside a line: after a space, glued to a capital or a digit ("... -At least ...").</summary>
    private static readonly System.Text.RegularExpressions.Regex InlineDash = new(
        @"(?<=\S)\s+-(?=[A-Z0-9])", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Lists written inside one line become lines: "Key responsibilities · A · B · C" gives a heading and bullet lines, and
    /// "Mandatory Qualifications -A -B -C" the same with dashes; a short label just before the first item becomes the
    /// heading. A line with fewer than <see cref="InlineListMin"/> separators is left as written.
    /// </summary>
    private static string ExpandInlineLists(string text)
    {
        var lines = new List<string>();
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var pieces = InlineDot.Split(line);
            if (pieces.Length > InlineListMin)
            {
                lines.AddRange(Lead(pieces[0]));
                lines.AddRange(pieces.Skip(1).Select(p => "• " + p.Trim()));
            }
            else
            {
                lines.Add(line);
            }
        }

        var result = new List<string>();
        foreach (var line in lines)
        {
            var pieces = InlineDash.Split(line);
            if (pieces.Length > InlineListMin)
            {
                result.AddRange(Lead(pieces[0]));
                result.AddRange(pieces.Skip(1).Select(p => "- " + p.Trim()));
            }
            else
            {
                result.Add(line);
            }
        }

        return string.Join('\n', result);
    }

    /// <summary>
    /// The text before an inline list: a short label alone becomes a Markdown heading line; a sentence that ends in such a
    /// label ("Integrate SSO. Mandatory Qualifications") is kept with the label split off as the heading.
    /// </summary>
    private static IEnumerable<string> Lead(string head)
    {
        head = head.TrimEnd();
        if (head.Length == 0) yield break;
        var bullet = BulletMark.Match(head);
        var prefix = bullet.Success ? head[..bullet.Length] : "";
        var content = head[prefix.Length..];
        var cut = content.LastIndexOf(". ", StringComparison.Ordinal);
        var label = cut >= 0 ? content[(cut + 2)..] : content;
        if (IsLabel(label))
        {
            if (cut >= 0) yield return prefix + content[..(cut + 1)];
            yield return "### " + label;
        }
        else
        {
            yield return head;
        }
    }

    /// <summary>A short heading-like phrase: one to six words, no closing punctuation, the first word capitalized.</summary>
    private static bool IsLabel(string s)
    {
        s = s.Trim();
        if (s.Length == 0 || s.Length > HeadingMaxLength || ".!?;,".Contains(s[^1], StringComparison.Ordinal)) return false;
        var words = s.TrimEnd(':').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length is >= 1 and <= 6 && char.IsUpper(words[0][0]);
    }

    /// <summary>A line that starts with a bullet mark ("•", "-", "*", "·", "▪", "–") and then a space.</summary>
    private static readonly System.Text.RegularExpressions.Regex BulletMark = new(
        @"^\s*[•\-*·▪◦–]\s+", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>A block (no blank line inside) of at least this many lines is read line by line even without bullet marks.</summary>
    private const int StructuredMinLines = 4;

    /// <summary>A line after a lead-in ending in ':' is a list item when it is at most this long; a longer one is prose.</summary>
    private const int ListItemMaxLength = 200;

    /// <summary>Short words that stay lower case in a title ("Cyber Data and Intelligence").</summary>
    private static readonly HashSet<string> TitleSmallWords = new(StringComparer.Ordinal)
        { "with", "from", "into", "that", "your", "about", "over", "upon" };

    /// <summary>
    /// A block read line by line: bullet lines become a list (the mark dropped); a heading is a short line that does not
    /// end a sentence and is either a lead-in or question ("You'll have opportunities to:") or in title case
    /// ("Core Responsibilities"), and is not followed by a lower-case continuation (so a hard-wrapped line never is one);
    /// after a line ending in ':' the following short lines are list items; any other line is its own paragraph.
    /// </summary>
    private static void AppendStructured(IDocument doc, IElement body, string[] rawLines)
    {
        var lines = rawLines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        // A source that marks its lists with bullets marks all of them: lines after a lead-in stay prose.
        var marked = lines.Any(l => BulletMark.IsMatch(l));
        IElement? list = null;
        var listMode = false;

        void AddItem(string text)
        {
            if (list is null)
            {
                list = doc.CreateElement("ul");
                body.AppendChild(list);
            }

            var li = doc.CreateElement("li");
            AppendInline(doc, li, text);
            list.AppendChild(li);
        }

        void AddBlock(string tag, string text)
        {
            list = null;
            var block = doc.CreateElement(tag);
            AppendInline(doc, block, text);
            body.AppendChild(block);
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var mark = BulletMark.Match(line);
            if (mark.Success)
            {
                var item = line[mark.Length..];
                var again = BulletMark.Match(item);
                AddItem(again.Success ? item[again.Length..] : item);
                continue;
            }

            var md = MarkdownHeading.Match(line);
            var title = md.Success ? (md.Groups["t"].Value + md.Groups["c"].Value).Trim() : "";
            if (md.Success && title.Length == 0) continue;
            // A long all-bold line is an emphasized sentence, not a heading: it falls through to a paragraph.
            if (md.Success && title.Length <= HeadingMaxLength)
            {
                AddBlock("h4", title);
                listMode = !marked && title.EndsWith(':');
                continue;
            }

            var next = i + 1 < lines.Count ? lines[i + 1] : null;
            if (IsHeading(line, next))
            {
                AddBlock("h4", line);
                listMode = !marked && line.EndsWith(':');
            }
            else if (listMode && line.Length <= ListItemMaxLength)
            {
                AddItem(line);
            }
            else
            {
                AddBlock("p", line);
                listMode = !marked && line.EndsWith(':');
            }
        }
    }

    /// <summary>A Markdown heading line ("### Accountabilities:") or a line that is all bold ("**Requirements:**").</summary>
    private static readonly System.Text.RegularExpressions.Regex MarkdownHeading = new(
        @"^(?:#{1,6}(?:\s+(?<t>.*))?|\*\*(?<t>[^*]+?)\*\*\s*(?<c>:?)\s*)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>Inline Markdown in a line: bold ("**C#**") and links ("[our site](https://...)", shown as their text).</summary>
    private static readonly System.Text.RegularExpressions.Regex InlineMarkdown = new(
        @"\*\*(?<b>[^*]+?)\*\*|\[(?<l>[^\]]+)\]\([^)\s]+\)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>Appends a line as text, with Markdown bold as <c>strong</c> and Markdown links as their text only.</summary>
    private static void AppendInline(IDocument doc, IElement into, string text)
    {
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in InlineMarkdown.Matches(text))
        {
            if (m.Index > at) into.AppendChild(doc.CreateTextNode(text[at..m.Index]));
            if (m.Groups["b"].Success)
            {
                var strong = doc.CreateElement("strong");
                strong.AppendChild(doc.CreateTextNode(m.Groups["b"].Value));
                into.AppendChild(strong);
            }
            else
            {
                into.AppendChild(doc.CreateTextNode(m.Groups["l"].Value));
            }

            at = m.Index + m.Length;
        }

        if (at < text.Length) into.AppendChild(doc.CreateTextNode(text[at..]));
    }

    private static bool IsHeading(string line, string? next)
    {
        if (line.Length > HeadingMaxLength || ".;,!".Contains(line[^1], StringComparison.Ordinal)) return false;
        if (char.IsLower(line[0]) || (next is not null && char.IsLower(next[0]))) return false;
        return line.EndsWith(':') || line.EndsWith('?') || IsTitleCase(line);
    }

    /// <summary>Most words of four letters or more start with a capital ("What We're Looking For").</summary>
    private static bool IsTitleCase(string line)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.TrimStart('(', '"', '“', '\''))
            .Where(w => w.Length >= 4 && char.IsLetter(w[0]) && !TitleSmallWords.Contains(w))
            .ToList();
        return words.Count > 0 && words.Count(w => char.IsUpper(w[0])) * 4 >= words.Count * 3;
    }

    /// <summary>Flat text shorter than this is shown as written: a sentence or two reads fine as one paragraph.</summary>
    private const int TidyMinLength = 200;

    /// <summary>A heading is a short question or label ("Who Are We?", "Key Responsibilities:"): at most this many characters.</summary>
    private const int HeadingMaxLength = 60;

    /// <summary>Words that end in a period without ending a sentence.</summary>
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
        { "e.g.", "i.e.", "etc.", "vs.", "inc.", "jr.", "sr.", "no.", "st.", "dr.", "mr.", "ms.", "mrs.", "approx.", "incl." };

    private static readonly System.Text.RegularExpressions.Regex SentenceGap = new(
        @"(?<=[.!?])\s+(?=[""“(\[]?[A-Z0-9])",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private const string LabelWords = "Responsibilities|Qualifications|Requirements|Skills|Benefits|Summary|Overview|Duties";

    /// <summary>
    /// A section label ("Key Responsibilities:", "Required Qualifications:") gets a line of its own: a break before its
    /// capitalized words and after its colon.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex LabelGap = new(
        $@"(?<!\b[A-Z][\w'’&/-]*)\s+(?=(?:[A-Z][\w'’&/-]*\s+){{0,3}}(?:{LabelWords})\s*:)|(?<=\b(?:{LabelWords})\s*:)\s+",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// A list whose items have no periods: a new line where an item typically begins, a capitalized action or
    /// qualification word right after a lowercase word ("solutions Lead the design").
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex BulletStart = new(
        @"(?<=[a-z0-9)%])\s+(?=(?:Lead|Leads|Define|Drive|Evaluate|Support|Provide|Promote|Champion|Help|Partner|Collaborate|" +
        @"Balance|Communicate|Contribute|Design|Develop|Build|Implement|Apply|Serve|Share|Own|Manage|Mentor|Write|Create|" +
        @"Maintain|Ensure|Participate|Architect|Deliver|Experience|Strong|Familiarity|Understanding|Knowledge|Proven|Ability|" +
        @"Comfortable|Adaptable|Passionate|Committed|Significant|Demonstrated|Excellent|Proficiency|Expertise|Solid|Deep|" +
        @"Exposure|Bachelor’s|Bachelor's|Master’s|Master's)\b)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// A common section heading run into the text after it with no punctuation ("What You'll Do Modernize the platform.",
    /// "Preferred Skills 10+ years of ..."): the heading at the start of a sentence, before a capital or a digit.
    /// </summary>
    private const int MaxGluedHeadings = 3;

    private static readonly System.Text.RegularExpressions.Regex GluedHeading = new(
        @"\G(?<h>(?:What (?:You[’']ll|You Will) (?:Do|Bring|Need)|What We (?:Offer|Provide)|What We[’']re Looking For"
        + @"|What[’']ll Set You Up for Success|What You[’']ll Need|What You Bring|Why (?:Join|Work With|Work For) Us"
        + @"|About (?:the|this) (?:Role|Job|Position|Team)|About You|About Us|A Day in the Life"
        + @"|(?:Key |Core |Main |Primary |Essential |Job )?(?:Responsibilities|Duties)"
        + @"|(?:Required|Preferred|Minimum|Basic|Desired|Key|Technical) (?:Skills(?: & Behaviors| and Behaviors)?|Qualifications|Experience)"
        + @"|Qualifications|Requirements|Nice to Have|Bonus Points|Benefits(?: and Perks| & Perks)?|Perks(?: and Benefits| & Benefits)?"
        + @"|Compensation(?: and Benefits| & Benefits)?|We [Oo]ffer:?|Our [Vv]alues|Who You Are|The Role|The Team|The Opportunity))"
        + @"\s+(?-i:(?=[A-Z0-9“""]))",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(250));

    /// <summary>A section question ("What Can We Give You?") that follows text with no period before it, such as a list.</summary>
    private static readonly System.Text.RegularExpressions.Regex QuestionStart = new(
        @"\s+(?=(?:What|Who|Why|How|Where|When)\b[^.?!:]{0,50}\?)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// Some sources deliver a posting as one long run with every line break gone. Such text (no line break at all, at least
    /// <see cref="TidyMinLength"/> characters) is split into sentences, and a short question starts a new section as its
    /// heading, so requirement lists read as lists again. Null for any other text, which is shown as written. Display
    /// only: the stored text, its hash and the screening never see this.
    /// </summary>
    private static List<(bool Heading, string Text)>? TidyFlat(string text)
    {
        var flat = text.Trim();
        if (flat.Length < TidyMinLength || flat.Contains('\n', StringComparison.Ordinal) || flat.Contains('\r', StringComparison.Ordinal))
        {
            return null;
        }

        var sentences = new List<string>();
        var pieces = SentenceGap.Split(flat)
            .SelectMany(p => QuestionStart.Split(p))
            .SelectMany(p => LabelGap.Split(p))
            .SelectMany(p => BulletStart.Split(p))
            .Where(p => p.Length > 0);
        foreach (var piece in pieces)
        {
            if (sentences.Count > 0 && JoinsNext(sentences[^1])) sentences[^1] += " " + piece;
            else sentences.Add(piece);
        }

        if (sentences.Count < 3) return null;
        var lines = new List<(bool Heading, string Text)>();
        foreach (var sentence in sentences)
        {
            // Headings run into the sentence ("What'll Set You Up for Success Required Skills You've led ...").
            // Matched in place from an offset (no copy per heading), at most MaxGluedHeadings per sentence.
            var at = 0;
            for (var n = 0; n < MaxGluedHeadings; n++)
            {
                var m = GluedHeading.Match(sentence, at);
                if (!m.Success || m.Index + m.Length >= sentence.Length) break;
                lines.Add((true, m.Groups["h"].Value));
                at = m.Index + m.Length;
            }

            var rest = sentence[at..];
            lines.Add(((rest.EndsWith('?') || rest.EndsWith(':')) && rest.Length <= HeadingMaxLength, rest));
        }

        return lines;
    }

    /// <summary>The sentence ends in an abbreviation or an initial ("U.S."), so the period did not end it.</summary>
    private static bool JoinsNext(string sentence)
    {
        var last = sentence[(sentence.LastIndexOf(' ') + 1)..];
        if (Abbreviations.Contains(last)) return true;
        return last.Length >= 2 && last[^1] == '.' && char.IsUpper(last[^2]) && (last.Length == 2 || !char.IsLetter(last[^3]));
    }

    private static void AppendTidied(IDocument doc, IElement body, List<(bool Heading, string Text)> lines)
    {
        IElement? paragraph = null;
        foreach (var (heading, line) in lines)
        {
            if (heading)
            {
                var h = doc.CreateElement("h4");
                h.AppendChild(doc.CreateTextNode(line));
                body.AppendChild(h);
                paragraph = null;
                continue;
            }

            if (paragraph is null)
            {
                paragraph = doc.CreateElement("p");
                body.AppendChild(paragraph);
            }
            else
            {
                paragraph.AppendChild(doc.CreateElement("br"));
            }

            paragraph.AppendChild(doc.CreateTextNode(line));
        }
    }

    /// <summary>
    /// Text nodes in document order with their text; where a block tag or line break sits between two of them a separator
    /// segment (no node, one newline) stands in, as the screening's evidence text has a line break there, so a quote
    /// that runs from one block into the next matches here as it did there.
    /// </summary>
    private static List<(IText? Node, string Text)> TextRun(INode root)
    {
        var run = new List<(IText?, string)>();
        void Separate()
        {
            if (run.Count > 0 && run[^1].Item1 is not null) run.Add((null, "\n"));
        }
        void Walk(INode node)
        {
            foreach (var child in node.ChildNodes.ToList())
            {
                if (child is IText t) run.Add((t, t.Data));
                else if (child is IElement e)
                {
                    var breaks = RunBreaks.Contains(e.LocalName);
                    if (breaks) Separate();
                    Walk(e);
                    if (breaks) Separate();
                }
            }
        }
        Walk(root);
        return run;
    }

    /// <summary>Replaces the text node with its unmarked pieces and one <c>mark</c> per marked piece.</summary>
    private static void Wrap(IDocument doc, IText node, List<(int Start, int End)> spans, int offset)
    {
        var data = node.Data;
        var pieces = new List<INode>();
        var pos = 0;
        foreach (var (start, end) in spans)
        {
            var s = Math.Max(start - offset, 0);
            var e = Math.Min(end - offset, data.Length);
            if (e <= s) continue;
            if (s > pos) pieces.Add(doc.CreateTextNode(data[pos..s]));
            var mark = doc.CreateElement("mark");
            mark.AppendChild(doc.CreateTextNode(data[s..e]));
            pieces.Add(mark);
            pos = e;
        }
        if (pieces.Count == 0) return;
        if (pos < data.Length) pieces.Add(doc.CreateTextNode(data[pos..]));
        node.Replace(pieces.ToArray());
    }
}
