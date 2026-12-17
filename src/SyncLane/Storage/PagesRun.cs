namespace SyncLane.Storage;

/// <summary>The pages one attempt finished, and how long the handler took for them together.</summary>
internal readonly record struct PagesRun(long Count, TimeSpan Time)
{
    public PagesRun With(TimeSpan page) => new(Count + 1, Time + page);
}
