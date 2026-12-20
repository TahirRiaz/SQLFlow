using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Background;
using SqlFlow.Core;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Runs;
using SqlFlow.Core.Secrets;
using SqlFlow.Yaml;

namespace SqlFlow.ControlPlane.Api;

/// <summary>
/// The flows a host module runs after an approved key match, in the same run group (sqlflow/docs/reference/flow/ing-match-keys-threshold.md,
/// Approving a withheld key match): a flow that reads the target's deleted marks and holds what it finds behind a guard of its
/// own, which the person approving the key match approves with it, so one approval lets a large removal of source rows through
/// every gate it meets. Followers are registered in the host's composition root and resolved per request, so one may depend on
/// scoped services; they are asked one at a time, in registration order.
/// </summary>
public interface IKeyMatchApprovalFollowers
{
    /// <summary>
    /// The flows to run after the ingestion flow <paramref name="subject"/> names, each with the parameters it runs with and the
    /// bound it lets through, or none. A refusal the person can act on is a <see cref="SqlFlowException"/>, whose redacted message
    /// the approval shows and which stops the approval: an approval is never queued without what follows it.
    /// </summary>
    Task<IReadOnlyList<KeyMatchApprovalFollower>> FollowersAsync(KeyMatchApprovalSubject subject, CancellationToken ct);
}

/// <summary>
/// What an approval of a key match is about: the ingestion flow and its repository, the table whose rows its key match marks (or
/// deletes), its action (<c>tag</c> or <c>delete</c>), how many rows the approval lets through, and the run whose key match stands
/// (<see cref="KeyMatchRunId"/>). <see cref="MarkedUtc"/> is set when that key match already marked the rows (when its run
/// ended): the approval then runs none of the flow, only what follows it, and a module follows with the flows that have not read
/// those marks since. Null for a key match that withheld its action, which the approval runs again.
/// </summary>
public sealed record KeyMatchApprovalSubject(
    Guid RepoId, string FlowName, RelationalObject Target, string Action, long Rows, Guid KeyMatchRunId, DateTime? MarkedUtc = null);

/// <summary>
/// One flow a module runs after an approved key match: its name and kind in the same repository, the parameters it runs with,
/// what it does in one sentence for the person approving (<see cref="Does"/>), the most it lets through (<see cref="Bound"/>,
/// which the approval echoes back so nothing other than what was shown is approved), and a word the person types to confirm
/// (<see cref="Confirm"/>, where the flow acts, say), or null when none is asked.
/// </summary>
public sealed record KeyMatchApprovalFollower(string FlowName, string FlowKind, RunParameters Parameters, string Does, long Bound, string? Confirm = null);

/// <summary>A flow an approval runs after the ingestion flow, as the approval shows it.</summary>
public sealed record KeyMatchApprovalFollowerDto(string FlowName, string FlowKind, Guid PipelineId, string Does, long Bound, string? Confirm);

/// <summary>
/// What approving a key match does, or why it cannot be approved. The key match is the flow's latest: the run asked about
/// (<see cref="RunId"/>), or a later run of the flow that kept its own (<see cref="LaterRunId"/>), whose count is then the one
/// shown and approved. The plan holds its flow, the table, the action, the rows it withheld (or marked) of the rows it weighed and
/// their share, the threshold that held them and why (<c>threshold</c>, <c>empty-source</c>; empty for one that acted), and when.
/// <see cref="Marked"/> is true when the key match already marked the rows and what follows it has not read them since: the
/// approval then runs only <see cref="Followers"/>, letting exactly those rows through. <see cref="Approvable"/> is false with
/// <see cref="Refusal"/> saying why (the key match acted and nothing waits on it; the flow is busy; the source read no key).
/// <see cref="Confirm"/> is what the person types to confirm, null when nothing is asked.
/// </summary>
public sealed record KeyMatchApprovalPlanDto(
    Guid RunId, Guid RepoId, string FlowName, Guid PipelineId, string Target, string Action, long Rows, long Weighed, double Share,
    int ThresholdPercent, long? ThresholdRows, bool ThresholdFromRun, string Reason, DateTime? AtUtc, bool Approvable, string? Refusal,
    Guid? LaterRunId, IReadOnlyList<KeyMatchApprovalFollowerDto> Followers, string? Confirm, bool Marked = false);

/// <summary>
/// An approval of a withheld key match: the rows the person was shown (<see cref="Expected"/>), the bound each flow that follows
/// was shown with (<see cref="Followers"/>, by flow name), what they typed to confirm, and optionally the pool the runs go to.
/// </summary>
public sealed record KeyMatchApprovalRequest(long? Expected, IReadOnlyDictionary<string, long>? Followers = null, string? Confirm = null, string? Pool = null);

