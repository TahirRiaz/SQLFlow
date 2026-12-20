using SqlFlow.Core;
using SqlFlow.Core.Model;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SqlFlow.Yaml;

/// <summary>A loaded flow document: a file flow (CSV/JSON/XML/XLS/Parquet into SQL), a relational
/// table-to-table ingestion flow, a file export, a stored-procedure flow, a standalone invoke flow, or an ML
/// health check, discriminated by the document's <c>flowType</c> key.</summary>
public abstract record FlowDocument
{
    /// <summary>The flow's declared schedule from its top-level <c>schedule:</c> block, or null when it declares
    /// none. Captured at the document envelope so every flow kind carries a schedule the same way; the control
    /// plane turns it into actual runs (the engine itself never schedules anything).</summary>
    public ScheduleSpec? Schedule { get; init; }

    /// <summary>The flow's declared execution mode from its top-level <c>mode:</c> key (auto | manual | disabled;
    /// absent is auto). Captured at the document envelope so every flow kind carries it the same way: a
    /// <c>mode: manual</c> or <c>mode: disabled</c> pipeline is excluded from every group expansion (a schedule's member
    /// set, and a Node run's descendant set unless that run asks for every descendant), and runs only when named
    /// directly, which IS the manual trigger. Manual reserves a working flow for direct triggers; disabled is how a
    /// deactivated pipeline (a retired source, a run-once replay) is kept out of automatic execution while staying
    /// runnable by hand.
    /// A health-check document reads the same key into its own flow model as well; the two never disagree
    /// because they bind the same YAML scalar.</summary>
    public Core.Runs.ExecutionMode Mode { get; init; }

    /// <summary>The <c>.sql</c> files the document's <c>sqlModules:</c> list names (file, ingestion and
    /// stored-procedure flows; empty for every other kind), so the node, the catalog sync and lineage read them the same
    /// way whatever the kind. Left out of the serialized definition: the flow model carries the same list.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public virtual IReadOnlyList<Core.SqlModules.SqlModuleFile> SqlModules => [];

    /// <summary>What the document says that the flow will not do, a sentence each: a key its loader reads past (misspelled,
    /// or under the wrong section), and a setting another one leaves without effect. The document is valid and runs;
    /// <c>validate</c> and every run show these as warnings. Left out of the serialized definition, which holds what the flow
    /// does. A kind whose reader refuses such a key has none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> Notices { get; init; } = [];
}

/// <summary>A file-source flow document (no <c>flowType</c> key, the original document shape).</summary>
public sealed record FileFlowDocument : FlowDocument
{
    public required FlowDefinition Flow { get; init; }

    /// <inheritdoc/>
    [System.Text.Json.Serialization.JsonIgnore]
    public override IReadOnlyList<Core.SqlModules.SqlModuleFile> SqlModules => Flow.SqlModules;
}

/// <summary>A relational ingestion flow document (<c>flowType: ing</c>).</summary>
public sealed record IngestionFlowDocument : FlowDocument
{
    public required IngestionDocument Document { get; init; }

    /// <inheritdoc/>
    [System.Text.Json.Serialization.JsonIgnore]
    public override IReadOnlyList<Core.SqlModules.SqlModuleFile> SqlModules => Document.Flow.SqlModules;
}

/// <summary>An export flow document (<c>flowType: exp</c>).</summary>
public sealed record ExportFlowDocument : FlowDocument
{
    public required ExportDocument Document { get; init; }
}

/// <summary>A stored-procedure flow document (<c>flowType: sp</c>).</summary>
public sealed record StoredProcedureFlowDocument : FlowDocument
{
    public required StoredProcedureDocument Document { get; init; }

    /// <inheritdoc/>
    [System.Text.Json.Serialization.JsonIgnore]
    public override IReadOnlyList<Core.SqlModules.SqlModuleFile> SqlModules => Document.Flow.SqlModules;
}

/// <summary>A standalone invoke flow document (<c>flowType: inv</c>).</summary>
public sealed record InvokeFlowDocument : FlowDocument
{
    public required InvokeDocument Document { get; init; }
}

/// <summary>An ML health-check flow document (<c>flowType: hc</c>).</summary>
public sealed record HealthCheckFlowDocument : FlowDocument
{
    public required HealthCheckDocument Document { get; init; }
}

/// <summary>A source-control flow document (<c>flowType: scm</c>).</summary>
public sealed record SourceControlFlowDocument : FlowDocument
{
    public required SourceControlDocument Document { get; init; }
}

/// <summary>A schema registration flow document (<c>flowType: sch</c>): register an external database's tables and
/// views in the catalog, with no data movement.</summary>
public sealed record SchemaRegistrationFlowDocument : FlowDocument
{
    public required SchemaRegistrationDocument Document { get; init; }
}

/// <summary>A batch flow document (<c>flowType: batch</c>).</summary>
public sealed record BatchFlowDocument : FlowDocument
{
    public required BatchDocument Document { get; init; }
}

