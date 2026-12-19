using Microsoft.EntityFrameworkCore;
using SqlFlow.Catalog;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// A catalog query that filters by a list sends the list as one JSON parameter, in every host's context, so a fan-out or
/// a cleanup over thousands of runs never meets SQL Server's limit of 2,100 parameters (EF Core 10 sends a parameter per
/// value unless told otherwise). No database is touched: the SQL is generated without connecting.
/// </summary>
public sealed class CatalogListParameterTests
{
    private const string Connection = "Server=tcp:unreachable.invalid,1433;Database=catalog;User Id=u;Password=p;";

    [Fact]
    public void BuildOptions_SendsAListAsOneJsonParameter()
    {
        using var context = new CatalogDbContext(CatalogDatabase.BuildOptions(Connection));
        AssertOneParameter(context);
    }

    [Fact]
    public void Configure_SendsAListAsOneJsonParameter_ForAnExternallyOwnedBuilder()
    {
        // The control plane's pooled registration builds its options through Configure.
        var builder = new DbContextOptionsBuilder<CatalogDbContext>();
        CatalogDatabase.Configure(builder, Connection);
        using var context = new CatalogDbContext(builder.Options);
        AssertOneParameter(context);
    }

    private static void AssertOneParameter(CatalogDbContext context)
    {
        var ids = Enumerable.Range(0, 3000).Select(_ => Guid.NewGuid()).ToList();
        var sql = context.Runs.Where(r => ids.Contains(r.RunId)).ToQueryString();
        Assert.Contains("OPENJSON(", sql, StringComparison.Ordinal);
        Assert.Single(sql.Split('\n'), line => line.StartsWith("DECLARE @", StringComparison.Ordinal));
    }
}
