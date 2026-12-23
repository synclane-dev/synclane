using System.Text.Json;
using SyncLane.Http;

namespace SyncLane.Cli.Probe;

/// <summary>What one page showed: its size, its ids or why it has none, a key per record's content, the first record's fields, and its dates.</summary>
internal sealed record PageSeen(
    int Count, IReadOnlyList<string> Ids, SyncError? IdError, IReadOnlyList<string> Content, IReadOnlyList<string> Fields, IReadOnlyList<DateField> Dates)
{
    /// <summary>What tells its records apart: their ids, or their content where they have none.</summary>
    public IReadOnlyList<string> Keys => IdError is null ? Ids : Content;

    public static PageSeen From(RecordPage page)
    {
        var ids = RecordIdentity.Inferred.Identify(page);
        var content = RecordIdentity.ByContent.Identify(page);
        var first = page.Count > 0 ? page.Records[0] : default;

        return new PageSeen(
            page.Count,
            ids.Succeeded ? [.. ids.Value!.Select(record => record.Key)] : [],
            ids.Succeeded ? null : ids.Errors[0],
            content.Succeeded ? [.. content.Value!.Select(record => record.Key)] : [],
            first.ValueKind == JsonValueKind.Object ? [.. first.EnumerateObject().Select(property => property.Name)] : [],
            DateField.In(page.Records));
    }
}
