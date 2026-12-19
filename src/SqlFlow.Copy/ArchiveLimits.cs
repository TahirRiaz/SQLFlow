using System.Globalization;
using System.IO.Compression;
using SqlFlow.Core;

namespace SqlFlow.Copy;

/// <summary>
/// The limits an archive is held to while a copy flow extracts it, so a hostile or corrupt archive (a zip bomb: a small
/// file that expands to gigabytes) fails its run with a message naming the archive, the entry and the limit, instead of
/// exhausting the node's memory or filling the target. They are judged on the bytes actually decompressed, never on the
/// sizes an archive declares for itself, which a hostile archive can forge.
/// </summary>
/// <remarks>
/// The limits sit far above what a real archive of data files reaches: text and tabular files compress roughly 5 to 20
/// times, highly repetitive ones up to about 100, while a single deflate stream can reach about 1000 and a zip bomb
/// relies on that. An entry is judged on its ratio only once it has expanded past <see cref="RatioFloorBytes"/>, so a
/// small, very compressible file (padding, an empty table) never trips it.
/// </remarks>
internal static class ArchiveLimits
{
    /// <summary>The most entries one archive may hold.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>The most bytes the entries of one archive may expand to in total: 16 GiB.</summary>
    public const long MaxExtractedBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>The highest ratio of an entry's decompressed bytes to its compressed bytes.</summary>
    public const long MaxCompressionRatio = 250;

    /// <summary>The size an entry must expand past before its compression ratio is judged: 64 MiB.</summary>
    public const long RatioFloorBytes = 64L * 1024 * 1024;

    /// <summary>The most bytes one entry may expand to: what one in-memory buffer can hold.</summary>
    public static long MaxEntryBytes => Array.MaxLength;

    private const int ChunkBytes = 81_920;

    /// <summary>Refuses an archive that holds more than <see cref="MaxEntries"/> entries.</summary>
    /// <exception cref="SqlFlowException">The archive holds too many entries.</exception>
    public static void CheckEntryCount(ZipArchive archive, string archiveName)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (archive.Entries.Count > MaxEntries)
        {
            throw new SqlFlowException(
                $"Archive '{archiveName}' holds {archive.Entries.Count} entries, more than the {MaxEntries} one archive may hold; " +
                "nothing was extracted from it. Split the archive, or extract it where it was made.");
        }
    }

    /// <summary>
    /// Decompresses one entry into memory, counting the bytes as they come and stopping as soon as a limit is passed.
    /// </summary>
    /// <param name="entry">The entry to read.</param>
    /// <param name="archiveName">The archive's name, for the message.</param>
    /// <param name="extractedBefore">The bytes the archive's earlier entries expanded to.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The entry's decompressed bytes.</returns>
    /// <exception cref="SqlFlowException">The entry passed one of the limits.</exception>
    public static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, string archiveName, long extractedBefore, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var compressed = Math.Max(1, entry.CompressedLength);
        var buffer = new byte[ChunkBytes];
        using var output = new MemoryStream();
        await using var input = entry.Open();
        long read = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            read += count;
            if (read > MaxEntryBytes)
            {
                throw Refused(archiveName, entry, $"expands past {Size(MaxEntryBytes)}, more than one entry may hold in memory");
            }

            if (extractedBefore + read > MaxExtractedBytes)
            {
                throw Refused(archiveName, entry, $"takes the archive past {Size(MaxExtractedBytes)} extracted, the most one archive may expand to");
            }

            if (read > RatioFloorBytes && read / compressed > MaxCompressionRatio)
            {
                throw Refused(archiveName, entry,
                    $"expands more than {MaxCompressionRatio} times its compressed size ({Size(compressed)} compressed, past {Size(read)} so far), as a zip bomb does");
            }

            output.Write(buffer, 0, count);
        }

        return output.ToArray();
    }

    private static SqlFlowException Refused(string archiveName, ZipArchiveEntry entry, string reason)
        => new($"Archive '{archiveName}' entry '{entry.FullName}' {reason}; the run stopped extracting so the node and the target stay safe. " +
               "Extract the archive where it was made, or split it.");

    private static string Size(long bytes)
        => bytes >= 1024L * 1024 * 1024
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):0.#} GiB")
            : bytes >= 1024L * 1024
                ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MiB")
                : string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes");
}
