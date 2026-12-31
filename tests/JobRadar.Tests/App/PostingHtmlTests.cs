using JobRadar.App.Postings;

namespace JobRadar.Tests.App;

public class PostingHtmlTests
{
    [Fact]
    public void Script_and_handlers_removed()
    {
        var html = "<p onclick=\"x()\" style=\"color:red\">Hello <script>alert(1)</script>world</p>"
            + "<img src=\"x\" onerror=\"alert(1)\"><style>p{color:red}</style>"
            + "<p><a href=\"javascript:alert(1)\">link text</a></p>";
        var clean = PostingHtml.Sanitize(html);
        Assert.DoesNotContain("script", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alert", clean);
        Assert.DoesNotContain("onerror", clean);
        Assert.DoesNotContain("onclick", clean);
        Assert.DoesNotContain("<img", clean);
        Assert.DoesNotContain("<style", clean);
        Assert.DoesNotContain("style=", clean);
        Assert.DoesNotContain("<a", clean);
        Assert.DoesNotContain("href", clean);
        Assert.DoesNotContain("javascript", clean);
        Assert.Contains("link text", clean);
        Assert.Contains("Hello", clean);
        Assert.Contains("<p>", clean);
    }

    [Fact]
    public void Allowed_tags_stay_without_attributes()
    {
        var clean = PostingHtml.Sanitize("<h2 class=\"t\">Role</h2><ul><li><strong>One</strong></li><li><em>Two</em></li></ul>");
        Assert.Equal("<h2>Role</h2><ul><li><strong>One</strong></li><li><em>Two</em></li></ul>", clean);
    }

    [Fact]
    public void Entities_stay_text()
    {
        var clean = PostingHtml.Sanitize("<p>Use &lt;script&gt;alert(1)&lt;/script&gt; carefully</p>");
        var marked = PostingHtml.Highlight(clean, ["use script alert 1 script carefully"]);
        Assert.DoesNotContain("<script", marked);
        Assert.Contains("&lt;script&gt;", marked);
        Assert.Contains("<mark>", marked);
    }

    [Fact]
    public void Quote_spanning_tags_is_marked_without_new_markup()
    {
        var clean = "<p>You will lead <strong>distributed systems</strong> work daily</p>";
        var marked = PostingHtml.Highlight(clean, ["lead distributed systems work"]);
        Assert.Equal("<p>You will <mark>lead </mark><strong><mark>distributed systems</mark></strong><mark> work</mark> daily</p>", marked);
        Assert.Equal(3, marked.Split("<mark>").Length - 1);
        Assert.Equal(clean, marked.Replace("<mark>", "").Replace("</mark>", ""));
    }

    [Fact]
    public void Quote_with_angle_bracket_or_ampersand_is_marked_as_text()
    {
        var clean = PostingHtml.Sanitize("<p>Needs R&amp;D experience and a &lt;b&gt;bold&lt;/b&gt; attitude here</p>");
        var marked = PostingHtml.Highlight(clean, ["R&D experience and a", "<b>bold</b> attitude here"]);
        Assert.Contains("<mark>R&amp;D experience and a</mark>", marked);
        Assert.Contains("&lt;<mark>b&gt;bold&lt;/b&gt; attitude here</mark>", marked);
        Assert.DoesNotContain("<b>", marked);
    }

    [Fact]
    public void Quote_that_is_markup_text_cannot_inject()
    {
        var clean = PostingHtml.Sanitize("<p>plain words only here</p>");
        var marked = PostingHtml.Highlight(clean, ["<script>alert(1)</script>", "plain words only"]);
        Assert.DoesNotContain("<script", marked);
        Assert.Equal("<p><mark>plain words only</mark> here</p>", marked);
    }

    [Fact]
    public void Unmatched_quote_changes_nothing()
    {
        var clean = "<p>Some words here</p><ul><li>and more</li></ul>";
        Assert.Equal(clean, PostingHtml.Highlight(clean, ["not in the posting at all", "", "  "]));
        Assert.Equal(clean, PostingHtml.Highlight(clean, []));
    }

    [Fact]
    public void Plain_text_is_escaped()
    {
        var html = PostingHtml.FromPlainText("First <b>para</b> & more\nsecond line\n\nNext \"para\"");
        Assert.Equal("<p>First &lt;b&gt;para&lt;/b&gt; &amp; more<br>second line</p><p>Next \"para\"</p>", html);
    }

    [Theory]
    [InlineData("<div>Responsibilities</div><div>Build things</div>", "Responsibilities", "Build things")]
    [InlineData("<table><tr><td>Salary</td><td>amount</td></tr></table>", "Salary", "amount")]
    [InlineData("<section><h5>Benefits</h5><dl><dt>PTO</dt><dd>Unlimited</dd></dl></section>", "Benefits", "PTO")]
    [InlineData("<blockquote>One</blockquote><pre>Two</pre>", "One", "Two")]
    public void Div_blocks_keep_word_separation(string html, string first, string second)
    {
        var clean = PostingHtml.Sanitize(html);
        Assert.DoesNotContain(first + second, clean);
        Assert.Contains(first, clean);
        Assert.Contains(second, clean);
        var marked = PostingHtml.Highlight(clean, [first + " " + second]);
        Assert.Equal(2, marked.Split("<mark>").Length - 1);
    }

    [Fact]
    public void Div_blocks_do_not_merge_words_across_a_highlight()
    {
        var clean = PostingHtml.Sanitize("<div>We value ownership</div><div>Build distributed systems</div>");
        Assert.Contains("ownership", clean);
        Assert.DoesNotContain("ownershipBuild", clean);
        Assert.DoesNotContain("<div", clean);
    }

    [Theory]
    [InlineData("Responsibilities<div>Build things</div>", "Responsibilities", "Build things")]
    [InlineData("<div><strong>Benefits</strong><div>PTO</div></div>", "Benefits", "PTO")]
    [InlineData("<div>Pay<table><tr><td>100k</td></tr></table></div>", "Pay", "100k")]
    [InlineData("<table><tr><td>a<table><tr><td>inner</td></tr></table>b</td></tr></table>", "a", "inner")]
    [InlineData("<table>foster<tr><td>x</td></tr></table>", "foster", "x")]
    [InlineData("<span>About</span><section>Us</section>", "About", "Us")]
    public void Text_before_or_inside_dropped_blocks_stays_separate(string html, string first, string second)
    {
        var clean = PostingHtml.Sanitize(html);
        Assert.DoesNotContain(first + second, clean);
        Assert.Contains(first, clean);
        Assert.Contains(second, clean);
    }

    [Fact]
    public void Nested_blocks_collapse_to_single_breaks_without_edge_breaks()
    {
        Assert.Equal("Pay<br>100k", PostingHtml.Sanitize("<div>Pay<table><tr><td>100k</td></tr></table></div>"));
        Assert.Equal("a <br>b", PostingHtml.Sanitize("<div><div><div>a</div></div></div><div> </div><div>b</div>"));
        Assert.Equal("<strong>Benefits</strong><br>PTO", PostingHtml.Sanitize("<div><strong>Benefits</strong><div>PTO</div></div>"));
    }

    [Theory]
    [InlineData("<strong>Benefits:<br></strong>Health", "Benefits:", "Health")]
    [InlineData("<p>Intro<b><br>Next</b></p>", "Intro", "Next")]
    [InlineData("<strong><div>Benefits</div></strong>PTO", "Benefits", "PTO")]
    [InlineData("<em><div>a</div></em><em><div>b</div></em>", "a", "b")]
    public void Breaks_at_the_edge_of_inline_elements_keep_words_apart(string html, string first, string second)
    {
        var clean = PostingHtml.Sanitize(html);
        Assert.Matches("<br>", clean);
        Assert.DoesNotContain(first + second, System.Text.RegularExpressions.Regex.Replace(clean.Replace("<br>", " "), "<[^>]+>", ""));
    }

    [Theory]
    [InlineData("Salary:<br><b>100k</b>", "Salary:<br><b>100k</b>")]
    [InlineData("<div>Title</div><strong>Bold next</strong>", "Title<br><strong>Bold next</strong>")]
    [InlineData("<div>a</div><span><b>b</b></span>", "a<br><b>b</b>")]
    [InlineData("x<br><em> <i>y</i></em>", "x<br><em> <i>y</i></em>")]
    [InlineData("<div>one</div> <a href=x><b>two</b></a>", "one <br><b>two</b>")]
    [InlineData("<p>p1</p><div>d</div><b>z</b>", "<p>p1</p>d<br><b>z</b>")]
    public void Pending_break_goes_before_the_next_inline_element(string html, string expected)
    {
        Assert.Equal(expected, PostingHtml.Sanitize(html));
    }

    [Theory]
    [InlineData("Salary:<br><b>100k</b>", "Salary 100k")]
    [InlineData("<div>Title</div><strong>Bold next</strong>", "Title Bold next")]
    public void Quote_across_a_break_before_an_inline_element_is_marked(string html, string quote)
    {
        var clean = PostingHtml.Sanitize(html);
        var marked = PostingHtml.Highlight(clean, [quote]);
        Assert.Equal(2, marked.Split("<mark>").Length - 1);
        Assert.Equal(clean, marked.Replace("<mark>", "").Replace("</mark>", ""));
    }

    public static TheoryData<string> ExpectedOutputs() => new(
        "<h2>Role</h2><ul><li><strong>One</strong></li><li><em>Two</em></li></ul>",
        "<p>You will lead <strong>distributed systems</strong> work daily</p>",
        "<p>plain words only here</p>",
        "<p>Some words here</p><ul><li>and more</li></ul>",
        "<p>First &lt;b&gt;para&lt;/b&gt; &amp; more<br>second line</p><p>Next \"para\"</p>",
        "Pay<br>100k",
        "a <br>b",
        "<strong>Benefits</strong><br>PTO",
        "Salary:<br><b>100k</b>",
        "Title<br><strong>Bold next</strong>",
        "a<br><b>b</b>",
        "x<br><em> <i>y</i></em>",
        "one <br><b>two</b>",
        "<p>p1</p>d<br><b>z</b>");

    [Theory]
    [MemberData(nameof(ExpectedOutputs))]
    public void Sanitize_is_idempotent_on_expected_outputs(string expected)
    {
        Assert.Equal(expected, PostingHtml.Sanitize(expected));
    }

    [Fact]
    public void Very_many_adjacent_breaks_sanitize_quickly()
    {
        const string unit = "x<br> <br>\n<br><div></div>";
        AssertLinear(unit);
        var clean = PostingHtml.Sanitize(string.Concat(Enumerable.Repeat(unit, 30000)));
        Assert.DoesNotMatch(@"<br>\s*<br>", clean);
        Assert.StartsWith("x", clean);
        Assert.Equal(30000 - 1, clean.Split("<br>").Length - 1);
    }

    [Fact]
    public void Very_many_breaks_before_inline_elements_sanitize_quickly()
    {
        const string unit = "x<br><b> </b><div></div><em><i>y</i></em><div></div>";
        AssertLinear(unit);
        var clean = PostingHtml.Sanitize(string.Concat(Enumerable.Repeat(unit, 30000)));
        Assert.StartsWith("x<b> </b><br><em><i>y</i></em><br>x", clean);
    }

    /// <summary>
    /// Sanitizing ten times the input takes about ten times as long, not a hundred: the large input must finish within
    /// 30 times the small one's time plus a second of slack. A ratio, not a wall-clock bound, so a busy machine does
    /// not fail it, while a quadratic pass (about 100 times) still does.
    /// </summary>
    private static void AssertLinear(string unit)
    {
        var small = string.Concat(Enumerable.Repeat(unit, 3000));
        var large = string.Concat(Enumerable.Repeat(unit, 30000));
        PostingHtml.Sanitize(small); // warm-up (JIT, regex caches)

        static TimeSpan Time(string html)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            PostingHtml.Sanitize(html);
            return watch.Elapsed;
        }

        var smallTime = Time(small);
        var largeTime = Time(large);
        Assert.True(largeTime < smallTime * 30 + TimeSpan.FromSeconds(1), $"3000 units took {smallTime}, 30000 took {largeTime}");
    }

