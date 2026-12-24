using System.Text.Json;
using System.Text.RegularExpressions;

namespace SyncLane.Http;

/// <summary>
/// A recipe checked once and split into parts ready to render. Building a request for a page does no parsing and no
/// validation of the recipe; only the values that change per job are checked.
/// </summary>
internal sealed partial class CompiledRecipe
{
    private const string Unnamed = "(unnamed)";

    /// <summary>A day: a list later than that is not one a window can wait for.</summary>
    private const int MaxLateBy = 86_400;

    /// <summary>Headers a recipe may not set: they decide where and how the request travels, which is not the recipe's call.</summary>
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Transfer-Encoding", "Connection"
    };

    /// <summary>Headers that carry credentials. A recipe is shared and committed, so it never holds one; auth sets them.</summary>
    private static readonly HashSet<string> CredentialHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization"
    };

    /// <summary>Reads a window from its last page to its first; <c>null</c> when the recipe does not page by number.</summary>
    private readonly BackwardPagination? _backward;

    /// <summary>Whether a window that is read once starts that way: only a list the API ends at the window's end loses records and never gains one.</summary>
    private readonly bool _readsBackward;

    private CompiledRecipe(
        HttpRecipe recipe,
        HttpMethod method,
        Template url,
        IReadOnlyList<(string Name, Template Value)> query,
        IReadOnlyList<(string Name, Template Value)> headers,
        IReadOnlyDictionary<string, Template> bodyStrings,
        RecordPath records,
        bool usesWindow,
        bool endsWindow,
        IReadOnlyList<string> ownerValues,
        Origin origin,
        IPaginator paginator,
        RecipeAuth? auth,
        CompiledRate? rate)
    {
        OwnerValues = ownerValues;
        Origin = origin;
        Recipe = recipe;
        Method = method;
        Url = url;
        Query = query;
        Headers = headers;
        BodyStrings = bodyStrings;
        Body = PaginationCompiler.WithSize(recipe.Request.Body, recipe.Pagination);
        Records = records;
        UsesWindow = usesWindow;
        EndsWindow = endsWindow;
        Paginator = paginator;
        _backward = paginator is NumberedPagination pages ? new BackwardPagination(recipe.Name, pages) : null;
        _readsBackward = endsWindow && recipe.Pagination?.Order is not PageOrder.Forward;
        SkipsInHistory = paginator is NumberedPagination && usesWindow && !endsWindow && recipe.Pagination?.Order is not PageOrder.Forward;
        Auth = auth;
        Rate = rate;
    }

    public HttpRecipe Recipe { get; }

    public string Name => Recipe.Name;

    public HttpMethod Method { get; }

    public Template Url { get; }

    public IReadOnlyList<(string Name, Template Value)> Query { get; }

    public IReadOnlyList<(string Name, Template Value)> Headers { get; }

    /// <summary>The body to send, with the page size in it when the recipe puts it there; <c>null</c> for none.</summary>
    public JsonElement? Body { get; }

    /// <summary>Every string value of the body that contains a placeholder, by its original text.</summary>
    public IReadOnlyDictionary<string, Template> BodyStrings { get; }

    public RecordPath Records { get; }

    public WindowFormat WindowFormat => Recipe.Window?.Format ?? WindowFormat.Iso8601;

    public bool UsesWindow { get; }

    /// <summary>Whether the recipe sends <c>{{window.end}}</c>, so a window's list holds nothing that changed after it.</summary>
    public bool EndsWindow { get; }

    /// <summary>The names of the owner's values the recipe uses, as in <c>{{owner.region}}</c>.</summary>
    public IReadOnlyList<string> OwnerValues { get; }

    /// <summary>Where requests may go. With hosts listed, every request's host is checked against them before it is sent.</summary>
    public Origin Origin { get; }

    public IPaginator Paginator { get; }

    /// <summary>
    /// Whether a window that is read once can lose records without the recipe having asked for it: it pages by number, and
    /// only its missing <c>{{window.end}}</c> keeps it from being read backwards. <c>"order": "forward"</c> is a choice.
    /// </summary>
    public bool SkipsInHistory { get; }

    /// <summary>
    /// The paging for the job's next page. A job that has begun keeps the direction it began in, which its cursor shows,
    /// so a changed recipe or a new version of the package never turns one round halfway.
    /// </summary>
    public IPaginator PaginatorFor(Job job) =>
        _backward is not null
        && (job.Cursor is null ? _readsBackward && job.WindowReadOnce : BackwardPagination.Wrote(job.Cursor))
            ? _backward
            : Paginator;

    /// <summary>How requests are authenticated, or <c>null</c> for an open API.</summary>
    public RecipeAuth? Auth { get; }

    /// <summary>The rate budget the requests draw from, or <c>null</c> for none.</summary>
    public CompiledRate? Rate { get; }

    /// <summary>Checks <paramref name="recipe"/> and returns every problem found, or the compiled recipe.</summary>
    public static SyncResult<CompiledRecipe> Compile(HttpRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);

        var errors = new List<SyncError>();
        var name = string.IsNullOrWhiteSpace(recipe.Name) ? Unnamed : recipe.Name;
        if (name == Unnamed)
            errors.Add(HttpErrors.FieldMissing(name, "name"));

        if (recipe.Request is not { } request)
        {
            errors.Add(HttpErrors.FieldMissing(name, "request"));
            return SyncResult<CompiledRecipe>.Failure(errors);
        }

        var placeholders = new List<(string Placeholder, string Location)>();

        var method = ParseMethod(request.Method);
        if (method is null)
            errors.Add(HttpErrors.MethodUnsupported(name, request.Method));

        var url = CheckUrl(name, request, errors, out var origin);
        if (url is not null)
            placeholders.AddRange(url.Placeholders.Select(placeholder => (placeholder, "request.url")));

        var query = new List<(string, Template)>();
        foreach (var (key, value) in request.Query)
        {
            var location = $"request.query.{key}";
            if (string.IsNullOrWhiteSpace(key))
                errors.Add(HttpErrors.FieldMissing(name, "request.query name"));
            else if (Parse(name, value, location, errors) is { } template)
            {
                query.Add((key, template));
                placeholders.AddRange(template.Placeholders.Select(placeholder => (placeholder, location)));
            }
        }

        var headers = new List<(string, Template)>();
        foreach (var (key, value) in request.Headers)
        {
            var location = $"request.headers.{key}";
            if (CredentialHeaders.Contains(key))
                errors.Add(HttpErrors.CredentialInRecipe(name, key));
            else if (!HeaderName().IsMatch(key) || ReservedHeaders.Contains(key) || value is null || value.AsSpan().ContainsAny('\r', '\n'))
                errors.Add(HttpErrors.HeaderInvalid(name, key));
            else if (Parse(name, value, location, errors) is { } template)
            {
                headers.Add((key, template));
                placeholders.AddRange(template.Placeholders.Select(placeholder => (placeholder, location)));
            }
        }

        var bodyStrings = new Dictionary<string, Template>(StringComparer.Ordinal);
        if (request.Body is { } body)
        {
            if (method == HttpMethod.Get)
                errors.Add(HttpErrors.BodyNotAllowed(name, method.Method));

            CollectBodyStrings(name, body, bodyStrings, errors);
            placeholders.AddRange(bodyStrings.Values.SelectMany(template => template.Placeholders).Select(placeholder => (placeholder, "request.body")));
        }

        foreach (var (placeholder, location) in placeholders.Where(found => !Placeholders.IsKnown(found.Placeholder)))
            errors.Add(HttpErrors.PlaceholderUnknown(name, placeholder, location));

        var records = RecordPath.Parse(recipe.Records);
        if (records is null)
            errors.Add(HttpErrors.RecordsPathInvalid(name, recipe.Records ?? ""));

        if (recipe.Window is { } window && !Enum.IsDefined(window.Format))
            errors.Add(HttpErrors.WindowFormatUnknown(name, window.Format.ToString()));

        if (recipe.Window?.LateBy is { } lateBy && lateBy is not (>= 0 and <= MaxLateBy))
            errors.Add(HttpErrors.WindowInvalid(name, "lateBy", $"must be the seconds a change can take to show up, 0 to {MaxLateBy}, as the API's documentation states it"));

        var auth = AuthCompiler.Compile(name, recipe, ReservedHeaders, errors);
        var rate = CompiledRate.Compile(name, recipe.Rate, errors);

        // Paging is checked only against a valid URL, because a next-page URL is compared with the recipe's host.
        var paginator = origin is null
            ? null
            : PaginationCompiler.Compile(name, recipe.Pagination, origin, request.Query, request.Body, auth?.SecretParam,
                placeholders.Any(found => found.Placeholder == Placeholders.WindowStart), recipe.Window?.Format ?? WindowFormat.Iso8601, errors);

        if (errors.Count > 0)
            return SyncResult<CompiledRecipe>.Failure(errors);

        var usesWindow = placeholders.Any(found => Placeholders.IsWindow(found.Placeholder));
        var endsWindow = placeholders.Any(found => found.Placeholder == Placeholders.WindowEnd);
        var ownerValues = placeholders.Select(found => Placeholders.OwnerValue(found.Placeholder)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return SyncResult<CompiledRecipe>.Success(
            new CompiledRecipe(recipe, method!, url!, query, headers, bodyStrings, records!, usesWindow, endsWindow, ownerValues, origin!, paginator!, auth, rate));
    }

    private static HttpMethod? ParseMethod(string? method) => method?.ToUpperInvariant() switch
    {
        "GET" => HttpMethod.Get,
        "POST" => HttpMethod.Post,
        _ => null
    };

    private static Template? CheckUrl(string name, HttpRecipeRequest request, List<SyncError> errors, out Origin? origin)
    {
        origin = null;
        if (string.IsNullOrWhiteSpace(request.Url))
        {
            errors.Add(HttpErrors.FieldMissing(name, "request.url"));
            return null;
        }

        var template = Parse(name, request.Url, "request.url", errors);
        if (template is null)
            return null;

        var schemeEnd = request.Url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            errors.Add(HttpErrors.UrlInvalid(name, "is not an absolute URL"));
            return null;
        }

        var authorityStart = schemeEnd + 3;
        var authorityEnd = request.Url.IndexOfAny(['/', '?', '#'], authorityStart);
        var beforePath = request.Url[..(authorityEnd < 0 ? request.Url.Length : authorityEnd)];
        var madeHost = beforePath.Contains("{{", StringComparison.Ordinal);
        if (madeHost && request.Hosts is null)
        {
            errors.Add(HttpErrors.PlaceholderInHost(name));
            return null;
        }

        if (!madeHost && request.Hosts is not null)
        {
            errors.Add(HttpErrors.UrlInvalid(name, "names its host, so request.hosts does not apply; list hosts only for a host made from the owner's values"));
            return null;
        }

        IReadOnlyList<string>? hosts = null;
        if (madeHost)
        {
            // A made host is letters, digits, dots, hyphens and the owner's values: no user name, no port.
            if (!MadeHost().IsMatch(beforePath[authorityStart..]))
            {
                errors.Add(HttpErrors.UrlInvalid(name, "makes its host from something other than letters, digits, dots, hyphens and {{owner.*}} placeholders"));
                return null;
            }

            hosts = request.Hosts!.Select(host => host?.Trim().ToLowerInvariant() ?? "").ToList();
            if (hosts.Count == 0 || hosts.Any(host => !HostPattern().IsMatch(host)))
            {
                errors.Add(HttpErrors.UrlInvalid(name, "lists hosts that are not all host names, or *. and a domain with at least two parts, such as *.example.com"));
                return null;
            }
        }

        // Placeholders only appear after the host, or make it up, so filling them with a plain letter checks the rest of the URL.
        var sample = template.Render(_ => "x");
        if (!Uri.TryCreate(sample, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            errors.Add(HttpErrors.UrlInvalid(name, "is not an absolute URL"));
        else if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && request.AllowHttp))
            errors.Add(HttpErrors.UrlInvalid(name, "must use https"));
        else if (!string.IsNullOrEmpty(uri.UserInfo))
            errors.Add(HttpErrors.UrlInvalid(name, "must not contain a user name or password; put credentials in headers"));
        else
        {
            origin = hosts is null ? Origin.Of(uri) : new Origin(uri.Scheme, "", uri.Port, hosts);
            return template;
        }

        return null;
    }

    private static void CollectBodyStrings(string name, JsonElement element, Dictionary<string, Template> found, List<SyncError> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    CollectBodyStrings(name, property.Value, found, errors);
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectBodyStrings(name, item, found, errors);
                break;

            case JsonValueKind.String:
                var text = element.GetString()!;
                if (text.Contains("{{", StringComparison.Ordinal) && !found.ContainsKey(text) && Parse(name, text, "request.body", errors) is { } template)
                    found[text] = template;
                break;
        }
    }

    private static Template? Parse(string name, string? text, string location, List<SyncError> errors)
    {
        var template = Template.Parse(text ?? "");
        if (template is null)
            errors.Add(HttpErrors.TemplateMalformed(name, location));

        return template;
    }

    /// <summary>An HTTP token as RFC 9110 defines it.</summary>
    [GeneratedRegex(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$")]
    private static partial Regex HeaderName();

    [GeneratedRegex(@"^([A-Za-z0-9.\-]|\{\{(owner\.[A-Za-z][A-Za-z0-9_]{0,63})\}\})+$")]
    private static partial Regex MadeHost();

    [GeneratedRegex(@"^(\*\.)?([a-z0-9]([a-z0-9\-]*[a-z0-9])?\.)+[a-z0-9]([a-z0-9\-]*[a-z0-9])?$")]
    private static partial Regex HostPattern();
}
