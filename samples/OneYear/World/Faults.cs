namespace OneYear.World;

/// <summary>The faults the API is going through at this moment, set by the conductor and read on every request.</summary>
internal sealed class Faults(TimeProvider time)
{
    private long _apiDownUntil;
    private long _dropConnections;
    private long _hiddenLimitUntil;
    private long _tokenDownUntil;

    public void ApiDown(TimeSpan lasting, bool dropConnections)
    {
        Interlocked.Exchange(ref _dropConnections, dropConnections ? 1 : 0);
        Interlocked.Exchange(ref _apiDownUntil, (time.GetUtcNow() + lasting).UtcTicks);
    }

    public void HiddenLimit(TimeSpan lasting) => Interlocked.Exchange(ref _hiddenLimitUntil, (time.GetUtcNow() + lasting).UtcTicks);

    public void TokenDown(TimeSpan lasting) => Interlocked.Exchange(ref _tokenDownUntil, (time.GetUtcNow() + lasting).UtcTicks);

    /// <summary>Whether the API is down, and if so whether it drops the connection instead of answering 502.</summary>
    public bool IsApiDown(out bool dropConnection)
    {
        dropConnection = Interlocked.Read(ref _dropConnections) == 1;
        return Now < Interlocked.Read(ref _apiDownUntil);
    }

    public bool IsLimitHidden => Now < Interlocked.Read(ref _hiddenLimitUntil);

    public bool IsTokenDown => Now < Interlocked.Read(ref _tokenDownUntil);

    private long Now => time.GetUtcNow().UtcTicks;
}
