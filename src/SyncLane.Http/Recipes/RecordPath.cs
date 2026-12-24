using System.Text.Json;
using System.Text.RegularExpressions;

namespace SyncLane.Http;

/// <summary>A place in JSON, such as where the records are in an answer: <c>$</c>, or <c>$.data.items</c>. Only property names, no filters.</summary>
internal sealed partial class RecordPath
{
    public const string Root = "$";

    private static readonly JsonElement NoRecords = JsonDocument.Parse("[]").RootElement.Clone();

    private readonly string[] _segments;

    private RecordPath(string text, string[] segments)
    {
        Text = text;
        _segments = segments;
    }

    public string Text { get; }

    /// <summary>The property names from the root on.</summary>
    public IReadOnlyList<string> Names => _segments;

    /// <summary>Reads <paramref name="text"/>, or returns <c>null</c> when it is not in the supported syntax.</summary>
    public static RecordPath? Parse(string? text)
    {
        text ??= Root;
        return Syntax().IsMatch(text) ? new RecordPath(text, text.Split('.')[1..]) : null;
    }

    /// <summary>The value at this path, if there is one.</summary>
    public bool TryFind(JsonElement root, out JsonElement value)
    {
        value = root;
        foreach (var segment in _segments)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
                return false;
        }

        return true;
    }

    /// <summary>
    /// The array at this path, or why there is none. An answer that is <c>{}</c> holds no records: some APIs leave an empty
    /// list out, and with nothing else to say that is all that is left. Anything beside a missing list may be an error.
    /// </summary>
    public SyncResult<JsonElement> Find(JsonElement root, string recipe)
    {
        if (!TryFind(root, out var current))
        {
            return root.ValueKind == JsonValueKind.Object && !root.EnumerateObject().Any()
                ? SyncResult<JsonElement>.Success(NoRecords)
                : SyncResult<JsonElement>.Failure(HttpErrors.RecordsNotFound(recipe, Text));
        }

        return current.ValueKind == JsonValueKind.Array
            ? SyncResult<JsonElement>.Success(current)
            : SyncResult<JsonElement>.Failure(HttpErrors.RecordsNotArray(recipe, Text, current.ValueKind.ToString().ToLowerInvariant()));
    }

    [GeneratedRegex(@"^\$(\.[A-Za-z0-9_\-]+)*$")]
    private static partial Regex Syntax();
}
