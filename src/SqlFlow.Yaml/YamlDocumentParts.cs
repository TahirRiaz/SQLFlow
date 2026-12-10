using SqlFlow.Core;
using SqlFlow.Core.Connections;
using SqlFlow.Core.Identity;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Runs;
using SqlFlow.Core.SqlModules;

namespace SqlFlow.Yaml;

/// <summary>
/// The shared mapping/validation vocabulary of the relational flow documents (flowType: ing / exp / sp): the
/// <c>connections:</c> block, endpoint-to-connection resolution, qualified object names, dates, and the stable
/// name-derived flow id. Every loader goes through these helpers so the YAML dialect stays one dialect: the
/// same connection forms, the same provider tokens, and the same error wording in every document kind.
/// </summary>
internal static class YamlDocumentParts
{
    /// <summary>Parses a <c>mode:</c> value (auto | manual | disabled; blank/absent is auto). One vocabulary for
    /// every place a definition opts out of automatic execution: the document envelope of every flow kind, a
    /// health-check flow, and an ingestion assertion. <c>manual</c> reserves a working definition for direct
    /// triggers; <c>disabled</c> deactivates a retired one, with the same automatic-execution exclusion and the
    /// retirement carried visibly on the pipeline row.</summary>
    public static ExecutionMode ParseExecutionMode(string? value, string property, string source)
        => value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "auto" => ExecutionMode.Auto,
            "manual" => ExecutionMode.Manual,
            "disabled" => ExecutionMode.Disabled,
            _ => throw new FlowValidationException(
                $"{source}: '{property}' has unknown value '{value}'. Allowed: auto, manual, disabled."),
        };

    /// <summary>Parses a <c>lifecycle:</c> value (production | development; blank/absent is production). One
    /// vocabulary for every document kind: a flow under active development declares <c>lifecycle: development</c>
    /// and stops generating notification events, while execution itself is unaffected. Production is the default
    /// so an existing estate (which declares nothing) keeps alerting exactly as before.</summary>
    public static FlowLifecycle ParseLifecycle(string? value, string source)
        => value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "production" => FlowLifecycle.Production,
            "development" => FlowLifecycle.Development,
            _ => throw new FlowValidationException(
                $"{source}: 'lifecycle' has unknown value '{value}'. Allowed: production, development."),
        };

    /// <summary>Maps the document's <c>connections:</c> block. Each value is either a plain string (SQL Server,
    /// the back-compatible form), a map with 'provider' and 'connection' keys, or NOTHING: a bare alias
    /// resolves <c>${env:SQLFLOW_CONN_&lt;NAME&gt;}</c> by the canonical convention, so an enterprise document
    /// can stay entirely reference-free (see docs/environment-variables.md).</summary>
    public static Dictionary<string, DataSource> MapConnections(Dictionary<string, object>? block, string source)
    {
        var connections = new Dictionary<string, DataSource>(StringComparer.OrdinalIgnoreCase);
        if (block is null)
        {
            return connections;
        }

        foreach (var (rawName, node) in block)
        {
            var connectionName = rawName?.Trim() ?? string.Empty;
            if (!IsValidConnectionName(connectionName))
            {
                throw new FlowValidationException(
                    $"{source}: connection name '{rawName}' is invalid. Use letters, digits, '_', '.', or '-'.");
            }

            var (reference, kind) = ParseConnectionNode(node, connectionName, source);
            if (!connections.TryAdd(connectionName, BuildDataSource(connectionName, reference, kind)))
            {
                throw new FlowValidationException($"{source}: connection '{connectionName}' is declared more than once.");
            }
        }

        return connections;
    }

    private static (string Reference, DataSourceKind Kind) ParseConnectionNode(object? node, string connectionName, string source)
    {
        switch (node)
        {
            // The canonical convention: a bare alias resolves its own well-known environment variable, so
            // a document can declare WHICH connections it needs without carrying any reference at all.
            case null:
            case string blank when string.IsNullOrWhiteSpace(blank):
                return (ConventionalConnectionReference(connectionName), DataSourceKind.MSSQL);

            case string reference:
                return (reference.Trim(), DataSourceKind.MSSQL);

            case IDictionary<object, object?> map:
            {
                string? provider = null;
                string? reference = null;
                foreach (var (key, value) in map)
                {
                    switch ((key as string)?.Trim().ToLowerInvariant())
                    {
                        case "provider":
                            provider = value as string;
                            break;
                        case "connection":
                            reference = value as string;
                            break;
                    }
                }

                // The map form without a 'connection:' keeps the provider and takes the convention.
                var resolved = string.IsNullOrWhiteSpace(reference)
                    ? ConventionalConnectionReference(connectionName)
                    : reference.Trim();
                return (resolved, ParseProvider(provider, $"connections.{connectionName}.provider", source));
            }

            default:
                throw new FlowValidationException(
                    $"{source}: connection '{connectionName}' must be a connection string, a ${{...}} reference, " +
                    "a map with 'provider' and 'connection', or bare (which resolves " +
                    $"'{ConventionalConnectionReference(connectionName)}' by convention).");
        }
    }

    /// <summary>The canonical reference of a bare-declared connection; the rule itself lives in
    /// <see cref="ConnectionConvention"/>, shared with the hygiene warning.</summary>
    public static string ConventionalConnectionReference(string connectionName)
        => ConnectionConvention.Reference(connectionName);

    public static DataSourceKind ParseProvider(string? provider, string field, string source)
        => provider?.Trim().ToLowerInvariant() switch
        {
            null or "" or "mssql" or "sqlserver" => DataSourceKind.MSSQL,
            "azdb" => DataSourceKind.AZDB,
            "mysql" => DataSourceKind.MySQL,
            "postgres" or "postgresql" => DataSourceKind.PostgreSQL,
            "oracle" => DataSourceKind.Oracle,
            _ => throw new FlowValidationException(
                $"{source}: '{field}' has unknown provider '{provider}'. Allowed: mssql, azdb, mysql, postgres, oracle."),
        };

    /// <summary>Resolves an endpoint to the connection NAME the model carries. The endpoint either references a
    /// declared connection by <c>server:</c> or carries a direct <c>connection:</c>, which is registered under
    /// the synthesized name.</summary>
    public static string ResolveEndpointConnection(
        string? server, string? connection, string? provider, string section, string syntheticName,
        Dictionary<string, DataSource> connections, string source)
    {
        var hasServer = !string.IsNullOrWhiteSpace(server);
        var hasConnection = !string.IsNullOrWhiteSpace(connection);

        if (hasServer && hasConnection)
        {
            throw new FlowValidationException(
                $"{source}: '{section}' sets both 'server' and 'connection'; use exactly one.");
        }

        if (hasServer)
        {
            var serverName = server!.Trim();
            if (!connections.ContainsKey(serverName))
            {
                throw new FlowValidationException(
                    $"{source}: '{section}.server' references '{serverName}', which is not declared under 'connections:'.");
            }

            return serverName;
        }

        if (!hasConnection)
        {
            throw new FlowValidationException(
                $"{source}: '{section}' needs a connection. Set '{section}.connection' to a connection string or " +
                $"a ${{...}} reference, or '{section}.server' to a name declared under 'connections:'.");
        }

        if (connections.ContainsKey(syntheticName))
        {
            throw new FlowValidationException(
                $"{source}: '{section}.connection' is set, but 'connections:' already declares '{syntheticName}'. " +
                $"Either rename that connection or use '{section}.server: {syntheticName}'.");
        }

        var kind = ParseProvider(provider, $"{section}.provider", source);
        connections.Add(syntheticName, BuildDataSource(syntheticName, connection!.Trim(), kind));
        return syntheticName;
    }

    public static DataSource BuildDataSource(string name, string reference, DataSourceKind kind)
        => new()
        {
            Alias = name,
            Kind = kind,
            ConnectionRef = reference,
            Credential = new CredentialProfile { Mode = CredentialMode.InlineConnectionString },
        };

    /// <summary>Rejects a foreign-provider connection where the engine requires SQL Server, at parse time rather
    /// than deep in the run. <paramref name="role"/> is the endpoint word ('source', 'target', 'procedure');
    /// <paramref name="requirement"/> reads like "an ingestion flow's target".</summary>
    public static void RequireSqlServerConnection(
        Dictionary<string, DataSource> connections, string connectionName, string role, string requirement, string source)
    {
        var kind = connections[connectionName].Kind;
        if (kind is not (DataSourceKind.MSSQL or DataSourceKind.AZDB))
        {
            throw new FlowValidationException(
                $"{source}: the {role} connection '{connectionName}' is '{kind}'; {requirement} must be SQL Server (mssql or azdb).");
        }
    }

    /// <summary>Parses a qualified object name through <see cref="RelationalObject.Parse"/>, rewrapping the
    /// model's error with the YAML field that carried the value.</summary>
    public static RelationalObject ParseQualifiedObject(string raw, string field, string source)
    {
        try
        {
            return RelationalObject.Parse(raw);
        }
        catch (SqlFlowException ex)
        {
            throw new FlowValidationException($"{source}: '{field}': {ex.Message}", ex);
        }
    }

    public static DateOnly? ParseDate(string? value, string field, string source)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateOnly.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new FlowValidationException($"{source}: '{field}' must be a date like 2024-01-31, got '{value}'.");
    }

    /// <summary>The document's required <c>name:</c>, which becomes SysAlias and seeds the stable flow id.</summary>
    public static string RequireFlowName(string? name, string kindLabel, string source)
        => NullIfBlank(name)?.Trim()
            ?? throw new FlowValidationException($"{source}: 'name' is required for {kindLabel}.");

    /// <summary>A stable positive flow id derived from the flow name (the deterministic name-based identity),
    /// so logs and staging tables key consistently across runs without a database to assign ids.</summary>
    public static int StableFlowId(string name)
        => BitConverter.ToInt32(FlowIdentity.FromName(name).ToByteArray(), 0) & 0x7FFFFFFF;

    public static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// Maps a document's <c>sqlModules:</c> list: each entry names a <c>.sql</c> file relative to the document's folder
    /// and inside it, so the file is in the same repository and travels with the flow to every environment. A blank
    /// entry, an absolute or drive path, a URL, a <c>${...}</c> reference, a <c>..</c> segment, a file that is not
    /// <c>.sql</c> and a file listed twice are refused. Backslashes become <c>/</c> and <c>.</c> segments drop, so a
    /// path written on Windows resolves the same on a Linux node. The files themselves are read when the document is
    /// loaded to run or validate (<c>DocumentLoader.Load</c>).
    /// </summary>
    public static IReadOnlyList<SqlModuleFile> MapSqlModules(List<string>? items, string source)
    {
        if (items is null || items.Count == 0)
        {
            return [];
        }

        var files = new List<SqlModuleFile>(items.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            var raw = items[i]?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                throw new FlowValidationException($"{source}: 'sqlModules[{i}]' is blank; name a .sql file in the document's folder.");
            }

            var segments = raw.Replace('\\', '/').Split('/');
            if (raw.Contains("${", StringComparison.Ordinal)
                || raw.Contains(':', StringComparison.Ordinal)
                || raw.StartsWith('/')
                || raw.StartsWith('\\')
                || segments.Any(s => s == ".."))
            {
                throw new FlowValidationException(
                    $"{source}: 'sqlModules[{i}]' is '{raw}'; it must be a path relative to the document's folder and inside " +
                    "it (no '..', drive, URL or reference), so the file is in the repository with the flow.");
            }

            var path = string.Join('/', segments.Where(s => s.Length > 0 && s != "."));
            if (!path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || path.Length == ".sql".Length)
            {
                throw new FlowValidationException($"{source}: 'sqlModules[{i}]' is '{raw}', which does not name a .sql file.");
            }

            if (!seen.Add(path))
            {
                throw new FlowValidationException($"{source}: 'sqlModules' lists '{raw}' more than once.");
            }

            files.Add(new SqlModuleFile { Path = path });
        }

        return files;
    }

    /// <summary>Normalizes a schema-name list (the schema filters of an scm or sch flow): blanks dropped, each name
    /// trimmed and unbracketed, and duplicates removed case-insensitively, since both consumers compare schema names
    /// case-insensitively.</summary>
    public static IReadOnlyList<string> NormalizeSchemas(List<string> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(items.Count);
        foreach (var raw in items)
        {
            var value = NullIfBlank(raw);
            if (value is null)
            {
                continue;
            }

            // A bracketed [raw] is the same schema as raw; strip a single surrounding pair, as data tables do.
            var name = SplitQualifiedName(value)[^1];
            if (name.Length > 0 && seen.Add(name))
            {
                result.Add(name);
            }
        }

        return result;
    }

    /// <summary>Splits a (possibly bracketed) qualified name on dots that sit outside <c>[...]</c>, stripping a
    /// single surrounding bracket pair from each part. Tolerant of the simple <c>schema.table</c> and bracketed
    /// <c>[schema].[table]</c> forms a data-table entry takes.</summary>
    public static List<string> SplitQualifiedName(string value)
    {
        var parts = new List<string>();
        var token = new System.Text.StringBuilder();
        var inBracket = false;
        foreach (var c in value)
        {
            switch (c)
            {
                case '[' when !inBracket:
                    inBracket = true;
                    break;
                case ']' when inBracket:
                    inBracket = false;
                    break;
                case '.' when !inBracket:
                    parts.Add(token.ToString().Trim());
                    token.Clear();
                    break;
                default:
                    token.Append(c);
                    break;
            }
        }

        parts.Add(token.ToString().Trim());
        return parts;
    }

    private static bool IsValidConnectionName(string name)
        => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');
}
