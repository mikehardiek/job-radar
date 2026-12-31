using System.Text.Json;

namespace JobRadar.Data.Import;

/// <summary>
/// Strict reading of one import entry: unknown or repeated keys (exact case) and present values of the
/// wrong kind are reported as errors instead of being read as missing.
/// </summary>
public sealed class JsonEntry
{
    private readonly JsonElement _element;
    private readonly Action<string> _err;
    private readonly HashSet<string> _wrongKind = new(StringComparer.Ordinal);

    private JsonEntry(JsonElement element, Action<string> err)
    {
        _element = element;
        _err = err;
    }

    /// <summary>Reports every key not in <paramref name="known"/> (ordinal, so wrong case is unknown) and every repeated key.</summary>
    public static JsonEntry Create(JsonElement element, IReadOnlySet<string> known, Action<string> err)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!known.Contains(property.Name))
            {
                err($"unknown key '{property.Name}' (expected one of: {string.Join(", ", known)}).");
            }
            else if (!seen.Add(property.Name))
            {
                err($"key '{property.Name}' appears more than once.");
            }
        }

        return new JsonEntry(element, err);
    }

    public bool Has(string name)
        => _element.TryGetProperty(name, out var p) && p.ValueKind != JsonValueKind.Null;

    /// <summary>True when <see cref="Str"/> already reported this key's value kind, so a "missing" error would repeat it.</summary>
    public bool WasWrongKind(string name) => _wrongKind.Contains(name);

    /// <summary>The string value; null when the key is absent or null. Any other kind is reported. Read each key once.</summary>
    public string? Str(string name)
    {
        if (!_element.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (p.ValueKind == JsonValueKind.String)
        {
            return p.GetString();
        }

        _wrongKind.Add(name);
        _err($"'{name}' must be a string or null, not {p.ValueKind}.");
        return null;
    }
}
