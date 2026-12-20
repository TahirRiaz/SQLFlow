namespace SqlFlow.Core;

/// <summary>How far one word is from another, for naming what a misspelled option or key was probably meant to be.</summary>
public static class EditDistance
{
    /// <summary>The candidate <paramref name="word"/> is most likely a slip of, whatever the case either is written in: at most two
    /// characters away and less than half of it different. Null when none is that near.</summary>
    public static string? Nearest(string word, IEnumerable<string> candidates)
    {
        ArgumentNullException.ThrowIfNull(word);
        ArgumentNullException.ThrowIfNull(candidates);
        return candidates
            .Select(c => (Word: c, Distance: Between(word.ToLowerInvariant(), c.ToLowerInvariant())))
            .Where(c => c.Distance <= 2 && c.Distance < c.Word.Length / 2.0)
            .OrderBy(c => c.Distance).ThenBy(c => c.Word, StringComparer.Ordinal)
            .Select(c => c.Word)
            .FirstOrDefault();
    }

    /// <summary>The number of characters inserted, deleted or replaced between the two, or <see cref="int.MaxValue"/> when
    /// their lengths differ by more than two: only a near miss is worth naming.</summary>
    public static int Between(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (Math.Abs(a.Length - b.Length) > 2)
        {
            return int.MaxValue;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var substitution = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), substitution);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
