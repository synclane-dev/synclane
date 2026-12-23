using System.Text.Json;

namespace SyncLane.Http;

/// <summary>One page of records, as a recipe found them in the response.</summary>
/// <remarks>
/// <see cref="Records"/> points into a buffer that is released when <see cref="IRecordSink.WriteAsync"/> returns.
/// Read or copy what you need inside the call; call <see cref="JsonElement.Clone"/> on anything you keep.
/// </remarks>
public sealed class RecordPage
{
    internal RecordPage(Job job, string recipe, JsonElement records)
    {
        Job = job;
        Recipe = recipe;
        Records = records;
    }

    /// <summary>The job the page belongs to: owner, type and window.</summary>
    public Job Job { get; }

    /// <summary>The name of the recipe that fetched the page.</summary>
    public string Recipe { get; }

    /// <summary>The records: a JSON array.</summary>
    public JsonElement Records { get; }

    /// <summary>When the page was asked for, or <c>null</c> for a page no recipe fetched.</summary>
    internal DateTimeOffset? AskedAt { get; init; }

    /// <summary>Whether no page comes after this one.</summary>
    internal bool IsLast { get; init; }

    /// <summary>Whether the page was asked for by its place in the list, so the reading may have missed records.</summary>
    internal bool ByPlace { get; init; }

    /// <summary>Whether the job reads the owner's whole list: a planned one without a window. One enqueued by hand may read a part.</summary>
    internal bool OfWholeList => AskedAt is not null && Job is { Mode: not JobMode.Manual, WindowStart: null, WindowEnd: null };

    /// <summary>How many records the page holds.</summary>
    public int Count => Records.GetArrayLength();
}
