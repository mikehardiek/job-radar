using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace JobRadar.Screening.Eval;

/// <summary>
/// The eval's answer cache: a JSON lines file, private, beside the label file. Each line holds one <c>ok</c> answer of
/// an in-memory call, keyed by the SHA-256 of its kind, rule, model, prompt version and posting block, so a re-run after a
/// prompt change pays only for the requests whose prompt version changed. Appends one line per answer as it arrives.
/// </summary>
public sealed class EvalCache
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string path;
    private readonly Dictionary<string, string> answers;

    private EvalCache(string path, Dictionary<string, string> answers)
    {
        this.path = path;
        this.answers = answers;
    }

    /// <summary>The cache at <paramref name="path"/> (empty when the file does not exist); a bad line throws <see cref="FormatException"/> naming its line (the caller names the file).</summary>
    public static EvalCache Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (File.Exists(path))
        {
            var n = 0;
            foreach (var line in File.ReadLines(path))
            {
                n++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var key = doc.RootElement.GetProperty("key").GetString();
                    var text = doc.RootElement.GetProperty("text").GetString();
                    if (string.IsNullOrEmpty(key) || text is null) throw new FormatException("missing key or text");
                    answers[key] = text;
                }
                catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
                {
                    throw new FormatException($"line {n}: {e.Message}");
                }
            }
        }
        return new EvalCache(path, answers);
    }

    /// <summary>The lower-case hex SHA-256 of the request's key parts.</summary>
    public static string Key(string kind, string? rule, string model, string promptVersion, string evidence)
    {
        var text = string.Join("\n", kind, rule ?? "", model, promptVersion, evidence);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    public bool TryGet(string key, out string text) => answers.TryGetValue(key, out text!);

    /// <summary>Adds an answer and appends its line; a result that is not an answer with text is not cached.</summary>
    public void Append(string key, ModelRequest request, ModelResult result)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);
        if (result.Error is not null || result.Text is null || !ScreeningClassifier.IsAnswer(result)) return;
        answers[key] = result.Text;
        var line = JsonSerializer.Serialize(new { key, kind = request.Kind, text = result.Text }, Json);
        File.AppendAllText(path, line + "\n");
    }
}
