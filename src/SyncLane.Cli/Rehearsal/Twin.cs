using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// A local twin of the API a recipe describes. It reads the page the way the recipe asks for it, puts the records and the
/// way to the next page where the recipe looks for them, and its records go on changing between two requests. It checks
/// no credential, and what the recipe does not say about the API it cannot know. The window it reads from two headers of
/// its own (<see cref="Rehearsed"/>), since a recipe may write it anywhere: in a path, a filter or a body.
/// </summary>
/// <remarks>
/// It is not neutral. What loses records is rare at random, so the twin makes it happen at the moment it does harm:
/// a record changes on a page just read, and a change shows up right after its window was read. It stays fair by one
/// rule: a record is struck once, in the first window that lists it. Settings that are right read it again in a later
/// window; if that one were struck too, no setting would be right. Every change goes through <see cref="MoveUp"/>, which
/// keeps the rule: a slow machine or a slow answer leaves time for any change to move the pages of a reader.
/// </remarks>
internal sealed partial class Twin
{
    /// <summary>What the twin allows, and what a rate budget of the recipe is declared with.</summary>
    public const int RequestsPerSecond = 5;
    public const int Burst = 10;

    /// <summary>Where a record says which of its versions it is, for the judge; the destination does not look at it.</summary>
    public const string VersionField = "rehearsal_version";

    private const int LoweredRequestsPerSecond = 2;
    private const int LargestPage = 50;
    private const double RecordsPerPeriod = 1.3 * LargestPage;
    private const double FailedShare = 0.01;
    private const double SlowShare = 0.001;
    private const int ShortBy = 10;
    private const string StartHeader = "Rehearsal-Window-Start";
    private const string EndHeader = "Rehearsal-Window-End";

    /// <summary>What the twin adds to the URL of the next page, for an API that writes that URL itself.</summary>
    private const string AfterParam = "rehearsal_after";

    /// <summary>Of a list that is read whole on each run, one step in this many makes a new record: it must not outgrow a run.</summary>
    private const int StepsPerNewRecord = 10;
    private static readonly TimeSpan Slowness = TimeSpan.FromSeconds(45);

    /// <summary>How long the world stands still for a client that is between two pages; a client gone for longer has failed.</summary>
    private static readonly TimeSpan BetweenPages = TimeSpan.FromSeconds(10);

    /// <summary>How many records of a page change while the process that holds it is frozen.</summary>
    public const int Outdated = 8;

    /// <summary>Of the runs of a list that is read whole, one in so many finds records deleted, comes incomplete, or misses a record that comes back later.</summary>
    private const int RunsPerDeletion = 4;
    private const int RunsPerShortList = 12;
    private const int RunsPerAbsence = 10;

    /// <summary>The runs an API that lost its data for a while answers with an empty list.</summary>
    private static readonly Range EmptyRuns = 40..46;

    private readonly HttpRecipe _recipe;
    private readonly RehearsalSettings _settings;
    private readonly RehearsalClock _clock;
    private readonly Trouble _trouble;
    private readonly DateTimeOffset _ends;
    private readonly TimeSpan _step;
    private readonly TimeSpan _lateBy;
    private readonly Random _world;
    private readonly Random _luck;
    private readonly Lock _gate = new();
    private readonly TwinRecords _records = new();
    private readonly HashSet<(int Index, int Version)> _listed = [];
    private readonly Dictionary<Reading, HashSet<int>> _firstListed = [];

    /// <summary>Where a record was when its page was read, for a cursor made of the last record: it goes on from there, even if the record has changed since.</summary>
    private readonly Dictionary<(DateTimeOffset From, DateTimeOffset To, string Cursor), DateTimeOffset> _places = [];

    /// <summary>For a list read by change time: the times of the last page of each window, between which its next page starts.</summary>
    private readonly Dictionary<Reading, (DateTimeOffset First, DateTimeOffset Last)> _pages = [];

