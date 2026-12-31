using System.IO.Compression;
using System.Text;
using JobRadar.App.Applications;

namespace JobRadar.Tests.App;

/// <summary>Minimal valid files built in memory for the file rules and the service tests.</summary>
internal static class TestFiles
{
    public static byte[] Pdf(int extra = 0)
    {
        var body = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");
        var all = new byte[body.Length + extra];
        body.CopyTo(all, 0);
        Array.Fill(all, (byte)' ', body.Length, extra);
        return all;
    }

    public static byte[] Docx(string entry = "word/document.xml")
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry(entry);
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body/></w:document>");
        }
        return ms.ToArray();
    }
}

public sealed class FileRulesTests
{
    [Fact]
    public void A_pdf_and_a_docx_pass()
    {
        var pdf = TestFiles.Pdf();
        var docx = TestFiles.Docx();
        Assert.Null(FileRules.Check("resume.pdf", pdf, pdf.Length));
        Assert.Null(FileRules.Check("Resume.DOCX", docx, docx.Length));
    }

    [Fact]
    public void Over_10_mb_is_rejected()
    {
        var pdf = TestFiles.Pdf();
        Assert.NotNull(FileRules.Check("big.pdf", pdf, FileRules.MaxBytes + 1));
        Assert.Null(FileRules.Check("edge.pdf", pdf, FileRules.MaxBytes));
    }

    [Fact]
    public void Empty_is_rejected()
    {
        Assert.NotNull(FileRules.Check("a.pdf", [], 0));
    }

    [Fact]
    public void A_renamed_non_pdf_is_rejected()
    {
        var text = Encoding.ASCII.GetBytes("just some text");
        var docx = TestFiles.Docx();
        Assert.NotNull(FileRules.Check("notes.pdf", text, text.Length));
        Assert.NotNull(FileRules.Check("doc.pdf", docx, docx.Length));
    }

    [Fact]
    public void A_zip_without_word_document_is_rejected()
    {
        var zip = TestFiles.Docx("other/file.xml");
        Assert.NotNull(FileRules.Check("x.docx", zip, zip.Length));
        var text = Encoding.ASCII.GetBytes("PK not really");
        Assert.NotNull(FileRules.Check("y.docx", text, text.Length));
    }

    [Fact]
    public void Other_extensions_are_rejected()
    {
        var pdf = TestFiles.Pdf();
        Assert.NotNull(FileRules.Check("run.exe", pdf, pdf.Length));
        Assert.NotNull(FileRules.Check("noext", pdf, pdf.Length));
    }

    [Fact]
    public void Text_and_markdown_names_map_to_utf8_text_types()
    {
        Assert.Equal(FileRules.TextType, FileRules.ContentTypeOf("a.TXT"));
        Assert.Equal(FileRules.MarkdownType, FileRules.ContentTypeOf("b.md"));
        Assert.Equal("text/plain; charset=utf-8", FileRules.TextType);
        Assert.Equal("text/markdown; charset=utf-8", FileRules.MarkdownType);
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("b.md")]
    public void Valid_utf8_text_is_accepted_with_or_without_bom(string name)
    {
        var plain = "Hello é"u8.ToArray();
        var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(plain).ToArray();
        Assert.Null(FileRules.Check(name, plain, plain.Length));
        Assert.Null(FileRules.Check(name, bom, bom.Length));
    }

    [Fact]
    public void Non_utf8_or_nul_text_is_refused()
    {
        const string message = "The file is not UTF-8 text; save it as UTF-8 and try again.";
        byte[] cp1252 = [0x93, 0x68, 0x69, 0x94];
        var utf16 = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("hi")).ToArray();
        var nul = "a\0b"u8.ToArray();
        Assert.Equal(message, FileRules.Check("a.txt", cp1252, cp1252.Length));
        Assert.Equal(message, FileRules.Check("a.md", utf16, utf16.Length));
        Assert.Equal(message, FileRules.Check("a.txt", nul, nul.Length));
    }

    [Fact]
    public void Other_types_are_refused_with_the_full_list()
    {
        var text = "hi"u8.ToArray();
        Assert.Equal("Only PDF, DOCX, TXT and MD files can be attached.", FileRules.Check("a.rtf", text, text.Length));
    }
}
