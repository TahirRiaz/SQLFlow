using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SqlFlow.Core.Engine;
using SqlFlow.Core.Lineage;
using SqlFlow.Core.Model;
using SqlFlow.Core.Secrets;

namespace SqlFlow.Catalog;

/// <summary>
/// Pure projections from the git/disk source of truth into shadow entities: a pipeline from its estate fields,
/// and a run from its on-disk <c>run.json</c> envelope. No EF, no IO, no clock - everything is passed in - so the
/// mapping is unit-testable in isolation. The header fields follow the stable run.json contract; metric fields
/// are read best-effort from the kind-specific result and left null when a kind does not report them.
/// </summary>
public static class CatalogProjection
{
    /// <summary>Projects a discovered estate flow into a pipeline row (Active, stamped at <paramref name="nowUtc"/>).
    /// The YAML and definition JSON are passed already secret-redacted by the caller.</summary>
    public static CatalogPipeline Pipeline(
        Guid repoId, string name, string kind, string? batch, string relativePath,
        string? sourceServer, string? targetServer, string contentHash, string yaml, string definitionJson, DateTime nowUtc,
        Core.Runs.ExecutionMode executionMode = Core.Runs.ExecutionMode.Auto,
        Core.Runs.FlowLifecycle lifecycle = Core.Runs.FlowLifecycle.Production)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new CatalogPipeline
        {
            Id = CatalogIdentity.Pipeline(repoId, name),
            RepoId = repoId,
            Name = name,
            Kind = kind ?? string.Empty,
            Batch = NullIfBlank(batch),
            RelativePath = relativePath ?? string.Empty,
            ExecutionMode = PipelineExecutionModes.From(executionMode),
            Lifecycle = PipelineLifecycles.From(lifecycle),
            SourceServer = NullIfBlank(sourceServer),
            TargetServer = NullIfBlank(targetServer),
            ContentHash = contentHash ?? string.Empty,
            Yaml = yaml ?? string.Empty,
            DefinitionJson = definitionJson ?? string.Empty,
            Active = true,
            FirstSeenUtc = nowUtc,
            LastSeenUtc = nowUtc,
        };
    }

    /// <summary>
    /// Projects the authored (YAML) column transforms of a flow into declared pipeline-column rows: one per
    /// authored <see cref="ColumnTransform"/>, in declaration order, with the <c>@ColName</c> placeholder resolved
    /// to the source column reference so the stored expression is the exact SQL the view uses. Pure - no database,
    /// no connection - so the estate's "which transforms are set" is queryable straight from the source of truth.
    /// A flow with no authored transforms yields no rows.
    /// </summary>
    public static IReadOnlyList<CatalogPipelineColumn> PipelineColumnsDeclared(
        Guid repoId, Guid pipelineId, TypeInferencePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var rows = new List<CatalogPipelineColumn>(policy.Columns.Count);
        var ordinal = 0;
        foreach (var transform in policy.Columns)
        {
            ordinal++;
            var reference = $"[{transform.Name.Replace("]", "]]", StringComparison.Ordinal)}]";
            var expression = transform.Virtual
                ? transform.Expression
                : transform.Expression is not null
                    ? ColumnTransformExpression.Substitute(transform.Expression, reference)
                    : transform.Type is not null
                        ? $"CAST({reference} AS {transform.Type})"
                        : null;

            rows.Add(new CatalogPipelineColumn
            {
                RepoId = repoId,
                PipelineId = pipelineId,
                Kind = PipelineColumnKinds.Declared,
                Ordinal = ordinal,
                ColumnName = string.IsNullOrWhiteSpace(transform.Alias) ? transform.Name : transform.Alias!,
                SourceColumn = transform.Virtual ? null : transform.Name,
                Expression = expression,
                DataType = transform.Type,
                SortOrder = transform.SortOrder,
                IsVirtual = transform.Virtual,
                ExcludeFromView = transform.ExcludeFromView,
                Converted = transform.Expression is not null || transform.Type is not null,
            });
        }

        return rows;
    }

    /// <summary>
    /// Projects a run's generated transformation view into detected pipeline-column rows, read best-effort from
    /// the run.json result (<c>result.transformView.columns</c>: the resolved projection the run refreshed the
    /// view with). One row per view column, in view order, carrying the resolved type and SELECT expression, so
    /// the catalog records exactly what the engine detected/applied, distinct from what the YAML declared. A run
    /// that generated no view yields no rows.
    /// </summary>
    public static IReadOnlyList<CatalogPipelineColumn> PipelineColumnsDetected(
        JsonElement root, Guid repoId, Guid pipelineId)
    {
        if (Prop(root, "result") is not { } result
            || Prop(result, "transformView") is not { ValueKind: JsonValueKind.Object } view
            || Prop(view, "columns") is not { ValueKind: JsonValueKind.Array } columns)
        {
            return [];
        }

        var rows = new List<CatalogPipelineColumn>();
        foreach (var column in columns.EnumerateArray())
        {
            var name = Str(column, "columnName");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            rows.Add(new CatalogPipelineColumn
            {
                RepoId = repoId,
                PipelineId = pipelineId,
                Kind = PipelineColumnKinds.Detected,
                Ordinal = rows.Count + 1,
                ColumnName = name,
                SourceColumn = null,
                Expression = NullIfBlank(Str(column, "selectExpression")),
                DataType = NullIfBlank(Str(column, "dataType")),
                SortOrder = null,
                IsVirtual = false,
                ExcludeFromView = false,
                Converted = Bool(column, "converted") ?? false,
            });
        }

        return rows;
    }

    /// <summary>The lowercase hex SHA-256 of a text, for change detection of a flow document.</summary>
    public static string Hash(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty)));

    /// <summary>Projects a lineage object node into a (global) catalog object row, stamped at <paramref name="nowUtc"/>.</summary>
    public static CatalogObject MapObject(LineageObjectNode node, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(node);
        return new CatalogObject
        {
            Key = node.Key,
            ServerRef = node.ServerRef,
            Database = NullIfBlank(node.Database),
            Schema = NullIfBlank(node.Schema),
            Name = node.Name,
            Kind = node.Kind.ToString(),
            // A captured module body (sys.sql_modules) can embed a literal credential, so it is run through the
            // same redactor as the YAML/definition JSON before it rests in the catalog (guard null: only redact
            // when a body was captured).
            Definition = node.Definition is null ? null : NullIfBlank(SecretHygiene.RedactedMessage(node.Definition)),
            // The generating DDL is redacted the same way as the module body: a hook or a generated statement
            // can embed a literal credential.
            Script = node.Script is null ? null : NullIfBlank(SecretHygiene.RedactedMessage(node.Script)),
            ScriptTier = node.ScriptTier?.ToString(),
            ScriptUpdatedUtc = node.Script is null ? null : nowUtc,
            KeyColumns = node.KeyColumns.Count > 0 ? string.Join(",", node.KeyColumns) : null,
            KeyOrigin = node.KeyColumns.Count > 0 ? node.KeyOrigin?.ToString() : null,
            FirstSeenUtc = nowUtc,
            LastSeenUtc = nowUtc,
        };
    }

    /// <summary>Projects an interpreted data-model relationship into a repo-scoped catalog row.</summary>
    public static CatalogObjectRelationship Relationship(LineageModelRelationship relationship, Guid repoId)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        return new CatalogObjectRelationship
        {
            RepoId = repoId,
            Name = NullIfBlank(relationship.Name),
            FromObjectKey = relationship.FromObjectKey,
            FromColumns = string.Join(",", relationship.FromColumns),
            ToObjectKey = relationship.ToObjectKey,
            ToColumns = string.Join(",", relationship.ToColumns),
            Operators = string.Join(",", relationship.Operators),
            JoinTypes = string.Join(",", relationship.JoinTypes),
            Origin = relationship.Origin.ToString(),
            Tier = relationship.Tier.ToString(),
            Occurrences = relationship.Occurrences,
        };
    }

    /// <summary>Projects a lineage edge into a repo-scoped catalog edge; <paramref name="objectName"/> is the
    /// display name of the edge's object, denormalized for listing.</summary>
    public static CatalogLineageEdge Edge(LineageEdge edge, Guid repoId, string objectName)
    {
        ArgumentNullException.ThrowIfNull(edge);
        return new CatalogLineageEdge
        {
            RepoId = repoId,
            Flow = NullIfBlank(edge.Flow),
            PipelineId = string.IsNullOrWhiteSpace(edge.Flow) ? null : CatalogIdentity.Pipeline(repoId, edge.Flow),
            ViaModule = NullIfBlank(edge.ViaModule),
            Relation = edge.Relation.ToString(),
            ObjectKey = edge.ObjectKey,
            ObjectName = objectName ?? edge.ObjectKey,
            Tier = edge.Tier.ToString(),
        };
    }

    /// <summary>The length of a shown object or column name, and of a note, in <c>catalog.LineageColumnMapping</c> and
    /// of an edge's object name in <c>catalog.LineageEdge</c>.</summary>
    public const int ObjectNameLength = 512;
    private const int NoteLength = 2000;

    /// <summary>A name as an edge or a column mapping shows it, cut to what its column holds.</summary>
    public static string ShownName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Truncate(name, ObjectNameLength);
    }

    /// <summary>Projects one mapped column of a lineage description into its catalog rows: one per source column, or
    /// a single row without a source for a column the described step makes itself.</summary>
    public static IEnumerable<CatalogLineageColumnMapping> ColumnMappings(LineageColumnMapping mapping, Guid repoId)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        CatalogLineageColumnMapping Row(int sourceOrdinal, LineageColumnSource? source) => new()
        {
            RepoId = repoId,
            PipelineId = CatalogIdentity.Pipeline(repoId, mapping.Flow),
            Flow = mapping.Flow,
            TargetObjectKey = mapping.TargetObjectKey,
            // An object of the estate is shown as database.schema.name, which may be longer than the column holds; the
            // key beside it is the identity, so the shown name is cut and never fails the sync.
            TargetObjectName = Truncate(mapping.TargetObjectName, ObjectNameLength),
            TargetColumn = Truncate(mapping.TargetColumn, ObjectNameLength),
            Ordinal = mapping.Ordinal,
            SourceOrdinal = sourceOrdinal,
            SourceObjectKey = source?.ObjectKey,
            SourceObjectName = source is null ? null : Truncate(source.ObjectName, ObjectNameLength),
            SourceColumn = source is null ? null : Truncate(source.Column, ObjectNameLength),
            // A note is served as stored, so it is redacted like the document it comes from: the reader refuses a
            // credential, and nothing that slipped past it rests here.
            Note = NullIfBlank(mapping.Note) is { } note ? Truncate(SecretHygiene.RedactedMessage(note), NoteLength) : null,
        };

        if (mapping.Sources.Count == 0)
        {
            yield return Row(0, null);
            yield break;
        }

        for (var i = 0; i < mapping.Sources.Count; i++)
        {
            yield return Row(i + 1, mapping.Sources[i]);
        }
    }

    /// <summary>Projects a flow-level lineage dependency into a repo-scoped catalog row; <paramref name="viaObjects"/>
    /// is the mediating objects' display names, comma-joined.</summary>
    public static CatalogFlowDependency FlowDependency(LineageFlowDependency dependency, Guid repoId, string viaObjects)
    {
        ArgumentNullException.ThrowIfNull(dependency);
        return new CatalogFlowDependency
        {
            RepoId = repoId,
            FromFlow = dependency.FromFlow,
            ToFlow = dependency.ToFlow,
            FromPipelineId = CatalogIdentity.Pipeline(repoId, dependency.FromFlow),
            ToPipelineId = CatalogIdentity.Pipeline(repoId, dependency.ToFlow),
            ViaObjects = viaObjects ?? string.Empty,
        };
    }

    /// <summary>The file rows of a run, read best-effort from the run.json result: a file flow's
    /// <c>processedFiles</c> (read inputs) and an export or copy flow's <c>files</c> (written outputs). Both are the
    /// per-run file drill-down; export/copy files carry no column count. A copy file also carries its content
    /// <c>hash</c>, which is projected so the file view can show whether a re-run actually changed the file.</summary>
    public static IReadOnlyList<CatalogRunFile> RunFiles(JsonElement root, Guid runId, Guid repoId)
    {
        if (Prop(root, "result") is not { } result)
        {
            return [];
        }

        var list = new List<CatalogRunFile>();

        // File flows: processedFiles[{ name, path, rows, columns, sizeBytes }].
        if (Prop(result, "processedFiles") is { ValueKind: JsonValueKind.Array } processed)
        {
            foreach (var file in processed.EnumerateArray())
            {
                var name = Str(file, "name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                list.Add(new CatalogRunFile
                {
                    RunId = runId,
                    RepoId = repoId,
                    Name = name,
                    Path = NullIfBlank(Str(file, "path")),
                    Modified = DateOffset(file, "modified"),
                    Rows = Long(file, "rows") ?? 0,
                    Columns = Int(Long(file, "columns")),
                    SizeBytes = Long(file, "sizeBytes") ?? 0,
                    Hash = NullIfBlank(Str(file, "hash")),
                });
            }
        }

        // Export flows: files[{ path, rows, bytes }]; copy flows: files[{ location, sizeBytes, hash }]. Both are
        // written outputs with no column count; the file name is the path's (or location's) last segment.
        if (Prop(result, "files") is { ValueKind: JsonValueKind.Array } exported)
        {
            foreach (var file in exported.EnumerateArray())
            {
                var path = NullIfBlank(Str(file, "path")) ?? NullIfBlank(Str(file, "location"));
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                list.Add(new CatalogRunFile
                {
                    RunId = runId,
                    RepoId = repoId,
                    Name = LastSegment(path),
                    Path = path,
                    Rows = Long(file, "rows") ?? 0,
                    Columns = 0,
                    SizeBytes = Long(file, "bytes") ?? Long(file, "sizeBytes") ?? 0,
                    Hash = NullIfBlank(Str(file, "hash")),
                });
            }
        }

        return list;
    }

    /// <summary>Every generated SQL statement of a run, in execution order: the kind-specific <c>sqlTrace</c>
    /// (every runner now emits one, including the file flow, and it already includes the surrogate-key statements)
    /// and, for a legacy file artifact that predates the file-flow trace, its <c>ddlExecuted</c> list. This is the
    /// central, queryable trace log; ordinals are assigned in projection order. Surrogate-key statements are NOT
    /// read from the surrogate-key result: they are already in the ingestion <c>sqlTrace</c>, so reading both would
    /// double them. A current file artifact carries only <c>sqlTrace</c> (its <c>ddlExecuted</c> is a strict subset
    /// kept out of the JSON), so the two branches never double-count the same statement.</summary>
    public static IReadOnlyList<CatalogRunStatement> RunStatements(JsonElement root, Guid runId, Guid repoId)
    {
        if (Prop(root, "result") is not { } result)
        {
            return [];
        }

        var list = new List<CatalogRunStatement>();

        void Add(string step, string? sql, string? error, DateTime? timestampUtc)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                return;
            }

            list.Add(new CatalogRunStatement
            {
                RunId = runId,
                RepoId = repoId,
                Ordinal = list.Count + 1,
                TimestampUtc = timestampUtc,
                Step = Truncate(step, 128),
                Sql = sql,
                Error = error,
            });
        }

        if (Prop(result, "sqlTrace") is { ValueKind: JsonValueKind.Array } trace)
        {
            foreach (var entry in trace.EnumerateArray())
            {
                Add(Str(entry, "step") ?? "sql", Str(entry, "sql"), Str(entry, "error"), Date(entry, "timestampUtc"));
            }
        }

        if (Prop(result, "ddlExecuted") is { ValueKind: JsonValueKind.Array } ddl)
        {
            foreach (var statement in ddl.EnumerateArray())
            {
                if (statement.ValueKind == JsonValueKind.String)
                {
                    Add("schema.ddl", statement.GetString(), null, null);
                }
            }
        }

        return list;
    }

    /// <summary>The canonical event timeline of a run, read from the artifact's top-level <c>events</c> array
    /// (see RunEventRecord in SqlFlow.Core): file progress, resolved watermarks, engine decisions, stage
    /// summaries, warnings. Ordinals are assigned in array (publication) order. Absent on artifacts that predate
    /// the event stream and on kinds that publish no events (batch): both project to no rows, best-effort like
    /// every other run detail.</summary>
    public static IReadOnlyList<CatalogRunEvent> RunEvents(JsonElement root, Guid runId, Guid repoId)
    {
        if (Prop(root, "events") is not { ValueKind: JsonValueKind.Array } events)
        {
            return [];
        }

        var list = new List<CatalogRunEvent>();
        foreach (var entry in events.EnumerateArray())
        {
            var message = Str(entry, "message");
            if (string.IsNullOrWhiteSpace(message) || Date(entry, "timestampUtc") is not { } timestampUtc)
            {
                continue;
            }

            list.Add(new CatalogRunEvent
            {
                RunId = runId,
                RepoId = repoId,
                Ordinal = list.Count + 1,
                TimestampUtc = timestampUtc,
                Level = Truncate(Str(entry, "level") ?? "info", 16),
                Step = NullIfBlank(Str(entry, "step")) is { } step ? Truncate(step, 128) : null,
                Message = message,
                Rows = Long(entry, "rows"),
                ElapsedMs = Dbl(entry, "elapsedMs"),
            });
        }

        return list;
    }

    /// <summary>How many warnings a run raised: the entries of the artifact's top-level <c>events</c> array at level
    /// <c>warning</c>, read by the rule <see cref="RunEvents"/> projects them by (an entry without a message or a
    /// timestamp is no event), so the count always agrees with the run's warning events. Zero for an artifact that
    /// carries no events.</summary>
    public static int WarningCount(JsonElement root)
    {
        if (Prop(root, "events") is not { ValueKind: JsonValueKind.Array } events)
        {
            return 0;
        }

        var count = 0;
        foreach (var entry in events.EnumerateArray())
        {
            if (!string.IsNullOrWhiteSpace(Str(entry, "message")) && Date(entry, "timestampUtc") is not null
                && string.Equals(Str(entry, "level"), Core.Runs.RunEventLevels.Warning, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>The length of a type change's table name in <c>catalog.ColumnTypeChange</c>: three bracketed,
    /// escaped identifiers of up to 128 characters and their separators.</summary>
    public const int TypeChangeTableLength = 776;

    /// <summary>The length of a type change's column name, as <c>catalog.ObjectColumn</c> holds one.</summary>
    public const int TypeChangeColumnLength = 512;

    /// <summary>The length of a type change's from and to types, as <c>catalog.ObjectColumn</c> holds a type.</summary>
    public const int TypeChangeTypeLength = 128;

    /// <summary>The tables and views a run's type changes name (<c>result.typeChanges[].table</c>), each once, in the
    /// order first reported: what the caller resolves to object keys before projecting the changes.</summary>
    public static IReadOnlyList<string> TypeChangeTables(JsonElement root)
    {
        var tables = new List<string>();
        foreach (var item in TypeChangeItems(root))
        {
            if (NullIfBlank(Str(item, "table")) is { } table && !tables.Contains(table, StringComparer.Ordinal))
            {
                tables.Add(table);
            }
        }

        return tables;
    }

    /// <summary>
    /// The changes to existing columns' types a run reported, read from its result's <c>typeChanges</c> (one
    /// TypeChangeReport each, in SqlFlow.Core), one row per report in the order reported. <paramref name="objectKeyOf"/>
    /// gives the catalog key of each reported table (<see cref="TypeChangeObjectKey"/>, fed what the catalog knows of
    /// the run's pipeline). A report without its layer, table, column, types, tier, status or message is skipped
    /// rather than stored half-identified, the message is redacted like every stored engine text, and every bounded
    /// value is cut to its column. A run that reported none projects no rows.
    /// </summary>
    public static IReadOnlyList<CatalogColumnTypeChange> TypeChanges(
        JsonElement root, Guid runId, Guid repoId, Guid pipelineId, DateTime occurredUtc, string? requestedBy,
        Func<string, string> objectKeyOf)
    {
        ArgumentNullException.ThrowIfNull(objectKeyOf);
        var list = new List<CatalogColumnTypeChange>();
        foreach (var item in TypeChangeItems(root))
        {
            if (NullIfBlank(Str(item, "layer")) is not { } layer
                || NullIfBlank(Str(item, "table")) is not { } table
                || NullIfBlank(Str(item, "column")) is not { } column
                || NullIfBlank(Str(item, "fromType")) is not { } fromType
                || NullIfBlank(Str(item, "toType")) is not { } toType
                || NullIfBlank(Str(item, "tier")) is not { } tier
                || NullIfBlank(Str(item, "status")) is not { } status
                || NullIfBlank(Str(item, "message")) is not { } message)
            {
                continue;
            }

            list.Add(new CatalogColumnTypeChange
            {
                RepoId = repoId,
                RunId = runId,
                PipelineId = pipelineId,
                ObjectKey = Truncate(objectKeyOf(table), 900),
                TableName = Truncate(table, TypeChangeTableLength),
                Layer = Truncate(layer, 16),
                ColumnName = Truncate(column, TypeChangeColumnLength),
                FromType = Truncate(fromType, TypeChangeTypeLength),
                ToType = Truncate(toType, TypeChangeTypeLength),
                Tier = Truncate(tier, 32),
                Status = Truncate(status, 16),
                RewritesTable = Bool(item, "rewritesTable") ?? false,
                IsKey = Bool(item, "isKey") ?? false,
                RequiresOptIn = NullIfBlank(Str(item, "requiresOptIn")) is { } optIn ? Truncate(optIn, 128) : null,
                Rows = Long(item, "rows"),
                FailingValues = Long(item, "failingValues"),
                SampleJson = TypeChangeSampleJson(item),
                Message = SecretHygiene.RedactedMessage(message),
                ManualStepsJson = TypeChangeStepsJson(item),
                OccurredUtc = occurredUtc,
                RequestedBy = NullIfBlank(requestedBy) is { } who ? Truncate(who, 256) : null,
            });
        }

        return list;
    }

    /// <summary>One object a run's pipeline writes or creates, as the catalog knows it: the candidates a reported
    /// table is matched against.</summary>
    public sealed record WrittenObject(string Key, string? Database, string? Schema, string Name);

    /// <summary>
    /// The catalog key of a table or view a type change names, resolved the way the catalog keys the object: among the
    /// objects the run's pipeline writes or creates (<paramref name="written"/>, its lineage), the one with that schema
    /// and name, in the named database when the name carries one, so the row joins to the object's
    /// <see cref="CatalogObjectColumn"/> rows and its lineage. A two-part name (a file flow's typed view) takes the one
    /// database its candidates agree on, since the catalog may have resolved the view's database from its connection.
    /// When lineage names no such object (it has not been computed yet, or the name is ambiguous), the key is composed
    /// the way lineage composes a declared object's (NodeKey in SqlFlow.Lineage): the pipeline's target server, then
    /// the database, schema and name the run reported.
    /// </summary>
    public static string TypeChangeObjectKey(string table, string? targetServer, IReadOnlyCollection<WrittenObject> written)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(written);
        var server = targetServer ?? string.Empty;
        var parts = SqlFlow.Core.Ingestion.IngestionText.SplitRespectingBrackets(table, '.')
            .Select(SqlFlow.Core.Ingestion.IngestionText.Unbracket)
            .ToList();
        if (parts.Count < 2 || parts.Any(p => p.Length == 0))
        {
            return SqlFlow.Lineage.Collection.NodeKey.For(server, null, null, table);
        }

        var name = parts[^1];
        var schema = parts[^2];
        var database = parts.Count >= 3 ? parts[^3] : null;
        var matches = written
            .Where(o => SameName(o.Schema, schema) && SameName(o.Name, name))
            .OrderBy(o => o.Key, StringComparer.Ordinal)
            .ToList();

        if (database is not null)
        {
            return matches.FirstOrDefault(o => SameName(o.Database, database))?.Key
                ?? SqlFlow.Lineage.Collection.NodeKey.For(server, database, schema, name);
        }

        var databases = matches
            .Where(o => !string.IsNullOrWhiteSpace(o.Database))
            .Select(o => o.Database!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return databases.Count switch
        {
            1 => matches.First(o => SameName(o.Database, databases[0])).Key,
            0 when matches.Count > 0 => matches[0].Key,
            _ => SqlFlow.Lineage.Collection.NodeKey.For(server, null, schema, name),
        };
    }

    private static bool SameName(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>The entries of a run's <c>result.typeChanges</c> array that are objects; none when it has no such array.</summary>
    private static IEnumerable<JsonElement> TypeChangeItems(JsonElement root)
    {
        if (Prop(root, "result") is not { } result
            || Prop(result, "typeChanges") is not { ValueKind: JsonValueKind.Array } items)
        {
            yield break;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                yield return item;
            }
        }
    }

    /// <summary>A refusal's sample of the values that do not convert, as compact JSON (<c>[{"value": ..., "rows": ...}]</c>),
    /// each value redacted and cut to the length the engine reports; null when the report carries none.</summary>
    private static string? TypeChangeSampleJson(JsonElement item)
    {
        if (Prop(item, "sample") is not { ValueKind: JsonValueKind.Array } sample)
        {
            return null;
        }

        var values = new List<TypeChangeSampleValue>();
        foreach (var entry in sample.EnumerateArray())
        {
            if (Str(entry, "value") is { } value)
            {
                values.Add(new TypeChangeSampleValue(
                    Truncate(SecretHygiene.RedactedMessage(value), TypeChangeValueSample.MaxLength), Long(entry, "rows") ?? 0));
            }
        }

        return values.Count == 0 ? null : JsonSerializer.Serialize(values, StoredJson);
    }

    /// <summary>The manual steps of a report as a compact JSON array of strings, redacted; null when it carries none.</summary>
    private static string? TypeChangeStepsJson(JsonElement item)
    {
        if (Prop(item, "manualSteps") is not { ValueKind: JsonValueKind.Array } steps)
        {
            return null;
        }

        var list = steps.EnumerateArray()
            .Where(s => s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
            .Select(s => SecretHygiene.RedactedMessage(s.GetString()!))
            .ToList();
        return list.Count == 0 ? null : JsonSerializer.Serialize(list, StoredJson);
    }

    /// <summary>One stored sample value of a type change (the shape <see cref="CatalogColumnTypeChange.SampleJson"/> holds).</summary>
    private sealed record TypeChangeSampleValue(string Value, long Rows);

    /// <summary>How the type history's JSON columns are written: camelCase, compact.</summary>
    private static readonly JsonSerializerOptions StoredJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// The schema differences a source-control run observed, read from its result's added/changed/deleted path
    /// lists. Each path is the repository-relative
    /// <c>&lt;database&gt;/&lt;category&gt;/&lt;schema&gt;.&lt;name&gt;.sql</c> the snapshot writer produced, so
    /// the object's identity is recovered by splitting it rather than by re-reading the database. A dry run is
    /// skipped: it writes a working tree nobody keeps, so recording its differences would date a change to a
    /// rehearsal and then report it again for real on the next scheduled run. Anything that does not parse as
    /// that layout is skipped rather than stored half-identified.
    /// </summary>
    public static IReadOnlyList<CatalogSchemaChange> SchemaChanges(
        JsonElement root, Guid runId, Guid repoId, Guid? pipelineId)
    {
        if (Prop(root, "result") is not { } result)
        {
            return [];
        }

        if (Bool(result, "dryRun") == true)
        {
            return [];
        }

        var occurredUtc = Date(root, "writtenUtc") ?? Date(result, "writtenUtc") ?? DateTime.UtcNow;
        var commitSha = Str(result, "commitSha");

        var list = new List<CatalogSchemaChange>();
        Collect(SchemaChangeKinds.Added, "addedObjects");
        Collect(SchemaChangeKinds.Changed, "changedObjects");
        Collect(SchemaChangeKinds.Deleted, "deletedObjects");
        return list;

        void Collect(string changeType, string property)
        {
            if (Prop(result, property) is not { ValueKind: JsonValueKind.Array } items)
            {
                return;
            }

            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || ParsePath(item.GetString()) is not { } parsed)
                {
                    continue;
                }

                list.Add(new CatalogSchemaChange
                {
                    RepoId = repoId,
                    RunId = runId,
                    PipelineId = pipelineId,
                    Database = parsed.Database,
                    Category = parsed.Category,
                    Schema = parsed.Schema,
                    Name = parsed.Name,
                    ChangeType = changeType,
                    CommitSha = commitSha,
                    OccurredUtc = occurredUtc,
                });
            }
        }
    }

    /// <summary>Splits a snapshot path into the object it names. The file stem is
    /// <c>schema.name</c> for a schema-bound object and bare <c>name</c> for one without a schema, matching what
    /// the snapshot writer emits; a name containing dots keeps them (only the FIRST dot separates the schema).
    /// Returns null for anything that is not the three-segment layout.</summary>
    private static (string Database, string Category, string? Schema, string Name)? ParsePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 3)
        {
            return null;
        }

        var stem = segments[2];
        if (stem.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^4];
        }

        if (stem.Length == 0)
        {
            return null;
        }

        var dot = stem.IndexOf('.', StringComparison.Ordinal);
        var schema = dot > 0 ? stem[..dot] : null;
        var name = dot > 0 ? stem[(dot + 1)..] : stem;
        return name.Length == 0 ? null : (segments[0], segments[1], schema, name);
    }

    /// <summary>
    /// The repository path one schema-change row's object occupies: <c>&lt;database&gt;/&lt;category&gt;/&lt;schema&gt;.&lt;name&gt;.sql</c>,
    /// or a bare <c>&lt;name&gt;.sql</c> stem for a schema-less object. This is the exact inverse of the split
    /// <c>ParsePath</c> performs, and the row's parts were produced by that split, so re-joining them reproduces
    /// the committed path character for character. Reading an object's DDL back out of the snapshot repository
    /// goes through here rather than re-deriving the layout, so the writer, the reader, and the drill-down all
    /// agree on one filename convention.
    /// </summary>
    public static string SnapshotPath(string database, string category, string? schema, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var stem = string.IsNullOrEmpty(schema) ? name : $"{schema}.{name}";
        return $"{database}/{category}/{stem}.sql";
    }

    /// <summary>The surrogate-key generation outcomes of a run (ingestion flows), read best-effort from the result.</summary>
    public static IReadOnlyList<CatalogRunSurrogateKey> RunSurrogateKeys(JsonElement root, Guid runId, Guid repoId)
    {
        if (Prop(root, "result") is not { } result || Prop(result, "surrogateKeys") is not { ValueKind: JsonValueKind.Array } items)
        {
            return [];
        }

        var list = new List<CatalogRunSurrogateKey>();
        foreach (var item in items.EnumerateArray())
        {
            var table = Str(item, "surrogateTable");
            if (string.IsNullOrWhiteSpace(table))
            {
                continue;
            }

            list.Add(new CatalogRunSurrogateKey
            {
                RunId = runId,
                RepoId = repoId,
                SurrogateKeyId = Int(Long(item, "surrogateKeyId")),
                SurrogateTable = table,
                SurrogateColumn = Str(item, "surrogateColumn") ?? string.Empty,
                IsRemote = Bool(item, "isRemote") ?? false,
                KeysGenerated = Long(item, "keysGenerated") ?? 0,
                RowsStamped = Long(item, "rowsStamped") ?? 0,
                Executed = Bool(item, "executed") ?? false,
                Error = NullIfBlank(Str(item, "error")),
            });
        }

        return list;
    }

    /// <summary>The per-metric health-check summaries of a run (hc flows), read best-effort from the result.</summary>
    public static IReadOnlyList<CatalogRunHealthCheckMetric> RunHealthCheckMetrics(JsonElement root, Guid runId, Guid repoId)
    {
        if (Prop(root, "result") is not { } result || Prop(result, "metricResults") is not { ValueKind: JsonValueKind.Array } items)
        {
            return [];
        }

        var list = new List<CatalogRunHealthCheckMetric>();
        foreach (var item in items.EnumerateArray())
        {
            var name = Str(item, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            list.Add(new CatalogRunHealthCheckMetric
            {
                RunId = runId,
                RepoId = repoId,
                Name = name,
                SeriesPoints = Int(Long(item, "seriesPoints")),
                ImputedPoints = Int(Long(item, "imputedPoints")),
                ImmaturePoints = Int(Long(item, "immaturePoints")),
                Anomalies = Int(Long(item, "anomalies")),
                LevelShifts = Int(Long(item, "levelShifts")),
                ModelTrained = Bool(item, "modelTrained") ?? false,
                ModelTrainer = NullIfBlank(Str(item, "modelTrainer")),
                Error = NullIfBlank(Str(item, "error")),
            });
        }

        return list;
    }

    /// <summary>The assertion-result rows of a run, read best-effort from the run.json result.</summary>
    public static IReadOnlyList<CatalogRunAssertion> RunAssertions(JsonElement root, Guid runId, Guid repoId)
    {
        if (Prop(root, "result") is not { } result || Prop(result, "assertions") is not { ValueKind: JsonValueKind.Array } items)
        {
            return [];
        }

        var list = new List<CatalogRunAssertion>();
        foreach (var item in items.EnumerateArray())
        {
            var name = Str(item, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            list.Add(new CatalogRunAssertion
            {
                RunId = runId,
                RepoId = repoId,
                Name = name,
                Result = Str(item, "result") ?? string.Empty,
                AssertedValue = Str(item, "assertedValue") ?? string.Empty,
                Evaluated = Bool(item, "evaluated") ?? false,
                Error = NullIfBlank(Str(item, "error")),
            });
        }

        return list;
    }

    /// <summary>
    /// Projects a parsed <c>run.json</c> document into a run row attributed to <paramref name="repoId"/> (the repo
    /// whose estate the artifact was found under), or null when the envelope lacks the required header (a corrupt
    /// or foreign file). The pipeline link is the same repo-scoped identity the registry sync assigns, so the run
    /// joins to its pipeline. Property lookups are case-insensitive so a casing change in the writer never silently
    /// drops fields.
    /// </summary>
    public static CatalogRun? RunFromJson(JsonElement root, Guid repoId)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // runId must be a GUID string; a missing, non-string, or non-GUID value is a corrupt/foreign artifact.
        // (TryGetGuid throws on a non-String element, so the ValueKind guard is required, not just a null check.)
        if (Prop(root, "runId") is not { ValueKind: JsonValueKind.String } runIdElement || !runIdElement.TryGetGuid(out var runId))
        {
            return null;
        }

        var flowName = Str(root, "flowName");
        var flowKind = Str(root, "flowKind");
        if (string.IsNullOrWhiteSpace(flowName) || string.IsNullOrWhiteSpace(flowKind))
        {
            return null;
        }

        var result = Prop(root, "result");
        var success = Bool(root, "success") ?? false;
        var incremental = result is { } inc ? Prop(inc, "incremental") : null;
        var startUtc = result is { } r1 ? Date(r1, "startTimeUtc") : null;
        var endUtc = result is { } r2 ? Date(r2, "endTimeUtc") : null;

        return new CatalogRun
        {
            RunId = runId,
            PipelineId = CatalogIdentity.Pipeline(repoId, flowName),
            RepoId = repoId,
            FlowName = flowName,
            FlowKind = flowKind,
            Success = success,
            // A run read straight from its on-disk artifact is already finished, so it is born in a terminal state.
            Status = success ? RunStatuses.Succeeded : RunStatuses.Failed,
            SchemaVersion = Int(Long(root, "schemaVersion")),
            WrittenUtc = Date(root, "writtenUtc") ?? default,
            Error = NullIfBlank(Str(root, "error")),
            WarningCount = WarningCount(root),
            StartUtc = startUtc,
            EndUtc = endUtc,
            // The kind's own figure when it reports one; a kind that reports only when it started and ended is timed by
            // those two instants, so its run still says how long it took.
            DurationSeconds = DurationSeconds(result) ?? RunElapsed.Seconds(startUtc, endUtc),
            // Each flow kind names its "rows read from the source" field for its own domain: a file flow lands
            // rowsLoaded/totalRows, an ingestion flow stages rowsStaged. Reading only the first two left RowsLoaded
            // NULL on every ingestion run ever recorded, so the GUI showed no rows for flows that were staging and
            // merging millions, and a healthy load was indistinguishable from an empty one. The fallback chain is
            // ordered, not merged: the first field the artifact actually carries wins.
            RowsLoaded = result is { } r3 ? Long(r3, "rowsLoaded") ?? Long(r3, "totalRows") ?? Long(r3, "rowsStaged") : null,
            // An artifact reaching the catalog without ever having been enqueued is a local `sqlflow run`
            // that was synced in afterwards. The queue overwrites this on completion for runs it dispatched,
            // so only genuinely node-local executions keep it.
            TriggerSource = RunTriggerSources.Cli,
            RowsInserted = result is { } r4 ? Long(r4, "rowsInserted") : null,
            RowsUpdated = result is { } r5 ? Long(r5, "rowsUpdated") : null,
            RowsDeleted = result is { } r6 ? Long(r6, "rowsDeleted") : null,
            Host = NullIfBlank(Str(root, "host")),
            IncrementalMode = incremental is { } i1 ? NullIfBlank(Str(i1, "mode")) : null,
            IncrementalFilter = incremental is { } i2 ? Truncate2048(Str(i2, "filter")) : null,
            IncrementalWatermark = incremental is { } i3 ? NullIfBlank(Str(i3, "watermark")) : null,
            IncrementalWatermarkSource = incremental is { } i4 ? NullIfBlank(Str(i4, "watermarkSource")) : null,
            DataSetConvention = result is { } r7 ? NullIfBlank(Str(r7, "dataSetConvention")) : null,
            MatchKeysJson = result is { } r8 ? MatchKeysJson(r8) : null,
        };
    }

    /// <summary>The longest key match outcome, in characters of compact JSON, a run row keeps (<see cref="CatalogRun.MatchKeysJson"/>).
    /// The engine's outcome is a dozen numbers and words, a few hundred characters.</summary>
    public const int MaxMatchKeysJsonChars = 2000;

    /// <summary>The result's <c>matchKeys</c> object as compact JSON, or null when the result holds none (or a value that is not
    /// an object) or one over <see cref="MaxMatchKeysJsonChars"/>. Never truncated: a cut document is not JSON.</summary>
    private static string? MatchKeysJson(JsonElement result)
    {
        if (Prop(result, "matchKeys") is not { ValueKind: JsonValueKind.Object } outcome)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            outcome.WriteTo(writer);
        }

        var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        return text.Length <= MaxMatchKeysJsonChars ? text : null;
    }

    /// <summary>The largest result object, in characters of compact JSON, recorded on a run row; a larger one stays in
    /// the run artifact only.</summary>
    public const int MaxResultJsonChars = 32_000;

    /// <summary>The artifact's <c>result</c> object as compact JSON, or null when the artifact carries no result object
    /// or the object is over <see cref="MaxResultJsonChars"/>. Never truncated: a cut document is not JSON.</summary>
    public static string? RunResultJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Prop(root, "result") is not { ValueKind: JsonValueKind.Object } result)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            result.WriteTo(writer);
        }

        // UTF-8 never takes fewer bytes than UTF-16 code units and never more than three per unit, so the byte count
        // settles both clear cases without decoding.
        if (buffer.Length > MaxResultJsonChars * 3L)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        return text.Length <= MaxResultJsonChars ? text : null;
    }

    /// <summary>The incremental filter is bounded by the column width (2048); an oversized WHERE fragment from an
    /// extreme flow is truncated rather than overflowing the insert.</summary>
    private static string? Truncate2048(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : Truncate(value, 2048);

    private static double? DurationSeconds(JsonElement? result)
    {
        if (result is not { } r)
        {
            return null;
        }

        // Read as a fraction: a kind times its run to the millisecond (an ingestion run reports 1.234), and reading the
        // field as a whole number dropped every such value, leaving those runs with no duration at all.
        if (Dbl(r, "durationSeconds") is { } seconds)
        {
            return seconds;
        }

        // The file flow reports milliseconds; convert so every kind lands in one unit.
        if (Prop(r, "totalMs") is { } ms && ms.ValueKind == JsonValueKind.Number && ms.TryGetDouble(out var totalMs))
        {
            return totalMs / 1000.0;
        }

        return null;
    }

    private static JsonElement? Prop(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string? Str(JsonElement element, string name)
        => Prop(element, name) is { ValueKind: JsonValueKind.String } p ? p.GetString() : null;

    private static bool? Bool(JsonElement element, string name)
        => Prop(element, name) is { } p && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;

    private static long? Long(JsonElement element, string name)
        => Prop(element, name) is { ValueKind: JsonValueKind.Number } p && p.TryGetInt64(out var v) ? v : null;

    private static double? Dbl(JsonElement element, string name)
        => Prop(element, name) is { ValueKind: JsonValueKind.Number } p && p.TryGetDouble(out var v) ? v : null;

    private static DateTime? Date(JsonElement element, string name)
        => Prop(element, name) is { ValueKind: JsonValueKind.String } p && p.TryGetDateTime(out var v) ? v : null;

    private static DateTimeOffset? DateOffset(JsonElement element, string name)
        => Prop(element, name) is { ValueKind: JsonValueKind.String } p && p.TryGetDateTimeOffset(out var v) ? v : null;

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>A long count saturated into int range, so an oversized run.json value never silently overflows.</summary>
    private static int Int(long? value) => (int)Math.Min(value ?? 0, int.MaxValue);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>The last path segment (file name) of a forward- or back-slashed path; the whole path when it has
    /// no separator or ends in one.</summary>
    private static string LastSegment(string path)
    {
        var i = path.LastIndexOfAny(['/', '\\']);
        var segment = i >= 0 ? path[(i + 1)..] : path;
        return string.IsNullOrEmpty(segment) ? path : segment;
    }
}
