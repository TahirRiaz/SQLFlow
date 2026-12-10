using System.Security.Cryptography;
using System.Text;
using SqlFlow.Core;
using SqlFlow.Core.SqlModules;

namespace SqlFlow.SqlServer.SqlModules;

/// <summary>
/// Finds and reads the <c>.sql</c> files a flow's <c>sqlModules:</c> list names, relative to the flow document's folder.
/// One place for the resolution, so the document load that runs or validates a flow, lineage and the catalog's change
/// detection all read the same file for the same entry.
/// </summary>
public static class SqlModuleFiles
{
    /// <summary>The largest module file read, far above any real module, so a misnamed file never fills memory.</summary>
    public const int MaxBytes = 4 * 1024 * 1024;

    /// <summary>The full path of <paramref name="path"/> (as a <c>sqlModules:</c> entry names it) for the document at
    /// <paramref name="documentFile"/>.</summary>
    public static string Resolve(string documentFile, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var folder = Path.GetDirectoryName(Path.GetFullPath(documentFile)) ?? Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(folder, path));
    }

    /// <summary>
    /// Reads and parses every file of <paramref name="files"/> for the document at <paramref name="documentFile"/>, in
    /// order, and returns the entries with their modules attached. Two files that define the same object are refused.
    /// </summary>
    /// <exception cref="FlowValidationException">A file is missing, too large, not UTF-8, not one module, or defines
    /// an object another file of the list defines.</exception>
    public static IReadOnlyList<SqlModuleFile> Load(IReadOnlyList<SqlModuleFile> files, string documentFile)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentFile);
        if (files.Count == 0)
        {
            return files;
        }

        var loaded = new List<SqlModuleFile>(files.Count);
        var definedBy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var fullPath = Resolve(documentFile, file.Path);
            var module = SqlModuleScript.Parse(ReadText(documentFile, file.Path, fullPath), file.Path, fullPath);
            if (definedBy.TryGetValue(module.QualifiedName, out var other))
            {
                throw new FlowValidationException(
                    $"{documentFile}: sqlModules '{other}' and '{file.Path}' both define {module.QualifiedName}; one object has one file.");
            }

            definedBy[module.QualifiedName] = file.Path;
            loaded.Add(file with { Module = module });
        }

        return loaded;
    }

    /// <summary>The SHA-256 (hex) of the file's bytes, or <c>missing</c> when there is no such file, for change
    /// detection: a flow changes when a module file it names changes, not only when its YAML does.</summary>
    public static string Digest(string documentFile, string path)
    {
        var fullPath = Resolve(documentFile, path);
        if (!File.Exists(fullPath))
        {
            return "missing";
        }

        using var stream = File.OpenRead(fullPath);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>The file's text: UTF-8 (with or without a byte order mark) or UTF-16/32 with one. Any other encoding is
    /// refused rather than read with its accented letters replaced, which would deploy a different module.</summary>
    private static string ReadText(string documentFile, string path, string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            throw new FlowValidationException($"{documentFile}: sqlModules names '{path}', which is not there ({fullPath}).");
        }

        try
        {
            var length = new FileInfo(fullPath).Length;
            if (length > MaxBytes)
            {
                throw new FlowValidationException($"{fullPath}: the file is {length} bytes, over the {MaxBytes}-byte limit of a sqlModules file.");
            }

            using var reader = new StreamReader(
                fullPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            throw new FlowValidationException($"{fullPath}: the file is not UTF-8 text; save it as UTF-8.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FlowValidationException($"{fullPath}: the file could not be read ({ex.Message}).", ex);
        }
    }
}
