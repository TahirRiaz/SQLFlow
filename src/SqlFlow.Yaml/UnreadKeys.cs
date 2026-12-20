using System.Globalization;
using System.Reflection;
using SqlFlow.Core;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace SqlFlow.Yaml;

/// <summary>A key of a document, and where it is written (from 1).</summary>
public sealed record DocumentKey(string Name, long Line, long Column);

/// <summary>
/// The keys of a flow document its loader reads past. The loaders bind a document to a model and leave alone what the model
/// has no property for, so that a flow written for a newer engine still runs on an older one; the price was that a misspelled
/// key, or one under the wrong section, did nothing and said nothing. This names each of them, with its line and what was
/// probably meant, for <c>validate</c> and for every run to show as a warning.
/// </summary>
public static class UnreadKeys
{
    /// <summary>The envelope keys the document loader reads for every kind, before the kind's own model does.</summary>
    private static readonly string[] Envelope = ["flowType", "documentType", "schedule", "mode", "lifecycle"];

    /// <summary>Keys a model has because it serves two places, which the loader reads in one of them only, by kind.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> BoundButNotRead = new Dictionary<string, string[]>(StringComparer.Ordinal)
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

    // A key of another section is worth naming while its homes are few; a name every section has says nothing.
    private const int MostHomes = 3;

    /// <summary>One sentence per key of <paramref name="yaml"/> that <paramref name="model"/>, the model of a
    /// <paramref name="kind"/> flow, does not read, in document order.</summary>
    /// <param name="yaml">The document, which its loader has already read.</param>
    /// <param name="kind">The flow kind (<c>file</c> for a document without a <c>flowType</c>).</param>
    /// <param name="model">The model the kind's loader deserializes into.</param>
    /// <param name="schedule">The model of an inline <c>schedule:</c> block.</param>
    internal static IReadOnlyList<string> Describe(string yaml, string kind, Type model, Type schedule)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(schedule);

        if (Root(yaml) is not { } root)
        {
            return [];
        }

        var walk = new Walk(kind, model);
        foreach (var (key, value) in Entries(root))
        {
            if (!Envelope.Contains(key.Value, StringComparer.Ordinal))
            {
                continue;
            }

            if (key.Value == "schedule")
            {
                walk.Visit(value, schedule, "schedule");
            }
        }