    /// <summary>The windows that are being read by number, and how many records of each the reader has behind it.</summary>
    private readonly Dictionary<Reading, int> _reading = [];
    private int _runs;
    private int _movedInRun;
    private Shortness _short;
    private int _deletions;
    private int _shortLists;
    private int _absences;
    private int _steps;
    private DateTimeOffset _nextStep;
    private DateTimeOffset _answered;
    private DateTimeOffset _standsUntil;
    private int _movedPages;
    private int _lateChanges;
    private DateTimeOffset _refilled;
    private double _tokens = Burst;
    private int _dropped;

    public Twin(HttpRecipe recipe, RehearsalSettings settings, RehearsalClock clock, int seed, Trouble trouble = Trouble.All)
    {
        (_recipe, _settings, _clock, _trouble) = (recipe, settings, clock, trouble);
        _world = new Random(seed);
        _luck = new Random(seed + 1);
        _lateBy = TimeSpan.FromSeconds(recipe.Window?.LateBy ?? 0);
        _step = settings.Every / RecordsPerPeriod;

        var now = clock.GetUtcNow();
        for (var n = 0; n < settings.HistoryRecords; n++)
            _records.Add(now - settings.Horizon + settings.Horizon * n / settings.HistoryRecords);

        _nextStep = now + _step;
        _refilled = now;
        _ends = now + settings.Period;
    }

    /// <summary>When the API is out of reach.</summary>
    public List<(DateTimeOffset From, DateTimeOffset To)> Outages { get; } = [];

    /// <summary>When the API has lost sight of its data: every list is empty, with a 200.</summary>
    public List<(DateTimeOffset From, DateTimeOffset To)> Blind { get; } = [];

    /// <summary>Until when the API answers with an empty list for a window that ends no later than a moment.</summary>
    public (DateTimeOffset Until, DateTimeOffset WindowsTo)? BlindToHistory { get; set; }

    /// <summary>When the API allows less than it says.</summary>
    public List<(DateTimeOffset From, DateTimeOffset To)> Lowered { get; } = [];

    /// <summary>Why the twin cannot stand in for this recipe's API, or <c>null</c> when it can.</summary>
    public static string? CannotRehearse(HttpRecipe recipe) =>
        recipe.Window?.Format == WindowFormat.Date && RecipeWindow.Of(recipe).Exists ? "its window is written as dates without a time" : null;

    /// <summary>
    /// The recipe as it is rehearsed: with pages small enough for a period of a few of them, its window in two headers
    /// the twin reads, one host instead of one per owner, and no credential.
    /// </summary>
    public static HttpRecipe Rehearsed(HttpRecipe recipe)
    {
        var window = RecipeWindow.Of(recipe);
        var headers = new Dictionary<string, string>(recipe.Request.Headers);
        if (window.HasStart)
            headers[StartHeader] = "{{window.start}}";

        if (window.HasEnd)
            headers[EndHeader] = "{{window.end}}";

        return recipe with
        {
            Auth = null,
            Request = recipe.Request with
            {
                Headers = headers,
                Url = recipe.Request.Hosts is null ? recipe.Request.Url : Host().Replace(recipe.Request.Url, "$1api.example.com", 1),
                Hosts = null
            },
            Pagination = recipe.Pagination is { Size: > LargestPage } paging ? paging with { Size = LargestPage } : recipe.Pagination
        };
    }

    /// <summary>The answer, and the records on its page.</summary>
    public async Task<(HttpResponseMessage Response, IReadOnlyList<TwinRecord> Page)> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        TimeSpan travel;
        lock (_gate)
            travel = TimeSpan.FromMilliseconds(40 + _luck.Next(120)) + (_luck.NextDouble() < SlowShare && _trouble.HasFlag(Trouble.Interruptions) ? Slowness : TimeSpan.Zero);

