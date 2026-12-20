using System.Text.Json;
using SqlFlow.Cli;
using SqlFlow.Yaml;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// <c>sqlflow validate --stdio</c>, the loader's checks an editor keeps running beside a document: each request line is
/// answered with what <c>validate</c> says of the text at that path, in one line, without the path the loader's sentence
/// starts with, at the place the loader knows. Driven in memory through the built-in loaders, so it needs no process.
/// </summary>
public sealed class ValidateServeTests
{
    private const string Path = "C:/estate/flows/orders.flow.yaml";

    private const string Flow = """
        name: Orders
        source:
          type: csv
          location: ./data
        target:
          connection: ${env:DWH}
          schema: dbo
          table: Orders

        """;

    private static readonly YamlDocumentLoader Documents = YamlDocumentLoader.CreateDefault(companions: [new ProbeMappingKind(), new FailingMappingKind()]);

    private static ValidateServe.CheckProblem Single(string text, string path = Path)
        => Assert.Single(ValidateServe.Check(Documents, path, text.ReplaceLineEndings("\n")));

    [Fact]
    public void A_valid_document_has_nothing_to_say()
        => Assert.Empty(ValidateServe.Check(Documents, Path, Flow.ReplaceLineEndings("\n")));

    [Fact]
    public void A_value_the_loader_cannot_convert_is_refused_at_its_place_with_the_reason()
    {
        var problem = Single(Flow + "load:\n  batchSize: lots\n");

        Assert.Equal("error", problem.Severity);
        Assert.Equal((10L, 14L), (problem.Line, problem.Column));
        Assert.Contains("Exception during deserialization", problem.Message, StringComparison.Ordinal);
        Assert.Contains("'lots'", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refusal_reads_without_the_documents_path_and_names_what_it_refuses()
    {
        var problem = Single(Flow[..Flow.IndexOf("target:", StringComparison.Ordinal)]);

        Assert.Equal("'target' is required.", problem.Message);
        Assert.Null(problem.Line);
    }

    [Fact]
    public void A_credential_written_into_the_document_is_a_warning_without_the_credential()
    {
        var problem = Single(Flow.Replace("${env:DWH}", "\"Server=db;User ID=loader;Password=Hunter2x\"", StringComparison.Ordinal));

        Assert.Equal("warning", problem.Severity);
        Assert.StartsWith("connection 'target' embeds a credential", problem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Hunter2x", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_the_loader_reads_past_is_a_warning_at_its_place()
    {
        var problem = Single(Flow + "load:\n  batchsize: 10\n");

        Assert.Equal(("warning", 10L, 3L), (problem.Severity, problem.Line, problem.Column));
        Assert.Contains("Did you mean 'load.batchSize'?", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_schedule_library_is_read_on_its_own_terms_and_its_place_is_taken_from_the_words()
    {
        var problem = Single("schedules:\n  - name: nightly\n", "C:/estate/schedules.yaml");

        Assert.Equal("error", problem.Severity);
        Assert.Equal((2L, 3L), (problem.Line, problem.Column));
    }

    [Fact]
    public void A_subscriber_library_is_not_read_so_it_has_nothing_to_say()
        => Assert.Empty(ValidateServe.Check(Documents, "C:/estate/subscribers.yaml", "subscribers:\n  - not: what the loader reads\n"));

    [Fact]
    public void A_companion_document_is_checked_under_its_document_type()
    {
        Assert.Empty(ValidateServe.Check(Documents, "C:/estate/mappings/Well.yaml", "documentType: probe-mapping\nname: Well\n"));
        Assert.Equal("a probe mapping requires a 'name'.", Single("documentType: probe-mapping\n", "C:/estate/mappings/Well.yaml").Message);
    }

    [Fact]
    public void A_loader_that_fails_on_its_own_says_so_on_the_document_and_the_next_document_is_still_answered()
    {
        var problem = Single("documentType: failing-mapping\nname: Well\n", "C:/estate/mappings/Well.yaml");

        Assert.Equal("error", problem.Severity);
        Assert.StartsWith("The loader stopped on an error of its own", problem.Message, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", problem.Message, StringComparison.Ordinal);
        Assert.Empty(ValidateServe.Check(Documents, Path, Flow.ReplaceLineEndings("\n")));
    }

    [Fact]
    public async Task Each_request_line_is_answered_on_one_line_in_order_until_the_input_ends()
    {
        var requests = string.Join(
            "\n",
            JsonSerializer.Serialize(new { id = 7, path = Path, text = Flow.ReplaceLineEndings("\n") }),
            "",
            JsonSerializer.Serialize(new { id = 8, path = Path, text = Flow.ReplaceLineEndings("\n") + "load:\n  batchSize: lots\n" }),
            "not json",
            JsonSerializer.Serialize(new { id = 9, path = Path }));
        using var input = new StringReader(requests + "\n");
        await using var output = new StringWriter { NewLine = "\n" };

        var exit = await ValidateServe.ServeAsync(Documents, input, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var answers = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement).ToList();
        Assert.Equal([7UL, 8UL, 0UL, 9UL], answers.Select(a => a.GetProperty("id").GetUInt64()));
        Assert.Equal(0, answers[0].GetProperty("problems").GetArrayLength());
        var refused = answers[1].GetProperty("problems")[0];
        Assert.Equal("error", refused.GetProperty("severity").GetString());
        Assert.Equal(10, refused.GetProperty("line").GetInt32());
        Assert.StartsWith("the request is not JSON", answers[2].GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("a request gives the document's path and its text", answers[3].GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(answers[0].TryGetProperty("error", out _), "an answer leaves out what it does not hold");
    }

    /// <summary>A companion kind whose parser has a defect of its own: it throws what no loader should.</summary>
    private sealed class FailingMappingKind : ICompanionDocumentKind
    {
        public string DocumentType => "failing-mapping";

        public string Description => "a test-only mapping whose parser fails";

        public string ParseCompanion(string yaml, string source) => throw new InvalidOperationException("the parser met a state it never expects");
    }
}
