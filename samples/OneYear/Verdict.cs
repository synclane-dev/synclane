namespace OneYear;

/// <summary>
/// What a contestant holds against the truth, key by key. A key the contestant holds twice counts once, with its
/// highest version, and once more as a duplicate.
/// </summary>
internal sealed record Verdict(long Expected, long Matched, long Missing, long Stale, long Ahead, long Extra, long Duplicates)
{
    /// <summary>Nothing lost, nothing old, nothing made up, nothing twice.</summary>
    public bool Perfect => Matched == Expected && Extra == 0 && Duplicates == 0;

    public static Verdict Compare(
        IReadOnlyDictionary<(string Account, string Id), int> truth, IEnumerable<(string Account, string Id, int Version)> held)
    {
        var best = new Dictionary<(string, string), int>();
        long duplicates = 0;
        foreach (var (account, id, version) in held)
        {
            if (best.TryGetValue((account, id), out var known))
            {
                duplicates++;
                best[(account, id)] = Math.Max(known, version);
            }
            else
            {
                best[(account, id)] = version;
            }
        }

        long matched = 0, stale = 0, ahead = 0, extra = 0;
        foreach (var (key, version) in best)
        {
            if (!truth.TryGetValue(key, out var expected))
                extra++;
            else if (version == expected)
                matched++;
            else if (version < expected)
                stale++;
            else
                ahead++;
        }

        return new Verdict(truth.Count, matched, truth.Count - matched - stale - ahead, stale, ahead, extra, duplicates);
    }
}
