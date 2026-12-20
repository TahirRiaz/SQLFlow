using SqlFlow.Core;

namespace SqlFlow.SqlServer.Ingestion;

/// <summary>
/// The shared chunk-range math ported from the legacy Functions.BatchByMonth / BatchByDay and
/// CommonDB.GetKeyRanges. One code path for every chunked feature (InitLoad backfill and Export): calendar-aligned
/// month windows, rolling fixed-width day windows, and buckets of whole keys. Pure and deterministic.
/// </summary>
internal static class ChunkRanges
{
    // Calendar-aligned month chunks (snap to month-end), first/last clamped to the window; NOT rolling 30-day.
    internal static IEnumerable<(DateOnly Start, DateOnly End)> ByMonth(DateOnly start, DateOnly end, int chunkSize)
    {
        var currentStart = start;
        while (currentStart <= end)
        {
            var anchor = chunkSize > 1 ? currentStart.AddMonths(chunkSize - 1) : currentStart;
            var currentEnd = new DateOnly(anchor.Year, anchor.Month, DateTime.DaysInMonth(anchor.Year, anchor.Month));
            if (currentEnd > end)
            {
                currentEnd = end;
            }

            yield return (currentStart, currentEnd);
            currentStart = currentEnd.AddDays(1);
        }
    }

    // Rolling fixed-width day windows, last chunk clamped.
    internal static IEnumerable<(DateOnly Start, DateOnly End)> ByDay(DateOnly start, DateOnly end, int chunkSize)
    {
        if (chunkSize < 1)
        {
            throw new SqlFlowException("Day batch size must be at least 1.");
        }

        var currentStart = start;
        var currentEnd = currentStart.AddDays(chunkSize - 1);
        while (currentStart <= end)
        {
            if (currentEnd > end)
            {
                currentEnd = end;
            }

            yield return (currentStart, currentEnd);
            currentStart = currentEnd.AddDays(1);
            currentEnd = currentStart.AddDays(chunkSize - 1);
        }
    }

    // Buckets of whole keys, lo to hi with both in it. None when the range is inverted (the caller still appends its IS NULL
    // segment). A key column can hold fractions, and 99.5 is in neither [0, 99] nor [100, 199], so a caller bounds a bucket
    // by the one after it (< hi + 1). Counted in long: the last bucket can end at the largest int.
    internal static IEnumerable<(long Lo, long Hi)> ByKey(int start, int end, int keysPerBucket)
    {
        if (keysPerBucket < 1)
        {
            throw new SqlFlowException($"Key batch size must be at least 1, got {keysPerBucket}.");
        }

        for (long lo = start; lo <= end; lo += keysPerBucket)
        {
            yield return (lo, Math.Min(lo + keysPerBucket - 1, end));
        }
    }
}