        await Task.Delay(travel, _clock, cancellationToken);
        var answer = Answer(request);
        await Task.Delay(travel, _clock, cancellationToken);
        return answer;
    }

    /// <summary>Changes some records of a page a process holds, so that what it holds is old when it goes on.</summary>
    public void Outdate(IReadOnlyList<TwinRecord> page)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var record in page.Where(record => MoveUp(record, now)).Take(Outdated).ToList())
                _records.Strike(record);
        }
    }

    /// <summary>What a perfect copy holds at the end, how often records changed on the way, and what the twin did to its reader.</summary>
    public (IReadOnlyList<TwinRecord> Records, int Changes, Hazards Hazards) End()
    {
        lock (_gate)
        {
            _standsUntil = default;
            LiveUntil(_clock.GetUtcNow());
            return (_records.Truth, _records.Changes, new Hazards
            {
                MovedPages = _movedPages, LateChanges = _lateChanges, Deletions = _deletions, ShortLists = _shortLists, Absences = _absences
            });
        }
    }

    private (HttpResponseMessage Response, IReadOnlyList<TwinRecord> Page) Answer(HttpRequestMessage request)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            LiveUntil(now);
            if (Outages.Exists(outage => outage.From <= now && now < outage.To))
            {
                // An outage has two faces: a gateway that answers for the API, and nothing that answers.
                return ++_dropped % 2 == 0 ? (new HttpResponseMessage(HttpStatusCode.BadGateway), []) : throw new HttpRequestException(HttpRequestError.ConnectionError);
            }

            if (!Admits(now))
            {
                var wait = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                wait.Headers.TryAddWithoutValidation("Retry-After", "1");
                return (wait, []);
            }

            return _luck.NextDouble() < FailedShare && _trouble.HasFlag(Trouble.Interruptions) ? (new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), []) : Page(request, now);
        }
    }

    private (HttpResponseMessage Response, IReadOnlyList<TwinRecord> Page) Page(HttpRequestMessage request, DateTimeOffset now)
    {
        // Without a start or an end, the list is open on that side.
        var from = Time(request, StartHeader) ?? DateTimeOffset.MinValue;
        var to = Time(request, EndHeader) ?? DateTimeOffset.MaxValue;
        var paging = _recipe.Pagination;
        var size = paging is null ? int.MaxValue - 1 : paging.Size ?? LargestPage;
        var byLink = paging?.Type is PaginationType.NextUrl or PaginationType.LinkHeader;
        var place = paging is null ? null : byLink ? Parameter(request.RequestUri!, AfterParam) : Sent(request, paging.Param);
        var skip = paging?.Type switch
        {
            PaginationType.Page when place is not null => (int.Parse(place, CultureInfo.InvariantCulture) - (paging.Start ?? 1)) * size,
            PaginationType.Offset when place is not null => int.Parse(place, CultureInfo.InvariantCulture) - (paging.Start ?? 0),
            _ => 0
        };

        var byCursor = byLink || paging?.Type == PaginationType.Cursor;
        if (!_settings.HasWindow && skip == 0 && !(byCursor && place is not null))
            BeginRun(now);

        var window = new Reading(from, to, _runs);
        var byTime = paging?.Type == PaginationType.ChangeTime;
        if (byTime)
            window = Continued(window);

        if (byCursor && place is not null)
            from = (paging!.FromLastRecord is null ? Marked(place) : _places[(window.From, window.To, place)]).AddTicks(1);

        var first = FirstListed(window, now);
        var records = _records.Find(from, to, skip, size + 1, now);
        if (_short == Shortness.Empty)
            records.Clear();
        else if (_short == Shortness.FirstPage && records.Count > size)
            records.RemoveAt(size);
        else if (_short == Shortness.LastRecords && records.Count is > ShortBy and <= LargestPage)
            records.RemoveRange(records.Count - ShortBy, ShortBy);

        if (records.Count > 0 && (Blind.Exists(spell => spell.From <= now && now < spell.To) || BlindToHistory is { } history && now < history.Until && to <= history.WindowsTo))
        {
            records.Clear();
            _shortLists++;
        }

        var next = records.Count > size ? records[^1] : null;
        var more = next is not null;
        if (more)
            records.RemoveAt(size);

        var list = new JsonArray([.. records.Select(Written)]);
        JsonNode answer = list;
        if (_recipe.Records is { } records_ && records_ != "$")
        {
            var root = new JsonObject();
            Put(root, records_, list);
            if (paging?.HasMore is { } hasMore)
                Put(root, hasMore, more);
            if (paging is { Type: PaginationType.Cursor, From: { } cursor })
                Put(root, cursor, more ? Mark(records[^1]) : null);
            if (paging is { Type: PaginationType.NextUrl, From: { } link })
                Put(root, link, more ? NextUrl(request.RequestUri!, records[^1]) : null);
            answer = root;
        }

        if (byTime && more)
            _pages[window] = (records[0].ChangedAt, records[^1].ChangedAt);
        else
            _pages.Remove(window);

        if (paging is { Type: PaginationType.Cursor, FromLastRecord: { } property } && records.Count > 0)
            _places[(window.From, window.To, list[^1]![property]!.ToString())] = records[^1].ChangedAt;

        if (more && paging?.Type is PaginationType.Page or PaginationType.Offset)
            _reading[window] = skip + records.Count;
        else
            _reading.Remove(window);

        // Nothing tells some recipes which page is the last, so they ask on until one is empty.
        var asksOn = paging is { Type: PaginationType.Page, Size: null } or { Type: PaginationType.Cursor, FromLastRecord: not null, HasMore: null } && records.Count > 0;

        _answered = now;
        _standsUntil = more || asksOn ? now + BetweenPages : default;
        if (next is not null && _trouble.HasFlag(Trouble.MovedPages))
            MovePages(records, next, first, now);
        else if (next is null && !asksOn && _trouble.HasFlag(Trouble.LateChanges))
            ChangeLate(to, now);

        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
        if (more && paging?.Type == PaginationType.LinkHeader)
            response.Headers.TryAddWithoutValidation("Link", $"<{NextUrl(request.RequestUri!, records[^1])}>; rel=\"next\"");

        return (response, records);
    }

    /// <summary>A list that is read whole is asked for from its first page, and what is meant for this reading of it happens.</summary>
    private void BeginRun(DateTimeOffset now)
    {
        _runs++;
        _short = Shortness.None;

        // Time for a table to see the last deletion in enough runs before the world ends.
        if (now >= _ends - TimeSpan.FromHours(1) - 6 * _settings.Every)
            return;

        if (_trouble.HasFlag(Trouble.Deletions) && _runs % RunsPerDeletion == 0 && _records.Any(_world) is { } deleted)
        {
            _records.Delete(deleted);
            _deletions++;
        }

        if (_trouble.HasFlag(Trouble.Absences) && _runs % RunsPerAbsence == 5 && _records.Any(_world) is { } absent)
        {
            _records.Hide(absent, now + 1.5 * _settings.Every);
            _absences++;
        }

        if (!_trouble.HasFlag(Trouble.ShortLists))
            return;

        if (_runs >= EmptyRuns.Start.Value && _runs < EmptyRuns.End.Value)
            _short = Shortness.Empty;
        else if (_runs % RunsPerShortList == 7)
            _short = (Shortness)(1 + _shortLists % 3);

        _shortLists += _short == Shortness.None ? 0 : 1;
    }

    /// <summary>The ids of the records deleted so far.</summary>
    public HashSet<string> Deleted()
    {
        lock (_gate)
            return _records.Deleted;
    }

    /// <summary>The window whose last page this request goes on from, or else the request's own: by change time, each page has a start of its own.</summary>
    private Reading Continued(Reading request)
    {
        foreach (var (window, (first, last)) in _pages)
        {
            if (window.To == request.To && first <= request.From && request.From < last)
                return window;
        }

        return request;
    }

    /// <summary>A place in the list that no change moves: right after this record, where it is now.</summary>
    private static string Mark(TwinRecord record) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(record.ChangedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)));

    private static DateTimeOffset Marked(string place) =>
        new(long.Parse(Encoding.UTF8.GetString(Base64Url.DecodeFromChars(place)), CultureInfo.InvariantCulture), TimeSpan.Zero);

    /// <summary>The URL of the page after this one: the same request, with the place to go on from.</summary>
    private static string NextUrl(Uri request, TwinRecord last)
    {
        var kept = request.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Where(pair => !pair.StartsWith(AfterParam + "=", StringComparison.Ordinal));
        return $"{request.GetLeftPart(UriPartial.Path)}?{string.Join('&', kept.Append($"{AfterParam}={Mark(last)}"))}";
    }

    /// <summary>A paging value where the recipe sends it: in the query, or at a place in the body.</summary>
    private static string? Sent(HttpRequestMessage request, string? param)
    {
        if (param?.StartsWith("$.", StringComparison.Ordinal) != true)
            return Parameter(request.RequestUri!, param);

        var at = JsonNode.Parse(request.Content!.ReadAsStream());
        foreach (var name in param.Split('.')[1..])
            at = (at as JsonObject)?[name];

        return at?.ToString();
    }

    private static string? Parameter(Uri url, string? name) => url.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
        .Where(pair => Uri.UnescapeDataString(pair[0]) == name).Select(pair => Uri.UnescapeDataString(pair[^1])).FirstOrDefault();

    /// <summary>The records no window before this one has listed.</summary>
    private HashSet<int> FirstListed(Reading window, DateTimeOffset now)
    {
        if (!_firstListed.TryGetValue(window, out var first))
        {
            first = [.. _records.Find(window.From, window.To, 0, int.MaxValue, now).Where(record => _listed.Add((record.Index, record.Version))).Select(record => record.Index)];
            _firstListed.Add(window, first);
        }

        return first;
    }

    /// <summary>
    /// Changes a record of the page just read. The list behind it moves up by one, so a client that asks for the next
    /// page by its number never sees <paramref name="next"/>, unless a later window lists it again.
    /// </summary>
    private void MovePages(List<TwinRecord> page, TwinRecord next, HashSet<int> first, DateTimeOffset now)
    {
        if (!first.Remove(next.Index) || _records.IsStruck(next) || now >= _ends)
            return;

        // A struck record changes no more. A list this short would soon stand still if every page of every run struck one.
        if (!_settings.HasWindow && _movedInRun == _runs)
            return;

        var from = _world.Next(page.Count);
        for (var n = 0; n < page.Count; n++)
        {
            if (!MoveUp(page[(from + n) % page.Count], now))
                continue;

            _records.Strike(next);
            _movedPages++;
            _movedInRun = _runs;
            return;
        }
    }

    /// <summary>
    /// Changes a record at once. It leaves its place, so whoever reads a window by number and has it behind them skips the
    /// record they would have read next. That one is struck by it; if it had been struck before, nothing changes.
    /// </summary>
    private bool MoveUp(TwinRecord record, DateTimeOffset at)
    {
        var skipped = new List<TwinRecord>();
        foreach (var ((from, to, _), read) in _reading)
        {
            if (record.ChangedAt < from || record.ChangedAt >= to)
                continue;

            if (_records.Find(from, to, read, 1, _clock.GetUtcNow()) is not [var next] || record.ChangedAt >= next.ChangedAt)
                continue;

            if (_records.IsStruck(next))
                return false;

            skipped.Add(next);
        }

        if (!_records.Change(record, at))
            return false;

        skipped.ForEach(next => _records.Strike(next));
        return true;
    }

    /// <summary>
    /// The window has just been read to its end. A record made and a record changed inside it, as long ago as the API
    /// says a change can take to show up, show up now.
    /// </summary>
    private void ChangeLate(DateTimeOffset to, DateTimeOffset now)
    {
        var margin = TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(1).Ticks, _lateBy.Ticks / 4));
        var made = now - _lateBy + margin;
        if (_lateBy == TimeSpan.Zero || made >= to || now >= _ends)
            return;

        _records.AddLate(made, now + margin);

        // Of a record no window being read has: its old place empties only when the change shows, under whoever reads then.
        _lateChanges += _records.ChangeLate(made, now + margin, made - _settings.Overlap - 2 * _settings.Every, _world) ? 2 : 1;
    }

    private JsonNode Written(TwinRecord record)
    {
        var written = new JsonObject { [VersionField] = record.Version };
        Put(written, _settings.KeyedBy, record.Id);
        Put(written, _settings.VersionedBy ?? RehearsalSettings.DefaultVersion, record.ChangedAt.ToString("O", CultureInfo.InvariantCulture));
        if (_recipe.Pagination?.FromLastRecord is { } property && !written.ContainsKey(property))
            written[property] = _recipe.Pagination.Type == PaginationType.ChangeTime ? record.ChangedAt.ToString("O", CultureInfo.InvariantCulture) : record.Id;

        return written;
    }

    /// <summary>Lets the records change as they did since the last look: one new record and one change at each step.</summary>
    private void LiveUntil(DateTimeOffset now)
    {
        // A client that is between two pages meets the hazard meant for it and no other.
        if (now < _standsUntil)
            return;

        for (; _nextStep <= now && _nextStep < _ends; _nextStep += _step)
        {
            // What waited for a client happens after the last answer, which did not show it.
            var at = _nextStep > _answered ? _nextStep : _answered;
            if (_settings.HasWindow || _steps++ % StepsPerNewRecord == 0)
                _records.Add(at);

            if (_records.Any(_world) is { } record)
                MoveUp(record, at);
        }
    }

    private bool Admits(DateTimeOffset now)
    {
        var rate = Lowered.Exists(spell => spell.From <= now && now < spell.To) ? LoweredRequestsPerSecond : RequestsPerSecond;
        _tokens = Math.Min(Burst, _tokens + (now - _refilled).TotalSeconds * rate);
        _refilled = now;
        if (_tokens < 1)
            return false;

        _tokens--;
        return true;
    }

    private DateTimeOffset? Time(HttpRequestMessage request, string header) =>
        request.Headers.TryGetValues(header, out var values) ? Time(values.First()) : null;

    private DateTimeOffset Time(string text) => _recipe.Window?.Format switch
    {
        WindowFormat.Unix => DateTimeOffset.FromUnixTimeSeconds(long.Parse(text, CultureInfo.InvariantCulture)),
        WindowFormat.UnixMilliseconds => DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(text, CultureInfo.InvariantCulture)),
        _ => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
    };

    /// <summary>Writes a value where a record path such as <c>$.paging.next</c> reads it.</summary>
    private static void Put(JsonObject root, string path, JsonNode? value)
    {
        var names = path.Split('.')[1..];
        var at = root;
        foreach (var name in names[..^1])
            at = (JsonObject)(at[name] ??= new JsonObject());

        at[names[^1]] = value;
    }

    [GeneratedRegex("^(https?://)[^/?#]+")]
    private static partial Regex Host();

    /// <summary>What is missing from a list that comes incomplete.</summary>
    private enum Shortness
    {
        None,
        Empty,
        FirstPage,
        LastRecords
    }

    /// <summary>One reading of the list: a window, or one run of a recipe that has none.</summary>
    private readonly record struct Reading(DateTimeOffset From, DateTimeOffset To, int Run);
}

/// <summary>The network of one rehearsed process: it leads to the twin only, and to nothing once the process is dead.</summary>
internal sealed class TwinNetwork(Twin twin, ProcessClock process, RehearsalClock clock) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var (response, page) = process.IsDead ? default : await twin.AnswerAsync(request, cancellationToken);
        if (page is { Count: >= Twin.Outdated } && process.PageArrived() is { } frozen)
        {
            twin.Outdate(page);
            await Task.Delay(frozen, clock, CancellationToken.None);
        }

        // Nothing of a dead process goes on, so its request never ends.
        if (response is null || process.IsDead)
            await Task.Delay(Timeout.Infinite, CancellationToken.None);

        return response!;
    }
}