    // A flat posting (no line breaks at all), shaped like the Workday ones the listing data delivers.
    private const string Flat =
        "Who Are We? We build outdoor equipment for parks and fields across the country. We give back to the places we work. " +
        "What Will You Do? Lead the design of commerce features, e.g. checkout and search. Mentor developers on the U.S. team. " +
        "Partner with product owners from design through support.";

    [Fact]
    public void Flat_text_gets_headings_and_a_line_per_sentence()
    {
        var html = PostingHtml.FromPlainText(Flat);

        Assert.Equal(
            "<h4>Who Are We?</h4>" +
            "<p>We build outdoor equipment for parks and fields across the country.<br>We give back to the places we work.</p>" +
            "<h4>What Will You Do?</h4>" +
            "<p>Lead the design of commerce features, e.g. checkout and search.<br>Mentor developers on the U.S. team.<br>" +
            "Partner with product owners from design through support.</p>",
            html);
        Assert.Equal(html, PostingHtml.Sanitize(html));
    }

    [Fact]
    public void Headings_run_into_the_next_sentence_get_their_own_line_even_before_a_closing_paragraph()
    {
        const string text =
            "Platform Engineer is a senior engineer on the team that runs our scheduling product for clinics. " +
            "What You’ll Do Modernize the platform. Move legacy services to the new runtime. " +
            "What’ll Set You Up for Success Required Skills You’ve led a large migration of a live system. " +
            "Preferred Skills 10+ years of professional experience. Multi-tenant SaaS.\n\n" +
            "About us: we make scheduling simple.";
        var html = PostingHtml.FromPlainText(text);

        Assert.Equal(
            "<p>Platform Engineer is a senior engineer on the team that runs our scheduling product for clinics.</p>" +
            "<h4>What You’ll Do</h4><p>Modernize the platform.<br>Move legacy services to the new runtime.</p>" +
            "<h4>What’ll Set You Up for Success</h4><h4>Required Skills</h4><p>You’ve led a large migration of a live system.</p>" +
            "<h4>Preferred Skills</h4><p>10+ years of professional experience.<br>Multi-tenant SaaS.</p>" +
            "<p>About us: we make scheduling simple.</p>",
            html);
        Assert.Equal(html, PostingHtml.Sanitize(html));
    }

