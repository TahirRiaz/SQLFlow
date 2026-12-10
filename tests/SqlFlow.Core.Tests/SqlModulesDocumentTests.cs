using System.Text;
using SqlFlow.Core;
using SqlFlow.Core.SqlModules;
using SqlFlow.Execution;
using SqlFlow.Yaml;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// A flow's <c>sqlModules:</c> list: the loaders of the three kinds that read it map it the same way and refuse a path
/// that would not travel with the flow, and the document load that runs or validates a flow reads every file beside the
/// document, so a file a run would refuse is refused by validate first.
/// </summary>
public sealed class SqlModulesDocumentTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sqlflow-sqlmodules-" + Guid.NewGuid().ToString("N"));

    public SqlModulesDocumentTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private const string FileFlow = """
        name: orders
        schedule:
          cron: "0 6 * * *"
        source:
          type: csv
          location: ./data/orders.csv
        target:
          connection: ${env:DW}
          schema: dbo
          table: Orders
        sqlModules:
          - sql/dbo.usp_Before.sql
        preProcess:
          - "EXEC dbo.usp_Before"
        """;

    private const string IngestionFlow = """
        flowType: ing
        name: orders-ing
        connections:
          erp: ${env:SRC}
          dwh: ${env:DW}
        source:
          server: erp
          object: Erp.dbo.Orders
        target:
          server: dwh
          object: DW.raw.Orders
        load:
          keyColumns: [OrderID]
        sqlModules:
          - sql/raw.usp_Before.sql
          - sql\raw.v_Orders.sql
        """;

    private const string StoredProcedureFlow = """
        flowType: sp
        name: refresh
        connections:
          dwh: ${env:DW}
        sqlModules:
          - ./sql/dbo.usp_Refresh.sql
        procedure:
          server: dwh
          object: DW.dbo.usp_Refresh
        """;

    private static readonly YamlDocumentLoader Documents = YamlDocumentLoader.CreateDefault([], []);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void The_three_kinds_that_read_it_map_the_list_with_forward_slashes()
    {
        var file = Assert.IsType<FileFlowDocument>(Documents.Parse(FileFlow, "flow.yaml"));
        var ingestion = Assert.IsType<IngestionFlowDocument>(Documents.Parse(IngestionFlow, "flow.yaml"));
        var procedure = Assert.IsType<StoredProcedureFlowDocument>(Documents.Parse(StoredProcedureFlow, "flow.yaml"));

        Assert.Equal(new[] { "sql/dbo.usp_Before.sql" }, file.SqlModules.Select(m => m.Path));
        Assert.Equal(new[] { "sql/raw.usp_Before.sql", "sql/raw.v_Orders.sql" }, ingestion.SqlModules.Select(m => m.Path));
        Assert.Equal(new[] { "sql/dbo.usp_Refresh.sql" }, procedure.SqlModules.Select(m => m.Path));
        Assert.All(file.SqlModules.Concat(ingestion.SqlModules).Concat(procedure.SqlModules), m => Assert.Null(m.Module));
    }

    [Fact]
    public void A_flow_without_the_key_lists_no_modules()
        => Assert.Empty(Documents.Parse(FileFlow.Replace("sqlModules:\n  - sql/dbo.usp_Before.sql\n", string.Empty, StringComparison.Ordinal), "flow.yaml").SqlModules);

    [Theory]
    [InlineData("\"\"", "'sqlModules[0]' is blank")]
    [InlineData("C:/sql/x.sql", "must be a path relative to the document's folder and inside it")]
    [InlineData("/sql/x.sql", "must be a path relative to the document's folder and inside it")]
    [InlineData("../shared/x.sql", "must be a path relative to the document's folder and inside it")]
    [InlineData("sql/../../x.sql", "must be a path relative to the document's folder and inside it")]
    [InlineData("https://example.com/x.sql", "must be a path relative to the document's folder and inside it")]
    [InlineData("${env:SQL_DIR}/x.sql", "must be a path relative to the document's folder and inside it")]
    [InlineData("sql/x.txt", "which does not name a .sql file")]
    [InlineData(".sql", "which does not name a .sql file")]
    public void A_path_that_would_not_travel_with_the_flow_is_refused(string entry, string reason)
    {
        var yaml = StoredProcedureFlow.Replace("  - ./sql/dbo.usp_Refresh.sql", "  - " + entry, StringComparison.Ordinal);

        var ex = Assert.Throws<FlowValidationException>(() => Documents.Parse(yaml, "flow.yaml"));
        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_listed_twice_is_refused()
    {
        var yaml = StoredProcedureFlow.Replace("  - ./sql/dbo.usp_Refresh.sql", "  - sql/dbo.usp_Refresh.sql\n  - SQL\\dbo.usp_Refresh.sql", StringComparison.Ordinal);

        var ex = Assert.Throws<FlowValidationException>(() => Documents.Parse(yaml, "flow.yaml"));
        Assert.Contains("lists 'SQL\\dbo.usp_Refresh.sql' more than once", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Loading_a_document_reads_every_module_beside_it_and_keeps_its_schedule()
    {
        var flowFile = Write("orders.flow.yaml", FileFlow);
        Write("sql/dbo.usp_Before.sql", "CREATE PROCEDURE dbo.usp_Before AS SELECT 1;\n");

        var document = Assert.IsType<FileFlowDocument>(DocumentLoader.Load(Documents, flowFile));

        var module = Assert.Single(SqlModuleFile.Loaded(document.Flow.SqlModules));
        Assert.Equal("[dbo].[usp_Before]", module.QualifiedName);
        Assert.Equal("sql/dbo.usp_Before.sql", module.File);
        Assert.NotNull(document.Schedule);
        Assert.Equal(Path.Combine(_folder, "data", "orders.csv"), document.Flow.Source.Location);
    }

    [Fact]
    public void An_ingestion_and_a_stored_procedure_document_load_their_modules_too()
    {
        var ingestionFile = Write("orders-ing.flow.yaml", IngestionFlow);
        var procedureFile = Write("refresh.flow.yaml", StoredProcedureFlow);
        Write("sql/raw.usp_Before.sql", "CREATE PROCEDURE raw.usp_Before AS SELECT 1;");
        Write("sql/raw.v_Orders.sql", "CREATE VIEW raw.v_Orders AS SELECT 1 AS a;");
        Write("sql/dbo.usp_Refresh.sql", "CREATE PROCEDURE dbo.usp_Refresh AS SELECT 1;");

        var ingestion = Assert.IsType<IngestionFlowDocument>(DocumentLoader.Load(Documents, ingestionFile));
        var procedure = Assert.IsType<StoredProcedureFlowDocument>(DocumentLoader.Load(Documents, procedureFile));

        Assert.Equal(
            new[] { ("[raw].[usp_Before]", false), ("[raw].[v_Orders]", true) },
            SqlModuleFile.Loaded(ingestion.Document.Flow.SqlModules).Select(m => (m.QualifiedName, m.BindsAtCreate)));
        Assert.Equal("[dbo].[usp_Refresh]", Assert.Single(SqlModuleFile.Loaded(procedure.Document.Flow.SqlModules)).QualifiedName);
    }

    [Fact]
    public void A_missing_file_is_refused_naming_the_document_and_the_path()
    {
        var flowFile = Write("refresh.flow.yaml", StoredProcedureFlow);

        var ex = Assert.Throws<FlowValidationException>(() => DocumentLoader.Load(Documents, flowFile));
        Assert.Contains("sqlModules names 'sql/dbo.usp_Refresh.sql', which is not there", ex.Message, StringComparison.Ordinal);
        Assert.StartsWith(flowFile, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_that_is_not_utf8_is_refused_rather_than_read_with_its_letters_replaced()
    {
        var flowFile = Write("refresh.flow.yaml", StoredProcedureFlow);
        var sql = Path.Combine(_folder, "sql", "dbo.usp_Refresh.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(sql)!);
        // "CREATE PROCEDURE dbo.usp_Refresh AS SELECT 'Bjorn'" with the o as Latin-1 0xF8, which is not UTF-8.
        File.WriteAllBytes(sql, [.. Encoding.ASCII.GetBytes("CREATE PROCEDURE dbo.usp_Refresh AS SELECT 'Bj"), 0xF8, .. Encoding.ASCII.GetBytes("rn'")]);

        var ex = Assert.Throws<FlowValidationException>(() => DocumentLoader.Load(Documents, flowFile));
        Assert.Contains("the file is not UTF-8 text", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_utf16_file_with_its_byte_order_mark_is_read()
    {
        var flowFile = Write("refresh.flow.yaml", StoredProcedureFlow);
        var sql = Path.Combine(_folder, "sql", "dbo.usp_Refresh.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(sql)!);
        File.WriteAllText(sql, "CREATE PROCEDURE dbo.usp_Refresh AS SELECT N'Bj" + (char)0xF8 + "rn' AS a;", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

        var procedure = Assert.IsType<StoredProcedureFlowDocument>(DocumentLoader.Load(Documents, flowFile));

        Assert.Contains("Bj" + (char)0xF8 + "rn", Assert.Single(SqlModuleFile.Loaded(procedure.Document.Flow.SqlModules)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_files_that_define_one_object_are_refused()
    {
        var flowFile = Write("orders-ing.flow.yaml", IngestionFlow);
        Write("sql/raw.usp_Before.sql", "CREATE VIEW raw.v_Orders AS SELECT 1 AS a;");
        Write("sql/raw.v_Orders.sql", "CREATE OR ALTER VIEW [raw].[v_Orders] AS SELECT 2 AS a;");

        var ex = Assert.Throws<FlowValidationException>(() => DocumentLoader.Load(Documents, flowFile));
        Assert.Contains("'sql/raw.usp_Before.sql' and 'sql/raw.v_Orders.sql' both define [raw].[v_Orders]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_runner_refuses_a_module_that_was_never_read()
    {
        var unread = Assert.IsType<StoredProcedureFlowDocument>(Documents.Parse(StoredProcedureFlow, "flow.yaml"));

        var ex = Assert.Throws<InvalidOperationException>(() => SqlModuleFile.Loaded(unread.Document.Flow.SqlModules));
        Assert.Contains("'sql/dbo.usp_Refresh.sql' was never read", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Editing_only_a_module_file_changes_the_flows_catalog_hash_and_a_flow_without_modules_keeps_its_own()
    {
        var flowFile = Write("refresh.flow.yaml", StoredProcedureFlow);
        var sql = Write("sql/dbo.usp_Refresh.sql", "CREATE PROCEDURE dbo.usp_Refresh AS SELECT 1;");
        var document = Documents.Parse(StoredProcedureFlow, flowFile);
        var warnings = new List<string>();

        var first = SqlFlow.Catalog.CatalogSync.PipelineContentHash(StoredProcedureFlow, document, flowFile, warnings);
        Assert.Equal(first, SqlFlow.Catalog.CatalogSync.PipelineContentHash(StoredProcedureFlow, document, flowFile, warnings));
        File.WriteAllText(sql, "CREATE PROCEDURE dbo.usp_Refresh AS SELECT 2;", new UTF8Encoding(false));
        var edited = SqlFlow.Catalog.CatalogSync.PipelineContentHash(StoredProcedureFlow, document, flowFile, warnings);
        File.Delete(sql);
        var missing = SqlFlow.Catalog.CatalogSync.PipelineContentHash(StoredProcedureFlow, document, flowFile, warnings);

        Assert.NotEqual(first, edited);
        Assert.NotEqual(edited, missing);
        Assert.NotEqual(SqlFlow.Catalog.CatalogProjection.Hash(StoredProcedureFlow), first);
        Assert.Contains(warnings, w => w.Contains("sqlModules names 'sql/dbo.usp_Refresh.sql', which is not there", StringComparison.Ordinal));

        var plain = Documents.Parse(FileFlow.Replace("sqlModules:\n  - sql/dbo.usp_Before.sql\n", string.Empty, StringComparison.Ordinal), flowFile);
        Assert.Equal(SqlFlow.Catalog.CatalogProjection.Hash("yaml text"), SqlFlow.Catalog.CatalogSync.PipelineContentHash("yaml text", plain, flowFile, warnings));
        Assert.Equal(SqlFlow.Catalog.CatalogProjection.Hash("yaml text"), SqlFlow.Catalog.CatalogSync.PipelineContentHash("yaml text", null, flowFile, warnings));
    }

    public static TheoryData<string> Samples()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(SamplesFolder(), "*.flow.yaml").Order(StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(file));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_sql_modules_sample_loads_with_its_modules(string sample)
    {
        var document = DocumentLoader.Load(Documents, Path.Combine(SamplesFolder(), sample));

        Assert.NotEmpty(document.SqlModules);
        Assert.All(document.SqlModules, m => Assert.NotNull(m.Module));
    }

    private static string SamplesFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SqlFlow.sln")))
            {
                return Path.Combine(directory.FullName, "samples", "sql-modules");
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not locate SqlFlow.sln above '{AppContext.BaseDirectory}'.");
    }
}
