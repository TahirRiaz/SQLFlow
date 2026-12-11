using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Background;
using SqlFlow.Core;
using SqlFlow.Core.Runs;

namespace SqlFlow.ControlPlane.Api;

/// <summary>A schedule as the API returns it: its timing, its members (<paramref name="MemberPipelineIds"/>, the flows
/// that joined it, which every fire runs), lifecycle flags, source, and the next/last fire.
/// <paramref name="MaxConcurrency"/> is how many members one fire runs at once (null = unbounded).
/// <paramref name="LastCounts"/> is how the last fire actually ended: its members tallied by lifecycle state (the one
/// run's own state for a single-member fire), null when the schedule has never fired or its runs have aged out. It is
/// what makes "did the last execution succeed" answerable from the list without opening the run board.
/// <paramref name="LastStartedUtc"/>, <paramref name="LastEndedUtc"/> and <paramref name="LastDurationSeconds"/> say
/// when that fire ran and how long it took: from its first member's start to its last member's end
/// (<see cref="RunSetTiming"/>), or the one run's own start, end and duration for a single-member fire. The end and the
/// duration stay null while the fire is still executing, and every one of them is null when the schedule has never fired
/// or its runs have aged out.
/// <para><paramref name="AfterSchedules"/> are the schedules this one CHAINS BEHIND, empty when it is clock driven. A
/// chained schedule has no cadence of its own and a null <paramref name="NextFireUtc"/>: it becomes due once, when its
/// parents' fires complete, and with several parents it waits for all of them.
/// <paramref name="LastStaleParents"/> names any parent that had not run within
/// <paramref name="ParentFreshnessHours"/> at the last fire, which proceeded anyway; it is null when everything was
/// current. <paramref name="TriggersSchedules"/> is the other direction, the schedules this one
/// sets off when it finishes, in chain order. It is on the DTO so a client can tell an operator what starting this
/// schedule will actually run: firing the head of a five-link chain dispatches all five, and a run dialog that shows
/// only the head's own members would understate what was just asked for. Each link keeps its OWN wave-ordered run
/// group; the chain sequences whole groups, it does not merge their waves.</para></summary>
public sealed record ScheduleDto(
    Guid Id, Guid RepoId, string Name, IReadOnlyList<Guid> MemberPipelineIds, string? Cron, int? IntervalSeconds, string Timezone,
    bool Enabled, bool Catchup, bool Paused, string Source, DateTime? NextFireUtc, DateTime? LastFireUtc, Guid? LastRunId,
    Guid? LastGroupId, bool LastGroupActive, DateTime CreatedUtc, DateTime UpdatedUtc, int? MaxConcurrency,
    RunGroupCountsDto? LastCounts, IReadOnlyList<string>? AfterSchedules = null,
    IReadOnlyList<ScheduleChainLinkDto>? TriggersSchedules = null,
    int ParentFreshnessHours = 24, string? LastStaleParents = null,
    string? Operation = null, [property: System.Text.Json.Serialization.JsonConverter(typeof(SqlFlow.Core.Runs.RunValuesJsonConverter))] IReadOnlyDictionary<string, string>? Values = null,
    DateTime? LastStartedUtc = null, DateTime? LastEndedUtc = null, double? LastDurationSeconds = null);

/// <summary>One link a schedule sets off, in chain order: the schedule that will fire, how many flows it runs, and
/// whether it is currently able to (a disabled or paused link stops the chain there, and an operator about to start
/// the head needs to see that before wondering why the tail never ran).</summary>
public sealed record ScheduleChainLinkDto(
    Guid Id, string Name, int Depth, int MemberCount, bool Enabled, bool Paused);

/// <summary>
/// The YAML behind a schedule: where git declares its cadence and the text of that declaration. A schedule declared
/// by an inline <c>schedule:</c> block serves its declaring flow's document (the pipeline row's secret-redacted copy,
/// so this read can never leak a literal credential); one declared in a <c>schedules.yaml</c> serves that library
/// file. <paramref name="Yaml"/> is null for an API-created schedule, which has no file behind it, and for a
/// git schedule whose declaring flow has left the estate.
/// </summary>
public sealed record ScheduleDefinitionDto(
    Guid ScheduleId, string Name, string Source, string? Path, string? FlowName, Guid? PipelineId, string? Yaml);

/// <summary>The body to create an ad-hoc API schedule: the member flows it runs, exactly one of cron /
/// intervalSeconds, and optionally a name (defaulting to the first member's flow name). Membership is what a fire
/// runs, so a schedule with no members is rejected.
/// <para><paramref name="MaxConcurrency"/> bounds how many members one fire executes at once. Omitted takes the
/// product's default (<see cref="ScheduleFireDefaults"/>, SQLFlow's being <see cref="ScheduleDefaults.MaxConcurrency"/>);
/// <c>0</c> asks for unbounded.</para>
/// <para><paramref name="Operation"/> and <paramref name="Values"/> are what every fire passes to the members of a
/// registered flow kind that declares the operation (or to every member of a registered kind when no operation is
/// named); at least one member's kind must accept them.</para></summary>
public sealed record CreateScheduleRequest(
    Guid RepoId, IReadOnlyList<string> Members, string? Cron, int? IntervalSeconds, string? Timezone, bool? Enabled,
    bool? Catchup = null, string? Name = null, int? MaxConcurrency = null, string? Operation = null,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(SqlFlow.Core.Runs.RunValuesJsonConverter))] IReadOnlyDictionary<string, string>? Values = null);

