using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SqlFlow.Core.Secrets;
using SqlFlow.Yaml;
using YamlDotNet.Core;

namespace SqlFlow.Cli;

/// <summary>
/// <c>sqlflow validate --stdio</c>: validate as a long-lived process an editor keeps beside a document while it is
/// written, so the loader's own word on a document is shown where it applies, as it is typed, rather than after a run.
/// The host and its modules are built once; each document is then validated exactly as <c>validate</c> validates a file
/// of an estate (<see cref="LocalInspectVerbs.ValidateDocument"/>), from the text the editor holds, saved or not, as the
/// file at its path.
/// <para>
/// One request per line on standard input, one answer per line on standard output, in order, until standard input ends.
/// Everything else the command line would write to standard output goes to standard error in this mode, so a line on
/// standard output is always an answer:
/// </para>
/// <code>
/// {"id":1,"path":"C:/estate/flows/orders.flow.yaml","text":"name: Orders\n..."}
/// {"id":1,"problems":[{"severity":"error","message":"'export.size' must be at least 1, got 0."}]}
/// </code>
/// <para>
/// A problem is the loader's sentence without the document's path it starts with (the editor shows the document
/// already), redacted as every error shown is. <c>line</c> and <c>column</c> (from 1) are given when the loader knows the
/// place, which it does for a YAML error; otherwise the sentence names the node by its path. A request that cannot be
/// read is answered with <c>error</c> and no problems.
/// </para>
/// </summary>
internal static partial class ValidateServe
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>What the loader says about a document.</summary>
    /// <param name="Severity"><c>error</c> for a refusal, <c>warning</c> for what loading warns of without refusing.</param>
    /// <param name="Message">The loader's sentence.</param>
    /// <param name="Line">The line it is about, from 1, when the loader knows it.</param>
    /// <param name="Column">The column on that line, from 1.</param>
    internal sealed record CheckProblem(string Severity, string Message, long? Line = null, long? Column = null);

    /// <summary>The answer to one request.</summary>
    internal sealed record CheckAnswer(ulong Id, IReadOnlyList<CheckProblem>? Problems = null, string? Error = null);

    /// <summary>Answers each request read from <paramref name="input"/> on <paramref name="output"/> until the input
    /// ends. Returns the process exit code: 0, since a document that is refused is an answer, not a failure.</summary>
    public static async Task<int> ServeAsync(YamlDocumentLoader documents, TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (await input.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            await output.WriteLineAsync(Answer(documents, line).AsMemory(), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>The answer line to one request line.</summary>
    internal static string Answer(YamlDocumentLoader documents, string line)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(line);

        ulong id = 0;
        string? path = null;
        string? text = null;
        try
        {
            using var request = JsonDocument.Parse(line);
            var root = request.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.Number && idValue.TryGetUInt64(out var parsed))
                {
                    id = parsed;
                }

                path = root.TryGetProperty("path", out var pathValue) && pathValue.ValueKind == JsonValueKind.String ? pathValue.GetString() : null;
                text = root.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String ? textValue.GetString() : null;
            }
        }
        catch (JsonException ex)
        {
            return Serialize(new CheckAnswer(id, Error: $"the request is not JSON: {ex.Message}"));
        }

        if (string.IsNullOrWhiteSpace(path) || text is null)
        {
            return Serialize(new CheckAnswer(
                id, Error: "a request gives the document's path and its text: {\"id\": 1, \"path\": \"<file>\", \"text\": \"<document>\"}"));
        }

        return Serialize(new CheckAnswer(id, Problems: Check(documents, path, text)));
    }

    /// <summary>What the loader says about <paramref name="text"/> as the document at <paramref name="path"/>.</summary>
    internal static IReadOnlyList<CheckProblem> Check(YamlDocumentLoader documents, string path, string text)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(text);

        LocalInspectVerbs.DocumentVerdict verdict;