/// <summary>A generic acquisition flow document (<c>flowType: api</c>): fetch from a third-party system over any
/// transport (HTTP, SFTP, S3, Azure Table) and land the raw payloads in the lake.</summary>
public sealed record AcquireFlowDocument : FlowDocument
{
    public required SqlFlow.Core.Acquire.AcquireFlow Flow { get; init; }
}

/// <summary>A file-copy flow document (<c>flowType: cpy</c>): copy files byte-for-byte between storage endpoints
/// (local disk, Azure Blob/ADLS) in any direction, with optional zip/unzip.</summary>
public sealed record CopyFlowDocument : FlowDocument
{
    public required SqlFlow.Core.Copy.CopyFlow Flow { get; init; }
}

/// <summary>An SFTP transfer flow document (<c>flowType: sftp</c>): download files from an SFTP server into the
/// lake/local, or upload the other way.</summary>
public sealed record SftpFlowDocument : FlowDocument
{
    public required SqlFlow.Core.Sftp.SftpFlow Flow { get; init; }
}

/// <summary>A calendar-dimension flow document (<c>flowType: cal</c>): generate a date dimension for a declared
/// range and merge it into a table. The only flow kind with no data source: its rows are computed.</summary>
public sealed record CalendarFlowDocument : FlowDocument
{
    public required CalendarDocument Document { get; init; }
}

/// <summary>A translation flow document (<c>flowType: trl</c>): map a SQL query result through a declared JSON
/// template into shaped documents, write them to a destination, and optionally deliver them to a remote API.</summary>
public sealed record TranslateFlowDocument : FlowDocument
{
    public required TranslateDocument Document { get; init; }
}

