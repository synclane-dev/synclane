using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace SyncLane.Http;

/// <summary>
/// Runs a job from its recipe: builds the request, authenticates it, sends it, finds the records and hands them to the
/// recipe's sink. Declare job types with it, for example <c>queue.Windowed&lt;HttpRecipeHandler&gt;("orders", ...)</c>,
/// and register their recipes with <c>AddSyncLaneHttp</c>.
/// </summary>
/// <remarks>
/// With a rate budget, every request first waits for a token, and the headers the recipe names tell the budget how many
/// requests are left. How answers become job outcomes: 2xx is a page; 429 waits, honouring <c>Retry-After</c>, or the
/// recipe's reset header without one, and with a budget pauses it for everyone on the key and costs the job no
/// attempt; a 403 with <c>Retry-After</c>,
/// or whose remaining header says zero, is the same "slow down"; 401 renews an OAuth 2.0 token once, and otherwise
/// abandons the job, as any other 403 does, because retrying with the same credentials cannot help;
/// 408, 500, 502, 503 and 504 are sent again in the page, after one and five seconds or a <c>Retry-After</c> of up to
/// 30 seconds, and then, like other 5xx, timeouts, network errors and broken JSON, retry with the queue's growing delay;
/// redirects and other 4xx abandon. No message ever contains a response body, a header value, a credential or a URL.
/// </remarks>
public sealed class HttpRecipeHandler : IJobHandler
{
    private static readonly TimeSpan MinResetWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestWaitInPage = TimeSpan.FromSeconds(30);

    private readonly RecipeRegistry _recipes;
    private readonly HttpClient _client;
    private readonly IServiceProvider _services;
    private readonly HttpSourceOptions _options;
    private readonly TimeProvider _time;

    internal HttpRecipeHandler(RecipeRegistry recipes, HttpClient client, IServiceProvider services, HttpSourceOptions options, TimeProvider time)
    {
        _recipes = recipes;
        _client = client;
        _services = services;
        _options = options;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<JobPage> RunPageAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        if (!_recipes.TryGet(job.Type, out var binding))
            throw new JobAbandonedException(HttpErrors.RecipeMissing(job.Queue, job.Type).ToString());

        var recipe = binding.Recipe;

        // A page saves its cursor and makes the attempt count one again, so a count above one with a cursor means the
        // attempt that saved it failed or died afterwards.
        var paginator = recipe.PaginatorFor(job);
        var cursor = paginator.Resume(job.Cursor, failedBefore: job.AttemptCount > 1);
        var pageRequest = paginator.Request(cursor, _options.MaxPagesPerJob);
        if (!pageRequest.Succeeded)
            throw new JobAbandonedException(string.Join("; ", pageRequest.Errors));

        var auth = recipe.Auth is { } scheme ? await AuthenticateAsync(recipe, scheme, job, cancellationToken) : null;
        Budget? budget = null;
        if (recipe.Rate is { } rate)
        {
            var key = rate.KeyOf(job, recipe.Name);
            if (!key.Succeeded)
                throw new JobAbandonedException(string.Join("; ", key.Errors));

            budget = new Budget(_services.GetRequiredService<RateBudgets>(), rate.Budget, key.Value!, rate.Headers);
        }
        var asked = _time.GetUtcNow();
        using var answer = await FetchAsync(recipe, job, pageRequest.Value, auth, budget, cancellationToken);
        if (answer is null)
            return new JobPage(paginator.NextAfterRefusal(cursor), 0);

        var records = recipe.Records.Find(answer.Document.RootElement, recipe.Name);
        if (!records.Succeeded)
        {
            // Past the end, some APIs leave the list out instead of sending an empty one.
            return pageRequest.Value.MayBePastEnd
                ? new JobPage(paginator.NextAfterRefusal(cursor), 0)
                : throw new SyncLaneException(records.Errors);
        }

        // The next cursor is worked out before the sink runs, so a pagination that cannot go on writes nothing.
        var next = paginator.Next(cursor, new PageAnswer(answer.Document.RootElement, records.Value, answer.Links, answer.Url)
        {
            WindowStart = job.WindowStart,
            WindowEnd = job.WindowEnd
        });
        if (!next.Succeeded)
            throw new JobAbandonedException(string.Join("; ", next.Errors));

        var page = new RecordPage(job, recipe.Name, records.Value) { AskedAt = asked, IsLast = next.Value is null, ByPlace = PagePlaces.Has(recipe.Recipe, cursor) };

        // Without an end the list also holds what changed just now, which no window has read yet and is not missing.
        if (job.IsVerification && recipe.EndsWindow && binding.Postgres is { } postgres)
        {
            var (missing, outdated) = await _services.GetRequiredService<PostgresSinks>().For(postgres).WriteCountingAsync(page, cancellationToken);
            return new JobPage(next.Value, page.Count) { Missing = missing, Outdated = outdated };
        }

        await WriteAsync(binding, page, cancellationToken);

        return new JobPage(next.Value, page.Count);
    }