/// <summary>The created-schedule acknowledgement.</summary>
public sealed record ScheduleCreated(Guid Id, DateTime? NextFireUtc);

/// <summary>The manual run-now acknowledgement: the run the fire enqueued (the group's first member when several
/// members fired), plus the run group and member count when the fire ran several members as one wave-ordered
/// group.</summary>
public sealed record ScheduleRunAccepted(Guid RunId, Guid? GroupId = null, int MemberCount = 1);

/// <summary>One flow a schedule runs: the wave that orders it within the fire and the batch it carries, so the run
/// board can group or filter the plan by batch and a fire can be narrowed to one batch's flows. <see cref="PipelineId"/>
/// is the flow itself, so a reader of the plan can open it rather than searching for the name; null only for a member
/// whose pipeline row the expansion did not resolve.</summary>
public sealed record SchedulePlanMemberDto(string FlowName, string FlowKind, int Wave, string Batch, Guid? PipelineId);

/// <summary>
/// When a schedule next runs and exactly what it executes: the cadence (so "when does this source get updated" is
/// answerable) plus the lineage-resolved flows in wave order (so "what runs, and in which order" is too). Members are
/// ordered by wave; every member sharing a wave runs concurrently, and a wave starts only once the previous one has
/// finished.
/// </summary>
public sealed record SchedulePlanDto(
    Guid ScheduleId, Guid RepoId, string Name, string? Cron, int? IntervalSeconds, string Timezone,
    bool Enabled, bool Paused, DateTime? NextFireUtc, DateTime? LastFireUtc, string Anchor, int MemberCount,
    int WaveCount, IReadOnlyList<SchedulePlanMemberDto> Members);

/// <summary>
/// What every flow a schedule runs is given when it fires: the operation, the value each parameter of its document takes and
/// where it comes from (the schedule, or the flow's default), the settings its document gives a run, and what would refuse
/// the run. Read the way a fire applies the schedule (<see cref="ScheduleFire.TakesKindArguments"/>) and the way the member's
/// kind resolves a run's values (<see cref="RunValueResolution"/>), so the preview is what a fire does.
/// <see cref="Values"/> is the schedule's own <c>values</c>; <see cref="Members"/> are in wave order, as they run.
/// </summary>
public sealed record ScheduleParametersDto(
    Guid ScheduleId, string Name, string? Operation,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(SqlFlow.Core.Runs.RunValuesJsonConverter))] IReadOnlyDictionary<string, string> Values,
    IReadOnlyList<ScheduleMemberParametersDto> Members);

/// <summary>
/// One flow a schedule runs, and what it is given when the schedule fires. <see cref="TakesScheduleArguments"/> is false for
/// a built-in kind, and for a kind without the schedule's operation: it runs as routed, with its document's own values, and
/// <see cref="Note"/> says so. <see cref="Values"/> is what the run takes for each declared parameter (with where each comes
/// from), then the kind's own run values the schedule gives, then any value the flow does not declare.
/// <see cref="Problems"/> lists what would refuse the run, each naming the parameter or argument; empty when it would start.
/// </summary>
public sealed record ScheduleMemberParametersDto(
    string FlowName, string FlowKind, int Wave, Guid? PipelineId, bool TakesScheduleArguments, string? Operation,
    IReadOnlyList<DeclaredRunParameter> Parameters, IReadOnlyList<ResolvedRunValue> Values, IReadOnlyList<RunSetting> Settings,
    IReadOnlyList<KindRunValue> KindValues, string? Note, IReadOnlyList<string> Problems);

