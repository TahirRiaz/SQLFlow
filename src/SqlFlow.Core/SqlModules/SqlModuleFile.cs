namespace SqlFlow.Core.SqlModules;

/// <summary>
/// One entry of a flow's <c>sqlModules:</c> list: a <c>.sql</c> file relative to the flow document's folder, and the
/// module read from it. The YAML loader records the path; the document load that executes or validates the flow
/// (<c>DocumentLoader.Load</c>) reads the file, checks it and attaches <see cref="Module"/>. A runner refuses an entry
/// whose module was never read rather than deploy nothing silently.
/// </summary>
public sealed record SqlModuleFile
{
    /// <summary>The path as the document names it, relative to the document's folder, with <c>/</c> separators.</summary>
    public required string Path { get; init; }

    /// <summary>The module the file defines; null until the document load reads the file.</summary>
    public SqlModule? Module { get; init; }

    /// <summary>The modules of <paramref name="files"/>, in the order the document lists them.</summary>
    /// <exception cref="InvalidOperationException">An entry was never read: the flow did not come through the document
    /// load that reads its module files.</exception>
    public static IReadOnlyList<SqlModule> Loaded(IReadOnlyList<SqlModuleFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var modules = new List<SqlModule>(files.Count);
        foreach (var file in files)
        {
            modules.Add(file.Module ?? throw new InvalidOperationException(
                $"The sqlModules file '{file.Path}' was never read. A flow that lists sqlModules runs from a document loaded " +
                "with DocumentLoader.Load, which reads and checks every file it names."));
        }

        return modules;
    }
}