    [Fact]
    public void Very_many_run_in_headings_tidy_quickly_and_stop_after_three()
    {
        var text = "We build tools for clinics across the country. " + string.Concat(Enumerable.Repeat("Requirements ", 20_000))
                   + "Experience with services. You will mentor engineers. You will review their work.";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var html = PostingHtml.FromPlainText(text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(html, "<h4>").Count);
    }

    [Fact]
    public void A_heading_word_inside_a_sentence_is_not_split()
    {
        var html = PostingHtml.FromPlainText(
            "We build tools for clinics and care teams across the country. Our team values Responsibilities shared by everyone. " +
            "You will design services and own them in production. You will mentor engineers on the team and review their work.");
        Assert.DoesNotContain("<h4>", html);
    }

    [Fact]
    public void Text_with_its_own_line_breaks_or_short_text_is_left_as_written()
    {
        Assert.Equal("<p>Who Are We? We build things.<br>We give back.</p>", PostingHtml.FromPlainText("Who Are We? We build things.\nWe give back."));
        Assert.Equal("<p>Who Are We? We build things. We give back.</p>", PostingHtml.FromPlainText("Who Are We? We build things. We give back."));
    }

    [Fact]
    public void A_quote_across_a_tidied_sentence_break_is_still_marked()
    {
        var clean = PostingHtml.Sanitize(PostingHtml.FromPlainText(Flat));

        var marked = PostingHtml.Highlight(clean, ["We give back to the places we work. What Will You Do?"]);

        Assert.Contains("<mark>", marked);
        Assert.Equal(clean, marked.Replace("<mark>", "").Replace("</mark>", ""));
    }

