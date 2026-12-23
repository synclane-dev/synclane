using System.Text.Json;
using SyncLane.Cli.Probe;
using SyncLane.Http;

namespace SyncLane.Cli.Commands;

/// <summary>
/// What two pages cannot show: whether the API keeps to the window, by which date, and whether the page size is the one
/// it gives. Each is asked with the recipe's own request and a narrower window or another page, at most six in all, and
/// answered from the records' dates. Nothing here fails the test but a list that would be cut short.
/// </summary>
/// <param name="recipe">The recipe under test.</param>
/// <param name="ask">Reads the first page of a recipe between two moments, or returns <c>null</c> when the API refused.</param>
internal sealed class TestQuestions(HttpRecipe recipe, Func<HttpRecipe, DateTimeOffset?, DateTimeOffset?, Task<PageSeen?>> ask)
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private readonly string _text = JsonSerializer.Serialize(recipe);
    private readonly List<string> _lines = [];
    private readonly List<string> _points = [];

    private bool SendsStart => _text.Contains("{{window.start}}", StringComparison.Ordinal);

    private bool SendsEnd => _text.Contains("{{window.end}}", StringComparison.Ordinal);

    private bool ByDay => recipe.Window?.Format == WindowFormat.Date;

    private bool ByNumber => recipe.Pagination?.Type is PaginationType.Page or PaginationType.Offset;

    /// <summary>What was found, a line each, for the report's columns.</summary>
    public IReadOnlyList<string> Lines => _lines;

    /// <summary>What to change or look up before the recipe is used.</summary>
    public IReadOnlyList<string> Points => _points;

    /// <summary>Asks whether a list that ended on a page shorter than the recipe's size really ended there.</summary>
    public async Task<SyncError?> PageSizeAsync(PageSeen first, DateTimeOffset? start, DateTimeOffset? end)
    {
        if (!ByNumber || recipe.Pagination is not { Size: { } size } paging || first.Count == 0 || first.Count >= size)
            return null;

        var next = paging.Type == PaginationType.Page ? (paging.Start ?? 1) + 1 : (paging.Start ?? 0) + first.Count;
        var second = await ask(recipe with { Pagination = paging with { Start = next, Size = first.Count } }, start, end);
        return second is { Count: > 0 } && !second.Keys.All(first.Keys.ToHashSet(StringComparer.Ordinal).Contains)
            ? CliErrors.PageCutShort(recipe.Name, size, first.Count)
            : null;
    }

    public void NextPage(string? cursor, PageSeen first)
    {
        if (recipe.Pagination?.Type is not (PaginationType.LinkHeader or PaginationType.NextUrl) || NextLink.Numbered(cursor) is not { } next)
            return;

        _points.Add(
            $"The next page's address holds a page number, '{next.Param}', so records that move while the pages are read are skipped, and history cannot be read backwards. " +
            $"Page by number instead: \"pagination\": {{ \"type\": \"page\", \"param\": \"{next.Param}\", \"size\": {first.Count} }}, with \"sizeParam\" when the request names the size.");
    }

    public async Task WindowAsync(PageSeen first, DateTimeOffset start, DateTimeOffset end)
    {
        if (!SendsStart || first.Count == 0)
            return;

        if (first.Dates.Count == 0)
        {
            _lines.Add("Window:  not checked, since no field holds a date in every record.");
            return;
        }

        var (followed, tried) = await FollowedAsync(first, end);
        if (tried is null)
        {
            _lines.Add(followed is null
                ? "Window:  not checked: the records' dates are too close together to try a narrower one. Widen it with --since."
                : "Window:  not checked: the API refused a narrower one.");
        }
        else if (followed!.Field is { } field)
        {
            var ended = SendsEnd && await EndAsync(first, field, start, WindowReading.Middle(field) ?? tried.Value);
            _lines.Add($"Window:  the API goes by {field.Path}{(ended ? ", and keeps to an earlier end too" : "")}.");
            Describe(followed, field);
            if (ByDay)
                await TimeOfDayAsync(first, field, end);
        }
        else if (followed.Ignored)
        {
            _lines.Add("Window:  the API did not keep to its start.");
            _points.Add("With a later {{window.start}}, records from before it came all the same. Check the name and the format of the parameter in the API's documentation: as it is, every run reads the whole list.");
        }
        else
        {
            _lines.Add("Window:  not checked: the records do not show which of their dates it is compared with.");
        }

        if (!SendsEnd && recipe.Pagination?.Type != PaginationType.ChangeTime)
        {
            _points.Add(
                $"The recipe sends no end, so every slice of history reads on to the present{(ByNumber ? ", and a record that changes meanwhile can hide another for good" : "")}. " +
                "If the API's documentation names a parameter for the end, add it with {{window.end}} and test again: the test says whether the API keeps to it.");
        }
    }

    /// <summary>Asks for the window from a moment between the first page's records on, by the date of change and then by creation.</summary>
    private async Task<(Followed? Followed, DateTimeOffset? Tried)> FollowedAsync(PageSeen first, DateTimeOffset end)
    {
        List<DateField?> fields =
        [
            first.Dates.FirstOrDefault(field => field.IsChange),
            first.Dates.FirstOrDefault(field => field.IsCreation) ?? first.Dates.FirstOrDefault(field => !field.IsChange)
        ];
        (Followed? Followed, DateTimeOffset? Tried) read = (null, null);

        // Sequential: the second date is asked about only when the first is not the one the API goes by.
        foreach (var field in fields.OfType<DateField>())
        {
            if (WindowReading.Middle(field) is not { } middle)
                continue;

            var from = ByDay ? DayOf(middle) : middle;
            if (await ask(recipe, from, end) is not { } narrowed)
                return (new Followed(null), null);

            var followed = WindowReading.Start(first, narrowed, from);
            if (followed.Field is not null)
                return (followed, middle);

            read = (read.Followed is { Ignored: true } earlier ? earlier : followed, middle);
        }

        return read;
    }

    private void Describe(Followed followed, DateField field)
    {
        if (field.IsChange)
            _lines.Add($"Version: {field.Path}. Give it to the destination with VersionedBy(\"{field.Path}\"), so an older copy never replaces a newer one.");

        if (followed.Missed is { } missed)
        {
            _points.Add(
                $"The window goes by {field.Path}, not by {missed.Path}: a record that changes after its window was read never comes again. " +
                "Look in the API's documentation for a parameter that filters by change, and test again.");
        }
        else if (followed.Unsure is { } unsure)
        {
            _points.Add(
                $"Nothing in these records tells whether the window goes by {field.Path} or by {unsure.Path}. If it is {unsure.Path}, changes to older records never come. " +
                "Test with a longer --since, or check the parameter in the API's documentation.");
        }
    }

    /// <summary>Whether the API kept to an earlier end; what to do about it when it did not.</summary>
    private async Task<bool> EndAsync(PageSeen first, DateField field, DateTimeOffset start, DateTimeOffset middle)
    {
        var limit = ByDay ? DayOf(middle) + Day : middle;
        if (await ask(recipe, start, middle) is not { } narrowed || WindowReading.KeptEnd(field, narrowed, limit) is not { } kept)
        {
            _points.Add("Whether the API keeps to {{window.end}} could not be tried. Test with a longer --since, or check the parameter in the API's documentation.");
            return false;
        }

        if (!kept)
            _points.Add("With an earlier {{window.end}}, records from after it came all the same. Check the name and the format of the parameter in the API's documentation.");

        return kept;
    }

    private async Task TimeOfDayAsync(PageSeen first, DateField field, DateTimeOffset end)
    {
        if (WindowReading.MiddleOfDay(field) is not { } moment)
        {
            _points.Add("The window is sent as days, so every run reads its whole day again. If the API takes a time as well, set \"window\": { \"format\": \"iso8601\" }.");
            return;
        }

        var timed = await ask(recipe with { Window = recipe.Window! with { Format = WindowFormat.Iso8601 } }, moment, end);
        if (timed is not null && WindowReading.KeptStart(field, timed, moment) == true)
            _points.Add("The window is sent as days, so every run reads its whole day again. The API kept to a time as well when it was tried: set \"window\": { \"format\": \"iso8601\" }.");
    }

    private static DateTimeOffset DayOf(DateTimeOffset moment) => new(moment.UtcDateTime.Date, TimeSpan.Zero);
}
