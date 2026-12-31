namespace JobRadar.Core.Facts;

/// <summary>Facts read from a description's text. An extractor that fails or times out yields its part empty.</summary>
public static class TextFacts
{
    public static JobFacts From(string description) => From(description, out _);

    /// <summary>As <see cref="From(string)"/>; <paramref name="failures"/> counts the extractors that failed or timed out (0 to 2).</summary>
    public static JobFacts From(string description, out int failures)
        => FromReader(description, PayTextExtractor.Read, RemoteScopeParser.FromDescription, out failures);

    internal static JobFacts From(
        string description, Func<string, IReadOnlyList<PayRange>> pay, Func<string, RemoteScope?> remote)
        => FromReader(description, d => (pay(d), []), remote, out _);

    internal static JobFacts From(
        string description, Func<string, IReadOnlyList<PayRange>> pay, Func<string, RemoteScope?> remote, out int failures)
        => FromReader(description, d => (pay(d), []), remote, out failures);

    /// <summary>As <see cref="From(string, out int)"/> with the pay reader (ranges and extras) and remote reader given.</summary>
    internal static JobFacts FromReader(
        string description, Func<string, (IReadOnlyList<PayRange> Ranges, IReadOnlyList<PayMention> Extras)> pay,
        Func<string, RemoteScope?> remote, out int failures)
    {
        failures = 0;
        IReadOnlyList<PayRange> ranges;
        IReadOnlyList<PayMention> extras;
        try
        {
            var read = pay(description);
            (ranges, extras) = (read.Ranges ?? [], read.Extras ?? []);
        }
        catch (Exception) { (ranges, extras) = ([], []); failures++; }

        RemoteScope? scope;
        try { scope = remote(description); }
        catch (Exception) { scope = null; failures++; }

        return new JobFacts(JobFacts.CurrentVersion, FactsSource.Text, ranges, scope) { Extras = extras };
    }
}
