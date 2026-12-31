using System.Globalization;
using JobRadar.Core.Screening;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Screening;

/// <summary>Settings for the AI role check, from the <c>Screening</c> configuration section.</summary>
public sealed class ScreeningOptions
{
    public const string SectionName = "Screening";

    public bool Enabled { get; set; }
    public string Model { get; set; } = ScreeningKey.DefaultModel;
    public int Concurrency { get; set; } = 4;
    public decimal MaxRunUsd { get; set; } = 0.50m;

    /// <summary>The most all model calls may cost in one run day (from 10:00 UTC), failed calls included.</summary>
    public decimal DailyBudgetUsd { get; set; } = 5.00m;

    /// <summary>The most all model calls may cost in one UTC month, failed calls included.</summary>
    public decimal MonthlyBudgetUsd { get; set; } = 30.00m;
    public int MaxAttempts { get; set; } = 2;
    public int MaxConsecutiveErrors { get; set; } = 5;
    public int RoleMaxTokens { get; set; } = 4000;
    public int FactsMaxTokens { get; set; } = 16000;

    /// <summary>Retries of a 408, 409, 429 or 5xx after the first attempt of a call; 0 turns retries off.</summary>
    public int TransportRetries { get; set; } = 2;

    /// <summary>The longest one attempt of a call may take, in seconds.</summary>
    public int RequestTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// A dollar amount of at least 0: digits with an optional decimal point, read the same in every culture. No sign, no
    /// thousands separator and no exponent, so "0,5" or "1,000" is rejected rather than read as 5 or 1000.
    /// </summary>
    public static bool TryParseUsd(string? text, out decimal amount)
        => decimal.TryParse(text?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    /// <summary>
    /// Binds key by key like the Workday lookup options: an absent or blank key keeps its default; a malformed value, or a
    /// number below its minimum (1 for counts, 0 for the dollar cap and the retries), throws <see cref="FormatException"/>.
    /// </summary>
    public static ScreeningOptions Bind(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var o = new ScreeningOptions();

        string? Text(string key) => string.IsNullOrWhiteSpace(section[key]) ? null : section[key]!.Trim();
        int Number(string key, int fallback, int min)
        {
            var text = Text(key);
            if (text is null) return fallback;
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                throw new FormatException($"Invalid setting {SectionName}:{key} = '{text}': expected a whole number.");
            return n >= min
                ? n
                : throw new FormatException($"Invalid setting {SectionName}:{key} = '{text}': expected a whole number of at least {min}.");
        }
        decimal Money(string key, decimal fallback)
        {
            var text = Text(key);
            if (text is null) return fallback;
            return TryParseUsd(text, out var d)
                ? d
                : throw new FormatException($"Invalid setting {SectionName}:{key} = '{text}': expected a dollar amount of at least 0, like 0.50.");
        }
        bool Flag(string key, bool fallback)
        {
            var text = Text(key);
            if (text is null) return fallback;
            return bool.TryParse(text, out var b)
                ? b
                : throw new FormatException($"Invalid setting {SectionName}:{key} = '{text}': expected true or false.");
        }

        o.Enabled = Flag(nameof(Enabled), o.Enabled);
        o.Model = Text(nameof(Model)) ?? o.Model;
        o.Concurrency = Number(nameof(Concurrency), o.Concurrency, min: 1);
        o.MaxRunUsd = Money(nameof(MaxRunUsd), o.MaxRunUsd);
        o.DailyBudgetUsd = Money(nameof(DailyBudgetUsd), o.DailyBudgetUsd);
        o.MonthlyBudgetUsd = Money(nameof(MonthlyBudgetUsd), o.MonthlyBudgetUsd);
        o.MaxAttempts = Number(nameof(MaxAttempts), o.MaxAttempts, min: 1);
        o.MaxConsecutiveErrors = Number(nameof(MaxConsecutiveErrors), o.MaxConsecutiveErrors, min: 1);
        o.RoleMaxTokens = Number(nameof(RoleMaxTokens), o.RoleMaxTokens, min: 1);
        o.FactsMaxTokens = Number(nameof(FactsMaxTokens), o.FactsMaxTokens, min: 1);
        o.TransportRetries = Number(nameof(TransportRetries), o.TransportRetries, min: 0);
        o.RequestTimeoutSeconds = Number(nameof(RequestTimeoutSeconds), o.RequestTimeoutSeconds, min: 1);
        return o;
    }
}