    [Fact]
    public void A_section_question_after_a_list_without_periods_still_starts_a_section()
    {
        var html = PostingHtml.FromPlainText(
            "We build outdoor equipment for parks and fields across the country and give back to the places we work. " +
            "Preferred Skills React, TypeScript, Node and PIM platforms What Can We Give You? " +
            "A competitive salary and a top tier medical plan. Paid time to volunteer in the community.");

        Assert.Contains("Node and PIM platforms</p><h4>What Can We Give You?</h4><p>A competitive salary", html);
    }

    [Fact]
    public void Lists_without_periods_get_their_labels_and_bullets_back()
    {
        var html = PostingHtml.FromPlainText(
            "We are seeking a senior engineer to help design and modernize software products across cloud and web. " +
            "Key Responsibilities: Architect and develop end-to-end software solutions Lead the design of cloud-native systems " +
            "Define and guide technical strategy for Azure workloads Required Qualifications: Bachelor’s degree in Computer Science " +
            "Experience working in Agile environments");

        Assert.True(html.Contains("<h4>Key Responsibilities:</h4>"), html);
        Assert.Contains("software solutions<br>Lead the design of cloud-native systems<br>Define and guide technical strategy for Azure workloads</p>", html);
        Assert.Contains("<h4>Required Qualifications:</h4><p>Bachelor’s degree in Computer Science<br>Experience working in Agile environments</p>", html);
    }