    /// <summary>The owner's credential for this page, or an abandoned job when the store has none.</summary>
    private async Task<AuthContext> AuthenticateAsync(CompiledRecipe recipe, RecipeAuth scheme, Job job, CancellationToken cancellationToken)
    {
        var store = _services.GetRequiredService<ICredentialStore>();
        var key = new CredentialKey(job.Owner, scheme.Credential);
        var credential = await store.GetAsync(key, cancellationToken)
            ?? throw new JobAbandonedException(HttpErrors.CredentialMissing(recipe.Name, scheme.Credential).ToString());

        return new AuthContext(key, credential, store, _services);
    }

    /// <summary>
    /// Sends the page's request and returns its answer, or throws the exception that gives the right outcome. An answer
    /// that is usually gone a moment later is tried again here: failing the attempt instead would hold the owner's data
    /// back by the queue's retry delay, fifteen seconds at first, for one 503 in a hundred. <c>null</c> means the API
    /// refused a page that may lie past the last one.
    /// </summary>
    private async Task<Answer?> FetchAsync(
        CompiledRecipe recipe, Job job, PageRequest page, AuthContext? auth, Budget? budget, CancellationToken cancellationToken)
    {
        // Sequential: a retry follows the try before it.
        for (var tried = 0; ; tried++)
        {
            try
            {
                return await FetchOnceAsync(recipe, job, page, auth, budget, cancellationToken);
            }
            catch (RefusedPage refused)
            {
                if (page.MayBePastEnd)
                    return null;

                throw refused.Failure;
            }
            catch (PassingFailure passing)
            {
                if (tried >= _options.Pauses.Length || passing.Asked > LongestWaitInPage)
                    throw passing.Failure;

                await Task.Delay(passing.Asked ?? Jitter(_options.Pauses[tried]), _time, cancellationToken);
            }
        }
    }

    /// <summary>
    /// One try of <see cref="FetchAsync"/>. A token the API rejects with 401 is renewed and the request sent once more,
    /// unless the token was fetched just now.
    /// </summary>
    private async Task<Answer> FetchOnceAsync(
        CompiledRecipe recipe, Job job, PageRequest page, AuthContext? auth, Budget? budget, CancellationToken cancellationToken)
    {
        var (first, stamp) = await PrepareAsync(recipe, job, page, auth, rejected: null, cancellationToken);
        using (first)
        {
            var renewable = recipe.Auth is { Renews: true } && !stamp.Fresh;
            if (await SendAsync(recipe, first, renewable, budget, cancellationToken) is { } answer)
                return answer;
        }

        var (second, _) = await PrepareAsync(recipe, job, page, auth, stamp.Token, cancellationToken);
        using (second)
            return await SendAsync(recipe, second, renewable: false, budget, cancellationToken) ?? throw new UnreachableException();
    }

