using System.Globalization;
using SqlFlow.Core;
using SqlFlow.Core.Model;
using SqlFlow.DuckDb;
using SqlFlow.Sources;
using SqlFlow.Yaml;

namespace SqlFlow.Execution;

/// <summary>
/// The options of a file flow's source its reader does not read: each does nothing, as a key the document's loader reads past
/// does, and is told the same way (<see cref="FlowDocument.Notices"/>). A source read by a kind of reader that is not known here
/// (one a host registers, or Dataverse, which refuses an option it does not know) is left alone.
/// </summary>
internal static class UnreadSourceOptions
{
    /// <summary>One sentence per unread option, in the order they are written.</summary>
    /// <param name="source">The flow's source.</param>
    /// <param name="yaml">The document's text, asked for only when an option is unread, for its place.</param>
    public static IReadOnlyList<string> Describe(SourceSpec source, Func<string> yaml)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(yaml);

        // The loader adds the flow's id to what the author wrote.
        var written = source.Options.Keys.Where(k => !string.Equals(k, "flowId", StringComparison.OrdinalIgnoreCase)).ToList();
        if (written.Count == 0 || Read(source) is not { } read || written.TrueForAll(read.Contains))
        {
            return [];
        }

        return UnreadKeys.KeysAt(yaml(), "source", "options")
            .Where(k => !read.Contains(k.Name))
            .Select(k =>
            {
                var meant = EditDistance.Nearest(k.Name, read) is { } near
                    ? $"Did you mean '{near}'?"
                    : "Remove it, or correct its name.";
                return string.Create(CultureInfo.InvariantCulture,
                    $"line {k.Line}, column {k.Column}: 'source.options.{k.Name}' is not an option the {source.Type} reader reads here, so it does nothing. {meant}");
            })
            .ToList();
    }

    private static IReadOnlySet<string>? Read(SourceSpec source)
        => SourceOptionNames.Of(source) ?? (DuckDbSourceReader.Handles(source.Type) ? DuckDbOptionNames.All : null);
}