        walk.Visit(root, model, string.Empty);
        return walk.Found;
    }

    /// <summary>The keys of the mapping at <paramref name="path"/> of a document, as written, with the place of each; none when
    /// the document has no mapping there.</summary>
    public static IReadOnlyList<DocumentKey> KeysAt(string yaml, params string[] path)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(path);
        var at = Root(yaml);
        foreach (var name in path)
        {
            at = at is null ? null : Entries(at).FirstOrDefault(e => e.Key.Value == name).Value as YamlMappingNode;
        }

        return at is null ? [] : Entries(at).Select(e => new DocumentKey(e.Key.Value!, e.Key.Start.Line, e.Key.Start.Column)).ToList();
    }

    private static YamlMappingNode? Root(string yaml)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException)
        {
            // The loader read the first document of the file; what follows it and does not parse is read by nobody.
            return null;
        }

        return stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
    }

    private static IEnumerable<(YamlScalarNode Key, YamlNode Value)> Entries(YamlMappingNode mapping)
        => mapping.Children.Where(c => c.Key is YamlScalarNode { Value: not null }).Select(c => ((YamlScalarNode)c.Key, c.Value));

    private sealed class Walk(string kind, Type model)
    {
        private readonly string[] _elsewhere = BoundButNotRead.GetValueOrDefault(kind, []);
        private ILookup<string, string>? _homes;

        public List<string> Found { get; } = [];

        public void Visit(YamlNode node, Type type, string path)
        {
            var shape = Nullable.GetUnderlyingType(type) ?? type;
            if (ElementOf(shape, typeof(IDictionary<,>)) is { } value)
            {
                // The author names the entries; only what is under each of them has a model.
                foreach (var (key, child) in node is YamlMappingNode map ? Entries(map) : [])
                {
                    Visit(child, value, Join(path, key.Value!));
                }

                return;
            }

            if (ElementOf(shape, typeof(IList<>)) is { } item)
            {
                foreach (var child in node is YamlSequenceNode list ? list.Children : [])
                {
                    Visit(child, item, path + "[]");
                }

                return;
            }

            if (node is not YamlMappingNode mapping || !IsModel(shape))
            {
                return;
            }

            var keys = KeysOf(shape);
            foreach (var (key, child) in Entries(mapping))
            {
                var name = key.Value!;
                var at = Join(path, name);
                if (keys.TryGetValue(name, out var property) && !_elsewhere.Contains(at, StringComparer.Ordinal))
                {
                    Visit(child, property, at);
                }
                else if (path.Length > 0 || !Envelope.Contains(name, StringComparer.Ordinal))
                {
                    Found.Add(string.Create(CultureInfo.InvariantCulture,
                        $"line {key.Start.Line}, column {key.Start.Column}: '{at}' is not a key this flow reads, so it does nothing. {Meant(name, path, keys.Keys)}"));
                }
            }
        }

        /// <summary>What to do about a key nothing reads: the sibling it is a slip of, or where a key of that name is read.</summary>
        private string Meant(string name, string path, IEnumerable<string> siblings)
        {
            if (EditDistance.Nearest(name, siblings.Where(s => !_elsewhere.Contains(Join(path, s), StringComparer.Ordinal))) is { } near)
            {
                return $"Did you mean '{Join(path, near)}'?";
            }

            // A key of the flow's other endpoint, which the two share a model for.
            var at = Join(path, name);
            if (_elsewhere.Contains(at, StringComparer.Ordinal))
            {
                var other = path.EndsWith("target", StringComparison.Ordinal) ? path[..^"target".Length] + "source" : path[..^"source".Length] + "target";
                return $"'{Join(other, name)}' is: move it there if that is what was meant.";
            }

            _homes ??= Paths(model, string.Empty).Where(p => !_elsewhere.Contains(p, StringComparer.Ordinal))
                .ToLookup(p => p[(p.LastIndexOf('.') + 1)..], StringComparer.Ordinal);
            var homes = _homes[name].ToList();
            return homes.Count is > 0 and <= MostHomes
                ? $"'{string.Join("' or '", homes)}' is: move it there if that is what was meant."
                : "Remove it, or correct its name.";
        }
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : path + "." + name;

    /// <summary>Every key path a model reads.</summary>
    private static IEnumerable<string> Paths(Type type, string path)
    {
        var shape = Nullable.GetUnderlyingType(type) ?? type;
        if (ElementOf(shape, typeof(IDictionary<,>)) is { } value)
        {
            return Paths(value, path + ".<name>");
        }

        if (ElementOf(shape, typeof(IList<>)) is { } item)
        {
            return Paths(item, path + "[]");
        }

        return IsModel(shape)
            ? KeysOf(shape).SelectMany(k => Paths(k.Value, Join(path, k.Key)).Prepend(Join(path, k.Key)))
            : [];
    }

    /// <summary>The keys a model reads, as its loader's naming convention spells them, with the type each binds to.</summary>
    private static Dictionary<string, Type> KeysOf(Type type)
        => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is { IsPublic: true } && p.GetCustomAttribute<YamlIgnoreAttribute>() is null)
            .ToDictionary(
                p => p.GetCustomAttribute<YamlMemberAttribute>()?.Alias ?? char.ToLowerInvariant(p.Name[0]) + p.Name[1..],
                p => p.PropertyType,
                StringComparer.Ordinal);

    /// <summary>One of the loaders' own models: anything else a property binds to is a value, or a shape the author gives.</summary>
    private static bool IsModel(Type type) => type.IsClass && type.Assembly == typeof(UnreadKeys).Assembly;

    /// <summary>The value type of a dictionary, or the element type of a list; null when <paramref name="type"/> is neither.</summary>
    private static Type? ElementOf(Type type, Type container)
        => type.GetInterfaces().Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == container)
            ?.GetGenericArguments()[^1];
}