    /// <summary>The request for the page, with its credential.</summary>
    private async Task<(HttpRequestMessage Request, AuthStamp Stamp)> PrepareAsync(
        CompiledRecipe recipe, Job job, PageRequest page, AuthContext? auth, string? rejected, CancellationToken cancellationToken)
    {
        var rendered = RequestRenderer.Render(recipe, job, page);
        if (!rendered.Succeeded)
            throw new JobAbandonedException(string.Join("; ", rendered.Errors));

        var request = rendered.Value!;
        if (!request.Headers.Contains("User-Agent"))
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);

        if (auth is null)
            return (request, AuthStamp.None);

        try
        {
            return (request, await recipe.Auth!.ApplyAsync(request, auth, rejected, cancellationToken));
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends one request, after its budget gives a token. <c>null</c> means a 401 that <paramref name="renewable"/>
    /// allows to try again.
    /// </summary>
    private async Task<Answer?> SendAsync(
        CompiledRecipe recipe, HttpRequestMessage request, bool renewable, Budget? budget, CancellationToken cancellationToken)
    {
        var permit = budget is null ? null : await budget.Budgets.WaitAsync(budget.Name, budget.Key, cancellationToken);

        using var timeout = new CancellationTokenSource(_options.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (renewable && response.StatusCode == HttpStatusCode.Unauthorized)
                return null;

            var reading = budget?.Headers?.Read(response, _time.GetUtcNow(), _options.MaxRetryAfter) ?? default;
            if (IsThrottle(response, reading))
                throw await SlowDownAsync(recipe, response, reading, budget, permit, cancellationToken);

            ThrowUnlessSuccess(response, recipe.Name, _time.GetUtcNow(), _options.MaxRetryAfter);

            if (permit is not null && reading.Remaining is { } remaining)
                await budget!.Budgets.ReportRemainingAsync(permit, remaining, reading.ResetsIn, cancellationToken);

            if (permit is not null && budget!.Headers?.ReadLimit(response) is { } reported)
                await budget.Budgets.ReportLimitAsync(permit, reported.Limit, reported.Per, cancellationToken);

            var links = response.Headers.TryGetValues("Link", out var values) ? values.ToArray() : [];
            var (document, tooLarge) = await JsonBody.ReadAsync(response.Content, _options.MaxResponseBytes, linked.Token);
            if (tooLarge)
                throw new JobAbandonedException(HttpErrors.ResponseTooLarge(recipe.Name, _options.MaxResponseBytes).ToString());

            return document is null
                ? throw new SyncLaneException(HttpErrors.ResponseNotJson(recipe.Name))
                : new Answer(document, links, request.RequestUri!);
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new SyncLaneException(HttpErrors.Timeout(recipe.Name, _options.Timeout), exception);
        }
        catch (HttpRequestException exception)
        {
            // The exception's own message may hold the URL, with a key in its query, or a proxy's credentials, and the
            // engine stores every message of the chain. Only the kind of failure is kept.
            throw new SyncLaneException(HttpErrors.Unreachable(recipe.Name, exception.HttpRequestError));
        }
    }

    private static void ThrowUnlessSuccess(HttpResponseMessage response, string recipe, DateTimeOffset now, TimeSpan maxRetryAfter)
    {
        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
            return;

        if (status is 408 or 500 or 502 or 503 or 504)
            throw new PassingFailure(new SyncLaneException(HttpErrors.ServerError(recipe, status)), RetryAfter.From(response, now, maxRetryAfter));

        if (status is 400 or 404 or 416 or 422)
            throw new RefusedPage(new JobAbandonedException(HttpErrors.RequestRejected(recipe, status).ToString()));

        throw status switch
        {
            401 or 403 => new JobAbandonedException(HttpErrors.Unauthorized(recipe, status).ToString()),
            408 or >= 500 => new SyncLaneException(HttpErrors.ServerError(recipe, status)),
            >= 300 and < 400 => new JobAbandonedException(HttpErrors.Redirected(recipe, status).ToString()),
            _ => (Exception)new JobAbandonedException(HttpErrors.RequestRejected(recipe, status).ToString())
        };
    }

    /// <summary>
    /// Whether an answer says "slow down": a 429, or a 403 that says when to come back or that nothing is left. Some APIs
    /// answer a spent limit with 403; without one of these signals a 403 still means the credentials are refused.
    /// </summary>
    private static bool IsThrottle(HttpResponseMessage response, RateReading reading) =>
        response.StatusCode == HttpStatusCode.TooManyRequests
        || (response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.RetryAfter is not null || reading.Remaining <= 0));

