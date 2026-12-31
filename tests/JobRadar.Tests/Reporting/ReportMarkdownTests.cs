using JobRadar.Core.Reporting;

namespace JobRadar.Tests.Reporting;

public sealed class ReportMarkdownTests
{
    private static readonly DateTimeOffset Started = new(2026, 3, 10, 11, 0, 0, TimeSpan.Zero);

    private static RankedJob Job(int position, string title = "Platform Engineer", string url = "https://jobs.example.com/1") => new(
        position, 30, title, "Contoso Invented", "Remote, US", 2, "kept",
        ["stack: COBOL", "agent: none", "employer: direct", "salary published: yes"], ["heavy travel"],
        ["stack hits 1 (+12)", "age 1 to 3 days (+6)"], url);

    private static AiRemoval Removal(string by, string title = "Data Engineer", string quote = "5 years of Fortran required") =>
        new(by, title, "Fabrikam Invented", $"requires {by}", quote, "https://jobs.example.com/r");

    private static ReportModel Model(
        IReadOnlyList<RankedJob>? ranked = null, IReadOnlyList<AiRemoval>? removals = null, IReadOnlyList<AiRemoval>? agency = null,
        IReadOnlyList<AuditRate>? audit = null) => new(
        new ReportRun(7, "succeeded", Started, Started.AddHours(-2)),
        new ReportCounts(
            120,
            new Dictionary<string, int> { ["title"] = 40, ["location"] = 12 },
            new Dictionary<string, int> { ["roleCalls"] = 9, ["verifyCalls"] = 2, ["factCalls"] = 8, ["ruleCalls"] = 1, ["failedCalls"] = 0, ["leftForCap"] = 3 },
            new Dictionary<string, IReadOnlyDictionary<string, int>>
            {
                ["language"] = new Dictionary<string, int> { ["removed"] = 2, ["pending"] = 1, ["kept"] = 0 },
                ["cloud"] = new Dictionary<string, int> { ["removed"] = 0 },
            },
            StillChecking: 4, NotScreened: 10),
        ranked ?? [Job(1)], ranked?.Count ?? 1,
        removals ?? [Removal("language")], agency ?? [],
        new ReportSpend(0.0123m, 0.25m, 3.5m, 5.00m, 30.00m),
        audit ?? []);