/// <summary>The run group an approval queued: its id, the ingestion flow's run, every member's run in wave order, and its status.</summary>
public sealed record KeyMatchApprovalAccepted(Guid GroupId, Guid RunId, IReadOnlyList<Guid> RunIds, int MemberCount, string Status);

/// <summary>
/// Approving what an ingestion flow's key match withheld (sqlflow/docs/reference/flow/ing-match-keys-threshold.md): <c>GET</c>
/// says what approving a run's withheld key match would do, and <c>POST</c> queues it as one run group, the ingestion flow
/// first with a key match threshold of 100% and a bound of exactly the rows the person was shown
/// (<see cref="RunParameters.MatchKeysThresholdRows"/>), then the flows host modules follow it with. When the flow's latest key
/// match already marked the rows and what follows has not read them since, the group runs only what follows. Both live under the
/// operate scope; an AI client is refused the approval, since it lets a key match mark more than its flow allows.
/// </summary>
public static class KeyMatchApprovalEndpoints
{
    public static RouteGroupBuilder MapKeyMatchApprovalEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet("/runs/{runId:guid}/key-match-approval", PlanAsync)
            .WithTags("Runs")
            .WithName("GetKeyMatchApproval")
            .RequireAuthorization("operate");

        group.MapPost("/runs/{runId:guid}/key-match-approval", ApproveAsync)
            .WithTags("Runs")
            .WithName("ApproveKeyMatch")
            .RequireAuthorization("operate");

