using System.Collections.Concurrent;

namespace OneYear.World;

/// <summary>
/// The limit, a token bucket per account, and what the API saw: requests, refusals, the busiest second, requests for
/// one account at the same moment, and the longest an account went without a page.
/// </summary>
internal sealed class Limits(Settings settings, Faults faults, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new();

    public long Requests;
    public long Refused;
    public long Failed;
    public long Down;
    public long Slow;
    public long Served;
    public long Records;
    public long AtOnce;

    public int BusiestSecond => _buckets.IsEmpty ? 0 : _buckets.Values.Max(bucket => bucket.Busiest);

    /// <summary>The longest time between two pages of one account while it was connected, and the account.</summary>
    public (double Seconds, string? Account, DateTimeOffset? Until) LongestSilence =>
        _buckets.IsEmpty
            ? (0, null, null)
            : _buckets.Select(pair => (pair.Value.LongestSilence.TotalSeconds, (string?)pair.Key, pair.Value.SilenceEnded)).MaxBy(entry => entry.TotalSeconds);

    public Bucket For(string account) => _buckets.GetOrAdd(account, _ => new Bucket(settings.Burst));

    /// <summary>Whether a request may pass: by the published limit, or by the lower one while it is hidden.</summary>
    public bool Admit(Bucket bucket) =>
        faults.IsLimitHidden
            ? bucket.Admit(time.GetUtcNow(), settings.HiddenLimit, settings.HiddenBurst)
            : bucket.Admit(time.GetUtcNow(), settings.Limit, settings.Burst);

    public void PageServed(Bucket bucket) => bucket.PageServed(time.GetUtcNow());

    /// <summary>An account connected, new or again: its silence counts from now, not from before it was away.</summary>
    public void Connected(string account) => For(account).Connected(time.GetUtcNow());

    internal sealed class Bucket(int burst)
    {
        private readonly Lock _gate = new();
        private double _tokens = burst;
        private DateTimeOffset _refilled = DateTimeOffset.MinValue;
        private DateTimeOffset? _lastPage;
        private long _second;
        private int _inSecond;

        public int InFlight;

        public int Busiest { get; private set; }

        public TimeSpan LongestSilence { get; private set; }

        public DateTimeOffset? SilenceEnded { get; private set; }

        public bool Admit(DateTimeOffset now, int limit, int burst)
        {
            lock (_gate)
            {
                var second = now.ToUnixTimeSeconds();
                if (second != _second)
                {
                    _second = second;
                    _inSecond = 0;
                }

                Busiest = Math.Max(Busiest, ++_inSecond);
                if (_refilled != DateTimeOffset.MinValue)
                    _tokens += (now - _refilled).TotalSeconds * limit;
                _tokens = Math.Min(burst, _tokens);
                _refilled = now;
                if (_tokens < 1)
                    return false;

                _tokens -= 1;
                return true;
            }
        }

        public void PageServed(DateTimeOffset now)
        {
            lock (_gate)
            {
                if (_lastPage is { } last && now - last > LongestSilence)
                {
                    LongestSilence = now - last;
                    SilenceEnded = now;
                }

                _lastPage = now;
            }
        }

        public void Connected(DateTimeOffset now)
        {
            lock (_gate)
                _lastPage = now;
        }
    }
}
