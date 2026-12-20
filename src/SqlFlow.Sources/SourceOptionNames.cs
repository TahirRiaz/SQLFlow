using System.Collections;
using System.Diagnostics.CodeAnalysis;
using SqlFlow.Core;
using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Model;

namespace SqlFlow.Sources;

/// <summary>
/// The options each file reader reads under a flow's <c>source.options</c>. They bind as free text, so a misspelled one was
/// dropped without a word. The names are not written down a second time: the reader's own binding is run over a set of options
/// that remembers what it was asked for, so an option a reader starts to read is known here with no change. The same run tells
/// the values a reader could not read (<c>maxRows: ten</c>), for which it goes by its default.
/// </summary>
public static class SourceOptionNames
{
    private static readonly FileSourceReaderBase[] Readers =
    [
        new CsvSourceReader(new LocalFileLifecycle(), []),
        new XlsSourceReader(new LocalFileLifecycle(), []),
        new JsonSourceReader(new LocalFileLifecycle(), []),
        new XmlSourceReader(new LocalFileLifecycle(), []),
        new ParquetSourceReader(new LocalFileLifecycle(), []),
    ];

    /// <summary>
    /// The option names the reader of <paramref name="source"/> reads, given the options it has (some are read only beside
    /// another) and given none. Null for a source no file reader here reads, and for options the reader refuses: the run fails
    /// on those, saying why.
    /// </summary>
    public static IReadOnlySet<string>? Of(SourceSpec source) => Of(source, out _);

    /// <inheritdoc cref="Of(SourceSpec)"/>
    /// <param name="source">The flow's source.</param>
    /// <param name="unreadValues">The options whose value the reader could not read, and what it wanted instead.</param>
    public static IReadOnlySet<string>? Of(SourceSpec source, out IReadOnlyDictionary<string, string> unreadValues)
    {
        var unread = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        unreadValues = unread;
        ArgumentNullException.ThrowIfNull(source);
        if (Array.Find(Readers, r => r.CanHandle(source.Type)) is not { } reader)
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var options in new[] { source.Options, new Dictionary<string, string?>() })
        {
            try
            {
                reader.BindOptions(source with { Options = new RecordingOptions(options, names, unread) });
            }
            catch (SqlFlowException)
            {
                return null;
            }
        }

        return names;
    }

    /// <summary>Options that note every name they are asked for, present or not, and every value that did not read.</summary>
    private sealed class RecordingOptions(IReadOnlyDictionary<string, string?> options, HashSet<string> asked, Dictionary<string, string> unread)
        : IReadOnlyDictionary<string, string?>, IUnreadOptionValues
    {
        void IUnreadOptionValues.Add(string key, string value, string expected) => unread[key] = expected;

        private readonly Dictionary<string, string?> _options = new(options, StringComparer.OrdinalIgnoreCase);

        public string? this[string key]
        {
            get
            {
                asked.Add(key);
                return _options[key];
            }
        }

        public IEnumerable<string> Keys => _options.Keys;

        public IEnumerable<string?> Values => _options.Values;

        public int Count => _options.Count;

        public bool ContainsKey(string key)
        {
            asked.Add(key);
            return _options.ContainsKey(key);
        }

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string? value)
        {
            asked.Add(key);
            return _options.TryGetValue(key, out value);
        }

        public IEnumerator<KeyValuePair<string, string?>> GetEnumerator() => _options.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