#pragma warning disable CA1031 // A long-lived checker answers for every document: a defect one document meets in a loader must not end the editor's checks of every other, and the editor shows it on the document instead.
        try
        {
            verdict = LocalInspectVerbs.ValidateDocument(documents, path, path, text);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return
            [
                new CheckProblem(
                    "error",
                    $"The loader stopped on an error of its own while reading this document, so it cannot say whether the document is valid ({ex.GetType().Name}): {SecretHygiene.RedactedMessage(ex)}"),
            ];
        }
#pragma warning restore CA1031

        var problems = new List<CheckProblem>();
        if (verdict.Refusal is { } refusal)
        {
            var sentence = WithCause(Sentence(refusal.Message, path), refusal);
            var (line, column) = PlaceOf(refusal) ?? PlaceIn(sentence) ?? (null, null);
            problems.Add(new CheckProblem("error", sentence, line, column));
        }
        else
        {
            problems.AddRange(verdict.Problems.Select(problem => Problem("error", Sentence(problem, path))));
        }

        problems.AddRange(verdict.Warnings.Select(warning => Problem("warning", Sentence(warning, path))));
        return problems;
    }

    private static CheckProblem Problem(string severity, string sentence)
    {
        var (line, column) = PlaceIn(sentence) ?? (null, null);
        return new CheckProblem(severity, sentence, line, column);
    }

    /// <summary>The loader's sentence without what the editor shows already, redacted: the marker a warning starts with on
    /// a terminal (<c>WARN  </c>), and the document's path.</summary>
    private static string Sentence(string message, string path)
    {
        var sentence = message.StartsWith("WARN ", StringComparison.Ordinal) ? message[5..].TrimStart() : message;
        var prefix = path + ": ";
        if (sentence.StartsWith(prefix, StringComparison.Ordinal))
        {
            sentence = sentence[prefix.Length..];
        }

        return SecretHygiene.RedactedMessage(sentence);
    }

    /// <summary>
    /// The sentence with the reason under it when the sentence does not give it: a YAML library's refusal of a value reads
    /// "Exception during deserialization", and why (the text is not a number, say) is the innermost exception's message.
    /// </summary>
    private static string WithCause(string sentence, Exception refusal)
    {
        var innermost = refusal;
        while (innermost.InnerException is not null)
        {
            innermost = innermost.InnerException;
        }

        var cause = innermost.Message.Trim();
        if (ReferenceEquals(innermost, refusal) || cause.Length == 0 || sentence.Contains(cause, StringComparison.Ordinal))
        {
            return sentence;
        }

        return $"{sentence.TrimEnd().TrimEnd('.')}: {SecretHygiene.RedactedMessage(cause)}";
    }

    /// <summary>Where in the text a refusal is, when the loader knows: the start of the node the outermost YAML error in
    /// the chain is about.</summary>
    private static (long? Line, long? Column)? PlaceOf(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is YamlException yaml && yaml.Start.Line > 0)
            {
                return (yaml.Start.Line, Math.Max(1, yaml.Start.Column));
            }
        }

        return null;
    }

    /// <summary>The place a sentence gives in words, as a YAML library writes it into a message it passes on
    /// (<c>(at Line: 2, Col: 3, Idx: 13)</c>, <c>at line 51, column 19</c>).</summary>
    private static (long? Line, long? Column)? PlaceIn(string sentence)
    {
        var match = WrittenPlace().Match(sentence);
        return match.Success
               && long.TryParse(match.Groups["line"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var line)
               && long.TryParse(match.Groups["column"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var column)
               && line > 0
            ? (line, Math.Max(1, column))
            : null;
    }

    [GeneratedRegex(@"\b[Ll]ine:?\s+(?<line>\d+),\s+(?:[Cc]ol|column):?\s+(?<column>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex WrittenPlace();

    private static string Serialize(CheckAnswer answer) => JsonSerializer.Serialize(answer, Json);
}
