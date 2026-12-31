using System.IO.Compression;
using System.Text;

namespace JobRadar.Data;

/// <summary>
/// Description text compressed in C# exactly as SQL Server's <c>COMPRESS(nvarchar)</c> does: GZip over the
/// UTF-16LE bytes. So <c>CAST(DECOMPRESS(x) AS nvarchar(max))</c> reads it back, descriptions are staged
/// already compressed (varbinary), and stage B never runs COMPRESS inside its transaction.
/// </summary>
public static class DescriptionCompression
{
    public static byte[] Compress(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(Encoding.Unicode.GetBytes(text));
        }

        return output.ToArray();
    }

    public static string Decompress(byte[] compressed)
    {
        ArgumentNullException.ThrowIfNull(compressed);
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var bytes = new MemoryStream();
        gzip.CopyTo(bytes);
        return Encoding.Unicode.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
    }
}
