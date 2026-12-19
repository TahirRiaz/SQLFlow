using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Api;
using SqlFlow.Core;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Runs;
using SqlFlow.Dispatch;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// Approving what an ingestion flow's key match withheld (sqlflow/docs/reference/flow/ing-match-keys-threshold.md): the plan says
/// what approving runs and why it cannot when it cannot (the key match acted, the flow is busy, the source read no key), and the
/// approval queues one run group, the flow with a threshold of 100% and a bound of exactly the rows the person was shown, then
/// what a module follows it with, refusing an approval of anything other than what was shown. The flow's latest key match
/// stands, whichever of its runs the approval is opened on. Every run is recorded as the control plane records one a node ran
/// (through its dispatch ledger, from the run.json the engine writes), since an ingestion run keeps no result on its row and
/// its key match must reach the approval all the same. Gated on a reachable catalog database, like the other DB-backed
/// control-plane suites.
/// </summary>
[Trait("Category", "Integration")]
public sealed class KeyMatchApprovalApiTests
{
    private const string Ingestion = """
        flowType: ing
        name: tpl-ing
        connections:
          ods: ${env:ODS}
        source:
          server: ods
          object: "[ods].[pre].[v_Template]"
        target:
          server: ods
          object: "[ods].[arc].[Template]"
        load:
          keyColumns: [key]
          matchKeysInSourceAndTarget: true
        matchKeys:
          thresholdPercent: 20
        """;

    private const string Withheld = """
        {"action":"tag","thresholdPercent":20,"flowThresholdPercent":20,"thresholdFromRun":false,"sourceKeys":3,
         "totalRows":24,"candidateRows":21,"affectedRows":0,"resurrectedRows":0,"withheld":"threshold"}
        """;

    private const string Node = "kma-node";

    /// <summary>
    /// A module that follows every approval with one flow, recording what it was asked. Marks a key match already wrote it follows
    /// only when told it has not read them since (<paramref name="unreadMarks"/>), as a module that read them has nothing left to do.
    /// </summary>
    private sealed class Follower(string flowName, string confirm, bool refuse = false, bool unreadMarks = false) : IKeyMatchApprovalFollowers
    {
        public ConcurrentQueue<KeyMatchApprovalSubject> Asked { get; } = new();

        public Task<IReadOnlyList<KeyMatchApprovalFollower>> FollowersAsync(KeyMatchApprovalSubject subject, CancellationToken ct)
        {
            Asked.Enqueue(subject);
            if (subject.MarkedUtc is not null && !unreadMarks)
            {
                return Task.FromResult<IReadOnlyList<KeyMatchApprovalFollower>>([]);
            }

            if (refuse)
            {
                throw new SqlFlowException("the follower's partition cannot be settled");
            }

            return Task.FromResult<IReadOnlyList<KeyMatchApprovalFollower>>(
                [new KeyMatchApprovalFollower(flowName, "hc", RunParameters.None, "checks the template after it", subject.Rows + 4, confirm)]);
        }
    }

    [SkippableFact]
    public async Task An_approval_queues_the_flow_letting_through_exactly_the_rows_shown_then_what_follows_it()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var name = $"kma-{Guid.NewGuid():N}";
        var repoId = SqlFlow.Core.Identity.FlowIdentity.FromName($"repo/{name}");
        var follower = new Follower("watch-template", "dev");

