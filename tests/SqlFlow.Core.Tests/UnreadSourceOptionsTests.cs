using System.Text.Json;
using SqlFlow.Core.Model;
using SqlFlow.DuckDb;
using SqlFlow.Execution;
using SqlFlow.Sources;
using SqlFlow.Yaml;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// An option under a file flow's <c>source.options</c> that its reader does not read. The options bind as free text, so a
/// misspelled one was dropped without a word and the file was read another way than the flow says. The flow still runs, and
/// says so, as it does for a key of its own.
/// </summary>
public sealed class UnreadSourceOptionsTests
{
    private static IReadOnlyList<string> Notices(string type, params string[] options)
        => DocumentLoader.Load(YamlDocumentLoader.CreateDefault(), "orders.flow.yaml", $$"""
            name: orders
            source:
              type: {{type}}
              location: /data/orders
              options:
            {{string.Join('\n', options.Select(o => "    " + o))}}
            target:
              connection: ${env:DWH}
              schema: pre
              table: Orders
            """).Notices;

    [Theory]
    [InlineData("csv", "delimeter: ';'", "'source.options.delimeter' is not an option the csv reader reads here, so it does nothing. Did you mean 'delimiter'?")]
    [InlineData("json", "somethingElse: 1", "'source.options.somethingElse' is not an option the json reader reads here, so it does nothing. Remove it, or correct its name.")]
    [InlineData("xls", "sheetNme: Sheet1", "'source.options.sheetNme' is not an option the xls reader reads here, so it does nothing. Did you mean 'sheetName'?")]
    [InlineData("xml", "initFromFileDat: 2026-01-01", "'source.options.initFromFileDat' is not an option the xml reader reads here, so it does nothing. Did you mean 'initFromFileDate'?")]
    [InlineData("parquet", "srcFle: '*.parquet'", "'source.options.srcFle' is not an option the parquet reader reads here, so it does nothing. Did you mean 'srcFile'?")]
    [InlineData("duckdb", "unionByNme: true", "'source.options.unionByNme' is not an option the duckdb reader reads here, so it does nothing. Did you mean 'unionByName'?")]
    [InlineData("delta", "deltaVersoin: 3", "'source.options.deltaVersoin' is not an option the delta reader reads here, so it does nothing. Did you mean 'deltaVersion'?")]
    public void An_option_the_reader_does_not_read_is_named_with_its_line_and_what_was_meant(string type, string option, string expected)
        => Assert.Equal("line 6, column 5: " + expected, Assert.Single(Notices(type, option)));

    [Theory]
    [InlineData("csv", "maxRows: ten", "'source.options.maxRows' is 'ten', which is not a whole number, so the csv reader goes by its default.")]
    [InlineData("csv", "header: yes", "'source.options.header' is 'yes', which is not true or false, so the csv reader goes by its default.")]
    [InlineData("json", "searchSubDirectories: 1", "'source.options.searchSubDirectories' is '1', which is not true or false, so the json reader goes by its default.")]
    [InlineData("duckdb", "unionByName: on", "'source.options.unionByName' is 'on', which is not true or false, so the duckdb reader goes by its default.")]
    public void An_option_whose_value_the_reader_cannot_read_says_what_it_wants(string type, string option, string expected)
        => Assert.Equal("line 6, column 5: " + expected, Assert.Single(Notices(type, option)));

    [Theory]
    [InlineData("csv", "maxRows: 10", "header: True", "trim: 'false'", "srcDeleteIngested:")] // one left blank is one not set
    [InlineData("duckdb", "unionByName: true", "hivePartitioning: False")]
    public void An_option_whose_value_reads_says_nothing(string type, params string[] options)
        => Assert.Empty(Notices(type, options));

    [Fact]
    public void Each_unread_option_is_its_own_notice_and_the_others_are_left_alone()
        => Assert.Collection(
            Notices("csv", "srcFile: '*.csv'", "delimter: ';'", "quoteing: x"),
            first => Assert.StartsWith("line 7, column 5: 'source.options.delimter'", first, StringComparison.Ordinal),
            second => Assert.StartsWith("line 8, column 5: 'source.options.quoteing'", second, StringComparison.Ordinal));

    [Theory]
    [InlineData("csv", "srcFile: '*.csv'", "DELIMITER: ';'", "initFromFileDate: 2026-01-01", "defaultColDataType: varchar(50)")] // whatever the case
    [InlineData("csv", "fileDate.from: name", @"fileDate.pattern: '_(?<year>\d{4})(?<month>\d{2})(?<day>\d{2})'")]
    [InlineData("duckdb", "query: SELECT 1", "extensions: httpfs", "defaultColDataType: varchar(50)")]
    [InlineData("made-up", "anything: goes")] // a reader a host registers knows its own
    public void An_option_the_reader_reads_says_nothing(string type, params string[] options)
        => Assert.Empty(Notices(type, options));

    [Fact]
    public void An_option_read_only_beside_another_is_named_where_the_other_is_missing()
    {
        // fileDate.pattern is asked for only once fileDate.from says where the date is, so alone it does nothing.
        var notice = Assert.Single(Notices("csv", @"fileDate.pattern: '_(?<year>\d{4})'"));

        Assert.Contains("'source.options.fileDate.pattern' is not an option the csv reader reads here", notice, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_option_the_census_lists_is_one_a_reader_reads()
    {
        using var census = JsonDocument.Parse(File.ReadAllText(Census()));
        var listed = census.RootElement.GetProperty("keys").EnumerateArray()
            .Select(k => k.GetProperty("path").GetString()!)
            .Where(p => p.StartsWith("source.options", StringComparison.Ordinal) && p != "source.options")
            .Select(p => p["source.options".Length..].Trim('.', '[', ']', '"'))
            .ToList();
        var read = new[] { "csv", "xls", "json", "xml", "parquet" }
            .SelectMany(type => SourceOptionNames.Of(new SourceSpec
            {
                Type = type,
                Options = new Dictionary<string, string?> { ["fileDate.from"] = "path", ["fileDate.pattern"] = @"(?<year>\d{4})" },
            })!)
            .Concat(DuckDbOptionNames.All)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // What is left is what the Dataverse reader reads, which refuses an option it does not know, and what the engine writes.
        Assert.Equal(
            [
                "apiVersion", "authorityHost", "clientId", "clientSecret", "excludeColumns", "formattedValues", "incrementalOrderColumn",
                "maxAttempts", "maxPageMegabytes", "maxRetryDelaySeconds", "pageSize", "table", "tenantId", "timeoutSeconds",
            ],
            listed.Where(o => !read.Contains(o)).Order(StringComparer.Ordinal));
    }

    // From the test's output folder, since a CI build does not keep the path of its sources.
    private static string Census()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "reference", "flow", "keys.json"));

    [Fact]
    public void A_source_no_file_reader_reads_or_whose_options_the_reader_refuses_is_left_to_its_reader()
    {
        Assert.Null(SourceOptionNames.Of(new SourceSpec { Type = "dataverse" }));
        Assert.Null(SourceOptionNames.Of(new SourceSpec
        {
            Type = "csv",
            Options = new Dictionary<string, string?> { ["fileDate.from"] = "nowhere" },
        }));
    }
}
