using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using SqlFlow.Yaml;
using Xunit;
using YamlDotNet.Serialization;

namespace SqlFlow.Tests;

/// <summary>
/// The key census (<c>docs/reference/flow/keys*.json</c>) is what the editor, the language server and the MCP server
/// check a flow document against, so it says exactly what the loaders read. Each built-in kind's census, as the language
/// engine assembles it (its own file with every <c>sameAs</c> expanded, and the shared blocks its <c>sharedBlocks</c>
/// names), is compared with the YAML model its loader deserializes into: every key the model binds is documented, every
/// key the file documents is bound, the shared blocks are the ones the model binds, and a key the model reads as a
/// number or a boolean is typed so, which is what lets the editor refuse a value the loader would refuse.
/// </summary>
public sealed class KeyCensusModelTests
{
    /// <summary>Each kind's census file and the model its loader deserializes into (by type name, the models being the
    /// loaders' own), with the type that declares the model when the name alone is ambiguous.</summary>
    private static readonly Dictionary<string, (string File, string Model, string? DeclaredIn)> Kinds = new(StringComparer.Ordinal)
    {
        ["file"] = ("keys.json", "FlowYaml", null),
        ["ing"] = ("keys.ing.json", "IngestionYaml", null),
        ["exp"] = ("keys.exp.json", "ExportYaml", null),
        ["sp"] = ("keys.sp.json", "StoredProcedureYaml", null),
        ["inv"] = ("keys.inv.json", "InvokeDocumentYaml", null),
        ["hc"] = ("keys.hc.json", "HealthCheckYaml", null),
        ["scm"] = ("keys.scm.json", "SourceControlYaml", null),
        ["sch"] = ("keys.sch.json", "SchemaRegistrationYaml", null),
        ["batch"] = ("keys.batch.json", "BatchYaml", null),
        ["api"] = ("keys.api.json", "AcquireDocumentYaml", null),
        ["cpy"] = ("keys.cpy.json", "CopyDocumentYaml", null),
        ["sftp"] = ("keys.sftp.json", "SftpDocumentYaml", null),
        ["cal"] = ("keys.cal.json", "CalendarYaml", null),
        ["trl"] = ("keys.trl.json", "TranslateYaml", null),
        ["schedules"] = ("keys.schedules.json", "LibraryYaml", "YamlScheduleLibraryLoader"),
        ["subscribers"] = ("keys.subscribers.json", "LibraryYaml", "YamlSubscriberLibraryLoader"),
    };

    /// <summary>The envelope the document loader reads for every kind before the kind's own loader runs (its probe), so
    /// no kind's model needs to bind it. The engine merges it from keys.json into every kind that runs.</summary>
    private static readonly string[] Envelope = ["flowType", "documentType", "schedule", "mode"];

    /// <summary>Keys a model binds because it serves two places, which the loader reads in one of them only.</summary>
    private static readonly Dictionary<string, string[]> BoundButNotRead = new(StringComparer.Ordinal)
    {
        // An ingestion flow's source and target share IngestionEndpointYaml; the loader reads the source-only keys on
        // the source and the target-only keys on the target (YamlIngestionFlowLoader.Map).
        ["ing"] =
        [
            "source.truncateBeforeLoad", "source.allowEmptySource", "source.columnStoreIndex", "source.identityColumn", "source.desiredIndexes",
            "target.filter", "target.filterIsAppend", "target.incrementalClause", "target.ignoreColumns", "target.dataSetColumn",
        ],
        // A copy's source and target share CopyEndpointYaml; a target is written, never listed, so its selection keys
        // are not read (AzureBlobCopyEndpoint.TargetHashIndexAsync lists the whole target).
        ["cpy"] =
        [
            "target.pattern", "target.recursive", "target.modifiedWithinDays",
            "items[].target.pattern", "items[].target.recursive", "items[].target.modifiedWithinDays",
        ],
    };

    private static readonly string[] SharedBlocks = ["connections", "invokes", "servicePrincipals", "preProcess", "postProcess", "preInvoke", "postInvoke", "sqlModules"];

    public static TheoryData<string> KindNames => new(Kinds.Keys);

    [Theory]
    [MemberData(nameof(KindNames))]
    public void Every_key_the_loader_binds_is_documented(string kind)
    {
        var census = Census(kind);
        var model = ModelPaths.Of(Model(kind));
        var exempt = BoundButNotRead.GetValueOrDefault(kind, []);
        var missing = model.Paths.Keys
            .Where(p => !p.EndsWith("[]", StringComparison.Ordinal) && !IsEnvelope(p) && !exempt.Contains(p))
            .Where(p => !Resolves(census, Segments(p)))
            .ToList();
        Assert.True(missing.Count == 0, $"{Kinds[kind].File} does not document what the {kind} loader binds: {string.Join(", ", missing)}");
    }