    [Fact]
    public void Bullet_lines_become_a_list_and_the_short_lines_between_them_headings()
    {
        var html = PostingHtml.FromPlainText(
            "What You’ll Be Doing:\nPosition Summary\nThe lead engineer leads the design of the platform.\n" +
            "Core Responsibilities\n• Lead the design and delivery.\n• Provide technical leadership.\n" +
            "AI-Enabled Delivery\n- Use approved tools.\n* Validate generated output.");

        Assert.Equal(
            "<h4>What You’ll Be Doing:</h4><h4>Position Summary</h4><p>The lead engineer leads the design of the platform.</p>" +
            "<h4>Core Responsibilities</h4><ul><li>Lead the design and delivery.</li><li>Provide technical leadership.</li></ul>" +
            "<h4>AI-Enabled Delivery</h4><ul><li>Use approved tools.</li><li>Validate generated output.</li></ul>",
            html);
        Assert.Equal(html, PostingHtml.Sanitize(html));
    }

    [Fact]
    public void Plain_text_with_an_email_or_a_bracketed_word_in_angle_brackets_is_still_plain_text()
    {
        const string text = "Core Responsibilities\n• Build <ASP.NET> MVC services.\n• Ship weekly.\nQuestions: write to <recruiting@example.com>.";

        var html = PostingCopies.SafeHtml(text, out var rich);

        Assert.True(rich);
        Assert.Equal(
            "<h4>Core Responsibilities</h4><ul><li>Build &lt;ASP.NET&gt; MVC services.</li><li>Ship weekly.</li></ul>" +
            "<p>Questions: write to &lt;recruiting@example.com&gt;.</p>",
            html);
        Assert.Equal(text, PostingCopies.PlainText(text));
    }

