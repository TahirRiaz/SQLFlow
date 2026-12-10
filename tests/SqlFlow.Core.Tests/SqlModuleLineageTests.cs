using SqlFlow.Core.Lineage;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// Lineage reads a flow's SQL modules (<c>sqlModules:</c>) offline, the way a run reads them: the flow creates each
/// module, and each module's body becomes the module's own lineage. So a stored-procedure flow that runs a procedure
/// another flow keeps waits for that flow, and inherits what the procedure reads and writes without a connected sync.
/// </summary>
public sealed class SqlModuleLineageTests
{
    private const string Procedure = """
        CREATE PROCEDURE dbo.usp_BuildFacts
        AS
            INSERT INTO dbo.FactOrders (Id) SELECT o.Id FROM dbo.Orders AS o;
        """;

    private static string LoadWithModule(string module) => LineageEstateHarness.Ingestion("load-orders", "Staging.dbo.Orders", "DW.dbo.Orders")
        + "\nsqlModules:\n  - " + module + "\n";

    [Fact]
    public async Task A_flow_running_a_procedure_another_flow_keeps_waits_for_it_and_inherits_its_writes()
    {
        using var estate = new LineageEstateHarness()
            .Flow("bronze/load-orders.flow.yaml", LoadWithModule("sql/dbo.usp_BuildFacts.sql"))
            .Flow("silver/build-facts.flow.yaml", LineageEstateHarness.StoredProcedure("build-facts", "DW.dbo.usp_BuildFacts"))
            .Flow("gold/watch.flow.yaml", LineageEstateHarness.HealthCheck("facts-watch", "DW.dbo.FactOrders", "OrderDate"));
        Directory.CreateDirectory(Path.Combine(estate.Root, "bronze", "sql"));
        File.WriteAllText(Path.Combine(estate.Root, "bronze", "sql", "dbo.usp_BuildFacts.sql"), Procedure);

        var report = await estate.ComputeAsync(includeObserved: false);

        Assert.Equal(
            new[] { new[] { "load-orders" }, new[] { "build-facts" }, new[] { "facts-watch" } },
            LineageEstateHarness.Waves(report).Select(w => w.ToArray()).ToArray());
        Assert.Contains(report.Objects, o => o.Name == "usp_BuildFacts" && o.Kind == LineageNodeKind.Procedure);
        Assert.Empty(report.Cycles);
    }

    [Fact]
    public async Task Without_the_module_file_the_flows_lose_that_order_and_lineage_says_why()
    {
        using var estate = new LineageEstateHarness()
            .Flow("bronze/load-orders.flow.yaml", LoadWithModule("sql/dbo.usp_BuildFacts.sql"))
            .Flow("silver/build-facts.flow.yaml", LineageEstateHarness.StoredProcedure("build-facts", "DW.dbo.usp_BuildFacts"));

        var report = await estate.ComputeAsync(includeObserved: false);

        Assert.Single(LineageEstateHarness.Waves(report));
        Assert.Contains(report.Warnings, w => w.Contains("flow 'load-orders': its SQL modules are left out of lineage", StringComparison.Ordinal)
            && w.Contains("sql/dbo.usp_BuildFacts.sql", StringComparison.Ordinal));
    }
}
