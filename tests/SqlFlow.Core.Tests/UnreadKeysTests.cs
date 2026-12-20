using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Model;
using SqlFlow.Execution;
using SqlFlow.Orchestration;
using SqlFlow.Yaml;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// What a flow document says that the flow will not do: a key its loader reads past, and a setting another one leaves without
/// effect. The document still loads and runs, so it has to say so, on <c>validate</c> and on the run.
/// </summary>
public sealed class UnreadKeysTests
{
    private const string Ing = """
        flowType: ing
        name: orders
        connections:
          src: ${env:SRC}
          dwh: ${env:DWH}
        source:
          server: src
          object: db.pre.vOrders
        target:
          server: dwh
          object: dw.arc.Orders
        load:
          keyColumns: [OrderId]

        """;

    private static IReadOnlyList<string> Notices(string yaml) => YamlDocumentLoader.CreateDefault().Parse(yaml, "orders.flow.yaml").Notices;

    [Fact]
    public void A_document_whose_every_key_is_read_says_nothing()
    {
        Assert.Empty(Notices(Ing));
        Assert.Empty(Notices(Ing + "mode: manual\nlifecycle: production\nschedule:\n  cron: '0 6 * * *'\n  timezone: UTC\n"));
        Assert.Empty(Notices(Ing + "schedule: [nightly, hourly]\n"));
    }

    [Theory]
    [InlineData("matchKeys:\n  thresholdPercnt: 5\n", "line 15, column 3: 'matchKeys.thresholdPercnt' is not a key this flow reads, so it does nothing. Did you mean 'matchKeys.thresholdPercent'?")]
    [InlineData("matchkeys:\n  thresholdPercent: 5\n", "line 14, column 1: 'matchkeys' is not a key this flow reads, so it does nothing. Did you mean 'matchKeys'?")]
    [InlineData("incremental:\n  columns: [Id]\n  retry: 3\n", "line 16, column 3: 'incremental.retry' is not a key this flow reads, so it does nothing. Remove it, or correct its name.")]
    [InlineData("initLoad:\n  truncateBeforeLoad: true\n", "line 15, column 3: 'initLoad.truncateBeforeLoad' is not a key this flow reads, so it does nothing. 'target.truncateBeforeLoad' is: move it there if that is what was meant.")]
    [InlineData("schedule:\n  cron: '0 6 * * *'\n  timezon: UTC\n", "line 16, column 3: 'schedule.timezon' is not a key this flow reads, so it does nothing. Did you mean 'schedule.timezone'?")]
    [InlineData("assertions:\n  - name: rows\n    expression: SELECT 1\n    modee: manual\n", "line 17, column 5: 'assertions[].modee' is not a key this flow reads, so it does nothing. Did you mean 'assertions[].mode'?")]
    public void A_key_the_loader_reads_past_is_named_with_its_line_and_what_was_meant(string block, string expected)
        => Assert.Equal(expected, Assert.Single(Notices(Ing + block)));

    [Fact]
    public void A_key_of_the_other_endpoint_is_one_the_loader_reads_past()
        => Assert.Equal(
            "line 12, column 3: 'target.filter' is not a key this flow reads, so it does nothing. 'source.filter' is: move it there if that is what was meant.",
            Assert.Single(Notices(Ing.Replace("  object: dw.arc.Orders\n", "  object: dw.arc.Orders\n  filter: AND 1 = 1\n", StringComparison.Ordinal))));

    [Fact]
    public void Names_the_author_gives_are_never_taken_for_keys()
        => Assert.Empty(Notices("""
            name: landing
            source:
              type: csv
              location: ./data
              options:
                srcFile: "*.csv"
                anything: goes
            target:
              connection: ${env:DWH}
              schema: pre
              table: Orders
            schema:
              overrides:
                OrderId: { type: int }
            """));

    [Theory]
    [InlineData("skipInsertNew", "load.skipInsertNew")]
    [InlineData("skipUpdateExisting", "load.skipUpdateExisting")]
    public void A_skip_flag_under_a_history_is_said_to_do_nothing(string flag, string named)
    {
        var yaml = Ing + $"  {flag}: true\n";
        Assert.Empty(Notices(yaml));
        Assert.StartsWith($"'{named}' does nothing under 'versioning.scd2'", Assert.Single(Notices(yaml + "versioning:\n  scd2:\n    enabled: true\n")), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_load_passes_them_on_as_warnings()
    {
        var warnings = new List<string>();
        DocumentLoader.Load(YamlDocumentLoader.CreateDefault(), "orders.flow.yaml", Ing + "matchkeys: {}\n", warnings.Add);
        Assert.StartsWith("WARN  orders.flow.yaml: line 14, column 1: 'matchkeys' is not a key", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_says_them_first_as_warnings()
    {
        var live = new CollectingSink();
        var events = new DocumentExecutionOptions { EventSink = live, Notices = ["line 14, column 1: 'matchkeys' is not a key this flow reads"] }.CreateEventCollector();

        var record = Assert.Single(events.Records);
        Assert.Equal(("warning", DocumentExecutionOptions.NoticeStage), (record.Level, record.Step));
        Assert.Equal(FlowEventLevel.Warning, Assert.Single(live.Events).Level);
    }

    /// <summary>The samples are what an author copies, so a key one of them shows is a key its loader reads.</summary>
    [Fact]
    public void No_sample_shows_a_key_its_loader_reads_past()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SqlFlow.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var documents = YamlDocumentLoader.CreateDefault();
        var found = new List<string>();
        var read = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root.FullName, "samples"), "*.yaml", SearchOption.AllDirectories))
        {
            FlowDocument document;
            try
            {
                document = documents.LoadFile(file);
            }
            catch (Core.FlowValidationException)
            {
                // A library or a template beside the flows, which is no flow document.
                continue;
            }

            read++;
            found.AddRange(document.Notices.Select(n => $"{Path.GetRelativePath(root.FullName, file)}: {n}"));
        }

        Assert.True(read > 30, $"only {read} sample flows were read");
        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    private sealed class CollectingSink : IFlowEventSink
    {
        public List<FlowEvent> Events { get; } = [];

        public void Publish(FlowEvent flowEvent) => Events.Add(flowEvent);
    }
}
