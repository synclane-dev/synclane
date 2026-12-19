using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OneYear.World;

/// <summary>The API every contestant syncs, as api.md describes it, plus the connections an application would keep itself.</summary>
internal sealed class ShopApi(
    Settings settings, IReadOnlyDictionary<string, Shop> shops, Tokens tokens, Limits limits, Faults faults, Contestants? contestants, TimeProvider time)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public void Map(WebApplication app)
    {
        app.MapPost("/oauth/token", (Delegate)TokenAsync);
        app.MapGet("/v1/accounts/{account}/orders", (Delegate)OrdersAsync);
        app.MapGet("/connections", Connections);
    }

    private async Task<IResult> TokenAsync(HttpContext http)
    {
        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        var (id, secret) = Client(http.Request) ?? (form?["client_id"].ToString(), form?["client_secret"].ToString());
        if (!tokens.IsClient(id, secret))
            return Results.Json(new { error = "invalid_client" }, Json, statusCode: StatusCodes.Status401Unauthorized);
        if (faults.IsTokenDown)
        {
            Interlocked.Increment(ref tokens.Unavailable);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (form?["grant_type"].ToString() != "refresh_token" || form["refresh_token"].ToString() is not { Length: > 0 } refresh)
            return Results.Json(new { error = "unsupported_grant_type" }, Json, statusCode: StatusCodes.Status400BadRequest);
        if (tokens.Exchange(refresh) is not { } issued)
            return Results.Json(new { error = "invalid_grant" }, Json, statusCode: StatusCodes.Status400BadRequest);

        return Results.Json(new { access_token = issued.Access, token_type = "Bearer", expires_in = settings.TokenSeconds, refresh_token = issued.Refresh }, Json);
    }

    private async Task<IResult> OrdersAsync(string account, HttpContext http)
    {
        Interlocked.Increment(ref limits.Requests);
        if (faults.IsApiDown(out var dropConnection))
        {
            Interlocked.Increment(ref limits.Down);
            if (!dropConnection)
                return Results.StatusCode(StatusCodes.Status502BadGateway);

            http.Abort();
            return Results.Empty;
        }

        if (!shops.TryGetValue(account, out var shop))
            return Results.NotFound();

        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || tokens.Account(header[7..]) is not { } holder)
            return Results.Json(new { error = "invalid_token" }, Json, statusCode: StatusCodes.Status401Unauthorized);
        if (holder != account)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var bucket = limits.For(account);
        if (Interlocked.Increment(ref bucket.InFlight) > 1)
            Interlocked.Increment(ref limits.AtOnce);
        try
        {
            if (!limits.Admit(bucket))
            {
                Interlocked.Increment(ref limits.Refused);
                http.Response.Headers.RetryAfter = "1";
                return Results.Json(new { error = "rate_limited" }, Json, statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (Random.Shared.NextDouble() < settings.FailureRate)
            {
                Interlocked.Increment(ref limits.Failed);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (settings.Faults && Random.Shared.NextDouble() < settings.SlowShare)
            {
                Interlocked.Increment(ref limits.Slow);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(settings.SlowSeconds), time, http.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    return Results.Empty;
                }
            }

            var query = http.Request.Query;
            if (!Time(query["updated_min"], out var from) || !Time(query["updated_max"], out var to) ||
                !Number(query["page"], 1, 1, int.MaxValue, out var page) || !Number(query["limit"], 50, 1, 100, out var size))
                return Results.Json(new { error = "invalid_request" }, Json, statusCode: StatusCodes.Status400BadRequest);

            var (orders, more) = shop.Find(from, to, page, size, time.GetUtcNow());
            Interlocked.Increment(ref limits.Served);
            limits.PageServed(bucket);
            contestants?.PageServed();
            Interlocked.Add(ref limits.Records, orders.Count);
            return Results.Json(new { orders, page, has_more = more }, Json);
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlight);
        }
    }

    /// <summary>
    /// Stands in for the application's own table of connected accounts: the refresh token each was connected with,
    /// and when. An account its owner disconnected is not in it; one connected again has a new token and a later time.
    /// </summary>
    private IResult Connections(HttpContext http) =>
        Client(http.Request) is var (id, secret) && tokens.IsClient(id, secret)
            ? Results.Json(tokens.Connections.OrderBy(connection => connection.Account, StringComparer.Ordinal), Json)
            : Results.StatusCode(StatusCodes.Status401Unauthorized);

    private static (string? Id, string? Secret)? Client(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) || header.Scheme != "Basic" || header.Parameter is null)
            return null;

        try
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter)).Split(':', 2);
            return pair.Length == 2 ? (Uri.UnescapeDataString(pair[0]), Uri.UnescapeDataString(pair[1])) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool Time(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrEmpty(text))
            return true;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return false;

        value = parsed;
        return true;
    }

    private static bool Number(string? text, int fallback, int min, int max, out int value)
    {
        value = fallback;
        return string.IsNullOrEmpty(text) || (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max);
    }
}
