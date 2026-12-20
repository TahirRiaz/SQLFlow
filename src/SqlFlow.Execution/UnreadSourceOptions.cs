using System.Globalization;
using SqlFlow.Core;
using SqlFlow.Core.Model;
using SqlFlow.DuckDb;
using SqlFlow.Sources;
using SqlFlow.Yaml;

namespace SqlFlow.Execution;

/// <summary>
/// The options of a file flow's source that do not do what they say: one its reader does not read does nothing, as a key the
/// document's loader reads past does, and one whose value its reader cannot read leaves the default in place. Both are told the
/// same way (<see cref="FlowDocument.Notices"/>). A source read by a kind of reader that is not known here (one a host
/// registers, or Dataverse, which refuses an option it does not know) is left alone.
/// </summary>
internal static class UnreadSourceOptions
{
    /// <summary>One sentence per such option, in the order they are written.</summary>
    /// <param name="source">The flow's source.</param>
    /// <param name="yaml">The document's text, asked for only when there is something to say, for its place.</param>
    public static IReadOnlyList<string> Describe(SourceSpec source, Func<string> yaml)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(yaml);

        // The loader adds the flow's id to what the author wrote.
        var written = source.Options.Keys.Where(k => !string.Equals(k, "flowId", StringComparison.OrdinalIgnoreCase)).ToList();
        if (written.Count == 0 || Read(source, out var unreadValues) is not { } read
            || written.TrueForAll(k => read.Contains(k) && !unreadValues.ContainsKey(k)))
        {
            return [];
        }

        return UnreadKeys.KeysAt(yaml(), "source", "options")
            .Select(k => (Key: k, Said: Said(k.Name)))
            .Where(k => k.Said is not null)
            .Select(k => string.Create(CultureInfo.InvariantCulture, $"line {k.Key.Line}, column {k.Key.Column}: 'source.options.{k.Key.Name}' {k.Said}"))
            .ToList();

        string? Said(string name)
        {
            if (!read.Contains(name))
            {
                var meant = EditDistance.Nearest(name, read) is { } near ? $"Did you mean '{near}'?" : "Remove it, or correct its name.";
                return $"is not an option the {source.Type} reader reads here, so it does nothing. {meant}";
            }

            return unreadValues.TryGetValue(name, out var expected)
                ? $"is '{source.Options[name]}', which is not {expected}, so the {source.Type} reader goes by its default."
                : null;
        }
    }

    private static IReadOnlySet<string>? Read(SourceSpec source, out IReadOnlyDictionary<string, string> unreadValues)
        => SourceOptionNames.Of(source, out unreadValues)
           ?? (DuckDbSourceReader.Handles(source.Type) ? DuckDbOptionNames.Read(source, out unreadValues) : null);
}
