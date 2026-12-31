using System.Security.Cryptography;
using System.Text;

namespace JobRadar.Core.Text;

/// <summary>Hash of a description's normalized text, for exact change detection between copies of the same posting.</summary>
public static class DescriptionHash
{
    /// <summary>NFC, CRLF and CR to LF, every whitespace run collapsed to one space, trimmed.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Normalize(NormalizationForm.FormC).Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(s.Length);
        var pendingSpace = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace) sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>SHA-256 of the UTF-8 bytes of the normalized text, lowercase hex (64 characters).</summary>
    public static string Compute(string? text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(text))));
}
