using System.Collections.Concurrent;

namespace OneYear.World;

/// <summary>
/// The published limit, a token bucket per account, and what the API saw: requests, refusals, the busiest second and
/// requests for one account at the same moment.
/// </summary>
internal sealed class Limits(Settings settings, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new();

    public long Requests;
    public long Refused;
    public long Failed;
    public long Served;
    public long Records;
    public long AtOnce;

    public int BusiestSecond => _buckets.IsEmpty ? 0 : _buckets.Values.Max(bucket => bucket.Busiest);

    public Bucket For(string account) => _buckets.GetOrAdd(account, _ => new Bucket(settings.Limit, settings.Burst));

    public bool Admit(Bucket bucket) => bucket.Admit(time.GetUtcNow());

    internal sealed class Bucket(int limit, int burst)
    {
        private readonly Lock _gate = new();
        private double _tokens = burst;
        private DateTimeOffset _refilled = DateTimeOffset.MinValue;
        private long _second;
        private int _inSecond;

        public int InFlight;

        public int Busiest { get; private set; }

        public bool Admit(DateTimeOffset now)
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
                    _tokens = Math.Min(burst, _tokens + (now - _refilled).TotalSeconds * limit);
                _refilled = now;
                if (_tokens < 1)
                    return false;

                _tokens -= 1;
                return true;
            }
        }
    }
}