    [Fact]
    public void Real_html_is_still_treated_as_html()
    {
        Assert.Equal("<p>One</p><ul><li>Two</li></ul>", PostingCopies.SafeHtml("<p>One</p><ul><li class=\"x\">Two</li></ul>", out _));
        Assert.Equal("One\n\nTwo", PostingCopies.PlainText("<p>One</p><p>Two</p>"));
    }

    [Fact]
    public void Lines_without_bullet_marks_get_headings_paragraphs_and_lists_after_a_colon()
    {
        var html = PostingHtml.FromPlainText(
            "We are building a new security platform for the whole company.\n" +
            "Mission Control: Build the Experience\n" +
            "Help us reimagine how security teams respond to incidents.\n" +
            "You'll have opportunities to:\n" +
            "Engineer applications that support incident response.\n" +
            "Build integrations between enterprise applications\n" +
            "What We're Looking For\n" +
            "At the heart of this role is strong software engineering, and we hire builders who like to ship reliable systems every " +
            "week, work closely with security analysts, and keep the platform simple enough for the next engineer to change safely.");

        Assert.Equal(
            "<p>We are building a new security platform for the whole company.</p>" +
            "<h4>Mission Control: Build the Experience</h4>" +
            "<p>Help us reimagine how security teams respond to incidents.</p>" +
            "<h4>You'll have opportunities to:</h4>" +
            "<ul><li>Engineer applications that support incident response.</li><li>Build integrations between enterprise applications</li></ul>" +
            "<h4>What We're Looking For</h4>" +
            "<p>At the heart of this role is strong software engineering, and we hire builders who like to ship reliable systems every " +
            "week, work closely with security analysts, and keep the platform simple enough for the next engineer to change safely.</p>",
            html);
    }

    [Fact]
    public void Hard_wrapped_lines_are_not_mistaken_for_headings()
    {
        var html = PostingHtml.FromPlainText(
            "We build tools for teams that care about reliable\nsoftware and good documentation for every\nrelease we ship to customers.\nThanks.");

        Assert.DoesNotContain("<h4>", html);
    }

    [Fact]
    public void Markdown_headings_bold_and_doubled_bullet_marks_show_as_formatting()
    {
        var html = PostingHtml.FromPlainText(
            "### Accountabilities:\nAs a developer you will own features end to end.\n- - Design APIs.\n- - Build screens.\n" +
            "**Requirements:**\nThe ideal candidate is experienced.\n- 5+ years of **C#** experience, see [our site](https://example.com).\n###");

        Assert.Equal(
            "<h4>Accountabilities:</h4><p>As a developer you will own features end to end.</p>" +
            "<ul><li>Design APIs.</li><li>Build screens.</li></ul>" +
            "<h4>Requirements:</h4><p>The ideal candidate is experienced.</p>" +
            "<ul><li>5+ years of <strong>C#</strong> experience, see our site.</li></ul>",
            html);
        Assert.Equal(html, PostingHtml.Sanitize(html));
    }

    [Fact]
    public void A_bold_line_between_blank_lines_is_a_heading_when_short_and_bold_text_when_long()
    {
        var html = PostingHtml.FromPlainText(
            "**Who We Are**\n\nWe build **site furniture**.\n\n" +
            "**This position is listed on behalf of a partner company, who manages all applications and next steps.**");

        Assert.Equal(
            "<h4>Who We Are</h4><p>We build <strong>site furniture</strong>.</p>" +
            "<p><strong>This position is listed on behalf of a partner company, who manages all applications and next steps.</strong></p>",
            html);
    }

    [Fact]
    public void A_hashtag_line_is_text_not_a_heading()
    {
        var html = PostingHtml.FromPlainText("We hire across the country.\n#LI-Remote\n- Apply online.");

        Assert.Equal("<p>We hire across the country.</p><p>#LI-Remote</p><ul><li>Apply online.</li></ul>", html);
    }