    [Theory]
    [MemberData(nameof(KindNames))]
    public void Every_key_the_census_documents_is_bound(string kind)
    {
        var model = ModelPaths.Of(Model(kind));
        var bound = model.Paths.Keys.Select(Segments).ToList();
        var freeForm = model.FreeForm.Select(Segments).ToList();
        var unbound = Own(kind)
            .Where(e => !IsEnvelope(e.Path))
            .Where(e => !bound.Any(b => Matches(b, e.Segments))
                && !freeForm.Any(f => e.Segments.Length > f.Length && Matches(f, e.Segments[..f.Length])))
            .Select(e => e.Path)
            .ToList();
        Assert.True(unbound.Count == 0, $"{Kinds[kind].File} documents keys the {kind} loader does not bind, so the editor accepts what is ignored: {string.Join(", ", unbound)}");
    }

    [Theory]
    [MemberData(nameof(KindNames))]
    public void The_shared_blocks_merged_in_are_the_ones_the_loader_reads(string kind)
    {
        if (kind == "schedules")
        {
            return;
        }

        var file = Read(Kinds[kind].File);
        var named = file["sharedBlocks"]?.AsArray().Select(b => b!.GetValue<string>()).ToHashSet(StringComparer.Ordinal)
            ?? throw new Xunit.Sdk.XunitException($"{Kinds[kind].File} does not name the shared blocks its loader reads (sharedBlocks).");
        var model = ModelPaths.Of(Model(kind));
        var read = SharedBlocks.Where(model.Paths.ContainsKey).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(read.Order(StringComparer.Ordinal), named.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(KindNames))]
    public void A_number_or_a_boolean_the_loader_reads_is_typed_so(string kind)
    {
        var census = Census(kind);
        var wrong = new List<string>();
        foreach (var (path, type) in ModelPaths.Of(Model(kind)).Paths)
        {
            var expected = type switch
            {
                "integer" => new[] { "int", "integer", "long" },
                "number" => ["number", "double", "decimal", "float"],
                "bool" => ["bool", "boolean"],
                _ => null,
            };
            var entry = census.FirstOrDefault(e => Matches(e.Segments, Segments(path)));
            if (expected is not null && entry is not null && !expected.Contains(entry.Type.Trim(), StringComparer.Ordinal))
            {
                wrong.Add($"{path} is read as {type} but typed '{entry.Type}'");
            }
        }

        Assert.True(wrong.Count == 0, $"{Kinds[kind].File}: {string.Join("; ", wrong)}");
    }

    private sealed record Entry(string Path, string[] Segments, string Type, bool FreeForm, string? SameAs);

    private static bool IsEnvelope(string path)
        => Envelope.Any(e => path == e || path.StartsWith(e + ".", StringComparison.Ordinal) || path.StartsWith(e + "[", StringComparison.Ordinal));

    private static Type Model(string kind)
    {
        var (_, name, declaredIn) = Kinds[kind];
        return typeof(YamlFlowLoader).Assembly.GetTypes()
            .Single(t => t.Name == name && (declaredIn is null || t.DeclaringType?.Name == declaredIn));
    }

