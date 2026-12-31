using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Ingest;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using JobRadar.Tests.Screening;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>
/// A per-class LocalDB database with synthetic jobs and hand-seeded Screenings rows, for the rank, report and audit tests.
/// Nothing here calls a model.
/// </summary>
public abstract class ScoredWorldBase : ScreenCliTestBase
{
    private protected static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);
    private protected static readonly Profile Shadow = TestProfiles.LoadFixture();
    private protected static readonly Profile RoleOn = Shadow with { Rules = new RuleSwitches(new HashSet<string>(["role"], StringComparer.Ordinal)) };
    private protected const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private protected const string BackendRole = """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"you will build services"}""";
    private protected const string SalesRoleAnswer = """{"role_family":"sales_or_presales","writes_code_share":"little","confidence":"high","quote":"you will own the sales pipeline"}""";
    private protected const string SalesVerifierNo = """{"mostly_writes_code":"no","quote":"you will own the sales pipeline"}""";
    private protected const string FortranQuote = "5 years of Fortran required";
    private protected const string FortranEvidence = "Requirements:\n5 years of Fortran required\nWe offer snacks.\n";
    private protected const string LanguageAgrees =
        """{"languages":[{"language":"Fortran","required":true,"alternative_accepted":false,"main_language":"yes","quote":"5 years of Fortran required"}]}""";

    private protected static readonly PruneSettings FortranPrune =
        new([PruneRules.Language], new LanguageLists([new StackItem("Fortran", [])], [], []), [], []);

    /// <summary>The language rule active and enforcing, Fortran required.</summary>
    private protected static readonly Profile LanguageOn =
        Shadow with { Prune = FortranPrune, Rules = new RuleSwitches(new HashSet<string>([PruneRules.Language], StringComparer.Ordinal)) };

    private protected readonly SqlFixture Db;
    private int _ids;

    private protected ScoredWorldBase(SqlFixture db)
    {
        Db = db;
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM Screenings; DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs; DELETE FROM Runs;");
    }

    private protected async Task<long> AddJobAsync(
        string location = "Remote - US", Workplace workplace = Workplace.Remote, DateTimeOffset? firstSeen = null, string title = "Senior Software Engineer",
        string company = "Example Co", DateTimeOffset? posted = null, string? text = null)
    {
        var n = ++_ids;
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = $"r-{n}", Tenant = "example", Url = $"https://careers.example.com/jobs?gh_jid={n}",
            Company = company, CompanyNorm = Normalize.Company(company), Title = title,
            TitleNorm = Normalize.Title(title), Location = location, LocationCountriesJson = "[\"US\"]",
            CountryIso = "US", Workplace = workplace, PostedAt = posted ?? Now.AddDays(-2), DescriptionMd5 = new string('1', 32),
            FirstSeen = firstSeen ?? Now.AddDays(-3), StapplyLastSeen = Now, StapplyLastSeenSnapshot = Now, Status = JobStatus.Open,
            RowHash = new string('0', 64),
        };
        await using var db = Db.NewContext();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        db.JobDescriptions.Add(new JobDescriptionRow
        {
            JobId = job.Id, Compressed = text is null ? [1, 2, 3] : JobRadar.Data.DescriptionCompression.Compress(text), Length = text?.Length ?? 5000,
            DescriptionHash = Hash, FetchedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private protected async Task<long> AddSnapshotAsync(DateTimeOffset at, string? countsJson = null)
    {
        await using var db = Db.NewContext();
        var run = new RunRow
        {
            Kind = RunValues.KindOnDemand, Trigger = RunValues.TriggerOnDemand, StartedAt = at, FinishedAt = at,
            State = RunValues.StateSucceeded, SnapshotGeneratedAt = at, ManifestCountsJson = "{}", SchemaVersion = "1",
            SchemaColumnsJson = "[]", CountsJson = countsJson,
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync(Ct);
        return run.Id;
    }

    private protected async Task<long> SeedAsync(
        long job, string kind, string json, string? checksJson = null, int minutes = 0, Profile? profile = null, string? rule = null,
        decimal? cost = null, DateTimeOffset? createdAt = null, string state = ScreeningStates.Ok, string? fieldsHash = null)
    {
        var fact = kind is ScreeningKinds.ScreenA or ScreeningKinds.ScreenB;
        await using var db = Db.NewContext();
        var row = new ScreeningRow
        {
            JobId = job, Kind = kind, Rule = kind == ScreeningKinds.Verify ? rule ?? "role" : null, DescriptionHash = Hash,
            Model = ScreeningKey.DefaultModel,
            PromptVersion = kind switch
            {
                ScreeningKinds.Verify when rule is not null && rule != "role" => ScreeningKey.RuleVerifyPromptVersion(rule),
                ScreeningKinds.Verify => ScreeningKey.RoleVerifyPromptVersion,
                ScreeningKinds.ScreenA => ScreeningKey.ScreenAPromptVersion,
                ScreeningKinds.ScreenB => ScreeningKey.ScreenBPromptVersion((profile ?? Shadow).Stack),
                _ => ScreeningKey.RolePromptVersion,
            },
            State = state, CountsAsAttempt = true, StopReason = "end_turn", ResultJson = state == ScreeningStates.Ok ? json : null,
            QuoteVerified = fact || state != ScreeningStates.Ok ? null : true, ChecksJson = state == ScreeningStates.Ok ? checksJson : null,
            CreatedAt = createdAt ?? Now.AddMinutes(minutes), CostUsd = cost ?? 0m, FieldsHash = fieldsHash,
        };
        db.Screenings.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    /// <summary>Request A: the fixture's base range, <c>travel_heavy</c> and <c>employer_type</c> as given, no other flag.</summary>
    private protected static string AJson(string travel = "no", string employer = "direct")
    {
        var n = JsonNode.Parse(FactFixtures.AJson())!;
        n["employer_type"]!["value"] = employer;
        n["contract_or_w2"]!["value"] = "no";
        n["seniority_fit"]!["value"] = "ic_senior";
        n["travel_heavy"]!["value"] = travel;
        return n.ToJsonString();
    }

    /// <summary>Request B: no agent work, IaC mentioned, two stack hits (the fixture's), no flags.</summary>
    private protected static string BJson()
    {
        var n = JsonNode.Parse(FactFixtures.BJson())!;
        n["mostly_mentoring"]!["value"] = "no";
        n["staff_scope"]!["value"] = "none";
        n["devrel"]!["value"] = "no";
        return n.ToJsonString();
    }

    /// <summary>Stored fact checks where the stack hits, the salary item, IaC and the given keys verified.</summary>
    private protected static string Checks(params string[] verified)
    {
        var ok = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["stack_hits[0]"] = true, ["stack_hits[1]"] = true, ["salary[0]"] = true, ["iac_years_required"] = true,
        };
        foreach (var key in verified) ok[key] = true;
        return new CheckedFacts(FactChecks.Version, ok, false).ToJson();
    }

    private protected async Task SeedScreenedAsync(long job, string travel = "no")
    {
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(travel), Checks("travel_heavy"), minutes: 1, fieldsHash: await FieldsHashAsync(job));
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(), Checks(), minutes: 2);
    }

    /// <summary>Request B with Fortran hard-required and nothing beside it, so the language rule has a candidate.</summary>
    private protected static string FortranBJson()
    {
        var b = JsonNode.Parse(BJson())!;
        b["languages_required"] = new JsonArray(new JsonObject
        {
            ["language"] = "Fortran", ["hard_requirement"] = true, ["is_primary"] = false, ["years_required"] = 5,
            ["equivalent_accepted"] = false, ["section"] = "required", ["quote"] = FortranQuote,
        });
        b["stack_hits"] = new JsonArray();
        b["cloud"]!["clouds_named"] = new JsonArray();
        b["cloud"]!["value"] = "not_mentioned";
        b["cloud"]!["quote"] = null;
        b["iac_years_required"]!["quote"] = null;
        return b.ToJsonString();
    }

    /// <summary>A job with a passing role, an A with <paramref name="employer"/> and the Fortran B; returns the job and B's row.</summary>
    private protected async Task<(long Job, long B)> FortranJobAsync(string employer = "direct", string title = "Senior Software Engineer")
    {
        var job = await AddJobAsync(title: title);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(employer: employer), Checks(), minutes: 1);
        Assert.True(ScreenBAnswer.TryParse(FortranBJson(), out var parsed));
        var b = await SeedAsync(job, ScreeningKinds.ScreenB, FortranBJson(), FactChecks.CheckB(parsed!, FortranEvidence, false).ToJson(),
            minutes: 2, profile: LanguageOn);
        return (job, b);
    }

    /// <summary>A Fortran job whose language second check agrees, so it is removed by the language rule under <see cref="LanguageOn"/>.</summary>
    private protected async Task<long> FortranRemovedAsync(string employer = "direct", string title = "Senior Software Engineer")
    {
        var (job, b) = await FortranJobAsync(employer, title);
        var c = Assert.Single((await DecideAsync(LanguageOn))[job].Facts.Candidates);
        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Language, LanguageAgrees, out var answer));
        var checks = VerifyChecks.Compute(PruneRules.Language, answer, c, b, FortranEvidence, FortranPrune);
        await SeedAsync(job, ScreeningKinds.Verify, LanguageAgrees, checks.ToJson(), minutes: 3, rule: PruneRules.Language);
        return job;
    }

    private protected async Task<IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)>> DecideAsync(Profile profile)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        return await AiVerdicts.DecideAsync(conn, null, profile, ScreeningInputs.Default, Ct);
    }

    private protected async Task<PrefilterRunResult> RunAsync(Profile profile, DateTimeOffset now)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        var result = await PrefilterService.RunAsync(conn, tx, 42, new PrefilterRunInputs(profile, new HashSet<(string, string)>(), now), Ct);
        await tx.CommitAsync(Ct);
        return result;
    }

    /// <summary>The hash of the job's current ATS fields, as the screening stores it on a request A row read under them.</summary>
    private protected async Task<string> FieldsHashAsync(long job)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {PostingFieldsReader.Columns} FROM Jobs j {PostingFieldsReader.WorkdayJoin} WHERE j.Id = @id;";
        cmd.Parameters.Add("@id", System.Data.SqlDbType.BigInt).Value = job;
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        return PostingBlock.FieldsHash(PostingFieldsReader.Read(r, 0, ""));
    }

    private protected async Task<VerdictRow> VerdictAsync(long job)
    {
        await using var db = Db.NewContext();
        return await db.Verdicts.AsNoTracking().SingleAsync(v => v.JobId == job, Ct);
    }

    private protected static string[] Reasons(VerdictRow v) => JsonSerializer.Deserialize<string[]>(v.ScoreReasonsJson!)!;

    /// <summary>The reasons of a screened job with no travel, ten or more days old.</summary>
    private protected static readonly string[] BaseReasons =
        ["stack hits 2 (+24)", "no agent work (+6)", "direct employer (+6)", "salary published (+5)", "IaC mentioned (-6)"];

    private protected async Task ExecAsync(FormattableString sql)
    {
        await using var db = Db.NewContext();
        await db.Database.ExecuteSqlAsync(sql, Ct);
    }
}