/// <summary>
/// The single entry point for loading any flow document: it sniffs the root <c>flowType</c> key with a cheap
/// probe pass, then delegates to the matching loader. No key (the long-standing default) means a file flow;
/// <c>ing</c> means a relational ingestion flow, <c>exp</c> a file export, <c>sp</c> a stored-procedure flow,
/// <c>inv</c> a standalone invoke, <c>hc</c> an ML health check, <c>sch</c> a schema registration. A host can
/// register further kinds (<see cref="IFlowDocumentKind"/>) and companion document types
/// (<see cref="ICompanionDocumentKind"/>); anything else is a clear error rather than a confusing downstream
/// validation failure.
/// </summary>
public sealed class YamlDocumentLoader
{
    /// <summary>The <c>flowType</c> values the loader parses itself (<c>file</c> names the key-less file flow). A
    /// registered kind may not claim one of them.</summary>
    public static readonly IReadOnlySet<string> BuiltInFlowTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "file", "ing", "exp", "sp", "inv", "hc", "scm", "sch", "batch", "api", "cpy", "sftp", "cal", "trl",
        Core.Lineage.LineageDescriptionFlow.FlowType,
        Core.Reports.ReportFlow.FlowType,
    };

    /// <summary>The lineage description kind (<c>flowType: lin</c>), which every loader reads: a description is the same
    /// document in every host, and no host registers anything to run it.</summary>
    private static readonly LineageDescriptionFlowKind LineageDescriptions = new();

    /// <summary>The report kind (<c>flowType: rpt</c>), which every loader reads: a report is the same document in every
    /// host, and no host registers anything to run it as a flow.</summary>
    private static readonly ReportFlowKind Reports = new();

    private sealed class DocumentKindYaml
    {
        public string? FlowType { get; set; }

        public string? DocumentType { get; set; }

        public ScheduleYaml? Schedule { get; set; }

        public string? Mode { get; set; }

        public string? Lifecycle { get; set; }
    }

    private sealed class ScheduleYaml
    {
        /// <summary>Set when the key was a bare scalar (<c>schedule: nightly</c>) or a sequence
        /// (<c>schedule: [nightly, hourly]</c>): the named schedules this flow joins.</summary>
        public List<string> Refs { get; set; } = [];

        public string? Name { get; set; }

        public string? Cron { get; set; }

        public int? IntervalSeconds { get; set; }

        public string? Timezone { get; set; }

        public bool? Enabled { get; set; }

        public bool? Catchup { get; set; }

        public int? MaxConcurrency { get; set; }

        public string? Operation { get; set; }

        public Dictionary<string, object?>? Values { get; set; }
    }

    /// <summary>The mapping shape the converter delegates an inline <c>schedule:</c> block to: the same inline fields
    /// as <see cref="ScheduleYaml"/> minus the reference-only <c>Refs</c>. It is deliberately NOT accepted by
    /// <see cref="ScheduleYamlConverter"/>, so the normal object deserializer binds it (camelCase, coercion,
    /// unknown-key tolerance) without recursing back into the converter.</summary>
    private sealed class InlineScheduleYaml
    {
        public string? Name { get; set; }

        public string? Cron { get; set; }

        public int? IntervalSeconds { get; set; }

        public string? Timezone { get; set; }

        public bool? Enabled { get; set; }

        public bool? Catchup { get; set; }

        public int? MaxConcurrency { get; set; }

        public string? Operation { get; set; }

        public Dictionary<string, object?>? Values { get; set; }
    }

    /// <summary>
    /// The <c>schedule:</c> key is written three ways: a bare scalar (joining one shared schedule by name, e.g.
    /// <c>schedule: nightly</c>), a sequence (joining several, e.g. <c>schedule: [nightly, hourly]</c>, so one flow
    /// can sit in a nightly full refresh and an hourly subset), or a mapping (an inline cadence, optionally carrying
    /// a <c>name:</c> to publish it for others to join). YamlDotNet cannot bind all three shapes to one type, so this
    /// converter reads the scalar and sequence forms itself and hands the mapping form to the normal deserializer.
    /// </summary>
    private sealed class ScheduleYamlConverter : IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(ScheduleYaml);

        public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        {
            // schedule: nightly
            if (parser.TryConsume<Scalar>(out var scalar))
            {
                return string.IsNullOrWhiteSpace(scalar.Value)
                    ? null
                    : new ScheduleYaml { Refs = [scalar.Value.Trim()] };
            }

            // schedule: [nightly, hourly]
            if (parser.Current is SequenceStart)
            {
                var names = rootDeserializer(typeof(List<string>)) as List<string> ?? [];
                var refs = names
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return refs.Count == 0 ? null : new ScheduleYaml { Refs = refs };
            }

            if (rootDeserializer(typeof(InlineScheduleYaml)) is not InlineScheduleYaml inline)
            {
                return null;
            }

            return new ScheduleYaml
            {
                Name = inline.Name,
                Cron = inline.Cron,
                IntervalSeconds = inline.IntervalSeconds,
                Timezone = inline.Timezone,
                Enabled = inline.Enabled,
                Catchup = inline.Catchup,
                MaxConcurrency = inline.MaxConcurrency,
                Operation = inline.Operation,
                Values = inline.Values,
            };
        }

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
            => throw new NotSupportedException("The schedule probe is read-only.");
    }

    private readonly IDeserializer _probe = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithTypeConverter(new ScheduleYamlConverter())
        .IgnoreUnmatchedProperties()
        .Build();

    private readonly YamlFlowLoader _fileFlows;
    private readonly YamlIngestionFlowLoader _ingestionFlows;
    private readonly YamlExportFlowLoader _exportFlows;
    private readonly YamlStoredProcedureFlowLoader _storedProcedureFlows;
    private readonly YamlInvokeFlowLoader _invokeFlows;
    private readonly YamlHealthCheckFlowLoader _healthCheckFlows;
    private readonly YamlSourceControlFlowLoader _sourceControlFlows;
    private readonly YamlBatchFlowLoader _batchFlows;
    private readonly YamlAcquireFlowLoader _acquireFlows;
    private readonly YamlCopyFlowLoader _copyFlows;
    private readonly YamlSftpFlowLoader _sftpFlows;
    private readonly YamlCalendarFlowLoader _calendarFlows;
    private readonly YamlTranslateFlowLoader _translateFlows;
    private readonly YamlSchemaRegistrationFlowLoader _schemaRegistrationFlows;
    private readonly Dictionary<string, IFlowDocumentKind> _kinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ICompanionDocumentKind> _companions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A loader over the built-in flow kinds only.</summary>
    public YamlDocumentLoader(
        YamlFlowLoader fileFlows,
        YamlIngestionFlowLoader ingestionFlows,
        YamlExportFlowLoader exportFlows,
        YamlStoredProcedureFlowLoader storedProcedureFlows,
        YamlInvokeFlowLoader invokeFlows,
        YamlHealthCheckFlowLoader healthCheckFlows,
        YamlSourceControlFlowLoader sourceControlFlows,
        YamlBatchFlowLoader batchFlows,
        YamlAcquireFlowLoader acquireFlows,
        YamlCopyFlowLoader copyFlows,
        YamlSftpFlowLoader sftpFlows,
        YamlCalendarFlowLoader calendarFlows,
        YamlTranslateFlowLoader translateFlows,
        YamlSchemaRegistrationFlowLoader schemaRegistrationFlows)
        : this(
            fileFlows, ingestionFlows, exportFlows, storedProcedureFlows, invokeFlows, healthCheckFlows, sourceControlFlows,
            batchFlows, acquireFlows, copyFlows, sftpFlows, calendarFlows, translateFlows, schemaRegistrationFlows, [], [])
    {
    }

    /// <summary>
    /// A loader over the built-in flow kinds plus the kinds and companion document types a host registered. A
    /// registered kind may not claim a built-in <c>flowType</c>, and no two registrations may share a
    /// <c>flowType</c> or a <c>documentType</c>: each would make one of them unreachable, so it is refused at
    /// construction rather than surfacing as a wrongly parsed document later. <paramref name="fireDefaults"/> is the
    /// width the host's product gives a schedule that leaves <c>maxConcurrency</c> out (<see cref="FireDefaults"/>);
    /// SQLFlow's when null.
    /// </summary>
    public YamlDocumentLoader(
        YamlFlowLoader fileFlows,
        YamlIngestionFlowLoader ingestionFlows,
        YamlExportFlowLoader exportFlows,
        YamlStoredProcedureFlowLoader storedProcedureFlows,
        YamlInvokeFlowLoader invokeFlows,
        YamlHealthCheckFlowLoader healthCheckFlows,
        YamlSourceControlFlowLoader sourceControlFlows,
        YamlBatchFlowLoader batchFlows,
        YamlAcquireFlowLoader acquireFlows,
        YamlCopyFlowLoader copyFlows,
        YamlSftpFlowLoader sftpFlows,
        YamlCalendarFlowLoader calendarFlows,
        YamlTranslateFlowLoader translateFlows,
        YamlSchemaRegistrationFlowLoader schemaRegistrationFlows,
        IEnumerable<IFlowDocumentKind> kinds,
        IEnumerable<ICompanionDocumentKind> companions,
        ScheduleFireDefaults? fireDefaults = null)
    {
        FireDefaults = fireDefaults ?? ScheduleFireDefaults.SqlFlow;
        ArgumentNullException.ThrowIfNull(fileFlows);
        ArgumentNullException.ThrowIfNull(ingestionFlows);
        ArgumentNullException.ThrowIfNull(exportFlows);
        ArgumentNullException.ThrowIfNull(storedProcedureFlows);
        ArgumentNullException.ThrowIfNull(invokeFlows);
        ArgumentNullException.ThrowIfNull(healthCheckFlows);
        ArgumentNullException.ThrowIfNull(sourceControlFlows);
        ArgumentNullException.ThrowIfNull(batchFlows);
        ArgumentNullException.ThrowIfNull(acquireFlows);
        ArgumentNullException.ThrowIfNull(copyFlows);
        ArgumentNullException.ThrowIfNull(sftpFlows);
        ArgumentNullException.ThrowIfNull(calendarFlows);
        ArgumentNullException.ThrowIfNull(translateFlows);
        ArgumentNullException.ThrowIfNull(schemaRegistrationFlows);
        ArgumentNullException.ThrowIfNull(kinds);
        ArgumentNullException.ThrowIfNull(companions);
        _fileFlows = fileFlows;
        _ingestionFlows = ingestionFlows;
        _exportFlows = exportFlows;
        _storedProcedureFlows = storedProcedureFlows;
        _invokeFlows = invokeFlows;
        _healthCheckFlows = healthCheckFlows;
        _sourceControlFlows = sourceControlFlows;
        _batchFlows = batchFlows;
        _acquireFlows = acquireFlows;
        _copyFlows = copyFlows;
        _sftpFlows = sftpFlows;
        _calendarFlows = calendarFlows;
        _translateFlows = translateFlows;
        _schemaRegistrationFlows = schemaRegistrationFlows;

        foreach (var kind in kinds)
        {
            if (kind is null)
            {
                throw new InvalidOperationException("A registered flow kind is null.");
            }

            var flowType = kind.FlowType?.Trim();
            if (string.IsNullOrEmpty(flowType))
            {
                throw new InvalidOperationException($"The flow kind '{kind.GetType().FullName}' declares no flowType.");
            }

            if (BuiltInFlowTypes.Contains(flowType))
            {
                throw new InvalidOperationException(
                    $"The flow kind '{kind.GetType().FullName}' claims the built-in flowType '{flowType}'; a registered kind needs a flowType of its own.");
            }

            if (!_kinds.TryAdd(flowType, kind))
            {
                throw new InvalidOperationException(
                    $"The flowType '{flowType}' is registered by both '{_kinds[flowType].GetType().FullName}' and '{kind.GetType().FullName}'.");
            }
        }

        foreach (var companion in companions)
        {
            if (companion is null)
            {
                throw new InvalidOperationException("A registered companion document type is null.");
            }

            var documentType = companion.DocumentType?.Trim();
            if (string.IsNullOrEmpty(documentType))
            {
                throw new InvalidOperationException($"The companion document type '{companion.GetType().FullName}' declares no documentType.");
            }

            if (!_companions.TryAdd(documentType, companion))
            {
                throw new InvalidOperationException(
                    $"The documentType '{documentType}' is registered by both '{_companions[documentType].GetType().FullName}' and '{companion.GetType().FullName}'.");
            }
        }
    }

    /// <summary>A loader over the built-in flow kinds, plus <paramref name="kinds"/> and <paramref name="companions"/>
    /// when given, with <paramref name="fireDefaults"/> (SQLFlow's when null): what a component that has no dependency
    /// injection of its own parses with.</summary>
    public static YamlDocumentLoader CreateDefault(
        IEnumerable<IFlowDocumentKind>? kinds = null, IEnumerable<ICompanionDocumentKind>? companions = null,
        ScheduleFireDefaults? fireDefaults = null)
        => new(
            new YamlFlowLoader(), new YamlIngestionFlowLoader(), new YamlExportFlowLoader(),
            new YamlStoredProcedureFlowLoader(), new YamlInvokeFlowLoader(), new YamlHealthCheckFlowLoader(),
            new YamlSourceControlFlowLoader(), new YamlBatchFlowLoader(), new YamlAcquireFlowLoader(),
            new YamlCopyFlowLoader(), new YamlSftpFlowLoader(), new YamlCalendarFlowLoader(),
            new YamlTranslateFlowLoader(), new YamlSchemaRegistrationFlowLoader(), kinds ?? [], companions ?? [], fireDefaults);

    /// <summary>
    /// The width this loader's product gives a schedule that leaves <c>maxConcurrency</c> out, which every schedule it
    /// reads resolves with: an inline block here, and a schedule library through <see cref="ScheduleLibraries"/>. The
    /// repository sync, the proposal preflight and the CLI read schedules through a loader, so they agree with it.
    /// </summary>
    public ScheduleFireDefaults FireDefaults { get; }

    /// <summary>A schedule library reader that resolves an omitted <c>maxConcurrency</c> with <see cref="FireDefaults"/>.</summary>
    public YamlScheduleLibraryLoader ScheduleLibraries() => new(FireDefaults);

    /// <summary>The flow kinds a host registered beside the built-in ones.</summary>
    public IReadOnlyCollection<IFlowDocumentKind> Kinds => _kinds.Values;

    /// <summary>The companion document types a host registered.</summary>
    public IReadOnlyCollection<ICompanionDocumentKind> CompanionKinds => _companions.Values;

    /// <summary>Whether <paramref name="flowType"/> names a built-in or a registered flow kind.</summary>
    public bool IsKnownFlowType(string? flowType)
        => !string.IsNullOrWhiteSpace(flowType)
           && (BuiltInFlowTypes.Contains(flowType.Trim()) || _kinds.ContainsKey(flowType.Trim()));

    /// <summary>The registered kind whose <c>flowType</c> is <paramref name="flowType"/>, or null for a built-in or
    /// unknown one.</summary>
    public IFlowDocumentKind? FindKind(string? flowType)
        => string.IsNullOrWhiteSpace(flowType) ? null : _kinds.GetValueOrDefault(flowType.Trim());

    /// <summary>
    /// The operation a run of a <paramref name="flowKind"/> flow performs when it is given <paramref name="operation"/>:
    /// the one the kind declares under that name, or, when none is named, the kind's default (the first it declares).
    /// Null for a built-in or unknown kind, a kind that declares no operations, and a name the kind does not declare
    /// (which <see cref="ValidateRunParameters"/> refuses). Every boundary that asks what a run will do (a run's
    /// explanation, a schedule's preview of its members, the control plane's refusal of a destructive operation to an AI
    /// client) asks here, so the default is resolved one way.
    /// </summary>
    public Core.Runs.FlowKindOperation? PerformedOperation(string? flowKind, string? operation)
    {
        if (FindKind(flowKind) is not { Operations.Count: > 0 } kind)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(operation)
            ? kind.Operations[0]
            : kind.Operations.FirstOrDefault(o => string.Equals(o.Name, operation.Trim(), StringComparison.Ordinal));
    }

    /// <summary>
    /// Why a document of kind <paramref name="flowKind"/> is never run, or null for a kind that runs. Two kinds never
    /// do: a lineage description (<c>lin</c>), which is read for lineage only, and a report (<c>rpt</c>), whose queries
    /// a person runs from its page. A boundary that would queue a run without checking its parameters (the anchor of a
    /// node-scoped trigger, a schedule taking a member) asks here, so the refusal is given before anything is queued;
    /// <see cref="ValidateRunParameters"/> gives the same one everywhere else.
    /// </summary>
    public static string? NeverRunReason(string? flowKind)
    {
        var kind = flowKind?.Trim();
        if (string.Equals(kind, Core.Lineage.LineageDescriptionFlow.FlowType, StringComparison.OrdinalIgnoreCase))
        {
            return LineageDescriptionFlowKind.NeverRuns;
        }

        return string.Equals(kind, Core.Reports.ReportFlow.FlowType, StringComparison.OrdinalIgnoreCase)
            ? ReportFlowKind.NeverRuns
            : null;
    }

    /// <summary>
    /// The kinds of document that are stored as a pipeline so their text has one home, and are not flows: nothing runs
    /// them, they are in no wave and no schedule, and the listings and counts of pipelines leave them out unless one is
    /// asked for by its kind (<see cref="NeverRunReason"/> says why each never runs).
    /// </summary>
    public static IReadOnlyList<string> NeverRunKinds { get; } =
        [Core.Lineage.LineageDescriptionFlow.FlowType, Core.Reports.ReportFlow.FlowType];

    /// <summary>
    /// The one rule every trust boundary applies to a run's parameters for a flow of kind <paramref name="flowKind"/>
    /// (a trigger, a schedule, the CLI, the executor): the parameters are valid on their own, and kind arguments
    /// (<see cref="Core.Runs.RunParameters.Operation"/>, <c>Values</c>, <c>Payload</c>) are accepted only by a registered
    /// kind, with the operation one the kind declares. A registered kind's own check
    /// (<see cref="IFlowDocumentKind.ValidateParameters"/>) runs for every run of the kind, whether or not it carries
    /// kind arguments: the kind alone knows which of the built-in overrides (a full load, a backfill window, a file
    /// pattern, a source filter) it applies, so one it does not apply is refused there instead of being ignored.
    /// Throws <see cref="SqlFlowException"/> naming what was refused.
    /// </summary>
    public void ValidateRunParameters(string? flowKind, Core.Runs.RunParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        // A lineage description and a report are never run, whatever they are given: every boundary that would start a
        // run asks here first, so this one refusal covers a trigger, a schedule, a batch, the command line and the
        // executor.
        if (NeverRunReason(flowKind) is { } neverRuns)
        {
            throw new SqlFlowException(neverRuns);
        }

        parameters.Validate();
        var kind = FindKind(flowKind);
        if (kind is null)
        {
            if (parameters.HasKindArguments)
            {
                throw new SqlFlowException(
                    $"operation, values and payload apply to flows of a registered kind; '{flowKind}' flows take none.");
            }

            return;
        }

        if (parameters.Operation is { } operation
            && !kind.Operations.Any(o => string.Equals(o.Name, operation, StringComparison.Ordinal)))
        {
            throw new SqlFlowException(kind.Operations.Count == 0
                ? $"'{kind.FlowType}' flows have a single operation and take no operation name; '{operation}' is not accepted."
                : $"operation must be one of {string.Join(", ", kind.Operations.Select(o => o.Name))} for '{kind.FlowType}' flows; '{operation}' is not.");
        }

        kind.ValidateParameters(parameters);
    }

    public FlowDocument LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FlowValidationException($"Pipeline file not found: '{path}'.");
        }

        return Parse(File.ReadAllText(path), path);
    }

    /// <summary>The model each built-in kind's loader deserializes into, for the check of the keys it reads past. The two
    /// kinds whose readers are strict, a lineage description and a report, refuse such a key themselves.</summary>
    private static readonly Dictionary<string, Type> Models = new(StringComparer.OrdinalIgnoreCase)
    {
        ["file"] = typeof(FlowYaml),
        ["ing"] = typeof(IngestionYaml),
        ["exp"] = typeof(ExportYaml),
        ["sp"] = typeof(StoredProcedureYaml),
        ["inv"] = typeof(InvokeDocumentYaml),
        ["hc"] = typeof(HealthCheckYaml),
        ["scm"] = YamlSourceControlFlowLoader.Model,
        ["sch"] = YamlSchemaRegistrationFlowLoader.Model,
        ["batch"] = YamlBatchFlowLoader.Model,
        ["api"] = typeof(AcquireDocumentYaml),
        ["cpy"] = typeof(CopyDocumentYaml),
        ["sftp"] = typeof(SftpDocumentYaml),
        ["cal"] = typeof(CalendarYaml),
        ["trl"] = typeof(TranslateYaml),
    };

    /// <summary>Reads a flow document, with what it says that the flow will not do (<see cref="FlowDocument.Notices"/>).</summary>
    public FlowDocument Parse(string yaml, string source = "<inline>")
    {
        var document = ParseDocument(yaml, source);
        var kind = document switch
        {
            RegisteredFlowDocument registered => registered.Kind,
            FileFlowDocument => "file",
            _ => Probe(yaml, source)?.FlowType?.Trim() ?? "file",
        };
        var notices = new List<string>();
        if (Models.TryGetValue(kind, out var model))
        {
            notices.AddRange(UnreadKeys.Describe(yaml, kind, model, typeof(InlineScheduleYaml)));
        }

        if (document is IngestionFlowDocument { Document.Flow: { Versioning.Scd2.Enabled: true, Load: var load } })
        {
            var skips = new[] { load.SkipUpdateExisting ? "load.skipUpdateExisting" : null, load.SkipInsertNew ? "load.skipInsertNew" : null };
            notices.AddRange(skips.OfType<string>().Select(skip =>
                $"'{skip}' does nothing under 'versioning.scd2': a history always closes the version that changed and opens the next, and opens one " +
                "for each new key. Remove it, or turn the history off."));
        }

        return notices.Count == 0 ? document : document with { Notices = notices };
    }

    private FlowDocument ParseDocument(string yaml, string source)
    {
        var probe = Probe(yaml, source);
        var flowType = probe?.FlowType?.Trim();

        // A lineage description is read before the envelope is: it is never run, so its own reader answers a schedule,
        // a mode or a lifecycle with why it takes none, where the envelope would have accepted them.
        if (string.Equals(flowType, Core.Lineage.LineageDescriptionFlow.FlowType, StringComparison.OrdinalIgnoreCase))
        {
            return LineageDescriptions.Parse(yaml, source);
        }

        // A report is read before the envelope too, for the same reason: it is never run as a flow, so its own reader
        // says why it takes no schedule or mode.
        if (string.Equals(flowType, Core.Reports.ReportFlow.FlowType, StringComparison.OrdinalIgnoreCase))
        {
            return Reports.Parse(yaml, source);
        }

        var schedule = MapSchedule(probe?.Schedule, source, FireDefaults);
        var mode = YamlDocumentParts.ParseExecutionMode(probe?.Mode, "mode", source);

        // A schedule's operation and values are run arguments like a trigger's, so the document's kind must accept them:
        // refusing here keeps a schedule no fire could honor out of the catalog.
        if (schedule is { } declared && (declared.Operation is not null || declared.Values.Count > 0))
        {
            try
            {
                ValidateRunParameters(
                    string.IsNullOrEmpty(flowType) ? "file" : flowType,
                    new Core.Runs.RunParameters { Operation = declared.Operation, Values = declared.Values });
            }
            catch (FlowValidationException)
            {
                throw;
            }
            catch (SqlFlowException ex)
            {
                throw new FlowValidationException($"{source}: schedule: {ex.Message}", ex);
            }
        }

        if (string.IsNullOrEmpty(flowType))
        {
            // A companion document (a mapping a registered kind owns, say) is not a key-less file flow: say what it
            // is, rather than failing file-flow validation on keys it never meant to have.
            if (probe?.DocumentType?.Trim() is { Length: > 0 } documentType && _companions.ContainsKey(documentType))
            {
                throw new FlowValidationException(
                    $"{source}: is a '{documentType}' document, not a flow document; it is read by the kind that registered the document type.");
            }

            return new FileFlowDocument { Flow = _fileFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "ing", StringComparison.OrdinalIgnoreCase))
        {
            return new IngestionFlowDocument { Document = _ingestionFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "exp", StringComparison.OrdinalIgnoreCase))
        {
            return new ExportFlowDocument { Document = _exportFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "sp", StringComparison.OrdinalIgnoreCase))
        {
            return new StoredProcedureFlowDocument { Document = _storedProcedureFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "inv", StringComparison.OrdinalIgnoreCase))
        {
            return new InvokeFlowDocument { Document = _invokeFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "hc", StringComparison.OrdinalIgnoreCase))
        {
            return new HealthCheckFlowDocument { Document = _healthCheckFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "scm", StringComparison.OrdinalIgnoreCase))
        {
            return new SourceControlFlowDocument { Document = _sourceControlFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "sch", StringComparison.OrdinalIgnoreCase))
        {
            return new SchemaRegistrationFlowDocument { Document = _schemaRegistrationFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "batch", StringComparison.OrdinalIgnoreCase))
        {
            return new BatchFlowDocument { Document = _batchFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "api", StringComparison.OrdinalIgnoreCase))
        {
            return new AcquireFlowDocument { Flow = _acquireFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "cpy", StringComparison.OrdinalIgnoreCase))
        {
            return new CopyFlowDocument { Flow = _copyFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "sftp", StringComparison.OrdinalIgnoreCase))
        {
            return new SftpFlowDocument { Flow = _sftpFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "cal", StringComparison.OrdinalIgnoreCase))
        {
            return new CalendarFlowDocument { Document = _calendarFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (string.Equals(flowType, "trl", StringComparison.OrdinalIgnoreCase))
        {
            return new TranslateFlowDocument { Document = _translateFlows.Parse(yaml, source), Schedule = schedule, Mode = mode };
        }

        if (_kinds.TryGetValue(flowType, out var registered))
        {
            var lifecycle = YamlDocumentParts.ParseLifecycle(probe?.Lifecycle, source);
            return ParseRegistered(registered, yaml, source, schedule, mode, lifecycle);
        }

        throw new FlowValidationException(
            $"{source}: unknown flowType '{flowType}'. Use 'ing' for a table-to-table ingestion flow, 'exp' for a " +
            "file export, 'sp' for a stored-procedure flow, 'inv' for an ADF/Automation trigger, 'hc' for an ML " +
            "health check, 'scm' for a database source-control snapshot, 'sch' to register an external database's " +
            "tables and views in the catalog, 'batch' for an ordered multi-flow batch, " +
            "'api' for a generic acquisition flow (HTTP / SFTP / Azure Table), 'cpy' for a file-copy flow "
            + "(local / Azure storage / S3, with optional zip/unzip), 'sftp' for an SFTP download or upload, "
            + "'cal' for a generated calendar dimension, "
            + "'trl' for a JSON translation flow (query result to shaped documents, optionally delivered to an API), "
            + "'lin' for a lineage description of a step another system runs (metadata only, never executed), "
            + "'rpt' for a report (read-only queries run on demand and shown as figures, charts and tables), "
            + "or omit flowType for a file flow."
            + (_kinds.Count == 0
                ? string.Empty
                : " Registered kinds: " + string.Join(
                    ", ", _kinds.Values.OrderBy(k => k.FlowType, StringComparer.OrdinalIgnoreCase).Select(k => $"'{k.FlowType}' for {k.Description}")) + "."));
    }

    /// <summary>
    /// Parses a companion document: a YAML whose top-level <c>documentType</c> a registered kind owns (a mapping, say).
    /// Returns the document type and the display name its kind reports, or null when the YAML declares no
    /// <c>documentType</c> (it is then a flow document or not a document of this estate at all). A
    /// <c>documentType</c> no registration owns is refused, naming the registered types.
    /// </summary>
    public (string DocumentType, string Name)? ParseCompanion(string yaml, string source = "<inline>")
    {
        var documentType = Probe(yaml, source)?.DocumentType?.Trim();
        if (string.IsNullOrEmpty(documentType))
        {
            return null;
        }

        if (!_companions.TryGetValue(documentType, out var companion))
        {
            throw new FlowValidationException(
                $"{source}: unknown documentType '{documentType}'."
                + (_companions.Count == 0
                    ? " No companion document types are registered in this host."
                    : " Registered document types: " + string.Join(
                        ", ", _companions.Values.OrderBy(c => c.DocumentType, StringComparer.OrdinalIgnoreCase).Select(c => $"'{c.DocumentType}' for {c.Description}")) + "."));
        }

        return (companion.DocumentType, companion.ParseCompanion(yaml, source));
    }

    private DocumentKindYaml? Probe(string yaml, string source)
    {
        try
        {
            return _probe.Deserialize<DocumentKindYaml>(yaml);
        }
        catch (YamlException ex)
        {
            throw new FlowValidationException($"{source}: invalid YAML - {ex.Message}", ex);
        }
    }

    /// <summary>Parses a document of a registered kind and stamps the envelope on it, so every kind carries its
    /// schedule, mode and lifecycle exactly as the built-in kinds do. A kind that returns no document, a document of
    /// another kind, or a document without a name is a defect of that kind, reported against the source file.</summary>
    private static RegisteredFlowDocument ParseRegistered(
        IFlowDocumentKind kind, string yaml, string source, ScheduleSpec? schedule, Core.Runs.ExecutionMode mode,
        Core.Runs.FlowLifecycle lifecycle)
    {
        var document = kind.Parse(yaml, source)
            ?? throw new FlowValidationException($"{source}: the '{kind.FlowType}' kind returned no document.");
        if (!string.Equals(document.Kind, kind.FlowType, StringComparison.OrdinalIgnoreCase))
        {
            throw new FlowValidationException(
                $"{source}: the '{kind.FlowType}' kind returned a document of kind '{document.Kind}'.");
        }

        if (string.IsNullOrWhiteSpace(document.Name))
        {
            throw new FlowValidationException($"{source}: a '{kind.FlowType}' flow must declare a name.");
        }

        return document with { Schedule = schedule, Mode = mode, Lifecycle = lifecycle };
    }

    private static ScheduleSpec? MapSchedule(ScheduleYaml? schedule, string source, ScheduleFireDefaults fireDefaults)
    {
        if (schedule is null)
        {
            return null;
        }

        // A membership declaration (schedule: nightly, or schedule: [nightly, hourly]): carry the names for the
        // repo-wide scan to bind. The cadence is deliberately NOT copied onto the flow (a single-file parse has no
        // view of the shared library anyway): the flow JOINS those schedules, and each one fires once for all of
        // its members.
        if (schedule.Refs.Count > 0)
        {
            return new ScheduleSpec { Refs = schedule.Refs };
        }

        // An inline block carrying neither a cron nor an interval declares nothing to fire; treat it as absent so
        // an empty/placeholder block is not stored as a broken schedule. The cron syntax itself is validated where
        // the schedule is armed (the catalog/control plane owns the cron library).
        if (string.IsNullOrWhiteSpace(schedule.Cron) && schedule.IntervalSeconds is null)
        {
            return null;
        }

        return new ScheduleSpec
        {
            Name = string.IsNullOrWhiteSpace(schedule.Name) ? null : schedule.Name.Trim(),
            Cron = string.IsNullOrWhiteSpace(schedule.Cron) ? null : schedule.Cron.Trim(),
            IntervalSeconds = schedule.IntervalSeconds,
            Timezone = string.IsNullOrWhiteSpace(schedule.Timezone) ? "UTC" : schedule.Timezone.Trim(),
            Enabled = schedule.Enabled ?? true,
            Catchup = schedule.Catchup ?? false,
            // Omitted takes the product's default; 0 is the explicit unbounded opt-out. The probe has nowhere to
            // surface a warning, so a meaningless negative simply falls back to the default (the schedule-library
            // loader, which does have a warning channel, reports it).
            MaxConcurrency = fireDefaults.Resolve(schedule.MaxConcurrency, out _),
            Operation = string.IsNullOrWhiteSpace(schedule.Operation) ? null : schedule.Operation.Trim(),
            Values = ScheduleValues(schedule.Values, source),
        };
    }

    /// <summary>The values an inline schedule declares, a sequence giving a parameter several (<see cref="YamlRunValues"/>).</summary>
    private static IReadOnlyDictionary<string, string> ScheduleValues(Dictionary<string, object?>? declared, string source)
    {
        if (declared is not { Count: > 0 })
        {
            return System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
        }

        try
        {
            return YamlRunValues.From(declared);
        }
        catch (SqlFlowException ex)
        {
            throw new FlowValidationException($"{source}: schedule: {ex.Message}", ex);
        }
    }
}
