namespace JobRadar.Core.Screening;

/// <summary>The role families the role check can answer with, and their fixed reason labels.</summary>
public static class RoleFamilies
{
    public static IReadOnlyList<string> All { get; } =
    [
        "backend_fullstack_frontend",
        "platform_infra_devops_sre",
        "data_ml_engineering",
        "security_software_engineering",
        "mobile_embedded_firmware",
        "vendor_platform_development",
        "vendor_platform_configuration",
        "forward_deployed_or_customer_engineering",
        "sales_or_presales",
        "it_admin_support",
        "security_analyst_operations",
        "analytics_bi",
        "hardware_electrical_mechanical",
        "qa_manual",
        "requirements_systems_engineering",
        "solutions_or_enterprise_architecture",
        "product_project_program",
        "research_science",
        "non_technical",
        "other",
    ];

    /// <summary>
    /// Families whose jobs write code. Removing one is a preference, not "not a software role", so its removal is decided on
    /// the role answer alone: the second check ("does it mostly write code?") would say yes and keep it.
    /// </summary>
    public static IReadOnlySet<string> WritesCode { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "backend_fullstack_frontend",
        "platform_infra_devops_sre",
        "data_ml_engineering",
        "security_software_engineering",
        "mobile_embedded_firmware",
        "vendor_platform_development",
        "forward_deployed_or_customer_engineering",
    };

    /// <summary>The generic default list of families removed as not a software role.</summary>
    public static IReadOnlyList<string> SampleRemove { get; } =
    [
        "sales_or_presales",
        "it_admin_support",
        "security_analyst_operations",
        "analytics_bi",
        "hardware_electrical_mechanical",
        "qa_manual",
        "product_project_program",
        "non_technical",
    ];

    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["backend_fullstack_frontend"] = "backend fullstack frontend",
        ["platform_infra_devops_sre"] = "platform infra devops sre",
        ["data_ml_engineering"] = "data ml engineering",
        ["security_software_engineering"] = "security software engineering",
        ["mobile_embedded_firmware"] = "mobile embedded firmware",
        ["vendor_platform_development"] = "vendor platform development",
        ["vendor_platform_configuration"] = "vendor platform configuration",
        ["forward_deployed_or_customer_engineering"] = "forward deployed or customer engineering",
        ["sales_or_presales"] = "sales or presales",
        ["it_admin_support"] = "it admin support",
        ["security_analyst_operations"] = "security analyst operations",
        ["analytics_bi"] = "analytics bi",
        ["hardware_electrical_mechanical"] = "hardware electrical mechanical",
        ["qa_manual"] = "qa manual",
        ["requirements_systems_engineering"] = "requirements systems engineering",
        ["solutions_or_enterprise_architecture"] = "solutions or enterprise architecture",
        ["product_project_program"] = "product project program",
        ["research_science"] = "research science",
        ["non_technical"] = "non technical",
        ["other"] = "other",
    };

    /// <summary>The fixed lower-case label used in removal reasons, so a reason is stable across runs.</summary>
    public static string Label(string family) =>
        Labels.TryGetValue(family, out var label)
            ? label
            : throw new ArgumentException($"unknown role family '{family}'", nameof(family));
}

/// <summary>The AI rules that can be switched from shadow to enforcing in the profile.</summary>
public static class AiRules
{
    public static IReadOnlyList<string> All { get; } = ["role", .. PruneRules.All];
}