        try
        {
            await SeedAsync(cs, repoId, name);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithServices(s => s.AddScoped<IKeyMatchApprovalFollowers>(_ => follower));
            using var client = factory.CreateClient();
            var token = await TokenAsync(client);
            var withheldRun = await CompleteAsync(factory, cs, repoId, "tpl-ing", "ing", Withheld);

            // The run keeps what its key match came to, though its result is far over what a row keeps and an ingestion run
            // keeps none: the approval reads it from there.
            await using (var db = CatalogDatabase.Create(cs))
            {
                var recorded = await db.Runs.AsNoTracking().SingleAsync(r => r.RunId == withheldRun);
                Assert.Null(recorded.ResultJson);
                Assert.Equal(21L, MatchKeyOutcome.FromJson(recorded.MatchKeysJson)?.CandidateRows);
            }

            // The plan: the rows withheld of the rows weighed, the table, and what follows, with the word to type.
            using (var plan = await GetAsync(client, token, $"/api/v1/runs/{withheldRun}/key-match-approval"))
            {
                var root = plan.RootElement;
                Assert.True(root.GetProperty("approvable").GetBoolean(), root.ToString());
                Assert.Equal((21L, 24L, 87.5, "[ods].[arc].[Template]", "tag", "threshold"), (
                    root.GetProperty("rows").GetInt64(), root.GetProperty("weighed").GetInt64(), root.GetProperty("share").GetDouble(),
                    root.GetProperty("target").GetString(), root.GetProperty("action").GetString(), root.GetProperty("reason").GetString()));
                var followed = Assert.Single(root.GetProperty("followers").EnumerateArray().ToList());
                Assert.Equal(("watch-template", 25L, "dev"), (followed.GetProperty("flowName").GetString(), followed.GetProperty("bound").GetInt64(), followed.GetProperty("confirm").GetString()));
                Assert.Equal("dev", root.GetProperty("confirm").GetString());
            }

            Assert.True(follower.Asked.TryPeek(out var subject));
            Assert.Equal((repoId, "tpl-ing", "Template", "tag", 21L, withheldRun), (subject!.RepoId, subject.FlowName, subject.Target.Name, subject.Action, subject.Rows, subject.KeyMatchRunId));
            Assert.Null(subject.MarkedUtc);

            // Nothing other than what was shown is approved: no count, another count, another bound, no confirmation, an AI client.
            using (var noCount = await ApproveAsync(client, token, withheldRun, new { followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "dev" }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, noCount.StatusCode);
            }

            using (var otherCount = await ApproveAsync(client, token, withheldRun, new { expected = 20, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "dev" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, otherCount.StatusCode);
                Assert.Contains("withheld 21 row(s), and the approval was given for 20", await otherCount.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            using (var otherBound = await ApproveAsync(client, token, withheldRun, new { expected = 21, followers = new Dictionary<string, long> { ["watch-template"] = 26 }, confirm = "dev" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, otherBound.StatusCode);
                Assert.Contains("What follows changed", await otherBound.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            using (var unconfirmed = await ApproveAsync(client, token, withheldRun, new { expected = 21, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "prod" }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
            }

            using (var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/runs/{withheldRun}/key-match-approval", UriKind.Relative)))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Add(AssistantScope.HeaderName, AssistantScope.McpValue);
                request.Content = JsonContent.Create(new { expected = 21, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "dev" });
                using var refusedToAi = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Forbidden, refusedToAi.StatusCode);
            }

            await using (var db = CatalogDatabase.Create(cs))
            {
                Assert.False(await db.Runs.AnyAsync(r => r.RepoId == repoId && r.RunId != withheldRun));
            }

            // A person's approval of what they were shown: one group, the flow first, then what follows it.
            using var accepted = await ApproveAsync(client, token, withheldRun, new { expected = 21, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "DEV", pool = "kma-unserved" });
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            var approval = await accepted.Content.ReadFromJsonAsync<KeyMatchApprovalAccepted>();
            Assert.NotNull(approval);
            Assert.Equal(2, approval.MemberCount);
            await using (var db = CatalogDatabase.Create(cs))
            {
                var group = await db.RunGroups.AsNoTracking().SingleAsync(g => g.GroupId == approval.GroupId);
                Assert.Equal((RunGroupModes.Approval, "tpl-ing", 2), (group.Mode, group.Anchor, group.MemberCount));
                var members = await db.Runs.AsNoTracking().Where(r => r.GroupId == approval.GroupId).OrderBy(r => r.GroupWave).ToListAsync();
                Assert.Equal(["tpl-ing", "watch-template"], members.Select(m => m.FlowName).ToArray());
                Assert.Equal((0, 100, 21L), (members[0].GroupWave, members[0].MatchKeysThresholdPercent, members[0].MatchKeysThresholdRows));
                Assert.Equal((1, (int?)null, (long?)null), (members[1].GroupWave, members[1].MatchKeysThresholdPercent, members[1].MatchKeysThresholdRows));
                Assert.Equal(approval.RunId, members[0].RunId);
                Assert.All(members, m => Assert.False(string.IsNullOrWhiteSpace(m.RequestedBy)));
            }

            // While the approval's run is queued, the flow is busy: a second approval waits for its count.
            using (var busy = await GetAsync(client, token, $"/api/v1/runs/{withheldRun}/key-match-approval"))
            {
                Assert.False(busy.RootElement.GetProperty("approvable").GetBoolean());
                Assert.Contains("is queued or running", busy.RootElement.GetProperty("refusal").GetString(), StringComparison.Ordinal);
                Assert.Empty(busy.RootElement.GetProperty("followers").EnumerateArray());
            }

            using var again = await ApproveAsync(client, token, withheldRun, new { expected = 21, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "dev" });
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    [SkippableFact]
    public async Task A_run_that_cannot_be_approved_says_why()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var name = $"kmr-{Guid.NewGuid():N}";
        var repoId = SqlFlow.Core.Identity.FlowIdentity.FromName($"repo/{name}");
        try
        {
            await SeedAsync(cs, repoId, name);
            var refusing = new Follower("watch-template", "dev", refuse: true);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithServices(s => s.AddScoped<IKeyMatchApprovalFollowers>(_ => refusing));
            using var client = factory.CreateClient();
            var token = await TokenAsync(client);
            var withheldRun = await CompleteAsync(factory, cs, repoId, "tpl-ing", "ing", Withheld);
            var later = await CompleteAsync(factory, cs, repoId, "tpl-ing", "ing",
                """{"action":"tag","thresholdPercent":20,"flowThresholdPercent":20,"sourceKeys":24,"totalRows":24,"candidateRows":2,"affectedRows":2,"resurrectedRows":0}""");
            var empty = await CompleteAsync(factory, cs, repoId, "tpl-empty", "ing",
                """{"action":"tag","thresholdPercent":100,"flowThresholdPercent":20,"thresholdFromRun":true,"sourceKeys":0,"totalRows":3,"candidateRows":3,"affectedRows":0,"resurrectedRows":0,"withheld":"empty-source"}""");
            var hc = await CompleteAsync(factory, cs, repoId, "watch-template", "hc", null);

            // A later run of the flow ran the key match and marked: nothing of this run waits.
            using (var superseded = await GetAsync(client, token, $"/api/v1/runs/{withheldRun}/key-match-approval"))
            {
                Assert.False(superseded.RootElement.GetProperty("approvable").GetBoolean());
                Assert.Equal(later, superseded.RootElement.GetProperty("laterRunId").GetGuid());
                Assert.Contains($"A later run of 'tpl-ing', {later:D}, ran the key match and marked 2 row(s)", superseded.RootElement.GetProperty("refusal").GetString(), StringComparison.Ordinal);
                Assert.Equal(("", 2L), (superseded.RootElement.GetProperty("reason").GetString(), superseded.RootElement.GetProperty("rows").GetInt64()));
            }

            // The later run is the one that stands; with nothing withheld, it is not approvable either.
            using (var acted = await GetAsync(client, token, $"/api/v1/runs/{later}/key-match-approval"))
            {
                Assert.Contains("withheld nothing", acted.RootElement.GetProperty("refusal").GetString(), StringComparison.Ordinal);
            }

            // An empty source read is never approved.
            using (var emptyRead = await GetAsync(client, token, $"/api/v1/runs/{empty}/key-match-approval"))
            {
                Assert.False(emptyRead.RootElement.GetProperty("approvable").GetBoolean());
                Assert.Contains("landed no key at all", emptyRead.RootElement.GetProperty("refusal").GetString(), StringComparison.Ordinal);
            }

            // Another kind's run, or one the catalog does not hold.
            Assert.Equal(HttpStatusCode.Conflict, (await RawGetAsync(client, token, $"/api/v1/runs/{hc}/key-match-approval")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await RawGetAsync(client, token, $"/api/v1/runs/{Guid.NewGuid()}/key-match-approval")).StatusCode);

            // A follower that cannot settle what follows stops the approval: it is never queued without it.
            await using (var db = CatalogDatabase.Create(cs))
            {
                await db.RunStatements.Where(r => r.RunId == later).ExecuteDeleteAsync();
                await db.RunEvents.Where(r => r.RunId == later).ExecuteDeleteAsync();
                await db.Runs.Where(r => r.RunId == later).ExecuteDeleteAsync();
            }

            using (var unsettled = await GetAsync(client, token, $"/api/v1/runs/{withheldRun}/key-match-approval"))
            {
                Assert.False(unsettled.RootElement.GetProperty("approvable").GetBoolean());
                Assert.Contains("could not be settled: the follower's partition cannot be settled", unsettled.RootElement.GetProperty("refusal").GetString(), StringComparison.Ordinal);
            }

            using var refused = await ApproveAsync(client, token, withheldRun, new { expected = 21 });
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    [SkippableFact]
    public async Task A_run_that_kept_no_key_match_leads_to_the_later_run_whose_count_stands()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var name = $"kml-{Guid.NewGuid():N}";
        var repoId = SqlFlow.Core.Identity.FlowIdentity.FromName($"repo/{name}");
        var follower = new Follower("watch-template", "dev");
        try
        {
            await SeedAsync(cs, repoId, name);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithServices(s => s.AddScoped<IKeyMatchApprovalFollowers>(_ => follower));
            using var client = factory.CreateClient();
            var token = await TokenAsync(client);

            // A run recorded before the catalog kept a run's key match, whose withheld note a page still names: its row holds none.
            var before = Guid.CreateVersion7();
            await using (var db = CatalogDatabase.Create(cs))
            {
                var start = DateTime.UtcNow.AddMinutes(-30);
                db.Runs.Add(new CatalogRun
                {
                    RunId = before, PipelineId = CatalogIdentity.Pipeline(repoId, "tpl-ing"), RepoId = repoId, FlowName = "tpl-ing", FlowKind = "ing",
                    Status = RunStatuses.Succeeded, Success = true, StartUtc = start, EndUtc = start.AddMinutes(1), WrittenUtc = start.AddMinutes(1), WarningCount = 1,
                });
                await db.SaveChangesAsync();
            }

            using (var none = await RawGetAsync(client, token, $"/api/v1/runs/{before}/key-match-approval"))
            {
                Assert.Equal(HttpStatusCode.Conflict, none.StatusCode);
                var detail = await none.Content.ReadAsStringAsync();
                Assert.Contains("kept no key match, and no later run of it did", detail, StringComparison.Ordinal);
                Assert.Contains("Run 'tpl-ing' again", detail, StringComparison.Ordinal);
            }

            // The flow ran again and its key match held the rows again: opened on the earlier run, the plan is the later run's.
            var again = await CompleteAsync(factory, cs, repoId, "tpl-ing", "ing", Withheld.Replace("\"candidateRows\":21", "\"candidateRows\":22", StringComparison.Ordinal));
            using (var plan = await GetAsync(client, token, $"/api/v1/runs/{before}/key-match-approval"))
            {
                var root = plan.RootElement;
                Assert.True(root.GetProperty("approvable").GetBoolean(), root.ToString());
                Assert.Equal((before, again, 22L), (root.GetProperty("runId").GetGuid(), root.GetProperty("laterRunId").GetGuid(), root.GetProperty("rows").GetInt64()));
            }

            Assert.True(follower.Asked.TryPeek(out var subject));
            Assert.Equal((again, 22L, (DateTime?)null), (subject!.KeyMatchRunId, subject.Rows, subject.MarkedUtc));

            // Approved from the earlier run, the count approved is the one that stands, and nothing else.
            using (var stale = await ApproveAsync(client, token, before, new { expected = 21, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "dev" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            }

            using var accepted = await ApproveAsync(client, token, before, new { expected = 22, followers = new Dictionary<string, long> { ["watch-template"] = 26 }, confirm = "dev", pool = "kml-unserved" });
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            var approval = await accepted.Content.ReadFromJsonAsync<KeyMatchApprovalAccepted>();
            Assert.NotNull(approval);
            await using (var db = CatalogDatabase.Create(cs))
            {
                var first = await db.Runs.AsNoTracking().SingleAsync(r => r.RunId == approval.RunId);
                Assert.Equal(("tpl-ing", 100, 22L), (first.FlowName, first.MatchKeysThresholdPercent, first.MatchKeysThresholdRows));
            }
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    [SkippableFact]
    public async Task Rows_a_key_match_already_marked_are_approved_through_what_follows_alone()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var name = $"kmm-{Guid.NewGuid():N}";
        var repoId = SqlFlow.Core.Identity.FlowIdentity.FromName($"repo/{name}");
        var follower = new Follower("watch-template", "dev", unreadMarks: true);
        try
        {
            await SeedAsync(cs, repoId, name);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithServices(s => s.AddScoped<IKeyMatchApprovalFollowers>(_ => follower));
            using var client = factory.CreateClient();
            var token = await TokenAsync(client);

            // The key match held the rows, then a run given its own bound marked them; what follows has not read the marks since.
            var withheldRun = await CompleteAsync(factory, cs, repoId, "tpl-ing", "ing", Withheld);
            var markingRun = await CompleteAsync(factory, cs, repoId, "tpl-ing", "ing",
                """{"action":"tag","thresholdPercent":100,"flowThresholdPercent":20,"thresholdFromRun":true,"thresholdRows":21,"sourceKeys":3,"totalRows":24,"candidateRows":21,"affectedRows":21,"resurrectedRows":0}""");

            // Opened from the run that held them (the note a removal read names it), the plan is the marking run's: the flow runs
            // no more, and what follows lets exactly the marked rows through.
            using (var plan = await GetAsync(client, token, $"/api/v1/runs/{withheldRun}/key-match-approval"))
            {
                var root = plan.RootElement;
                Assert.True(root.GetProperty("approvable").GetBoolean(), root.ToString());
                Assert.True(root.GetProperty("marked").GetBoolean());
                Assert.Equal((markingRun, 21L, 24L, 87.5, ""), (
                    root.GetProperty("laterRunId").GetGuid(), root.GetProperty("rows").GetInt64(), root.GetProperty("weighed").GetInt64(),
                    root.GetProperty("share").GetDouble(), root.GetProperty("reason").GetString()));
                var followed = Assert.Single(root.GetProperty("followers").EnumerateArray().ToList());
                Assert.Equal(("watch-template", 25L), (followed.GetProperty("flowName").GetString(), followed.GetProperty("bound").GetInt64()));
            }

            Assert.True(follower.Asked.TryPeek(out var subject));
            Assert.Equal((markingRun, 21L), (subject!.KeyMatchRunId, subject.Rows));
            Assert.NotNull(subject.MarkedUtc);

            // Another count is refused, saying the rows were marked; the one shown queues what follows alone, in the first wave.
            using (var otherCount = await ApproveAsync(client, token, withheldRun, new { expected = 20, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "dev" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, otherCount.StatusCode);
                Assert.Contains($"The key match of run {markingRun:D} marked 21 row(s), and the approval was given for 20", await otherCount.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            using var accepted = await ApproveAsync(client, token, withheldRun, new { expected = 21, followers = new Dictionary<string, long> { ["watch-template"] = 25 }, confirm = "dev", pool = "kmm-unserved" });
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            var approval = await accepted.Content.ReadFromJsonAsync<KeyMatchApprovalAccepted>();
            Assert.NotNull(approval);
            Assert.Equal(1, approval.MemberCount);
            await using (var db = CatalogDatabase.Create(cs))
            {
                var group = await db.RunGroups.AsNoTracking().SingleAsync(g => g.GroupId == approval.GroupId);
                Assert.Equal((RunGroupModes.Approval, "tpl-ing", 1), (group.Mode, group.Anchor, group.MemberCount));
                var member = await db.Runs.AsNoTracking().SingleAsync(r => r.GroupId == approval.GroupId);
                Assert.Equal(("watch-template", 0, approval.RunId), (member.FlowName, member.GroupWave, member.RunId));
                Assert.Null(member.MatchKeysThresholdRows);
            }

            // While what follows is queued, the approval waits for it, so it is never queued twice.
            using (var busy = await GetAsync(client, token, $"/api/v1/runs/{withheldRun}/key-match-approval"))
            {
                Assert.False(busy.RootElement.GetProperty("approvable").GetBoolean());
                Assert.Contains("is queued or running", busy.RootElement.GetProperty("refusal").GetString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            await CleanupAsync(cs, repoId);
        }
    }

    private static async Task SeedAsync(string cs, Guid repoId, string name)
    {
        await using var db = CatalogDatabase.Create(cs);
        var now = DateTime.UtcNow;
        db.Repos.Add(new CatalogRepo { Id = repoId, Name = name, FirstSeenUtc = now, LastSyncUtc = now });
        var ing = Pipeline(repoId, "tpl-ing", "ing", now);
        ing.Yaml = Ingestion;
        var empty = Pipeline(repoId, "tpl-empty", "ing", now);
        empty.Yaml = Ingestion.Replace("name: tpl-ing", "name: tpl-empty", StringComparison.Ordinal);
        db.Pipelines.AddRange(ing, empty, Pipeline(repoId, "watch-template", "hc", now));
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// A run of <paramref name="flowName"/> as the control plane records one a node ran: enqueued, handed out, and completed
    /// through its dispatch ledger with the run.json the engine writes, whose result holds <paramref name="matchKeys"/> (the key
    /// match's outcome, when it ran one) beside a SQL trace far over what a run row keeps of a result, as a real ingestion run's is.
    /// </summary>
    private static async Task<Guid> CompleteAsync(ControlPlaneAppFactory factory, string cs, Guid repoId, string flowName, string kind, string? matchKeys)
    {
        Guid runId;
        await using (var db = CatalogDatabase.Create(cs))
        {
            runId = (await RunQueueStore.EnqueueAsync(db, new RunEnqueueRequest(repoId, flowName, kind), DateTime.UtcNow)).RunId;
            Assert.NotNull(await RunQueueStore.MarkHandedOutAsync(db, runId, 0, Node, DateTime.UtcNow));
        }

        var trace = string.Join(',', Enumerable.Range(1, 300).Select(i => string.Create(CultureInfo.InvariantCulture,
            $"{{\"ordinal\":{i},\"step\":\"upsert\",\"sql\":\"UPDATE trg SET col{i} = src.col{i} {new string('x', 120)}\"}}")));
        var outcome = matchKeys is null ? string.Empty : $",\"matchKeys\":{matchKeys}";
        var artifact = string.Create(CultureInfo.InvariantCulture,
            $"{{\"schemaVersion\":1,\"flowKind\":\"{kind}\",\"flowName\":\"{flowName}\",\"runId\":\"{runId}\",\"success\":true,\"writtenUtc\":\"{DateTime.UtcNow:O}\","
            + $"\"result\":{{\"rowsStaged\":3,\"rowsInserted\":0,\"rowsUpdated\":0,\"durationSeconds\":1.0{outcome},\"sqlTrace\":[{trace}]}}}}");
        Assert.True(artifact.Length > CatalogProjection.MaxResultJsonChars);
        var recorded = await factory.Services.GetRequiredService<IDispatchLedger>()
            .RecordRunOutcomeAsync(runId, Node, 1, RunOutcomeKind.Completed, null, artifact, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(RunOutcomeStatus.Recorded, recorded.Status);
        return runId;
    }

    private static CatalogPipeline Pipeline(Guid repoId, string name, string kind, DateTime now) => new()
    {
        Id = CatalogIdentity.Pipeline(repoId, name),
        RepoId = repoId,
        Name = name,
        Kind = kind,
        ExecutionMode = PipelineExecutionModes.Auto,
        RelativePath = $"{name}.flow.yaml",
        Active = true,
        FirstSeenUtc = now,
        LastSeenUtc = now,
    };

    private static async Task<string> TokenAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri("/api/v1/auth/token", UriKind.Relative),
            new TokenRequest(ControlPlaneAppFactory.BootstrapSecret, null, ["read", "operate"]));
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>();
        Assert.NotNull(token);
        return token.AccessToken;
    }

    private static async Task<HttpResponseMessage> RawGetAsync(HttpClient client, string token, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client, string token, string path)
    {
        using var response = await RawGetAsync(client, token, path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body);
    }

    private static async Task<HttpResponseMessage> ApproveAsync(HttpClient client, string token, Guid runId, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/runs/{runId}/key-match-approval", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task CleanupAsync(string cs, Guid repoId)
    {
        await using var db = CatalogDatabase.Create(cs);
        await db.RunStatements.Where(s => s.RepoId == repoId).ExecuteDeleteAsync();
        await db.RunEvents.Where(e => e.RepoId == repoId).ExecuteDeleteAsync();
        await db.Runs.Where(r => r.RepoId == repoId).ExecuteDeleteAsync();
        await db.RunGroups.Where(g => g.RepoId == repoId).ExecuteDeleteAsync();
        await db.Pipelines.Where(p => p.RepoId == repoId).ExecuteDeleteAsync();
        await db.Repos.Where(r => r.Id == repoId).ExecuteDeleteAsync();
    }
}