/// <summary>
/// The schedule surface over the catalog. The reads (list, detail) are mapped under the "read" scope; the mutations
/// (create an ad-hoc schedule, pause/resume an operational override, delete) under "operate". A schedule fires by
/// enqueuing onto the durable run queue, so this surface only manages WHEN; the run itself goes through the same
/// path as a manual trigger.
/// </summary>
public static class ScheduleEndpoints
{
    public static RouteGroupBuilder MapScheduleReadEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var schedules = group.MapGroup("/schedules").WithTags("Schedules");
        schedules.MapGet("/", ListSchedulesAsync).WithName("ListSchedules");
        schedules.MapGet("/{id:guid}", GetScheduleAsync).WithName("GetSchedule");
        schedules.MapGet("/{id:guid}/definition", GetScheduleDefinitionAsync).WithName("GetScheduleDefinition");
        schedules.MapGet("/{id:guid}/plan", GetSchedulePlanAsync).WithName("GetSchedulePlan");
        schedules.MapGet("/{id:guid}/parameters", GetScheduleParametersAsync).WithName("GetScheduleParameters");
        return group;
    }

    public static RouteGroupBuilder MapScheduleWriteEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var schedules = group.MapGroup("/schedules").WithTags("Schedules");
        schedules.MapPost("/", CreateScheduleAsync).WithName("CreateSchedule");
        schedules.MapPost("/{id:guid}/run", RunScheduleAsync).WithName("RunScheduleNow");
        schedules.MapPost("/{id:guid}/pause", PauseScheduleAsync).WithName("PauseSchedule");
        schedules.MapPost("/{id:guid}/resume", ResumeScheduleAsync).WithName("ResumeSchedule");
        schedules.MapDelete("/{id:guid}", DeleteScheduleAsync).WithName("DeleteSchedule");
        return group;
    }

    /// <summary>
    /// The schedules, paged and ordered by name, narrowed by repo, membership (<c>pipelineId</c>), origin
    /// (<c>source</c>), <c>enabled</c>, and a free-text <c>search</c> over the name. The search is server-side
    /// because the paging is: an estate runs hundreds of schedules, so filtering only the rows of the page in hand
    /// would hide every match on the pages behind it.
    /// </summary>
    private static async Task<Ok<PagedResult<ScheduleDto>>> ListSchedulesAsync(
        CatalogDbContext db, Guid? repoId, Guid? pipelineId, string? source, bool? enabled, string? search,
        int? page, int? pageSize, CancellationToken ct)
    {
        var (p, size) = PageRequest.Normalize(page, pageSize);
        var query = db.Schedules.AsNoTracking().AsQueryable();
        if (repoId is { } r)
        {
            query = query.Where(s => s.RepoId == r);
        }

        if (pipelineId is { } pid)
        {
            // "Which schedules run this flow?", answered by MEMBERSHIP rather than ownership. A flow that declares no
            // schedule of its own but joined one with 'schedule: <name>' is still listed here, which is the whole
            // point: it is scheduled, and the GUI must be able to say so.
            query = query.Where(s => db.ScheduleMembers.Any(m => m.ScheduleId == s.Id && m.PipelineId == pid));
        }

        if (!string.IsNullOrWhiteSpace(source))
        {
            var normalized = source.Trim().ToLowerInvariant();
            query = query.Where(s => s.Source == normalized);
        }

        if (enabled is { } e)
        {
            query = query.Where(s => s.Enabled == e);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            // The name is what a person knows a schedule by (it is what a flow joins with 'schedule: <name>', and
            // names are source-prefixed), so a substring of it is the whole search. Matching is left to the column's
            // case-insensitive collation rather than a ToLower() that would defeat the index.
            var term = search.Trim();
            query = query.Where(s => s.Name.Contains(term));
        }

        var ordered = query.OrderBy(s => s.Name).ThenBy(s => s.Id);
        var total = await ordered.LongCountAsync(ct).ConfigureAwait(false);
        var rows = await ordered.Skip((p - 1) * size).Take(size)
            .Select(Project(db)).ToListAsync(ct).ConfigureAwait(false);
        var items = await WithLastFireOutcomeAsync(db, rows, ct).ConfigureAwait(false);
        return TypedResults.Ok(new PagedResult<ScheduleDto>(items, p, size, total));
    }

    private static async Task<Results<Ok<ScheduleDto>, ProblemHttpResult>> GetScheduleAsync(
        Guid id, CatalogDbContext db, CancellationToken ct)
    {
        var row = await db.Schedules.AsNoTracking().Where(s => s.Id == id)
            .Select(Project(db)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        var dto = await WithLastFireOutcomeAsync(db, [row], ct).ConfigureAwait(false);
        return TypedResults.Ok(dto[0]);
    }

    /// <summary>
    /// The YAML that defines a schedule, so "why does this fire at 04:15" is answerable from the GUI without going
    /// to git. The sync records where git declares the cadence; an inline block resolves to its declaring flow's
    /// stored (secret-redacted) document, a library entry to the <c>schedules.yaml</c> text kept on the row. An
    /// API-created schedule has no file, and answers with a null document rather than a fabricated one.
    /// </summary>
    private static async Task<Results<Ok<ScheduleDefinitionDto>, ProblemHttpResult>> GetScheduleDefinitionAsync(
        Guid id, CatalogDbContext db, CancellationToken ct)
    {
        var schedule = await db.Schedules.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => new
            {
                s.Id, s.RepoId, s.Name, s.Source, s.DefinitionPath, s.DefinitionFlow, s.DefinitionYaml,
            })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (schedule is null)
        {
            return TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        if (schedule.DefinitionFlow is not { Length: > 0 } flowName)
        {
            return TypedResults.Ok(new ScheduleDefinitionDto(
                schedule.Id, schedule.Name, schedule.Source, schedule.DefinitionPath, null, null, schedule.DefinitionYaml));
        }

        // The declaring flow's document is the definition: it is served from the pipeline row rather than copied onto
        // the schedule, so it stays in step with the flow and carries the same redaction every other YAML read does.
        var pipelineId = CatalogIdentity.Pipeline(schedule.RepoId, flowName);
        var pipeline = await db.Pipelines.AsNoTracking()
            .Where(pl => pl.Id == pipelineId)
            .Select(pl => new { pl.Id, pl.RelativePath, pl.Yaml })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return TypedResults.Ok(new ScheduleDefinitionDto(
            schedule.Id, schedule.Name, schedule.Source, pipeline?.RelativePath ?? schedule.DefinitionPath,
            flowName, pipeline?.Id, pipeline?.Yaml));
    }

    /// <summary>
    /// The schedule's cadence plus the flows it actually runs, in wave order. The membership comes from the same
    /// <see cref="RunScopeExpander"/> the fire itself uses, so this answers "when does this source get updated, and
    /// what runs in which order" with exactly what the scheduler will enqueue rather than a second opinion.
    /// </summary>
    private static async Task<Results<Ok<SchedulePlanDto>, ProblemHttpResult>> GetSchedulePlanAsync(
        Guid id, CatalogDbContext db, CancellationToken ct)
    {
        var schedule = await db.Schedules.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        if (schedule is null)
        {
            return TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        var expansion = await RunScopeExpander
            .ExpandScheduleAsync(db, schedule.RepoId, schedule.Id, schedule.Name, batchFilter: null, ct).ConfigureAwait(false);

        var members = expansion.Members
            .Select(m => new SchedulePlanMemberDto(m.FlowName, m.FlowKind, m.Wave, m.Batch, m.PipelineId))
            .ToList();
        return TypedResults.Ok(new SchedulePlanDto(
            schedule.Id, schedule.RepoId, schedule.Name, schedule.Cron,
            schedule.IntervalSeconds, schedule.Timezone, schedule.Enabled, schedule.Paused, schedule.NextFireUtc,
            schedule.LastFireUtc, expansion.Anchor, members.Count,
            members.Select(m => m.Wave).Distinct().Count(), members));
    }

    /// <summary>
    /// What each flow the schedule runs is given when it fires (<see cref="ScheduleParametersDto"/>): the members a fire
    /// expands to, in wave order; for each, whether it takes the schedule's operation and values, the operation it runs,
    /// the value each parameter of its document takes and where it comes from, its document's run settings, and what would
    /// refuse the run, including the refusal the fire itself would meet. Reads the catalog's copy of each member's document;
    /// nothing is enqueued.
    /// </summary>
    private static async Task<Results<Ok<ScheduleParametersDto>, ProblemHttpResult>> GetScheduleParametersAsync(
        Guid id, CatalogDbContext db, SqlFlow.Yaml.YamlDocumentLoader documents, CancellationToken ct)
    {
        var schedule = await db.Schedules.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        if (schedule is null)
        {
            return TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        var expansion = await RunScopeExpander
            .ExpandScheduleAsync(db, schedule.RepoId, schedule.Id, schedule.Name, batchFilter: null, ct).ConfigureAwait(false);
        var ids = expansion.Members.Where(m => m.PipelineId is not null).Select(m => m.PipelineId!.Value).ToList();
        var documentsById = await db.Pipelines.AsNoTracking().Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.Yaml, p.RelativePath })
            .ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var values = RunParameters.ValuesFromJson(schedule.ValuesJson);
        var hasArguments = schedule.Operation is not null || values.Count > 0;
        var none = new Dictionary<string, string>(StringComparer.Ordinal);

        var members = new List<ScheduleMemberParametersDto>(expansion.Members.Count);
        foreach (var member in expansion.Members)
        {
            var kind = documents.FindKind(member.FlowKind);
            var takes = ScheduleFire.TakesKindArguments(documents, schedule, member.FlowKind);
            var defaultOperation = documents.PerformedOperation(member.FlowKind, operation: null)?.Name;
            var operation = ScheduleFire.PerformedOperation(documents, schedule, member.FlowKind)?.Name;

            // The run the fire queues: the schedule's operation and values for a member that takes them, none otherwise,
            // explained as a run form explains its own and checked as the fire checks it.
            var document = member.PipelineId is { } pipelineId && documentsById.TryGetValue(pipelineId, out var row) ? row : null;
            var explained = RunExplanation.Explain(
                documents, member.FlowKind, document?.Yaml ?? string.Empty, document?.RelativePath ?? member.FlowName,
                takes ? schedule.Operation : null, takes ? values : none, payload: null);

            string? note = null;
            if (!takes && hasArguments)
            {
                note = kind is null
                    ? "A built-in kind takes no operation or values: this flow runs as its document defines."
                    : $"Its kind has no operation '{schedule.Operation}': this flow runs its default operation ({defaultOperation}) with its document's own values.";
            }

            var settings = explained.Inputs.Settings
                .Where(s => s.Operations.Count == 0 || operation is null || s.Operations.Contains(operation, StringComparer.Ordinal))
                .ToList();
            members.Add(new ScheduleMemberParametersDto(
                member.FlowName, member.FlowKind, member.Wave, member.PipelineId, takes, operation,
                explained.Inputs.Parameters, explained.Values, settings, explained.Inputs.KindValues, note, explained.Problems));
        }

        return TypedResults.Ok(new ScheduleParametersDto(schedule.Id, schedule.Name, schedule.Operation, values, members));
    }

    private static async Task<Results<Created<ScheduleCreated>, ProblemHttpResult>> CreateScheduleAsync(
        CreateScheduleRequest request, CatalogDbContext db, SqlFlow.Yaml.YamlDocumentLoader documents, TimeProvider clock,
        CancellationToken ct)
    {
        if (request is null || request.Members is not { Count: > 0 })
        {
            return TypedResults.Problem(
                detail: "A schedule requires at least one member flow: membership is what a fire runs.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        var timezone = string.IsNullOrWhiteSpace(request.Timezone) ? "UTC" : request.Timezone.Trim();
        if (!ScheduleClock.TryValidate(request.Cron, request.IntervalSeconds, timezone, out var error))
        {
            return TypedResults.Problem(detail: error, statusCode: StatusCodes.Status400BadRequest, title: "Invalid schedule");
        }

        var members = request.Members
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (members.Count == 0)
        {
            return TypedResults.Problem(
                detail: "A schedule requires at least one non-blank member flow name.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        // Every member must be a real, active flow: a schedule pointing at a name that does not exist would sit in
        // the catalog looking armed while firing nothing.
        var memberIds = members.ToDictionary(m => CatalogIdentity.Pipeline(request.RepoId, m), m => m);
        var active = await db.Pipelines.AsNoTracking()
            .Where(pl => pl.RepoId == request.RepoId && pl.Active && memberIds.Keys.Contains(pl.Id))
            .Select(pl => new { pl.Id, pl.Kind }).ToListAsync(ct).ConfigureAwait(false);
        var missing = memberIds.Where(kv => active.All(a => a.Id != kv.Key)).Select(kv => kv.Value).ToList();
        if (missing.Count > 0)
        {
            return TypedResults.Problem(
                detail: $"No active pipeline in repo '{request.RepoId}' for: {string.Join(", ", missing)}.",
                statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        // A lineage description is never run, so a schedule cannot take one as a member: its fires would queue a run no
        // node will ever execute.
        var neverRun = active.FirstOrDefault(a => SqlFlow.Yaml.YamlDocumentLoader.NeverRunReason(a.Kind) is not null);
        if (neverRun is not null)
        {
            return TypedResults.Problem(
                detail: $"'{memberIds[neverRun.Id]}': {SqlFlow.Yaml.YamlDocumentLoader.NeverRunReason(neverRun.Kind)}",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid schedule");
        }

        // A schedule's operation and values are run arguments its fires pass on, so they are validated here exactly as
        // a trigger's are: by every member kind that would take them, and at least one member must take them, or the
        // schedule would carry arguments no fire ever uses.
        var operation = string.IsNullOrWhiteSpace(request.Operation) ? null : request.Operation.Trim();
        var values = request.Values is { Count: > 0 } declared
            ? new Dictionary<string, string>(declared, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (operation is not null || values.Count > 0)
        {
            var kindArguments = new RunParameters { Operation = operation, Values = values };
            try
            {
                kindArguments.Validate();
                var takers = active
                    .Select(a => documents.FindKind(a.Kind))
                    .Where(kind => kind is not null
                        && (operation is null || kind.Operations.Any(o => string.Equals(o.Name, operation, StringComparison.Ordinal))))
                    .ToList();
                if (takers.Count == 0)
                {
                    return TypedResults.Problem(
                        detail: operation is null
                            ? "values apply to members of a registered flow kind; none of this schedule's members is one."
                            : $"No member of this schedule is of a flow kind that declares the operation '{operation}'.",
                        statusCode: StatusCodes.Status400BadRequest, title: "Invalid run parameters");
                }

                foreach (var kind in takers)
                {
                    documents.ValidateRunParameters(kind!.FlowType, kindArguments);
                }
            }
            catch (SqlFlow.Core.SqlFlowException ex)
            {
                return TypedResults.Problem(
                    detail: ex.Message, statusCode: StatusCodes.Status400BadRequest, title: "Invalid run parameters");
            }
        }

        // The name is this schedule's identity in the repo. The store checks it and inserts under the repo's
        // schedule-name lock, the one a catalog sync takes too, so a name a git-declared or API schedule holds (or a
        // concurrent sync is writing) is a 409, never a race into the unique index.
        var name = string.IsNullOrWhiteSpace(request.Name) ? members[0] : request.Name.Trim();
        var now = clock.GetUtcNow().UtcDateTime;
        // A cron whose date never comes has no next fire: the schedule is created parked, so it never fires on its own
        // and a run-now still fires it. Arming it at "now" would fire it once at the next tick for no occurrence.
        var next = ScheduleClock.NextFire(request.Cron, request.IntervalSeconds, timezone, now);
        Guid id;
        try
        {
            id = await ScheduleStore.CreateApiScheduleAsync(
                db, request.RepoId, name, members, request.Cron, request.IntervalSeconds, timezone,
                request.Enabled ?? true, request.Catchup ?? false, documents.FireDefaults.Resolve(request.MaxConcurrency, out _),
                next, now, operation, values, ct).ConfigureAwait(false);
        }
        catch (ScheduleNameTakenException ex)
        {
            return TypedResults.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict, title: "Duplicate schedule");
        }
        catch (ScheduleNamesBusyException ex)
        {
            return TypedResults.Problem(detail: ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Schedules busy");
        }

        return TypedResults.Created($"/api/v1/schedules/{id}", new ScheduleCreated(id, next));
    }

    /// <summary>
    /// Fires a schedule right now, on demand: it enqueues the schedule's member set through the same durable path the
    /// automatic scheduler and a direct manual trigger take, and stamps the schedule so the fire is visible in its
    /// "last run". One member enqueues one run; several expand in wave order into a run group, and the response points
    /// at the group. The cadence is untouched (the next scheduled fire does not move), so this is a safe way to test a
    /// schedule.
    /// <para>
    /// The optional <c>batch</c> query parameter narrows the fire to members carrying that <c>batch:</c> tag: "run the
    /// nightly, but only the small tables". It may be repeated (<c>?batch=small&amp;batch=medium</c>) to run several
    /// batches at once, and can only ever select a subset of the schedule's own members. It carries an explicit
    /// <see cref="FromQueryAttribute"/> because minimal-API binding only infers an array parameter as a query
    /// collection on methods that cannot carry a body; on this POST an uninferred <c>string[]</c> would be read from
    /// the (absent) JSON body and silently bind to null, firing the whole schedule instead of the chosen batches.
    /// </para>
    /// <para>
    /// <c>chain=false</c> keeps the fire to THIS schedule: the schedules chained behind it are marked as having
    /// already consumed this fire, so they do not follow. It defaults to true, which is what the schedule does when
    /// the clock fires it, so a manual run is not silently a different execution from the automatic one.
    /// </para>
    /// Answers 202 with the run (and group) reference, 404 for an unknown schedule, and 409 when nothing is runnable.
    /// </summary>
    private static async Task<Results<Accepted<ScheduleRunAccepted>, ProblemHttpResult>> RunScheduleAsync(
        Guid id, [FromQuery] string[]? batch, DateTime? from, DateTime? to, bool? chain,
        CatalogDbContext db, IRunDispatcher dispatcher, SqlFlow.Yaml.YamlDocumentLoader documents, TimeProvider clock,
        ClaimsPrincipal user, CancellationToken ct)
    {
        var schedule = await db.Schedules.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        if (schedule is null)
        {
            return TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        // The optional from/to window turns the fire into a backfill: the schedule re-processes the source for that
        // date range (its integration roots re-land the slice, its silver flows re-pull from the source minimum). It
        // is validated here, at the trust boundary, exactly as a single-flow trigger's window is.
        RunParameters? backfillWindow = null;
        if (from is not null || to is not null)
        {
            backfillWindow = new RunParameters { BackfillFrom = from, BackfillTo = to };
            try
            {
                backfillWindow.Validate();
            }
            catch (SqlFlow.Core.SqlFlowException ex)
            {
                return TypedResults.Problem(
                    detail: ex.Message, statusCode: StatusCodes.Status400BadRequest, title: "Invalid run parameters");
            }
        }

        var filter = batch is null
            ? null
            : batch.Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim())
                .Distinct(StringComparer.Ordinal).ToList();
        var now = clock.GetUtcNow().UtcDateTime;
        ScheduleFire.FireResult fire;
        try
        {
            // A run-now is the caller asking, never the schedule firing on its own: its runs record the caller. It runs what
            // the schedule defines for anyone who may operate, an AI client too (DestructiveOperations).
            fire = await ScheduleFire
                .EnqueueAsync(
                    db, dispatcher, documents, schedule, now, ct, filter, backfillWindow,
                    ScheduleFire.Origin.AskedBy(RequestActor.Of(user))).ConfigureAwait(false);
        }
        catch (SqlFlow.Core.SqlFlowException ex)
        {
            // A member's kind refused the schedule's operation or values: nothing was enqueued.
            return TypedResults.Problem(
                detail: ex.Message, statusCode: StatusCodes.Status400BadRequest, title: "Invalid run parameters");
        }
        if (!fire.Queued)
        {
            var detail = filter is not { Count: > 0 }
                ? $"Schedule '{schedule.Name}' resolved to no runnable flow: nothing joins it, or every member is "
                  + "deactivated or mode: manual."
                : $"Schedule '{schedule.Name}' has no runnable member carrying "
                  + (filter.Count == 1 ? $"batch '{filter[0]}'." : $"any of the batches: {string.Join(", ", filter)}.");
            return TypedResults.Problem(
                detail: detail, statusCode: StatusCodes.Status409Conflict, title: "Cannot run schedule");
        }

        // Whether this fire carries its chain. A manual run means one of two different things depending on why it was
        // asked for: "re-run this region" or "run the whole source now". Defaulting to carrying the chain matches what
        // the schedule does on its own, so the manual path is not a quietly different execution; chain=false marks the
        // links behind it as having already consumed this fire, which holds them without touching their own cadence.
        if (chain == false)
        {
            await ScheduleStore.SuppressChainAsync(db, schedule.RepoId, schedule.Name, now, ct).ConfigureAwait(false);
        }

        // A group fire points at the group, whose detail reflects the whole set as it executes; a single-flow fire
        // points at its run, exactly as before.
        var location = fire.GroupId is { } groupId
            ? $"/api/v1/runs/groups/{groupId}"
            : $"/api/v1/runs/{fire.RunId}";
        return TypedResults.Accepted(location, new ScheduleRunAccepted(fire.RunId, fire.GroupId, fire.MemberCount));
    }

    private static Task<Results<Ok<ScheduleDto>, ProblemHttpResult>> PauseScheduleAsync(
        Guid id, CatalogDbContext db, TimeProvider clock, CancellationToken ct)
        => SetPausedAsync(id, paused: true, db, clock, ct);

    private static Task<Results<Ok<ScheduleDto>, ProblemHttpResult>> ResumeScheduleAsync(
        Guid id, CatalogDbContext db, TimeProvider clock, CancellationToken ct)
        => SetPausedAsync(id, paused: false, db, clock, ct);

    private static async Task<Results<Ok<ScheduleDto>, ProblemHttpResult>> SetPausedAsync(
        Guid id, bool paused, CatalogDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        // On resume, recompute the next fire from now so a schedule paused across many missed occurrences does not
        // fire a burst when it is resumed. A schedule with no computable next fire keeps none: a chained schedule is
        // driven by its parents and never by the clock, and a parked one (an invalid or exhausted cron) has nothing to
        // fire. Arming either at "now" would let the clock scan claim an occurrence that runs nothing, stamp its last
        // fire, and set off every schedule chained behind it.
        DateTime? nextOnResume = null;
        if (!paused)
        {
            var spec = await db.Schedules.AsNoTracking().Where(s => s.Id == id)
                .Select(s => new { s.Cron, s.IntervalSeconds, s.Timezone }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (spec is null)
            {
                return TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
            }

            nextOnResume = ScheduleClock.NextFire(spec.Cron, spec.IntervalSeconds, spec.Timezone, now);
        }

        var outcome = await ScheduleStore.SetPausedAsync(db, id, paused, nextOnResume, now, ct).ConfigureAwait(false);
        if (outcome == ScheduleMutation.NotFound)
        {
            return TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        var row = await db.Schedules.AsNoTracking().Where(s => s.Id == id)
            .Select(Project(db)).FirstAsync(ct).ConfigureAwait(false);
        var dto = await WithLastFireOutcomeAsync(db, [row], ct).ConfigureAwait(false);
        return TypedResults.Ok(dto[0]);
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteScheduleAsync(
        Guid id, CatalogDbContext db, CancellationToken ct)
    {
        var outcome = await ScheduleStore.DeleteAsync(db, id, ct).ConfigureAwait(false);
        return outcome == ScheduleMutation.Applied
            ? TypedResults.NoContent()
            : TypedResults.Problem(detail: $"No schedule '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
    }

    /// <summary>One (run group, status) tally from the last-fire pass, with the earliest start and latest end among
    /// the group's members in that state.</summary>
    private sealed record GroupStatusTally(Guid? GroupId, string Status, int Count, DateTime? FirstStart, DateTime? LastEnd);

    /// <summary>One single-run fire's current status and timing, keyed by the run the schedule points at.</summary>
    private sealed record RunStatusRow(Guid Id, string Status, DateTime? StartUtc, DateTime? EndUtc, double? DurationSeconds);

    /// <summary>A schedule as the database returns it: everything but the last fire's outcome, which is tallied for
    /// the whole page in one pass rather than as a correlated subquery per row.</summary>
    private sealed record ScheduleRow(
        Guid Id, Guid RepoId, string Name, IReadOnlyList<Guid> MemberPipelineIds, string? Cron, int? IntervalSeconds,
        string Timezone, bool Enabled, bool Catchup, bool Paused, string Source, DateTime? NextFireUtc,
        DateTime? LastFireUtc, Guid? LastRunId, Guid? LastGroupId, DateTime CreatedUtc, DateTime UpdatedUtc,
        int? MaxConcurrency, IReadOnlyList<string> AfterSchedules, int ParentFreshnessHours, string? LastStaleParents,
        string? Operation, string? ValuesJson);

    // An expression (not a method body) so EF Core translates the projection into the SELECT column list. It takes the
    // context because the member count is a correlated subquery over the member table: a schedule's whole meaning is
    // what it runs, so a list that could not say how many flows that is would be answering the wrong question.
    private static Expression<Func<CatalogSchedule, ScheduleRow>> Project(CatalogDbContext db) => s => new ScheduleRow(
        s.Id, s.RepoId, s.Name,
        db.ScheduleMembers.Where(m => m.ScheduleId == s.Id).Select(m => m.PipelineId).ToList(),
        s.Cron, s.IntervalSeconds, s.Timezone,
        s.Enabled, s.Catchup, s.Paused, s.Source, s.NextFireUtc, s.LastFireUtc, s.LastRunId, s.LastGroupId,
        s.CreatedUtc, s.UpdatedUtc, s.MaxConcurrency,
        db.ScheduleParents.Where(p => p.ScheduleId == s.Id).OrderBy(p => p.Ordinal).Select(p => p.ParentName).ToList(),
        s.ParentFreshnessHours, s.LastStaleParents, s.Operation, s.ValuesJson);

    /// <summary>
    /// Walks the chain forward from each schedule on the page: which schedules its completion sets off, theirs in
    /// turn, and so on, in chain order with the depth each sits at.
    /// <para>
    /// One query for the whole repo rather than a walk per row: a chain is a handful of rows and the page needs the
    /// same map for every schedule on it. Following a name to its child is guarded against a cycle by remembering
    /// what has already been visited, so a mis-declared loop yields the links it can reach instead of hanging the
    /// request. A disabled or paused link is still reported: it is exactly what an operator needs to see, because the
    /// chain stops there and the tail will not run.
    /// </para>
    /// </summary>
    private static async Task<Dictionary<Guid, IReadOnlyList<ScheduleChainLinkDto>>> ChainsAsync(
        CatalogDbContext db, IReadOnlyList<ScheduleRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var repoIds = rows.Select(r => r.RepoId).Distinct().ToList();
        // One row per (child, parent) pair, so a fan-in child appears once under each parent that sets it off. That
        // is what the forward walk wants: an operator starting one schedule needs to see everything its completion
        // can contribute to, even where the child also waits on others.
        var chained = await db.ScheduleParents.AsNoTracking()
            .Where(p => repoIds.Contains(p.RepoId))
            .Join(db.Schedules.AsNoTracking(), p => p.ScheduleId, s => s.Id, (p, s) => new
            {
                s.Id,
                s.RepoId,
                s.Name,
                Parent = p.ParentName,
                s.Enabled,
                s.Paused,
                MemberCount = db.ScheduleMembers.Count(m => m.ScheduleId == s.Id),
            })
            .ToListAsync(ct).ConfigureAwait(false);

        if (chained.Count == 0)
        {
            return [];
        }

        // Children keyed by (repo, parent name): a name identifies a schedule within its repo, and that is the same
        // key the scheduler resolves a chain by.
        var childrenByParent = chained
            .GroupBy(c => (c.RepoId, Parent: c.Parent.ToLowerInvariant()))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList());

        var result = new Dictionary<Guid, IReadOnlyList<ScheduleChainLinkDto>>();
        foreach (var row in rows)
        {
            var links = new List<ScheduleChainLinkDto>();
            var visited = new HashSet<Guid>();
            var frontier = new List<(string Name, int Depth)> { (row.Name, 0) };

            while (frontier.Count > 0)
            {
                var next = new List<(string Name, int Depth)>();
                foreach (var (name, depth) in frontier)
                {
                    if (!childrenByParent.TryGetValue((row.RepoId, name.ToLowerInvariant()), out var children))
                    {
                        continue;
                    }

                    foreach (var child in children)
                    {
                        if (!visited.Add(child.Id))
                        {
                            continue; // already reached: a cycle, or a diamond back onto the same link
                        }

                        links.Add(new ScheduleChainLinkDto(
                            child.Id, child.Name, depth + 1, child.MemberCount, child.Enabled, child.Paused));
                        next.Add((child.Name, depth + 1));
                    }
                }

                frontier = next;
            }

            if (links.Count > 0)
            {
                result[row.Id] = links;
            }
        }

        return result;
    }

    /// <summary>
    /// Fills in how each schedule's last fire ended and how long it took: the member states and the span of the run
    /// group it enqueued, or the single run's own state and timing when the fire ran one flow. Two set-based queries for
    /// the whole page (one grouped tally over the groups, one read over the single runs) rather than a handful of
    /// correlated subqueries per row, so the cost does not scale with page size. A schedule that never fired, or whose
    /// runs have aged out of the catalog, gets a null tally and no timing: "unknown", never a fabricated success.
    /// </summary>
    private static async Task<IReadOnlyList<ScheduleDto>> WithLastFireOutcomeAsync(
        CatalogDbContext db, IReadOnlyList<ScheduleRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var groupIds = rows.Where(r => r.LastGroupId is not null).Select(r => r.LastGroupId).Distinct().ToList();
        var runIds = rows.Where(r => r.LastGroupId is null && r.LastRunId is not null)
            .Select(r => r.LastRunId!.Value).Distinct().ToList();

        var groupTallies = new List<GroupStatusTally>();
        if (groupIds.Count > 0)
        {
            groupTallies = await db.Runs.AsNoTracking()
                .Where(r => groupIds.Contains(r.GroupId))
                .GroupBy(r => new { r.GroupId, r.Status })
                .Select(g => new GroupStatusTally(
                    g.Key.GroupId, g.Key.Status, g.Count(), g.Min(r => r.StartUtc), g.Max(r => r.EndUtc)))
                .ToListAsync(ct).ConfigureAwait(false);
        }

        var runStatuses = new List<RunStatusRow>();
        if (runIds.Count > 0)
        {
            runStatuses = await db.Runs.AsNoTracking()
                .Where(r => runIds.Contains(r.RunId))
                .Select(r => new RunStatusRow(r.RunId, r.Status, r.StartUtc, r.EndUtc, r.DurationSeconds))
                .ToListAsync(ct).ConfigureAwait(false);
        }

        var byGroup = groupTallies
            .Where(t => t.GroupId is not null)
            .GroupBy(t => t.GroupId!.Value)
            .ToDictionary(g => g.Key, g =>
            {
                var counts = Tally(g.Select(t => (t.Status, t.Count)));
                var timing = RunSetTiming.Of(
                    g.Min(t => t.FirstStart), g.Max(t => t.LastEnd), finished: counts.Queued + counts.Running == 0);
                return (Counts: counts, Timing: timing);
            });
        // A single-member fire is its run: its own start, its end and duration once it is terminal.
        var byRun = runStatuses.ToDictionary(r => r.Id, r =>
        {
            var finished = RunStatuses.IsTerminal(r.Status);
            return (
                Counts: Tally([(r.Status, 1)]),
                Timing: new RunSetTiming(r.StartUtc, finished ? r.EndUtc : null, finished ? r.DurationSeconds : null));
        });
        var chains = await ChainsAsync(db, rows, ct).ConfigureAwait(false);

        return rows.Select(r =>
        {
            (RunGroupCountsDto Counts, RunSetTiming Timing) fire = default;
            var known = r.LastGroupId is { } groupId
                ? byGroup.TryGetValue(groupId, out fire)
                : r.LastRunId is { } runId && byRun.TryGetValue(runId, out fire);
            var counts = known ? fire.Counts : null;
            var timing = known ? fire.Timing : null;

            chains.TryGetValue(r.Id, out var triggers);

            return new ScheduleDto(
                r.Id, r.RepoId, r.Name, r.MemberPipelineIds, r.Cron, r.IntervalSeconds, r.Timezone,
                r.Enabled, r.Catchup, r.Paused, r.Source, r.NextFireUtc, r.LastFireUtc, r.LastRunId, r.LastGroupId,
                // Whether the last scoped fire's group is still executing, so the list can surface a live re-entry
                // point to it. A single-member fire has no group, so this is always false there.
                r.LastGroupId is not null && counts is { } c && c.Queued + c.Running > 0,
                r.CreatedUtc, r.UpdatedUtc, r.MaxConcurrency, counts, r.AfterSchedules, triggers,
                r.ParentFreshnessHours, r.LastStaleParents, r.Operation, RunParameters.ValuesFromJson(r.ValuesJson),
                timing?.StartedUtc, timing?.EndedUtc, timing?.DurationSeconds);
        }).ToList();
    }

    /// <summary>Rolls a fire's (status, count) pairs into the lifecycle tally the run board uses, so a schedule's last
    /// fire and a run group's header are read the same way.</summary>
    private static RunGroupCountsDto Tally(IEnumerable<(string Status, int Count)> statusCounts)
    {
        var byStatus = statusCounts.ToList();
        int CountOf(string status) => byStatus.Where(x => x.Status == status).Sum(x => x.Count);
        return new RunGroupCountsDto(
            byStatus.Sum(x => x.Count),
            CountOf(RunStatuses.Queued), CountOf(RunStatuses.Running), CountOf(RunStatuses.Succeeded),
            CountOf(RunStatuses.Failed), CountOf(RunStatuses.Cancelled), CountOf(RunStatuses.Skipped));
    }
}
