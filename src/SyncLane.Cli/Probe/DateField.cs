using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SyncLane.Cli.Probe;

/// <summary>
/// A field that holds a date in every record of a page, with its values in the records' order. The values stay in
/// memory, to be compared with a window; only the path is ever printed.
/// </summary>
/// <param name="Path">Where the field is, such as <c>$.updated_at</c>.</param>
/// <param name="Values">One value for each record.</param>
/// <param name="Slack">How far a value may be from the moment it stands for: a day when it has no time or no zone.</param>
internal sealed partial record DateField(string Path, IReadOnlyList<DateTimeOffset> Values, TimeSpan Slack)
{
    private static readonly TimeSpan Exact = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Loose = TimeSpan.FromDays(1);

    /// <summary>Whether its name says it moves whenever the record changes.</summary>
    public bool IsChange => ChangeName().IsMatch(Name);

    /// <summary>Whether its name says when the record came to be, which never moves.</summary>
    public bool IsCreation => CreationName().IsMatch(Name);

    public bool IsExact => Slack == Exact;

    private string Name => Path[(Path.LastIndexOf('.') + 1)..];

    /// <summary>The dates of a page's records, the fields of the record itself before those one level down.</summary>
    public static IReadOnlyList<DateField> In(JsonElement records)
    {
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() == 0 || records[0].ValueKind != JsonValueKind.Object)
            return [];

        var paths = records[0].EnumerateObject().Select(property => new[] { property.Name })
            .Concat(records[0].EnumerateObject().Where(property => property.Value.ValueKind == JsonValueKind.Object)
                .SelectMany(property => property.Value.EnumerateObject().Select(nested => new[] { property.Name, nested.Name })))
            .Where(path => path.All(name => PathName().IsMatch(name)));

        return [.. paths.Select(path => Read(records, path)).OfType<DateField>()];
    }

    private static DateField? Read(JsonElement records, string[] path)
    {
        var values = new List<DateTimeOffset>(records.GetArrayLength());
        var slack = Exact;
        foreach (var record in records.EnumerateArray())
        {
            var value = record;
            foreach (var name in path)
            {
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
                    return null;
            }

            if (Date(value, path[^1]) is not { } date)
                return null;

            values.Add(date.Moment);
            if (!date.IsExact)
                slack = Loose;
        }

        return new DateField($"$.{string.Join('.', path)}", values, slack);
    }

    private static (DateTimeOffset Moment, bool IsExact)? Date(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && IsoDate().Match(text) is { Success: true } iso
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return (parsed, iso.Groups["zone"].Success);

        // A number is a date only when its name says so: an id can be as large as the seconds since 1970.
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && TimeName().IsMatch(name))
        {
            if (number is >= 946_684_800 and <= 4_102_444_800)
                return (DateTimeOffset.FromUnixTimeSeconds(number), true);

            if (number is >= 946_684_800_000 and <= 4_102_444_800_000)
                return (DateTimeOffset.FromUnixTimeMilliseconds(number), true);
        }

        return null;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}([T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(?<zone>Z|[+-]\d{2}:?\d{2})?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex IsoDate();

    [GeneratedRegex("updat|modif|chang|activity", RegexOptions.IgnoreCase)]
    private static partial Regex ChangeName();

    [GeneratedRegex("creat|added|insert|placed", RegexOptions.IgnoreCase)]
    private static partial Regex CreationName();

    [GeneratedRegex("date|time|creat|updat|modif|chang|_at$|_on$|_ts$|At$")]
    private static partial Regex TimeName();

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex PathName();
}
