using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Screening;

/// <summary>Settings of the prefilter audit, from the <c>Audit</c> configuration section. Off by default.</summary>
public sealed record AuditOptions(bool Enabled, int SampleSize, decimal MaxUsd)
{
    public const string SectionName = "Audit";

    public static AuditOptions Default { get; } = new(false, 10, 0.05m);

    /// <summary>
    /// Binds key by key like <see cref="ScreeningOptions"/>: an absent or blank key keeps its default; a malformed value, a
    /// sample below 1 or a cap below 0 throws <see cref="FormatException"/>.
    /// </summary>
    public static AuditOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        string? Text(string key) => string.IsNullOrWhiteSpace(section[key]) ? null : section[key]!.Trim();

        var enabled = Default.Enabled;
        if (Text(nameof(Enabled)) is { } e && !bool.TryParse(e, out enabled))
            throw new FormatException($"Invalid setting {SectionName}:{nameof(Enabled)} = '{e}': expected true or false.");
        var sample = Default.SampleSize;
        if (Text(nameof(SampleSize)) is { } s && (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out sample) || sample < 1))
            throw new FormatException($"Invalid setting {SectionName}:{nameof(SampleSize)} = '{s}': expected a whole number of at least 1.");
        var max = Default.MaxUsd;
        if (Text(nameof(MaxUsd)) is { } m && !ScreeningOptions.TryParseUsd(m, out max))
            throw new FormatException($"Invalid setting {SectionName}:{nameof(MaxUsd)} = '{m}': expected a dollar amount of at least 0, like 0.05.");
        return new AuditOptions(enabled, sample, max);
    }
}
