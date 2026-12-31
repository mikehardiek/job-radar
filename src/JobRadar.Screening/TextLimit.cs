namespace JobRadar.Screening;

/// <summary>Shortens text for storage without splitting a surrogate pair.</summary>
internal static class TextLimit
{
    /// <summary>
    /// <paramref name="text"/> cut to at most <paramref name="max"/> chars. When the cut would leave a lone high surrogate
    /// (the first half of an emoji, say), it moves back one char, so the result is always valid UTF-16.
    /// </summary>
    public static string Prefix(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }
}
