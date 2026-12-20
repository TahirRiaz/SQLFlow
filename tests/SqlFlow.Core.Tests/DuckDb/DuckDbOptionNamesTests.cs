using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using SqlFlow.Core.Model;
using SqlFlow.DuckDb;
using Xunit;

namespace SqlFlow.Tests.DuckDb;

/// <summary>Holds the list of the DuckDB reader's options to its source: an option the reader starts to read, or stops
/// reading, changes the list with it, so a flow is never told that an option it uses does nothing.</summary>
public sealed partial class DuckDbOptionNamesTests
{
    /// <summary>Options read for this reader outside its project: the file date by <see cref="FileDateSpec"/>, and the default
    /// column type by the flow loader.</summary>
    private static readonly string[] ReadElsewhere = ["defaultColDataType", "fileDate.from", "fileDate.hive", "fileDate.pattern"];

    private static readonly Dictionary<string, string> Constants = new(StringComparer.Ordinal)
    {
        [nameof(WatermarkPredicate.ColumnOption)] = WatermarkPredicate.ColumnOption,
        [nameof(WatermarkPredicate.KindOption)] = WatermarkPredicate.KindOption,
        [nameof(WatermarkPredicate.ValueOption)] = WatermarkPredicate.ValueOption,
    };

    [Fact]
    public void The_list_is_what_the_reader_asks_for()
    {
        var asked = Directory.EnumerateFiles(ReaderSource(), "*.cs")
            .SelectMany(file => Ask().Matches(File.ReadAllText(file)))
            .Select(m => m.Groups["name"].Success ? m.Groups["name"].Value : Constants[m.Groups["constant"].Value])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.NotEmpty(asked);
        Assert.Equal(
            asked.Concat(ReadElsewhere).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase),
            DuckDbOptionNames.All.Order(StringComparer.OrdinalIgnoreCase));
    }

    private static string ReaderSource([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "src", "SqlFlow.DuckDb"));

    [GeneratedRegex("""\bOption\(source, (?:"(?<name>[^"]+)"|WatermarkPredicate\.(?<constant>\w+))""")]
    private static partial Regex Ask();
}