    /// <summary>
    /// What a "slow down" makes of the job. The wait is <c>Retry-After</c>, or else the reset the recipe's headers gave,
    /// at least a second, because a reset in whole seconds may have been rounded down.
    /// <list type="bullet">
    /// <item>With a budget, the whole budget pauses for everyone on the key, on every instance, and the job gives its
    /// slot back for the pause without using an attempt: the budget is what keeps the API safe, and pacing is not
    /// failing.</item>
    /// <item>Without one, nothing slows the next request down, so the attempt counts, and the queue's throttle delay
    /// applies when the API named no wait.</item>
    /// </list>
    /// </summary>
    private async Task<Exception> SlowDownAsync(
        CompiledRecipe recipe, HttpResponseMessage response, RateReading reading, Budget? budget, BudgetPermit? permit, CancellationToken cancellationToken)
    {
        var message = HttpErrors.Throttled(recipe.Name, (int)response.StatusCode).ToString();
        var asked = RetryAfter.From(response, _time.GetUtcNow(), _options.MaxRetryAfter)
            ?? (reading.ResetsIn is { } reset ? (reset > MinResetWait ? reset : MinResetWait) : null);

        if (budget is null || permit is null)
            return new JobThrottledException(message, asked);

        return new JobPostponedException(message, await budget.Budgets.ThrottledAsync(permit, asked, cancellationToken));
    }

    private static TimeSpan Jitter(TimeSpan pause) => pause * (0.8 + Random.Shared.NextDouble() * 0.4);

    /// <summary>An answer that is usually gone a moment later, and the wait it asked for. Never leaves the handler.</summary>
    private sealed class PassingFailure(SyncLaneException failure, TimeSpan? asked) : Exception
    {
        public SyncLaneException Failure { get; } = failure;

        public TimeSpan? Asked { get; } = asked;
    }

    /// <summary>An answer that says there is no such page, or that the request is wrong. Never leaves the handler.</summary>
    private sealed class RefusedPage(JobAbandonedException failure) : Exception
    {
        public JobAbandonedException Failure { get; } = failure;
    }

    /// <summary>The rate budget a page's requests draw from, whose bucket, and the headers that say what is left.</summary>
    private sealed record Budget(RateBudgets Budgets, string Name, string Key, RateHeaders? Headers);

    /// <summary>A parsed answer and what paging needs from its headers.</summary>
    private sealed record Answer(JsonDocument Document, IReadOnlyList<string> Links, Uri Url) : IDisposable
    {
        public void Dispose() => Document.Dispose();
    }

    private Task WriteAsync(HttpRecipeBinding binding, RecordPage page, CancellationToken cancellationToken) =>
        binding.Postgres is { } postgres ? _services.GetRequiredService<PostgresSinks>().For(postgres).WriteAsync(page, cancellationToken)
        : binding.Http is { } http ? _services.GetRequiredService<HttpSinks>().For(http).WriteAsync(page, cancellationToken)
        : binding.SinkDelegate is { } write ? write(page, cancellationToken)
        : ((IRecordSink)_services.GetRequiredService(binding.SinkType!)).WriteAsync(page, cancellationToken);
}
