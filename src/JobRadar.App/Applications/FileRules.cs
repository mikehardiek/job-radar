using System.IO.Compression;
using System.Text;

namespace JobRadar.App.Applications;

/// <summary>The rules for a file attached to an application: a real PDF or DOCX, or UTF-8 plain text (.txt or .md), at most 10 MB.</summary>
public static class FileRules
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const string PdfType = "application/pdf";
    public const string DocxType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public const string TextType = "text/plain; charset=utf-8";
    public const string MarkdownType = "text/markdown; charset=utf-8";

    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] DocumentEntry = "word/document.xml"u8.ToArray();

    /// <summary>The content type for an accepted file name, or null when the extension is not allowed.</summary>
    public static string? ContentTypeOf(string fileName) => Path.GetExtension(fileName ?? "").ToLowerInvariant() switch
    {
        ".pdf" => PdfType,
        ".docx" => DocxType,
        ".txt" => TextType,
        ".md" => MarkdownType,
        _ => null,
    };

    /// <summary>
    /// Null when the file is acceptable, else the reason. <paramref name="head"/> is the start of the content (all of it when
    /// <paramref name="size"/> equals its length, which is how the service calls it); the DOCX check opens the archive when it has all of it.
    /// </summary>
    public static string? Check(string fileName, ReadOnlySpan<byte> head, long size)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "The file needs a name.";
        if (size <= 0) return "The file is empty.";
        if (size > MaxBytes) return "The file is larger than 10 MB.";
        switch (ContentTypeOf(fileName))
        {
            case PdfType:
                return head.StartsWith(PdfMagic) ? null : "The file is not a PDF.";
            case DocxType:
                if (!head.StartsWith(ZipMagic)) return "The file is not a Word document.";
                return HasDocumentEntry(head, size) ? null : "The file is not a Word document.";
            case TextType:
            case MarkdownType:
                return IsUtf8Text(head) ? null : "The file is not UTF-8 text; save it as UTF-8 and try again.";
            default:
                return "Only PDF, DOCX, TXT and MD files can be attached.";
        }
    }

    private static bool IsUtf8Text(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(Utf8Bom)) head = head[Utf8Bom.Length..];
        if (head.IndexOf((byte)0) >= 0) return false;
        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(head);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool HasDocumentEntry(ReadOnlySpan<byte> head, long size)
    {
        if (head.Length < size) return head.IndexOf(DocumentEntry) >= 0;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(head.ToArray()), ZipArchiveMode.Read);
            return zip.GetEntry("word/document.xml") is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
