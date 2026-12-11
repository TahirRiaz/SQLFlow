using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Api;
using SqlFlow.ControlPlane.Security;
using SqlFlow.Core;
using SqlFlow.Core.Identity;
using SqlFlow.Core.Runs;
using SqlFlow.Yaml;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// An AI client (a call an MCP server marked) is refused a run that destroys or reverses what earlier runs wrote, while
/// the same call from a person queues it: a single flow's trigger naming the destructive operation or naming none of a
/// kind whose default is one, and a node scope with such a member. A schedule's run-now is queued for both, whatever
/// its members do. The kinds are test-only ones, registered as a module registers its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DestructiveOperationApiTests
{
    private static ControlPlaneAppFactory Host(string catalog)
        => new ControlPlaneAppFactory()
            .WithSetting("ControlPlane:Worker:Enabled", "false")
            .WithServices(services =>
            {
                services.AddSingleton<IFlowDocumentKind, WipeKind>();
                services.AddSingleton<IFlowDocumentKind, SendKind>();
            })
            .WithCatalog(catalog);

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task Kinds_SayWhichOperationIsDestructive()
    {
        var cs = CatalogTestDb.Require();
        await using var factory = Host(cs);
        using var client = factory.CreateClient();
        var token = await IssueTokenAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/kinds", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var kinds = await response.Content.ReadFromJsonAsync<List<FlowKindDto>>();
        var wipe = Assert.Single(kinds!, k => k.FlowType == "wipe");
        Assert.Equal([("purge", true), ("check", false)], wipe.Operations.Select(o => (o.Name, o.Destructive)));
        Assert.All(Assert.Single(kinds!, k => k.FlowType == "send").Operations, o => Assert.False(o.Destructive));
    }

    [SkippableTheory]
    [Trait("Category", "Integration")]
    [InlineData("purge")]
    [InlineData(null)]
    public async Task Trigger_ADestructiveOperation_IsRefusedToAnMcpServer_AndQueuedForAPerson(string? operation)
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var (repoId, suffix) = NewRepo();
        var flowName = "wipe_" + suffix;

        await using var factory = Host(cs);
        try
        {
            await SeedAsync(cs, repoId, (flowName, "wipe"));
            using var client = factory.CreateClient();
            var token = await IssueTokenAsync(client);
            var trigger = new RunTriggerRequest(repoId, flowName, Operation: operation);

            // Naming the operation, or naming none of a kind whose default is the operation, is the same run.
            using (var refused = await PostAsync(client, token, "/api/v1/runs", trigger, AssistantScope.McpValue))
            {
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                var body = await refused.Content.ReadAsStringAsync();
                Assert.Contains(DestructiveOperations.RefusedTitle, body, StringComparison.Ordinal);
                Assert.Contains($"A run of '{flowName}' performing 'purge' (Purge)", body, StringComparison.Ordinal);
                Assert.Contains("in the GUI or with the sqlflow CLI", body, StringComparison.Ordinal);
            }

            await using (var db = CatalogDatabase.Create(cs))
            {
                Assert.False(await db.Runs.AnyAsync(r => r.RepoId == repoId));
            }

            using var queued = await PostAsync(client, token, "/api/v1/runs", trigger, marker: null);
            Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task Trigger_AnOperationThatDestroysNothing_IsQueuedForAnMcpServer()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var (repoId, suffix) = NewRepo();
        string wipe = "wipe_" + suffix, send = "send_" + suffix;

        await using var factory = Host(cs);
        try
        {
            await SeedAsync(cs, repoId, (wipe, "wipe"), (send, "send"));
            using var client = factory.CreateClient();
            var token = await IssueTokenAsync(client);

            using var check = await PostAsync(client, token, "/api/v1/runs", new RunTriggerRequest(repoId, wipe, Operation: "check"), AssistantScope.McpValue);
            Assert.Equal(HttpStatusCode.Accepted, check.StatusCode);
            using var sent = await PostAsync(client, token, "/api/v1/runs", new RunTriggerRequest(repoId, send), AssistantScope.McpValue);
            Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task Trigger_ANodeScopeWithAMemberWhoseDefaultDestroys_IsRefusedToAnMcpServer()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var (repoId, suffix) = NewRepo();
        string send = "send_" + suffix, wipe = "wipe_" + suffix;

        await using var factory = Host(cs);
        try
        {
            // The wipe flow runs after the send flow, as its lineage descendant.
            await SeedAsync(cs, repoId, (send, "send"), (wipe, "wipe"));
            await LinkAsync(cs, repoId, send, wipe);
            using var client = factory.CreateClient();
            var token = await IssueTokenAsync(client);
            var node = new RunTriggerRequest(repoId, send, Scope: "node");

            using (var refused = await PostAsync(client, token, "/api/v1/runs", node, AssistantScope.McpValue))
            {
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.Contains($"A run of '{wipe}' performing 'purge'", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            await using (var db = CatalogDatabase.Create(cs))
            {
                Assert.False(await db.Runs.AnyAsync(r => r.RepoId == repoId));
            }

            using var queued = await PostAsync(client, token, "/api/v1/runs", node, marker: null);
            Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task RunNow_OfASchedule_IsQueuedForAnMcpServer_EvenWhenAMemberDestroys()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var (repoId, suffix) = NewRepo();
        string send = "send_" + suffix, wipe = "wipe_" + suffix;

        await using var factory = Host(cs);
        try
        {
            await SeedAsync(cs, repoId, (send, "send"), (wipe, "wipe"));
            Guid purging, checking;
            await using (var db = CatalogDatabase.Create(cs))
            {
                var now = DateTime.UtcNow;
                // One schedule leaves the wipe flow its default, the purge; the other gives it the check.
                await ScheduleStore.StageYamlUpsertAsync(
                    db, repoId, "purging_" + suffix, [send, wipe], "0 4 1 1 *", null, "UTC", enabled: true, catchup: false,
                    maxConcurrency: null, now.AddDays(30), now);
                await ScheduleStore.StageYamlUpsertAsync(
                    db, repoId, "checking_" + suffix, [send, wipe], "0 4 1 1 *", null, "UTC", enabled: true, catchup: false,
                    maxConcurrency: null, now.AddDays(30), now, operation: "check");
                await db.SaveChangesAsync();
                purging = await db.Schedules.Where(s => s.RepoId == repoId && s.Name == "purging_" + suffix).Select(s => s.Id).SingleAsync();
                checking = await db.Schedules.Where(s => s.RepoId == repoId && s.Name == "checking_" + suffix).Select(s => s.Id).SingleAsync();
            }

            using var client = factory.CreateClient();
            var token = await IssueTokenAsync(client);

            // Firing a schedule runs what its definition says, so an MCP client fires the purging one as a person does.
            using var purged = await PostAsync(client, token, $"/api/v1/schedules/{purging}/run", new { }, AssistantScope.McpValue);
            Assert.Equal(HttpStatusCode.Accepted, purged.StatusCode);
            using var checkedRun = await PostAsync(client, token, $"/api/v1/schedules/{checking}/run", new { }, AssistantScope.McpValue);
            Assert.Equal(HttpStatusCode.Accepted, checkedRun.StatusCode);

            await using (var db = CatalogDatabase.Create(cs))
            {
                var operations = await db.Runs.AsNoTracking().Where(r => r.RepoId == repoId && r.FlowName == wipe)
                    .Select(r => r.Operation).ToListAsync();
                // The check is given by the schedule; the other run-now leaves the purge to the kind's default.
                Assert.Equal(["check", null], operations.OrderBy(o => o is null));
            }
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    private static (Guid RepoId, string Suffix) NewRepo()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return (FlowIdentity.FromName("destructive_" + suffix), suffix);
    }

    private static async Task SeedAsync(string cs, Guid repoId, params (string Name, string Kind)[] pipelines)
    {
        await using var db = CatalogDatabase.Create(cs);
        var now = DateTime.UtcNow;
        db.Repos.Add(new CatalogRepo
        {
            Id = repoId,
            Name = "destructive_" + repoId.ToString("N")[..8],
            RemoteUrl = "https://git.invalid/destructive.git",
            RootPath = Path.Combine(Path.GetTempPath(), "destructive_" + repoId.ToString("N")[..8]),
            FirstSeenUtc = now,
            LastSyncUtc = now,
        });
        var wave = 0;
        foreach (var (name, kind) in pipelines)
        {
            db.Pipelines.Add(new CatalogPipeline
            {
                Id = CatalogIdentity.Pipeline(repoId, name),
                RepoId = repoId,
                Name = name,
                Kind = kind,
                RelativePath = $"flows/{name}.yaml",
                Active = true,
                Wave = wave++,
                ExecutionMode = PipelineExecutionModes.Auto,
                FirstSeenUtc = now,
                LastSeenUtc = now,
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Makes <paramref name="reader"/> a lineage descendant of <paramref name="writer"/>.</summary>
    private static async Task LinkAsync(string cs, Guid repoId, string writer, string reader)
    {
        await using var db = CatalogDatabase.Create(cs);
        db.FlowDependencies.Add(new CatalogFlowDependency
        {
            RepoId = repoId,
            FromPipelineId = CatalogIdentity.Pipeline(repoId, writer),
            ToPipelineId = CatalogIdentity.Pipeline(repoId, reader),
            FromFlow = writer,
            ToFlow = reader,
        });
        await db.SaveChangesAsync();
    }

    private static async Task CleanupAsync(string cs, Guid repoId)
    {
        await using var db = CatalogDatabase.Create(cs);
        await db.ScheduleMembers.Where(m => m.RepoId == repoId).ExecuteDeleteAsync();
        await db.Schedules.Where(s => s.RepoId == repoId).ExecuteDeleteAsync();
        await db.Runs.Where(r => r.RepoId == repoId).ExecuteDeleteAsync();
        await db.RunGroups.Where(g => g.RepoId == repoId).ExecuteDeleteAsync();
        await db.FlowDependencies.Where(d => d.RepoId == repoId).ExecuteDeleteAsync();
        await db.Pipelines.Where(p => p.RepoId == repoId).ExecuteDeleteAsync();
        await db.Repos.Where(r => r.Id == repoId).ExecuteDeleteAsync();
    }

    private static async Task<string> IssueTokenAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri("/api/v1/auth/token", UriKind.Relative),
            new TokenRequest(ControlPlaneAppFactory.BootstrapSecret, null, ["read", "operate"]));
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>();
        Assert.NotNull(token);
        return token.AccessToken;
    }

    private static async Task<HttpResponseMessage> PostAsync<T>(HttpClient client, string token, string url, T body, string? marker)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url, UriKind.Relative))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (marker is not null)
        {
            request.Headers.Add(AssistantScope.HeaderName, marker);
        }

        return await client.SendAsync(request);
    }

    /// <summary>A test-only kind whose default operation destroys what earlier runs wrote.</summary>
    private sealed class WipeKind : IFlowDocumentKind
    {
        public string FlowType => "wipe";

        public string Description => "a test-only flow whose default purges";

        public IReadOnlyList<FlowKindOperation> Operations { get; } =
        [
            new("purge", "Purge", "Removes what the flow wrote to its target.", WritesTarget: true, Destructive: true),
            new("check", "Check", "Reads what the flow wrote to its target.", WritesTarget: false),
        ];

        public RegisteredFlowDocument Parse(string yaml, string source)
            => throw new FlowValidationException($"{source}: the wipe kind parses no documents in these tests.");

        public void ValidateParameters(RunParameters parameters) => ArgumentNullException.ThrowIfNull(parameters);
    }

    /// <summary>A test-only kind whose only operation writes and destroys nothing.</summary>
    private sealed class SendKind : IFlowDocumentKind
    {
        public string FlowType => "send";

        public string Description => "a test-only flow that sends";

        public IReadOnlyList<FlowKindOperation> Operations { get; } =
            [new("send", "Send", "Sends the flow's records.", WritesTarget: true)];

        public RegisteredFlowDocument Parse(string yaml, string source)
            => throw new FlowValidationException($"{source}: the send kind parses no documents in these tests.");

        public void ValidateParameters(RunParameters parameters) => ArgumentNullException.ThrowIfNull(parameters);
    }
}