    [Fact]
    public void Inline_dot_and_dash_lists_become_headings_and_lists()
    {
        var html = PostingHtml.FromPlainText(
            "We are hiring a developer for a county health department.\n\n" +
            "Key responsibilities · Design apps. · Support MVC apps. · Integrate SSO. Mandatory Qualifications " +
            "-At least seven years of .NET. -Demonstrated C# skill. -Experience with SQL.\n\n" +
            "We are an equal opportunity employer.");

        Assert.Equal(
            "<p>We are hiring a developer for a county health department.</p>" +
            "<h4>Key responsibilities</h4><ul><li>Design apps.</li><li>Support MVC apps.</li><li>Integrate SSO.</li></ul>" +
            "<h4>Mandatory Qualifications</h4><ul><li>At least seven years of .NET.</li><li>Demonstrated C# skill.</li><li>Experience with SQL.</li></ul>" +
            "<p>We are an equal opportunity employer.</p>",
            html);
    }

    [Fact]
    public void A_dash_or_dot_in_ordinary_prose_is_left_alone()
    {
        Assert.Equal("<p>Pay is 2020 -2022 rates · see below.</p>", PostingHtml.FromPlainText("Pay is 2020 -2022 rates · see below."));
        Assert.Equal("<p>A full-time role. Work -Remote friendly.</p>", PostingHtml.FromPlainText("A full-time role. Work -Remote friendly."));
    }

    [Fact]
    public void Items_separated_by_invisible_zero_width_spaces_become_a_list()
    {
        var text = "We build tools for clinics. Here are some of the things that we do: ​ Web application development "
                   + "​ Cloud backend development ​ Code reviews and unit testing ​ Mentoring junior colleagues";
        var html = PostingHtml.FromPlainText(text);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(html, "<li>").Count);
        Assert.Contains("<li>Cloud backend development</li>", html);
    }

    private static int Marks(string html) => System.Text.RegularExpressions.Regex.Matches(html, "<mark>").Count;

    [Fact]
    public void Terms_are_marked_on_their_own()
    {
        var clean = PostingHtml.Sanitize("<p>Build Example# services on .EXAMPLE with Example Server. ASP.EXAMPLE Core too; not Example#Plus or XExample Server.</p>");
        var marked = PostingHtml.HighlightTerms(clean, ["Example#", ".EXAMPLE", "Example Server", "ASP.EXAMPLE Core"]);
        Assert.Contains("<mark>Example#</mark> services", marked);
        Assert.Contains("on <mark>.EXAMPLE</mark> with", marked);
        Assert.Contains("<mark>Example Server</mark>.", marked);
        Assert.Contains("<mark>ASP.EXAMPLE Core</mark> too", marked);
        Assert.Equal(4, Marks(marked));
    }

    [Fact]
    public void Longer_terms_ignore_case_and_short_ones_do_not()
    {
        var clean = PostingHtml.Sanitize("<p>Write Go daily. We go far with example server and k8s.</p>");
        var marked = PostingHtml.HighlightTerms(clean, ["Go", "Example Server", "k8s"]);
        Assert.Contains("Write <mark>Go</mark> daily", marked);
        Assert.Contains("We go far", marked);
        Assert.Contains("<mark>example server</mark>", marked);
        Assert.Contains("<mark>k8s</mark>", marked);
        Assert.Equal(3, Marks(marked));
    }

    [Fact]
    public void Terms_inside_tags_and_blank_terms()
    {
        var clean = PostingHtml.Sanitize("<ul><li><strong>Example#</strong> and Example#</li></ul>");
        Assert.Equal("<ul><li><strong><mark>Example#</mark></strong> and <mark>Example#</mark></li></ul>", PostingHtml.HighlightTerms(clean, ["Example#", " ", ""]));
        Assert.Equal(clean, PostingHtml.HighlightTerms(clean, []));
    }
}
