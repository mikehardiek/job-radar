using System.Security.Cryptography;
using JobRadar.Core.Text;

namespace JobRadar.Tests.Text;

public sealed class DescriptionSignalsTests
{
    private static string Words(int seed, int count)
    {
        var rng = new Random(seed);
        return string.Join(' ', Enumerable.Range(0, count).Select(_ => "w" + rng.Next(5000)));
    }

    private static string Replace(string text, int start, int length, string tag)
    {
        var words = text.Split(' ');
        for (var i = start; i < start + length; i++) words[i] = $"{tag}{i}";
        return string.Join(' ', words);
    }

    [Fact]
    public void Normalization_ignores_line_endings_whitespace_and_unicode_form()
    {
        var a = "Café  team\r\nBuild   things.\n\n";
        var b = " Café team Build things. ";
        Assert.Equal(DescriptionHash.Normalize(a), DescriptionHash.Normalize(b));
        Assert.Equal(DescriptionHash.Compute(a), DescriptionHash.Compute(b));
        Assert.Equal(64, DescriptionHash.Compute(a).Length);
        Assert.NotEqual(DescriptionHash.Compute(a), DescriptionHash.Compute(a + "x"));
    }

    [Fact]
    public void Identical_texts_have_jaccard_one()
    {
        var s = MinHash.Compute(Words(1, 800))!;
        Assert.Equal(1.0, MinHash.Jaccard(s, MinHash.Compute(Words(1, 800))!));
    }

    [Fact]
    public void One_contiguous_replaced_span_stays_similar()
    {
        var text = Words(2, 800);
        var j = MinHash.Jaccard(MinHash.Compute(text)!, MinHash.Compute(Replace(text, 300, 20, "x"))!);
        Assert.InRange(j, 0.90, 1.0);
    }

    [Fact]
    public void Two_separate_replaced_spans_are_less_similar()
    {
        // The estimator is unbiased (mean 0.890 over 20 seeds against a true 0.886), with a spread of about 0.03.
        var text = Words(10, 800);
        var edited = Replace(Replace(text, 200, 20, "x"), 550, 20, "y");
        var j = MinHash.Jaccard(MinHash.Compute(text)!, MinHash.Compute(edited)!);
        Assert.InRange(j, 0.80, 0.92);
    }

    [Fact]
    public void Unrelated_texts_are_dissimilar()
    {
        var j = MinHash.Jaccard(MinHash.Compute(Words(4, 800))!, MinHash.Compute(Words(5, 800))!);
        Assert.True(j < 0.2, $"jaccard {j}");
    }

    [Fact]
    public void Unicode_form_does_not_change_the_signature()
    {
        var nfc = string.Join(' ', Enumerable.Range(0, 60).Select(i => "café" + i));
        var nfd = nfc.Normalize(System.Text.NormalizationForm.FormD);
        Assert.NotEqual(nfc, nfd);
        Assert.Equal(MinHash.Compute(nfc), MinHash.Compute(nfd));
    }

    [Fact]
    public void Short_texts_have_no_signature()
    {
        Assert.Null(MinHash.Compute(Words(6, 30)));
        Assert.Null(MinHash.Compute(Words(6, MinHash.MinWords - 1)));
        Assert.Null(MinHash.Compute(""));
        Assert.NotNull(MinHash.Compute(Words(6, MinHash.MinWords)));
    }

    [Fact]
    public void Signature_bytes_are_deterministic_and_round_trip()
    {
        var text = string.Join(' ', Enumerable.Range(0, 60).Select(i => "word" + i));
        var signature = MinHash.Compute(text)!;
        var bytes = MinHash.ToBytes(signature);
        Assert.Equal(MinHash.ByteLength, bytes.Length);
        Assert.Equal(signature, MinHash.FromBytes(bytes));
        Assert.Equal(ExpectedFirst, signature.Take(4).ToArray());
        Assert.Equal(ExpectedSha, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        // Case and punctuation do not matter; the words do.
        Assert.Equal(signature, MinHash.Compute(text.ToUpperInvariant().Replace(" ", ",  ")));
    }

    private static readonly uint[] ExpectedFirst = [41958801, 64050431, 149838507, 14874874];
    private const string ExpectedSha = "b7a570a9ba4213cef399d5ba88fd3519fd63ba1a4459e293bf9091123080bd7d";

    [Fact]
    public void Remote_phrase_matches_whole_phrases_only()
    {
        string[] phrases = ["work from home", "fully remote"];
        Assert.True(RemoteSignals.DescriptionHasRemotePhrase("You may Work   From\nHOME on Fridays.", phrases));
        Assert.False(RemoteSignals.DescriptionHasRemotePhrase("We build distributed systems.", phrases));
        Assert.False(RemoteSignals.DescriptionHasRemotePhrase("Remote is not enough; work from homeland.", phrases));
        Assert.False(RemoteSignals.DescriptionHasRemotePhrase("anything", []));
    }

    [Fact]
    public void Lexicon_hash_depends_on_the_phrases_not_their_order_or_case()
    {
        Assert.Equal(RemoteSignals.LexiconHash(["work from home", "fully remote"]), RemoteSignals.LexiconHash(["Fully Remote", "work  from home"]));
        Assert.NotEqual(RemoteSignals.LexiconHash(["work from home"]), RemoteSignals.LexiconHash(["work from home", "fully remote"]));
        Assert.Equal(64, RemoteSignals.LexiconHash(["work from home"]).Length);
    }
}
