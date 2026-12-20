using Microsoft.EntityFrameworkCore;
using SqlFlow.Catalog;
using SqlFlow.Core.Identity;
using SqlFlow.Yaml;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// Repositories synced at the same time, against the real catalog, each reading the table the one before it writes. What a
/// pass settles for the whole estate, each object's depth in its data movement, is worked out from every repository's edges
/// after the pass has committed, so it has to come out the same whichever of them finishes last.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CatalogSyncSideBySideIntegrationTests : IDisposable
{
    private const int Repositories = 5;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlflow_catside_" + Guid.NewGuid().ToString("N"));

    public CatalogSyncSideBySideIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [SkippableFact]
    public async Task Repositories_that_feed_each_other_are_ordered_whichever_sync_ends_last()
    {
        var cs = IntegrationDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repos = Enumerable.Range(1, Repositories).Select(i => $"cat_side_{suffix}_{i}").ToList();
        for (var i = 1; i <= Repositories; i++)
        {
            await WriteFlowAsync(repos[i - 1], suffix, from: i - 1, to: i);
        }

        try
        {
            // Twice: every row is new the first time, and every one is there already the second, with a changed flow to read again.
            for (var round = 0; round < 2; round++)
            {
                var results = await Task.WhenAll(repos.Select(repo => SyncAsync(cs, repo)));
                Assert.All(results, r => Assert.DoesNotContain(r.Warnings, w => w.Contains("not settled", StringComparison.Ordinal)));
                Assert.Equal(Enumerable.Range(0, Repositories + 1).Select(i => (TableOf(suffix, i), (int?)i)), await LevelsAsync(cs, suffix));
                foreach (var repo in repos)
                {
                    await File.AppendAllTextAsync(FlowOf(repo), $"\n# round {round}\n");
                }
            }
        }
        finally
        {
            await CleanupAsync(cs, suffix, repos);
        }
    }

    private string FlowOf(string repo) => Path.Combine(_dir, repo, "orders.flow.yaml");

    private static string TableOf(string suffix, int i) => $"side_{suffix}_{i}";

    private async Task WriteFlowAsync(string repo, string suffix, int from, int to)
    {
        Directory.CreateDirectory(Path.Combine(_dir, repo));
        await File.WriteAllTextAsync(FlowOf(repo), $$"""
            flowType: ing
            name: side_{{suffix}}_flow_{{to}}
            connections:
              db: ${env:SQLFLOW_SIDE_{{suffix}}}
            source:
              server: db
              object: Estate.dbo.{{TableOf(suffix, from)}}
            target:
              server: db
              object: Estate.dbo.{{TableOf(suffix, to)}}
            load:
              keyColumns: [Id]
            """);
    }

    private async Task<CatalogSyncResult> SyncAsync(string cs, string repo)
    {
        await using var db = CatalogDatabase.Create(cs);
        return await new CatalogSync(YamlDocumentLoader.CreateDefault()).SyncAsync(db, Path.Combine(_dir, repo), repo, null, DateTime.UtcNow);
    }

    private static async Task<List<(string Name, int? Level)>> LevelsAsync(string cs, string suffix)
    {
        await using var db = CatalogDatabase.Create(cs);
        var rows = await db.Objects.Where(o => o.Name.StartsWith("side_" + suffix)).OrderBy(o => o.Name).Select(o => new { o.Name, o.Level }).ToListAsync();
        return rows.Select(r => (r.Name, r.Level)).ToList();
    }

    private static async Task CleanupAsync(string cs, string suffix, List<string> repos)
    {
        await using var db = CatalogDatabase.Create(cs);
        var ids = repos.Select(FlowIdentity.FromName).ToList();
        var keys = await db.Objects.Where(o => o.Name.StartsWith("side_" + suffix)).Select(o => o.Key).ToListAsync();
        await db.ObjectColumns.Where(c => keys.Contains(c.ObjectKey)).ExecuteDeleteAsync();
        await db.Objects.Where(o => keys.Contains(o.Key)).ExecuteDeleteAsync();
        await db.FlowDependencies.Where(d => ids.Contains(d.RepoId)).ExecuteDeleteAsync();
        await db.LineageEdges.Where(e => ids.Contains(e.RepoId)).ExecuteDeleteAsync();
        await db.PipelineColumns.Where(c => ids.Contains(c.RepoId)).ExecuteDeleteAsync();
        await db.Pipelines.Where(p => ids.Contains(p.RepoId)).ExecuteDeleteAsync();
        await db.Repos.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync();
    }
}
