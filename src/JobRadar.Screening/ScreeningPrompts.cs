using JobRadar.Core.Screening;

namespace JobRadar.Screening;

/// <summary>
/// The role check prompts (embedded resources) and their output schemas. Line endings are
/// normalized to LF so the text, and the hash pinned in tests, do not depend on how git checked the files out. Editing a
/// prompt or schema means bumping its version in <see cref="ScreeningKey"/>.
/// </summary>
public static class ScreeningPrompts
{
    public const string RoleVersion = ScreeningKey.RolePromptVersion;
    public const string RoleVerifyVersion = ScreeningKey.RoleVerifyPromptVersion;

    public static string Role { get; } = Load("role.md");

    public static string RoleVerify { get; } = Load("role-verify.md");

    /// <summary>
    /// The second-check prompt of a prune rule: it names no language, cloud, platform, place or figure; the profile decides
    /// which matter.
    /// </summary>
    public static string RuleVerify(string rule) => RulePrompts[Check(rule)];

    public static string RuleVerifySchema(string rule) => RuleSchemas[Check(rule)];

    /// <summary>The question put after the posting in a rule's second check. It never mentions a first answer.</summary>
    public static string RuleVerifyQuestion(string rule) => RuleQuestions[Check(rule)];

    private static readonly IReadOnlyDictionary<string, string> RulePrompts =
        PruneRules.Checked.ToDictionary(r => r, r => Load($"verify-{r}.md"));

    private static readonly IReadOnlyDictionary<string, string> RuleSchemas =
        PruneRules.Checked.ToDictionary(r => r, r => Load($"verify-{r}.schema.json"));

    private static readonly IReadOnlyDictionary<string, string> RuleQuestions = new Dictionary<string, string>
    {
        [PruneRules.Language] = "Which programming languages must a hire already know? For each: is it required, is an alternative accepted, and is it the main language of the role?",
        [PruneRules.IacYears] = "Does the role require a stated number of years with a specific infrastructure-as-code or infrastructure tool (for example Terraform or Kubernetes)? Which tool, how many years, do the years apply to that tool itself (not to general experience), and is it required or preferred?",
        [PruneRules.Cloud] = "Which cloud platforms must a hire know, and is any alternative accepted?",
        [PruneRules.Clearance] = "Does the role require a security clearance the person already holds, or can it be obtained after hire?",
        [PruneRules.AgentsProduct] = "Is the product itself autonomous AI agents? Does the role require experience with a named agent framework?",
        [PruneRules.SecurityDomain] = "Does the role require prior security-specialist work (detection, threat research, cryptography, offensive security)? In which section of the posting is that stated?",
        [PruneRules.EnterprisePlatform] = "Does the role require hands-on experience with a specific enterprise business or low-code platform (ERP, CRM, HCM, BPM or similar), with or without a number of years? Which platform, how many years if stated, and is it required or preferred?",
        [PruneRules.Seniority] = "Is this an individual-contributor role, a hands-on coding lead, or a people-manager role, and what level (entry or junior, mid, senior, staff or above)?",
        [PruneRules.Location] = "List every work arrangement this job allows: remote (and where), hybrid or on site (and where).",
        [PruneRules.Salary] = "What base salary ranges does the posting list, for which places, and are they base or on-target earnings?",
        [PruneRules.Travel] = "Does the role require frequent or heavy travel, roughly 25% of the time or more or regular overnight trips? How much travel does the posting state?",
    };

    private static string Check(string rule) =>
        RulePrompts.ContainsKey(rule) ? rule : throw new ArgumentException($"unknown prune rule '{rule}'", nameof(rule));

    /// <summary>The prompt shared by full-screen requests A and B.</summary>
    public static string Facts { get; } = Load("facts.md");

    public static string FactsASchema { get; } = Load("facts-a.schema.json");

    public static string FactsBSchema { get; } = Load("facts-b.schema.json");

    public static string RoleSchema { get; } = """
        {
          "type": "object", "additionalProperties": false,
          "properties": {
            "role_family": { "type": "string", "enum": ["backend_fullstack_frontend","platform_infra_devops_sre","data_ml_engineering","security_software_engineering","mobile_embedded_firmware","vendor_platform_development","vendor_platform_configuration","forward_deployed_or_customer_engineering","sales_or_presales","it_admin_support","security_analyst_operations","analytics_bi","hardware_electrical_mechanical","qa_manual","requirements_systems_engineering","solutions_or_enterprise_architecture","product_project_program","research_science","non_technical","other"] },
            "writes_code_share": { "type": "string", "enum": ["most","some","little","unknown"] },
            "confidence": { "type": "string", "enum": ["high","medium","low"] },
            "quote": { "type": "string" }
          },
          "required": ["role_family","writes_code_share","confidence","quote"]
        }
        """.ReplaceLineEndings("\n");

    public static string RoleVerifySchema { get; } = """
        {"type":"object","additionalProperties":false,"properties":{"mostly_writes_code":{"type":"string","enum":["yes","no","unclear"]},"quote":{"type":"string"}},"required":["mostly_writes_code","quote"]}
        """;

    public const string RoleVerifyQuestion =
        "Does the hire spend most of their time writing software code? Answer yes, no or unclear, with the quote that best supports your answer.";

    private static string Load(string name)
    {
        var resource = $"JobRadar.Screening.Prompts.{name}";
        using var stream = typeof(ScreeningPrompts).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded prompt {resource} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd();
    }
}