    private static string FlowDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SqlFlow.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "docs", "reference", "flow");
    }

    private static JsonObject Read(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(FlowDirectory(), file)))!.AsObject();

    private static List<Entry> Entries(string file)
        => Read(file)["keys"]!.AsArray().Select(k => k!.AsObject()).Select(k => new Entry(
            k["path"]!.GetValue<string>(),
            Segments(k["path"]!.GetValue<string>()),
            k["type"]?.ToString() ?? string.Empty,
            k["freeForm"]?.GetValue<bool>() ?? false,
            k["sameAs"]?.GetValue<string>())).ToList();

    /// <summary>A kind's own file with every sameAs expanded, as the language engine expands it (census.rs).</summary>
    private static List<Entry> Own(string kind)
    {
        var entries = Entries(Kinds[kind].File);
        for (var pass = 0; pass < 8; pass++)
        {
            var have = entries.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
            var added = new List<Entry>();
            foreach (var entry in entries.Where(e => e.SameAs is not null))
            {
                var split = entry.SameAs!.Split(':', 2);
                var (file, root) = split.Length == 2 ? (split[0], split[1]) : ((string?)null, split[0]);
                var referenced = file is null ? entries : Entries(file);
                foreach (var source in referenced)
                {
                    if (!source.Path.StartsWith(root, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var rest = source.Path[root.Length..];
                    if (!(rest.StartsWith('.') || rest.StartsWith('[')) || !have.Add(entry.Path + rest))
                    {
                        continue;
                    }

                    var onward = file is not null && source.SameAs is { } s && !s.Contains(':', StringComparison.Ordinal) ? file + ":" + s : source.SameAs;
                    added.Add(source with { Path = entry.Path + rest, Segments = Segments(entry.Path + rest), SameAs = onward });
                }
            }

            if (added.Count == 0)
            {
                break;
            }

            entries.AddRange(added);
        }

        return entries;
    }

    /// <summary>The census the engine checks a kind's documents against: its own keys, the shared blocks it names, and
    /// the envelope.</summary>
    private static List<Entry> Census(string kind)
    {
        var entries = Own(kind);
        var named = Read(Kinds[kind].File)["sharedBlocks"]?.AsArray().Select(b => b!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        var have = entries.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        entries.AddRange(Entries("keys.shared.json").Where(e => named.Contains(e.Segments[0]) && !have.Contains(e.Path)));
        return entries;
    }

    /// <summary>A path's segments: a key, <c>[]</c> for a list element, <c>&lt;*&gt;</c> for an author-named key, and a
    /// quoted literal (<c>["fileDate.from"]</c>) as the key it names.</summary>
    private static string[] Segments(string path)
    {
        var segments = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c == '.')
            {
                Flush();
            }
            else if (c == '[')
            {
                Flush();
                if (path[i + 1] == ']')
                {
                    segments.Add("[]");
                    i++;
                }
                else
                {
                    var quote = path[i + 1];
                    var end = path.IndexOf(quote, i + 2);
                    segments.Add(path[(i + 2)..end]);
                    i = path.IndexOf(']', end);
                }
            }
            else
            {
                current.Append(c);
            }
        }

        Flush();
        return segments.Select(s => s.StartsWith('<') && s.EndsWith('>') ? "<*>" : s).ToArray();

        void Flush()
        {
            if (current.Length > 0)
            {
                segments.Add(current.ToString());
                current.Clear();
            }
        }
    }

    /// <summary>Whether a census path documents an authored one: the same keys, an author-named key matching any.</summary>
    private static bool Matches(string[] census, string[] authored)
        => census.Length == authored.Length && census.Zip(authored).All(p => p.First == p.Second || p.First == "<*>" || p.Second == "<*>");

    /// <summary>census.rs Census::resolve: the path is documented, a container of documented paths, below a free-form
    /// attribute, or a member of an author-named dictionary.</summary>
    private static bool Resolves(List<Entry> census, string[] path)
    {
        if (census.Any(e => Matches(e.Segments, path)))
        {
            return true;
        }

        if (census.Any(e => e.Segments.Length > path.Length && Matches(e.Segments[..path.Length], path)))
        {
            return true;
        }

        for (var depth = 1; depth < path.Length; depth++)
        {
            if (census.Any(e => e.FreeForm && Matches(e.Segments, path[..depth])))
            {
                return true;
            }
        }

        var parent = path[..^1];
        return census.Any(e => e.Segments.Length == path.Length && Matches(e.Segments[..parent.Length], parent) && e.Segments[^1] == "<*>");
    }

    /// <summary>Every key path a YAML model binds, in the census's path form, with the kind of value it reads. A property
    /// of type <see cref="object"/> is the author's own shape, so nothing below it is listed; its path is in FreeForm.</summary>
    private sealed class ModelPaths
    {
        public SortedDictionary<string, string> Paths { get; } = new(StringComparer.Ordinal);

        public SortedSet<string> FreeForm { get; } = new(StringComparer.Ordinal);

        public static ModelPaths Of(Type model)
        {
            var result = new ModelPaths();
            result.Walk(model, string.Empty, []);
            return result;
        }

        private void Walk(Type type, string prefix, HashSet<Type> visiting)
        {
            Assert.True(visiting.Add(type), $"{type.Name} contains itself at '{prefix}', which a YAML model never does.");
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetCustomAttribute<YamlIgnoreAttribute>() is not null || property.SetMethod is not { IsPublic: true })
                {
                    continue;
                }

                var name = property.GetCustomAttribute<YamlMemberAttribute>()?.Alias ?? char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
                Value(property.PropertyType, prefix.Length == 0 ? name : prefix + "." + name, visiting);
            }

            visiting.Remove(type);
        }

        private void Value(Type type, string path, HashSet<Type> visiting)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            if (underlying == typeof(object))
            {
                Paths[path] = "object";
                FreeForm.Add(path);
                return;
            }

            if (underlying == typeof(bool))
            {
                Paths[path] = "bool";
                return;
            }

            if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short))
            {
                Paths[path] = "integer";
                return;
            }

            if (underlying == typeof(double) || underlying == typeof(decimal) || underlying == typeof(float))
            {
                Paths[path] = "number";
                return;
            }

            if (underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string) || underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset) || underlying == typeof(TimeSpan))
            {
                Paths[path] = "text";
                return;
            }

            var map = underlying.GetInterfaces().Append(underlying)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>) && i.GetGenericArguments()[0] == typeof(string));
            if (map is not null)
            {
                Paths[path] = "map";
                Value(map.GetGenericArguments()[1], path + ".<name>", visiting);
                return;
            }

            var list = typeof(IEnumerable).IsAssignableFrom(underlying)
                ? underlying.GetInterfaces().Append(underlying).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IList<>))
                : null;
            if (list is not null)
            {
                Paths[path] = "list";
                Value(list.GetGenericArguments()[0], path + "[]", visiting);
                return;
            }

            Paths[path] = "object";
            Walk(underlying, path, visiting);
        }
    }
}
