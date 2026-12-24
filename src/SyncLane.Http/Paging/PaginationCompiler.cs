using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SyncLane.Http;

/// <summary>Checks a recipe's pagination and builds its paginator. Every problem is added to the recipe's list of errors.</summary>
internal static partial class PaginationCompiler
{
    public static IPaginator? Compile(
        string recipe,
        HttpRecipePagination? pagination,
        Origin origin,
        IReadOnlyDictionary<string, string> query,
        JsonElement? body,
        string? secretParam,
        bool sendsWindowStart,
        WindowFormat format,
        List<SyncError> errors)
    {
        if (pagination is null)
            return SinglePage.Instance;

        var before = errors.Count;
        var type = Name(pagination.Type);

        void Fail(string field, string rule) => errors.Add(HttpErrors.PaginationInvalid(recipe, field, rule));

        void Required(string field, object? value)
        {
            if (value is null || value is string text && string.IsNullOrWhiteSpace(text))
                Fail(field, $"is required for type {type}");
        }

        void NotFor(string field, object? value)
        {
            if (value is not null)
                Fail(field, $"does not apply to type {type}");
        }

        RecordPath? Path(string field, string? text)
        {
            if (text is null)
                return null;

            var path = RecordPath.Parse(text);
            if (path is null)
                Fail(field, "is not a supported path; use $.name.name");

            return path;
        }

        if (!Enum.IsDefined(pagination.Type))
        {
            Fail("type", "is not one of page, offset, cursor, nextUrl, linkHeader or changeTime");
            return null;
        }

        if (pagination.Order is { } order && !Enum.IsDefined(order))
            Fail("order", "is not backward or forward");

        if (pagination.Start < 0)
            Fail("start", "must be zero or more");

        if (pagination.Size < 1)
            Fail("size", "must be at least 1");

        if (pagination.SizeParam is not null && pagination.Size is null)
            Fail("sizeParam", "needs size, the value to send");

        foreach (var (field, name) in new[] { ("param", pagination.Param), ("sizeParam", pagination.SizeParam) })
        {
            // For changeTime, param is refused below: "set it in one place" would send the reader the wrong way.
            if (name is not null && query.ContainsKey(name) && !(field == "param" && pagination.Type == PaginationType.ChangeTime))
                Fail(field, $"'{name}' is also set in request.query; set it in one place");
        }

        RecordPath? Place(string field, string? name)
        {
            if (!PagingParam.IsInBody(name))
                return null;

            var place = Path(field, name);
            if (place is not null && Misplaced(place, body) is { } rule)
                Fail(field, $"'{name}' {rule}");

            return place;
        }

        var place = pagination.Type == PaginationType.ChangeTime ? null : Place("param", pagination.Param);
        var sizePlace = Place("sizeParam", pagination.SizeParam);
        if (place is not null && sizePlace is not null && place.Names.Zip(sizePlace.Names).All(pair => pair.First == pair.Second))
            Fail("sizeParam", "is the same place in request.body as param, or one of them lies inside the other");

        if (pagination.FromLastRecord is not null && !PropertyName().IsMatch(pagination.FromLastRecord))
            Fail("fromLastRecord", "must be a property name: letters, digits, underscores and hyphens");

        var from = Path("from", pagination.From);
        var hasMore = Path("hasMore", pagination.HasMore);

        switch (pagination.Type)
        {
            case PaginationType.Page or PaginationType.Offset:
                Required("param", pagination.Param);
                if (pagination.Type == PaginationType.Offset)
                    Required("size", pagination.Size);

                NotFor("from", pagination.From);
                NotFor("fromLastRecord", pagination.FromLastRecord);
                NotFor("hasMore", pagination.HasMore);
                break;

            case PaginationType.Cursor:
                Required("param", pagination.Param);
                NotFor("start", pagination.Start);
                if ((pagination.From is null) == (pagination.FromLastRecord is null))
                    Fail("from", "or fromLastRecord is required, and only one of them");

                NotFor("order", pagination.Order);
                break;

            case PaginationType.NextUrl or PaginationType.LinkHeader:
                if (pagination.Type == PaginationType.NextUrl)
                    Required("from", pagination.From);
                else
                    NotFor("from", pagination.From);

                NotFor("param", pagination.Param);
                NotFor("start", pagination.Start);
                NotFor("size", pagination.Size);
                NotFor("sizeParam", pagination.SizeParam);
                NotFor("fromLastRecord", pagination.FromLastRecord);
                NotFor("hasMore", pagination.HasMore);
                NotFor("order", pagination.Order);
                break;

            case PaginationType.ChangeTime:
                Required("fromLastRecord", pagination.FromLastRecord);
                if (pagination.Size is null && pagination.HasMore is null)
                    Fail("size", "or hasMore is required for type changeTime; nothing else tells which page is the last");

                if (!sendsWindowStart)
                    Fail("type", "changeTime needs {{window.start}} in the request, which it moves from page to page");

                if (format == WindowFormat.Date)
                    Fail("type", "changeTime needs a window.format with a time of day, since a page can end within a day");

                NotFor("param", pagination.Param);
                NotFor("start", pagination.Start);
                NotFor("from", pagination.From);
                NotFor("order", pagination.Order);
                break;
        }

        if (errors.Count > before)
            return null;

        // A size in the body is the same on every page, so the compiled recipe's body already holds it.
        var sizeParam = sizePlace is null ? pagination.SizeParam : null;
        var param = new PagingParam(pagination.Param ?? "", place);
        return pagination.Type switch
        {
            PaginationType.Page => new NumberedPagination(recipe, false, param, pagination.Start ?? 1, pagination.Size, sizeParam),
            PaginationType.Offset => new NumberedPagination(recipe, true, param, pagination.Start ?? 0, pagination.Size, sizeParam),
            PaginationType.Cursor => new CursorPagination(recipe, param, from, pagination.FromLastRecord, hasMore, pagination.Size, sizeParam),
            PaginationType.ChangeTime => new ChangeTimePagination(recipe, pagination.FromLastRecord!, hasMore, pagination.Size, sizeParam, format),
            _ => new UrlPagination(recipe, origin, from, secretParam)
        };
    }

    /// <summary>The body with the page size in it, when that is where the recipe sends it.</summary>
    public static JsonElement? WithSize(JsonElement? body, HttpRecipePagination? pagination) =>
        body is { } sent && PagingParam.IsInBody(pagination?.SizeParam)
            ? new BodyValue(RecordPath.Parse(pagination!.SizeParam)!, pagination.Size!.Value.ToString(CultureInfo.InvariantCulture)).In(sent)
            : body;

    /// <summary>Why a value cannot go at <paramref name="place"/> in the body, or <c>null</c> when it can.</summary>
    private static string? Misplaced(RecordPath place, JsonElement? body)
    {
        if (body is not { } current)
            return "is a place in request.body, which the recipe does not have; use POST with the body the API expects";

        foreach (var name in place.Names)
        {
            if (current.ValueKind != JsonValueKind.Object)
                return "goes through a value of request.body that is not an object";

            if (!current.TryGetProperty(name, out current) || current.ValueKind == JsonValueKind.Null)
                return null;
        }

        return "is also set in request.body; set it in one place";
    }

    private static string Name(PaginationType type) => type switch
    {
        PaginationType.Page => "page",
        PaginationType.Offset => "offset",
        PaginationType.Cursor => "cursor",
        PaginationType.NextUrl => "nextUrl",
        PaginationType.LinkHeader => "linkHeader",
        PaginationType.ChangeTime => "changeTime",
        _ => type.ToString()
    };

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex PropertyName();
}