        return group;
    }

    private static async Task<Results<Ok<KeyMatchApprovalPlanDto>, ProblemHttpResult>> PlanAsync(
        Guid runId, CatalogDbContext db, YamlDocumentLoader documents, [FromServices] IEnumerable<IKeyMatchApprovalFollowers> followers,
        ILoggerFactory logs, CancellationToken ct)
    {
        var plan = await BuildAsync(runId, db, documents, followers, logs, ct).ConfigureAwait(false);
        return plan.Problem is { } problem ? problem : TypedResults.Ok(plan.Dto!);
    }

    /// <summary>
    /// Queues the approval: refused with 400 for a request without the count it was shown or without the confirmation asked
    /// for, 403 for an AI client, 404 for a run the catalog does not hold, and 409 when the run cannot be approved
    /// (<see cref="KeyMatchApprovalPlanDto.Refusal"/>), or when the count or what follows differs from what the person was shown.
    /// </summary>
    private static async Task<Results<Accepted<KeyMatchApprovalAccepted>, ProblemHttpResult>> ApproveAsync(
        Guid runId, KeyMatchApprovalRequest? request, CatalogDbContext db, YamlDocumentLoader documents,
        [FromServices] IEnumerable<IKeyMatchApprovalFollowers> followers, IRunDispatcher dispatcher, ClaimsPrincipal user, HttpContext http,
        ILoggerFactory logs, CancellationToken ct)
    {
        if (request?.Expected is not > 0)
        {
            return Problem(StatusCodes.Status400BadRequest, "Count required",
                "Give expected, the number of rows you were shown the key match withheld or marked; nothing is approved without it.");
        }

        var plan = await BuildAsync(runId, db, documents, followers, logs, ct).ConfigureAwait(false);
        if (plan.Problem is { } problem)
        {
            return problem;
        }

        var dto = plan.Dto!;
        if (Security.DestructiveOperations.IsRefusedTo(http))
        {
            return TypedResults.Problem(
                detail: Security.DestructiveOperations.Explain(
                    $"An approval of the {dto.Rows.ToString(CultureInfo.InvariantCulture)} row(s) the key match of '{dto.FlowName}' {(dto.Marked ? "marked" : "withheld")}"),
                statusCode: StatusCodes.Status403Forbidden,
                title: Security.DestructiveOperations.RefusedTitle);
        }

        if (!dto.Approvable)
        {
            return Problem(StatusCodes.Status409Conflict, "Not approvable", dto.Refusal!);
        }

        if (request.Expected != dto.Rows)
        {
            return Problem(StatusCodes.Status409Conflict, "Count changed", string.Create(CultureInfo.InvariantCulture,
                $"The key match of run {dto.LaterRunId ?? runId:D} {(dto.Marked ? "marked" : "withheld")} {dto.Rows} row(s), and the approval was given for {request.Expected}. Nothing was queued; look at it again and approve again."));
        }

        var shown = request.Followers ?? new Dictionary<string, long>();
        var asked = dto.Followers.ToDictionary(f => f.FlowName, f => f.Bound, StringComparer.Ordinal);
        if (shown.Count != asked.Count || shown.Any(f => !asked.TryGetValue(f.Key, out var bound) || bound != f.Value))
        {
            return Problem(StatusCodes.Status409Conflict, "What follows changed",
                $"Approving now would run {Describe(asked)} after '{dto.FlowName}', and the approval was given for {Describe(shown)}. Nothing was queued; look at it again and approve again.");
        }

        if (dto.Confirm is { } confirm && !string.Equals(request.Confirm?.Trim(), confirm, StringComparison.OrdinalIgnoreCase))
        {
            return Problem(StatusCodes.Status400BadRequest, "Confirmation required", $"Type {confirm} to confirm.");
        }

        // Rows the key match already marked need none of the flow again: only what follows it runs, in the group's first wave.
        var members = new List<RunScopeMember>();
        var parameters = new Dictionary<string, RunParameters>(StringComparer.Ordinal);
        try
        {
            if (!dto.Marked)
            {
                var approval = new RunParameters { MatchKeysThresholdPercent = 100, MatchKeysThresholdRows = dto.Rows };
                approval.Validate();
                documents.ValidateRunParameters("ing", approval);
                members.Add(new RunScopeMember(dto.FlowName, "ing", 0, string.Empty, dto.PipelineId));
                parameters[dto.FlowName] = approval;
            }

            var wave = dto.Marked ? 0 : 1;
            foreach (var follower in plan.Followers)
            {
                follower.Parameters.Validate();
                documents.ValidateRunParameters(follower.FlowKind, follower.Parameters);
                members.Add(new RunScopeMember(follower.FlowName, follower.FlowKind, wave, string.Empty, CatalogIdentity.Pipeline(dto.RepoId, follower.FlowName)));
                parameters[follower.FlowName] = follower.Parameters;
            }
        }
        catch (SqlFlowException ex)
        {
            return Problem(StatusCodes.Status409Conflict, "Not approvable", $"The approval's runs would not run as given: {SecretHygiene.RedactedMessage(ex)}");
        }

        var result = await dispatcher.EnqueueGroupAsync(
            db,
            new RunGroupEnqueueRequest(
                dto.RepoId, RunGroupModes.Approval, dto.FlowName, members, string.IsNullOrWhiteSpace(request.Pool) ? null : request.Pool.Trim(), null,
                parameters, RequestedBy: RequestActor.Of(user)),
            ct).ConfigureAwait(false);
        return TypedResults.Accepted(
            $"/api/v1/runs/groups/{result.GroupId}",
            new KeyMatchApprovalAccepted(result.GroupId, result.RunIds[0], result.RunIds, members.Count, RunStatuses.Queued));
    }

    /// <summary>The approval of run <paramref name="runId"/> as it stands now, with the followers it would run, or the problem to answer with.</summary>
    private static async Task<(KeyMatchApprovalPlanDto? Dto, IReadOnlyList<KeyMatchApprovalFollower> Followers, ProblemHttpResult? Problem)> BuildAsync(
        Guid runId, CatalogDbContext db, YamlDocumentLoader documents, IEnumerable<IKeyMatchApprovalFollowers> contributors, ILoggerFactory logs,
        CancellationToken ct)
    {
        var run = await db.Runs.AsNoTracking()
            .Where(r => r.RunId == runId)
            .Select(r => new { r.RunId, r.PipelineId, r.RepoId, r.FlowName, r.FlowKind, r.Status, r.StartUtc, r.EndUtc })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (run is null)
        {
            return (null, [], Problem(StatusCodes.Status404NotFound, "Not found", $"No run '{runId}'."));
        }

        if (!string.Equals(run.FlowKind, "ing", StringComparison.OrdinalIgnoreCase) || run.RepoId is not { } repoId)
        {
            return (null, [], Problem(StatusCodes.Status409Conflict, "Not approvable",
                $"Run {runId:D} is a run of '{run.FlowName}', a '{run.FlowKind}' flow; only an ingestion flow's key match withholds rows a person approves."));
        }

        // The key match that stands is the flow's latest: this run's, or a later run's when one kept its own. A card or a note
        // that names an earlier run leads here all the same, and what is approved is the count of the run that stands, which the
        // plan names (LaterRunId when it is not this one).
        var standing = await db.Runs.AsNoTracking()
            .Where(r => r.PipelineId == run.PipelineId && r.MatchKeysJson != null && (r.RunId == run.RunId || r.StartUtc > run.StartUtc))
            .OrderByDescending(r => r.StartUtc)
            .ThenByDescending(r => r.EndUtc)
            .Select(r => new { r.RunId, r.StartUtc, r.EndUtc, r.MatchKeysJson })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (standing is null)
        {
            return (null, [], Problem(StatusCodes.Status409Conflict, "Not approvable",
                $"Run {runId:D} of '{run.FlowName}' kept no key match, and no later run of it did: it ran none, ended before it, or ended before the catalog kept a run's key match. Run '{run.FlowName}' again: if its key match holds the rows again, approve them then."));
        }

        MatchKeyOutcome? outcome;
        try
        {
            outcome = MatchKeyOutcome.FromJson(standing.MatchKeysJson);
        }
        catch (SqlFlowException ex)
        {
            return (null, [], Problem(StatusCodes.Status409Conflict, "Not approvable", $"Run {standing.RunId:D} of '{run.FlowName}': {ex.Message}"));
        }

        if (outcome is null)
        {
            return (null, [], Problem(StatusCodes.Status409Conflict, "Not approvable",
                $"Run {standing.RunId:D} of '{run.FlowName}' kept a key match outcome that holds nothing this engine reads."));
        }

        Guid? laterRunId = standing.RunId == run.RunId ? null : standing.RunId;
        var target = string.Empty;
        string? refusal = null;
        RelationalObject? table = null;
        var pipeline = await db.Pipelines.AsNoTracking()
            .Where(p => p.Id == run.PipelineId)
            .Select(p => new { p.Active, p.Kind, p.Yaml })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (pipeline is not { Active: true } || !string.Equals(pipeline.Kind, "ing", StringComparison.OrdinalIgnoreCase))
        {
            refusal = $"'{run.FlowName}' is no longer an active ingestion flow in the catalog, so nothing of it can be run again.";
        }
        else
        {
            try
            {
                if (documents.Parse(pipeline.Yaml, "<catalog>") is IngestionFlowDocument { Document.Flow: var flow })
                {
                    table = flow.Target.Table;
                    target = table.QualifiedName;
                    if (!flow.Load.MatchKeysInSourceAndTarget)
                    {
                        refusal = $"'{run.FlowName}' no longer runs the key match (load.matchKeysInSourceAndTarget), so a run of it marks nothing.";
                    }
                }
                else
                {
                    refusal = $"The catalog's copy of '{run.FlowName}' is no longer an ingestion flow.";
                }
            }
            catch (SqlFlowException ex)
            {
                refusal = $"The catalog's copy of '{run.FlowName}' does not load: {SecretHygiene.RedactedMessage(ex)} Fix the document and sync the repository again.";
            }
        }

        var standingRun = laterRunId is { } later ? $"A later run of '{run.FlowName}', {later:D}," : $"The key match of run {runId:D}";
        var acted = string.Create(CultureInfo.InvariantCulture,
            $"{standingRun} {(laterRunId is null ? "withheld nothing: it" : "ran the key match and")} {(outcome.Action == "delete" ? "deleted" : "marked")} {outcome.AffectedRows} row(s), so nothing waits for an approval.");

        // A key match that acted marked the rows itself: nothing of the flow runs again, but what follows it may not have read the
        // marks yet (a gate of its own holds what it finds, say), and a module says so when asked.
        var marked = outcome.Withheld is null && string.Equals(outcome.Action, "tag", StringComparison.Ordinal) && outcome.AffectedRows > 0;
        var rows = marked ? outcome.AffectedRows : outcome.CandidateRows;
        refusal ??= outcome.Withheld switch
        {
            null when !marked => acted,
            null => null,
            MatchKeyWithheldReasons.EmptySource =>
                "The source's key read landed no key at all, which is more often a broken read than a source that removed everything, and no approval lets it through. Check what the flow reads, then run it again. A flow whose source may be empty says so with matchKeys.allowEmptySource.",
            _ when outcome.CandidateRows <= 0 => $"{standingRun} withheld no row.",
            _ => null,
        };

        if (refusal is null)
        {
            var busy = await db.Runs.AsNoTracking()
                .Where(r => r.PipelineId == run.PipelineId && (r.Status == RunStatuses.Queued || r.Status == RunStatuses.Running))
                .Select(r => (Guid?)r.RunId)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (busy is { } busyRun)
            {
                refusal = $"Run {busyRun:D} of '{run.FlowName}' is queued or running; approve once it ends, since its key match may come to another count.";
            }
        }

        var follows = new List<KeyMatchApprovalFollower>();
        var followerDtos = new List<KeyMatchApprovalFollowerDto>();
        if (refusal is null && table is not null)
        {
            var subject = new KeyMatchApprovalSubject(
                repoId, run.FlowName, table, outcome.Action, rows, standing.RunId, marked ? standing.EndUtc ?? standing.StartUtc : null);
            foreach (var contributor in contributors)
            {
                try
                {
                    follows.AddRange(await contributor.FollowersAsync(subject, ct).ConfigureAwait(false));
                }
                catch (SqlFlowException ex)
                {
                    refusal = $"What follows '{run.FlowName}' could not be settled: {SecretHygiene.RedactedMessage(ex)}";
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logs.CreateLogger(typeof(KeyMatchApprovalEndpoints)).LogError(
                        ex, "Settling what follows an approval of run {RunId} of {Flow} failed in {Contributor}", runId, run.FlowName, contributor.GetType().FullName);
                    refusal = $"What follows '{run.FlowName}' could not be settled ({contributor.GetType().Name} failed; the control plane's log says why), so nothing is approved without it.";
                    break;
                }
            }

            if (refusal is null)
            {
                (followerDtos, refusal) = await FollowersAsync(db, repoId, run.FlowName, follows, ct).ConfigureAwait(false);
            }

            // Marks nothing that follows waits on are done with: there is nothing to approve.
            if (refusal is null && marked && followerDtos.Count == 0)
            {
                refusal = acted;
            }
        }

        var confirmWords = followerDtos.Select(f => f.Confirm).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var dto = new KeyMatchApprovalPlanDto(
            run.RunId, repoId, run.FlowName, run.PipelineId, target, outcome.Action, rows, outcome.TotalRows,
            outcome.TotalRows > 0 ? Math.Round(rows * 100.0 / outcome.TotalRows, 1) : 0,
            outcome.ThresholdPercent, outcome.ThresholdRows, outcome.ThresholdFromRun, outcome.Withheld ?? string.Empty, standing.EndUtc ?? standing.StartUtc,
            refusal is null, refusal, laterRunId, refusal is null ? followerDtos : [], refusal is null && confirmWords.Count > 0 ? string.Join(", ", confirmWords) : null,
            refusal is null && marked);
        return (dto, refusal is null ? follows : [], null);
    }

    /// <summary>
    /// The followers as the approval shows them, each an active flow of the repository that is not queued or running and is
    /// followed once; or why they cannot run.
    /// </summary>
    private static async Task<(List<KeyMatchApprovalFollowerDto> Followers, string? Refusal)> FollowersAsync(
        CatalogDbContext db, Guid repoId, string flowName, IReadOnlyList<KeyMatchApprovalFollower> follows, CancellationToken ct)
    {
        var dtos = new List<KeyMatchApprovalFollowerDto>(follows.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal) { flowName };
        foreach (var follower in follows)
        {
            if (!seen.Add(follower.FlowName))
            {
                return ([], $"'{follower.FlowName}' is named twice among what follows '{flowName}'; a flow runs once in an approval.");
            }

            var pipelineId = CatalogIdentity.Pipeline(repoId, follower.FlowName);
            var pipeline = await db.Pipelines.AsNoTracking()
                .Where(p => p.Id == pipelineId && p.RepoId == repoId)
                .Select(p => new { p.Active, p.Kind })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (pipeline is not { Active: true } || !string.Equals(pipeline.Kind, follower.FlowKind, StringComparison.OrdinalIgnoreCase))
            {
                return ([], $"'{follower.FlowName}', which follows '{flowName}', is not an active '{follower.FlowKind}' flow of the repository.");
            }

            var busy = await db.Runs.AsNoTracking()
                .Where(r => r.PipelineId == pipelineId && (r.Status == RunStatuses.Queued || r.Status == RunStatuses.Running))
                .Select(r => (Guid?)r.RunId)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (busy is { } running)
            {
                return ([], $"Run {running:D} of '{follower.FlowName}', which follows '{flowName}', is queued or running; approve once it ends, so what it holds is what you are shown.");
            }

            dtos.Add(new KeyMatchApprovalFollowerDto(follower.FlowName, follower.FlowKind, pipelineId, follower.Does, follower.Bound, follower.Confirm));
        }

        return (dtos, null);
    }

    private static string Describe(IReadOnlyDictionary<string, long> followers)
        => followers.Count == 0
            ? "nothing"
            : string.Join(", ", followers.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => string.Create(CultureInfo.InvariantCulture, $"'{f.Key}' (at most {f.Value})")));

    private static ProblemHttpResult Problem(int status, string title, string detail)
        => TypedResults.Problem(detail: detail, statusCode: status, title: title);
}
