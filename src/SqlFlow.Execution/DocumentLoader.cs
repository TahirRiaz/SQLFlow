using SqlFlow.Core.Copy;
using SqlFlow.Core.Export;
using SqlFlow.Core.Model;
using SqlFlow.Core.Secrets;
using SqlFlow.SqlServer.SqlModules;
using SqlFlow.Yaml;

namespace SqlFlow.Execution;

/// <summary>Loads any flow document for execution, applying the file-relative path fixups and the secret-hygiene
/// check that both <c>validate</c> and <c>run</c> rely on. This is the one load path the CLI's verbs and the
/// shared <see cref="DocumentExecutor"/> go through, so a batch member loads under exactly the same rules as a
/// directly-invoked flow.</summary>
public static class DocumentLoader
{
    /// <summary>Loads any flow document, applying the file-relative path fixups: a file flow's source location
    /// and an export flow's target path resolve against the document's directory, and the <c>.sql</c> files a file,
    /// ingestion or stored-procedure flow lists under <c>sqlModules:</c> are read from beside it and checked. Every
    /// load also runs the secret-hygiene check, so an embedded credential warns on validate AND run, before it reaches a
    /// commit, and passes on what the document says that the flow will not do (<see cref="FlowDocument.Notices"/>). Both are
    /// surfaced through <paramref name="onWarning"/>; a null sink loads silently.</summary>
    public static FlowDocument Load(YamlDocumentLoader documents, string file, Action<string>? onWarning = null)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        return Prepare(documents.LoadFile(file), file, () => File.ReadAllText(file), onWarning);
    }

    /// <summary>Loads a flow document from <paramref name="yaml"/>, the text of <paramref name="file"/> as an editor holds
    /// it (saved or not), exactly as <see cref="Load(YamlDocumentLoader, string, Action{string}?)"/> loads the file: the
    /// same file-relative fixups against the file's folder, and the same warnings.</summary>
    public static FlowDocument Load(YamlDocumentLoader documents, string file, string yaml, Action<string>? onWarning = null)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        ArgumentNullException.ThrowIfNull(yaml);
        return Prepare(documents.Parse(yaml, file), file, () => yaml, onWarning);
    }

    /// <summary>The file-relative fixups and the secret-hygiene check every load applies to a parsed document, and the
    /// reading of its SQL module files (<c>sqlModules:</c>): each is read beside the document and checked to be one
    /// procedure, function or view, so validate refuses a file a run would refuse, and a run deploys exactly what was
    /// checked.</summary>
    /// <exception cref="SqlFlow.Core.FlowValidationException">A module file is missing, unreadable, or not one module.</exception>
    private static FlowDocument Prepare(FlowDocument parsed, string file, Func<string> yaml, Action<string>? onWarning)
    {
        var document = parsed switch
        {
            FileFlowDocument doc => doc with
            {
                Flow = ResolveRelativeLocation(doc.Flow, file) with { SqlModules = SqlModuleFiles.Load(doc.Flow.SqlModules, file) },
                Notices = [.. doc.Notices, .. UnreadSourceOptions.Describe(doc.Flow.Source, yaml)],
            },
            IngestionFlowDocument { Document.Flow.SqlModules.Count: > 0 } doc => doc with
            {
                Document = doc.Document with
                {
                    Flow = doc.Document.Flow with { SqlModules = SqlModuleFiles.Load(doc.Document.Flow.SqlModules, file) },
                },
            },
            StoredProcedureFlowDocument { Document.Flow.SqlModules.Count: > 0 } doc => doc with
            {
                Document = doc.Document with
                {
                    Flow = doc.Document.Flow with { SqlModules = SqlModuleFiles.Load(doc.Document.Flow.SqlModules, file) },
                },
            },
            ExportFlowDocument doc => new ExportFlowDocument { Document = ResolveRelativeExportPath(doc.Document, file) },
            TranslateFlowDocument doc => new TranslateFlowDocument { Document = ResolveRelativeTranslatePath(doc.Document, file) },
            CopyFlowDocument doc => doc with { Flow = ResolveRelativeCopyLocations(doc.Flow, file) },
            var other => other,
        };

        if (onWarning is not null)
        {
            WarnOnEmbeddedSecrets(document, file, onWarning);
            foreach (var notice in document.Notices)
            {
                onWarning($"WARN  {file}: {notice}");
            }
        }

        return document;
    }

    /// <summary>
    /// The offline check <c>validate</c> adds to a load, for the single-file and the estate form alike: a document of a
    /// registered kind whose companion files are not on disk where it says
    /// (<see cref="RegisteredFlowDocument.CheckOffline"/>) is refused with every problem, naming the file, and so is a
    /// report with a statement that is not one read-only <c>SELECT</c>, which only the T-SQL parser can tell. Only
    /// <c>validate</c> calls it; a run, the estate scan and the catalog sync load the document as it stands.
    /// </summary>
    /// <exception cref="SqlFlow.Core.FlowValidationException">The document names a companion that is not there, or is a
    /// report with a statement that cannot run.</exception>
    public static void CheckOffline(FlowDocument document, string file)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        if (document is ReportFlowDocument report)
        {
            var refused = SqlServer.Query.ReportStatements.Problems(report.Flow);
            if (refused.Count > 0)
            {
                throw new SqlFlow.Core.FlowValidationException(
                    $"{file}: {refused.Count} quer{(refused.Count == 1 ? "y" : "ies")} of the report cannot run:{Environment.NewLine}  "
                    + string.Join(Environment.NewLine + "  ", refused.Select(r => $"query '{r.Query}': {r.Problem}")));
            }
        }

        if (document is not RegisteredFlowDocument registered)
        {
            return;
        }

        var problems = registered.CheckOffline(Path.GetFullPath(file));
        if (problems.Count > 0)
        {
            throw new SqlFlow.Core.FlowValidationException($"{file}: {string.Join(" ", problems)}");
        }
    }

    /// <summary>The source-control guard: a connection literal that embeds a credential gets a loud warning
    /// naming the canonical alternatives, routed to the supplied sink. The value itself is never echoed.</summary>
    private static void WarnOnEmbeddedSecrets(FlowDocument document, string file, Action<string> onWarning)
    {
        var connections = document switch
        {
            IngestionFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            ExportFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            StoredProcedureFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            HealthCheckFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            SourceControlFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            SchemaRegistrationFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            CalendarFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            TranslateFlowDocument doc => doc.Document.Connections.Select(c => (c.Alias, c.ConnectionRef)),
            FileFlowDocument doc => [("target", doc.Flow.Target.Connection)],
            RegisteredFlowDocument doc => doc.CredentialReferences.Select(c => (c.Key, c.Value)),
            _ => Enumerable.Empty<(string, string)>(),
        };

        foreach (var (alias, reference) in connections)
        {
            if (SecretHygiene.LooksLikeEmbeddedSecret(reference))
            {
                onWarning(SecretHygiene.Warning(alias, file));
            }
        }
    }

    /// <summary>Resolves each step's local locations against the flow file's own directory, as a file flow's location is,
    /// so a copy flow in a repository runs wherever its node materialized it. Absolute paths, storage URIs and references
    /// are left alone.</summary>
    private static CopyFlow ResolveRelativeCopyLocations(CopyFlow flow, string file)
    {
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? Directory.GetCurrentDirectory();
        CopyEndpoint Resolve(CopyEndpoint endpoint)
            => endpoint.Location.Contains("://", StringComparison.Ordinal)
               || Core.Engine.SourceLocations.NamesReference(endpoint.Location)
               || Path.IsPathRooted(endpoint.Location)
                ? endpoint
                : endpoint with { Location = Path.GetFullPath(Path.Combine(baseDir, endpoint.Location)) };

        return flow with { Steps = [.. flow.Steps.Select(s => s with { Source = Resolve(s.Source), Target = Resolve(s.Target) })] };
    }

    private static TranslateDocument ResolveRelativeTranslatePath(TranslateDocument document, string file)
    {
        var path = document.Flow.Output.Path;
        if (!path.Contains("://", StringComparison.Ordinal) && !Path.IsPathRooted(path))
        {
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? Directory.GetCurrentDirectory();
            var resolved = Path.GetFullPath(Path.Combine(baseDir, path));
            document = document with { Flow = document.Flow with { Output = document.Flow.Output with { Path = resolved } } };
        }

        return document;
    }

    private static ExportDocument ResolveRelativeExportPath(ExportDocument document, string file)
    {
        if (document.Flow.TrgPath is { } path
            && !path.Contains("://", StringComparison.Ordinal)
            && !Path.IsPathRooted(path))
        {
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? Directory.GetCurrentDirectory();
            var resolved = Path.GetFullPath(Path.Combine(baseDir, path));
            document = document with { Flow = document.Flow with { TrgPath = resolved } };
        }

        return document;
    }

    /// <summary>Resolves a relative source location against the flow file's own directory, so a sample's
    /// <c>./data/x.json</c> works no matter which directory the command runs from (paths in a config file are
    /// naturally relative to that file). Absolute locations, cloud URIs (any <c>scheme://</c> such as
    /// <c>abfss://</c>, <c>s3://</c>, <c>gs://</c>, <c>https://</c>), a location that names a reference
    /// (<c>${env:LANDING_URL}/orders</c>, resolved when the flow runs, <see cref="Core.Engine.SourceLocations"/>), and
    /// non-file sources are left untouched. Public because the CLI's flow-only verbs resolve the same way a document load
    /// does.</summary>
    public static FlowDefinition ResolveRelativeLocation(FlowDefinition flow, string file)
    {
        if (flow.Source.Location is { } location
            && !location.Contains("://", StringComparison.Ordinal)
            && !Core.Engine.SourceLocations.NamesReference(location)
            && !Path.IsPathRooted(location))
        {
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? Directory.GetCurrentDirectory();
            var resolved = Path.GetFullPath(Path.Combine(baseDir, location));
            flow = flow with { Source = flow.Source with { Location = resolved } };
        }

        return flow;
    }
}