    [Fact]
    public void Sections_in_fixed_order()
    {
        var md = ReportMarkdown.Render(Model());
        string[] headings =
        [
            "# Job Radar report", "## Counts", "## Ranked jobs", "## Removed by AI", "## Removed on agency postings (lower confidence)",
            "## Prefilter audit",
        ];
        var positions = headings.Select(h => md.IndexOf("\n" + h + "\n", StringComparison.Ordinal) is var i and >= 0 ? i : md.StartsWith(h + "\n", StringComparison.Ordinal) ? 0 : -1).ToList();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order().ToList(), positions);
    }

    [Fact]
    public void Header_and_counts_lines()
    {
        var md = ReportMarkdown.Render(Model());
        Assert.Contains("Run 7 (succeeded), started 2026-03-10 11:00 UTC, snapshot 2026-03-10 09:00 UTC.", md);
        Assert.Contains("- Open jobs: 120", md);
        Assert.Contains("- Removed by the prefilter: 52 (title 40, location 12)", md);
        Assert.Contains("- AI calls this run: 9 role checks, 2 second checks, 8 fact reads, 1 rule checks, 0 failed, 3 left for the cap", md);
        Assert.Contains("- Rule outcomes: language 2 removed, 1 pending", md);
        Assert.Contains("- Ranked: 1; still checking the role: 4; not screened: 10; removed by AI: 1 (0 on agency postings)", md);
        Assert.Contains("- Spend: $0.0123 this run, $0.2500 today of the $5.00 daily budget, $3.5000 this month of the $30.00 monthly budget", md);
    }

    [Fact]
    public void Ranked_table_shows_score_facts_flags_and_link()
    {
        var md = ReportMarkdown.Render(Model());
        Assert.Contains("| # | Score | Job | Company | Location | Age | State | Key facts | Flags | Why |", md);
        Assert.Contains(
            "| 1 | 30 | [Platform Engineer](https://jobs.example.com/1) | Contoso Invented | Remote, US | 2 days | kept | "
            + "stack: COBOL; agent: none; employer: direct; salary published: yes | heavy travel | stack hits 1 \\(+12\\); age 1 to 3 days \\(+6\\) |", md);
    }

    [Fact]
    public void Ranked_rows_below_the_total_say_how_many_are_shown()
    {
        var md = ReportMarkdown.Render(Model() with { RankedTotal = 5 });
        Assert.Contains("Showing the top 1 of 5.", md);
    }

    [Fact]
    public void Removals_grouped_by_rule_in_rule_order_with_reason_and_quote()
    {
        var md = ReportMarkdown.Render(Model(removals:
        [
            Removal("cloud", "B Engineer", "only ExampleCloud"), Removal("role", "Sales Lead", "you will own the sales pipeline"),
            Removal("language", "A Engineer"),
        ]));
        var role = md.IndexOf("### role", StringComparison.Ordinal);
        var language = md.IndexOf("### language", StringComparison.Ordinal);
        var cloud = md.IndexOf("### cloud", StringComparison.Ordinal);
        Assert.True(role >= 0 && role < language && language < cloud);
        Assert.Contains("| [A Engineer](https://jobs.example.com/r) | Fabrikam Invented | requires language | \"5 years of Fortran required\" |", md);
    }

    [Fact]
    public void Agency_removals_only_in_lower_confidence_section()
    {
        var md = ReportMarkdown.Render(Model(removals: [], agency: [Removal("language", "Agency Engineer")]));
        var ai = md.IndexOf("## Removed by AI", StringComparison.Ordinal);
        var agency = md.IndexOf("## Removed on agency postings (lower confidence)", StringComparison.Ordinal);
        var row = md.IndexOf("Agency Engineer", StringComparison.Ordinal);
        Assert.True(row > agency && agency > ai);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(md, "Agency Engineer", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void Empty_sections_say_none()
    {
        var md = ReportMarkdown.Render(Model(ranked: [], removals: [], agency: [], audit: []));
        Assert.Equal(4, md.Split("\nNone.\n").Length - 1);
    }

    [Fact]
    public void Pipes_and_newlines_in_cells_are_escaped()
    {
        var md = ReportMarkdown.Render(Model(ranked: [Job(1, "Engineer | Platform\nTeam")], removals: [Removal("language", quote: "C | C++\r\nrequired")]));
        Assert.Contains("[Engineer \\| Platform Team](https://jobs.example.com/1)", md);
        Assert.Contains("\"C \\| C++ required\"", md);
    }

    [Fact]
    public void Brackets_in_link_text_are_escaped()
    {
        var md = ReportMarkdown.Render(Model(ranked: [Job(1, "Engineer [Remote]")]));
        Assert.Contains("[Engineer \\[Remote\\]](https://jobs.example.com/1)", md);
    }

    [Fact]
    public void Missing_quote_prints_no_quote()
    {
        var md = ReportMarkdown.Render(Model(removals: [Removal("language", quote: "")]));
        Assert.Contains("| requires language | (no quote) |", md);
    }

    [Fact]
    public void Audit_rates_are_listed()
    {
        var md = ReportMarkdown.Render(Model(audit: [new AuditRate("title", 10, 1, 2, 0.1, 0.018, 0.404, true), new AuditRate("salary", 0, 0, 3, double.NaN, double.NaN, double.NaN, false)]));
        Assert.Contains("- title: 1 wrong of 10 (10.0%, 95% CI 1.8% to 40.4%), 2 cannot tell, check this step", md);
        Assert.Contains("- salary: 0 wrong of 0 (no data), 3 cannot tell", md);
    }

    [Fact]
    public void Report_has_no_em_dash()
    {
        var md = ReportMarkdown.Render(Model(audit: [new AuditRate("title", 10, 1, 2, 0.1, 0.018, 0.404, true)]));
        Assert.DoesNotContain("—", md);
        Assert.DoesNotContain("–", md);
    }

    [Fact]
    public void Render_is_deterministic() => Assert.Equal(ReportMarkdown.Render(Model()), ReportMarkdown.Render(Model()));

    [Fact]
    public void Unknown_age_prints_unknown()
    {
        var md = ReportMarkdown.Render(Model(ranked: [Job(1) with { AgeDays = null, Location = null }]));
        Assert.Contains("| Contoso Invented |  | unknown | kept |", md);
    }

    // ---------------------------------------------------------------- third-party text (titles, companies, URLs, quotes)

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<b>x</b>")]
    [InlineData("/jobs/relative/path")]
    [InlineData("ftp://files.example.com/job")]
    public void Non_http_url_gives_no_link(string url)
    {
        var md = ReportMarkdown.Render(Model(ranked: [Job(1, "Platform Engineer", url)], removals: [Removal("language") with { Url = url }]));
        Assert.DoesNotContain("](", md);
        Assert.DoesNotContain("javascript:", md);
        Assert.Contains("| Platform Engineer |", md);
        Assert.Contains("| Data Engineer |", md);
    }

    [Fact]
    public void Angle_brackets_and_quotes_in_url_are_percent_encoded()
    {
        var md = ReportMarkdown.Render(Model(ranked: [Job(1, "Platform Engineer", "https://jobs.example.com/a<b>\"c d)")]));
        Assert.Contains("[Platform Engineer](https://jobs.example.com/a%3Cb%3E%22c%20d%29)", md);
    }

    [Fact]
    public void Backslash_before_pipe_stays_in_one_cell()
    {
        var md = ReportMarkdown.Render(Model(ranked: [Job(1, @"Engineer\|", "https://jobs.example.com/1")], removals: [Removal("language", quote: @"a\|b")]));
        Assert.Contains(@"[Engineer\\\|](https://jobs.example.com/1)", md);
        Assert.Contains(@"""a\\\|b""", md);
        var row = md.Split('\n').Single(l => l.StartsWith("| 1 |", StringComparison.Ordinal));
        // Ten columns: every pipe not preceded by an odd run of backslashes is a cell border.
        Assert.Equal(11, System.Text.RegularExpressions.Regex.Matches(row, @"(?<!\\)(?:\\\\)*\|",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
            .Count(m => m.Value == "|"));
    }

    [Fact]
    public void Markdown_link_in_posting_text_is_escaped()
    {
        var md = ReportMarkdown.Render(Model(
            ranked: [Job(1) with { Company = "[apply](javascript:alert`1`)", Location = "[home](https://evil.example.com/x)", Flags = ["[f](javascript:x)"] }],
            removals: [Removal("language", quote: "see [here](javascript:alert(1))")]));
        Assert.DoesNotContain("](javascript", md);
        Assert.DoesNotContain("](https://evil", md);
        Assert.Contains(@"| \[apply\]\(javascript:alert\`1\`\) |", md);
        Assert.Contains(@"| \[home\]\(https://evil.example.com/x\) |", md);
        Assert.Contains(@"\[f\]\(javascript:x\)", md);
        Assert.Contains(@"""see \[here\]\(javascript:alert\(1\)\)""", md);
    }

    [Fact]
    public void Markdown_image_in_posting_text_is_escaped()
    {
        var md = ReportMarkdown.Render(Model(
            ranked: [Job(1) with { Company = "![](http://host.example.com/pixel.png)" }],
            removals: [Removal("language", quote: "![x](http://host.example.com/p.png)")]));
        Assert.DoesNotContain("![", md);
        Assert.DoesNotContain("](http://host", md);
        Assert.Contains(@"| \!\[\]\(http://host.example.com/pixel.png\) |", md);
        Assert.Contains(@"""\!\[x\]\(http://host.example.com/p.png\)""", md);
    }

    [Fact]
    public void Html_in_posting_text_is_escaped()
    {
        var md = ReportMarkdown.Render(Model(
            ranked: [Job(1, "<b>Engineer</b> & co") with { Company = "<img src=x onerror=alert(1)>" }],
            removals: [Removal("language", quote: "<script>alert(1)</script>")]));
        Assert.DoesNotContain("<script>", md);
        Assert.DoesNotContain("<img", md);
        Assert.DoesNotContain("<b>", md);
        Assert.Contains(@"&lt;script&gt;alert\(1\)&lt;/script&gt;", md);
        Assert.Contains(@"&lt;img src=x onerror=alert\(1\)&gt;", md);
        Assert.Contains("[&lt;b&gt;Engineer&lt;/b&gt; &amp; co](https://jobs.example.com/1)", md);
    }
}
