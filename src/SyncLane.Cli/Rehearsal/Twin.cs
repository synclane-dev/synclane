using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// A local twin of the API a recipe describes. It reads the window and the page the way the recipe sends them, puts the
/// records where the recipe looks for them, and its records go on changing between two requests. It checks no
/// credential, and what the recipe does not say about the API it cannot know.
/// </summary>
/// <remarks>
/// It is not neutral. What loses records is rare at random, so the twin makes it happen at the moment it does harm:
/// a record changes on a page just read, and a change shows up right after its window was read. It stays fair by one
/// rule: a record is struck once, in the first window that lists it. Settings that are right read it again in a later
/// window; if that one were struck too, no setting would be right. Every change goes through <see cref="MoveUp"/>, which
/// keeps the rule: a slow machine or a slow answer leaves time for any change to move the pages of a reader.
/// </remarks>
internal sealed class Twin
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
    private const string WindowStart = "{{window.start}}";
    private const string WindowEnd = "{{window.end}}";
    private static readonly TimeSpan Slowness = TimeSpan.FromSeconds(45);

    /// <summary>How long the world stands still for a client that is between two pages; a client gone for longer has failed.</summary>
    private static readonly TimeSpan BetweenPages = TimeSpan.FromSeconds(10);

    /// <summary>How many records of a page change while the process that holds it is frozen.</summary>
    public const int Outdated = 8;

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
    private readonly string _startParam;
    private readonly string _endParam;
    private readonly HashSet<(int Index, int Version)> _listed = [];
    private readonly Dictionary<(DateTimeOffset From, DateTimeOffset To), HashSet<int>> _firstListed = [];

    /// <summary>The windows that are being read by number, and how many records of each the reader has behind it.</summary>
    private readonly Dictionary<(DateTimeOffset From, DateTimeOffset To), int> _reading = [];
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
        _startParam = Param(recipe, WindowStart)!;
        _endParam = Param(recipe, WindowEnd)!;
        _lateBy = TimeSpan.FromSeconds(recipe.Window?.LateBy ?? 0);
        _step = settings.Every / RecordsPerPeriod;

        var now = clock.GetUtcNow();
        for (var n = 0; n < RehearsalSettings.HistoryRecords; n++)
            _records.Add(now - settings.Horizon + settings.Horizon * n / RehearsalSettings.HistoryRecords);

        _nextStep = now + _step;
        _refilled = now;
        _ends = now + settings.Period;
    }

    /// <summary>When the API is out of reach.</summary>
    public List<(DateTimeOffset From, DateTimeOffset To)> Outages { get; } = [];

    /// <summary>When the API allows less than it says.</summary>
    public List<(DateTimeOffset From, DateTimeOffset To)> Lowered { get; } = [];

    /// <summary>Why the twin cannot stand in for this recipe's API, or <c>null</c> when it can.</summary>
    public static string? CannotRehearse(HttpRecipe recipe)
    {
        if (Param(recipe, WindowStart) is null || Param(recipe, WindowEnd) is null)
            return "its window is not two query parameters that hold {{window.start}} and {{window.end}}";

        if (recipe.Window?.Format == WindowFormat.Date)
            return "its window is written as dates without a time";

        return recipe.Pagination switch
        {
            null or { Type: PaginationType.Page or PaginationType.Offset } or { Type: PaginationType.Cursor, From: not null } => null,
            { Type: PaginationType.Cursor } => "its cursor is taken from the last record",
            _ => "its next page is a URL in the answer"
        };
    }

    /// <summary>The recipe as it is rehearsed: with pages small enough for a period of a few of them, and no credential.</summary>
    public static HttpRecipe Rehearsed(HttpRecipe recipe) => recipe with
    {
        Auth = null,
        Pagination = recipe.Pagination is { Size: > LargestPage } paging ? paging with { Size = LargestPage } : recipe.Pagination
    };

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
            return (_records.Truth, _records.Changes, new Hazards { MovedPages = _movedPages, LateChanges = _lateChanges });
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
        var query = request.RequestUri!.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[^1]), StringComparer.Ordinal);
        var from = Time(query[_startParam]);
        var to = Time(query[_endParam]);
        var window = (from, to);
        var paging = _recipe.Pagination;
        var size = paging is null ? int.MaxValue - 1 : paging.Size ?? LargestPage;
        var skip = 0;
        if (paging?.Param is { } param && query.TryGetValue(param, out var place))
        {
            if (paging.Type == PaginationType.Cursor)
                from = new DateTimeOffset(long.Parse(Encoding.UTF8.GetString(Base64Url.DecodeFromChars(place)), CultureInfo.InvariantCulture) + 1, TimeSpan.Zero);
            else if (paging.Type == PaginationType.Page)
                skip = (int.Parse(place, CultureInfo.InvariantCulture) - (paging.Start ?? 1)) * size;
            else
                skip = int.Parse(place, CultureInfo.InvariantCulture) - (paging.Start ?? 0);
        }

        var first = FirstListed(window, now);
        var records = _records.Find(from, to, skip, size + 1, now);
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
                Put(root, cursor, more ? Base64Url.EncodeToString(Encoding.UTF8.GetBytes(records[^1].ChangedAt.UtcTicks.ToString(CultureInfo.InvariantCulture))) : null);
            answer = root;
        }

        if (more && paging?.Type is PaginationType.Page or PaginationType.Offset)
            _reading[window] = skip + records.Count;
        else
            _reading.Remove(window);

        _answered = now;
        _standsUntil = more ? now + BetweenPages : default;
        if (next is not null && _trouble.HasFlag(Trouble.MovedPages))
            MovePages(records, next, first, now);
        else if (next is null && _trouble.HasFlag(Trouble.LateChanges))
            ChangeLate(to, now);

        return (new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") }, records);
    }

    /// <summary>The records no window before this one has listed.</summary>
    private HashSet<int> FirstListed((DateTimeOffset From, DateTimeOffset To) window, DateTimeOffset now)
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

        var from = _world.Next(page.Count);
        for (var n = 0; n < page.Count; n++)
        {
            if (!MoveUp(page[(from + n) % page.Count], now))
                continue;

            _records.Strike(next);
            _movedPages++;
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
        foreach (var ((from, to), read) in _reading)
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

    private DateTimeOffset Time(string text) => _recipe.Window?.Format switch
    {
        WindowFormat.Unix => DateTimeOffset.FromUnixTimeSeconds(long.Parse(text, CultureInfo.InvariantCulture)),
        WindowFormat.UnixMilliseconds => DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(text, CultureInfo.InvariantCulture)),
        _ => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
    };

    private static string? Param(HttpRecipe recipe, string placeholder) =>
        recipe.Request.Query.Where(pair => pair.Value == placeholder).Select(pair => pair.Key).FirstOrDefault();

    /// <summary>Writes a value where a record path such as <c>$.paging.next</c> reads it.</summary>
    private static void Put(JsonObject root, string path, JsonNode? value)
    {
        var names = path.Split('.')[1..];
        var at = root;
        foreach (var name in names[..^1])
            at = (JsonObject)(at[name] ??= new JsonObject());

        at[names[^1]] = value;
    }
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
