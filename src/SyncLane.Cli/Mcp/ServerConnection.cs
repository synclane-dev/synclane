using System.Net.Http.Headers;
using System.Text.Json;

namespace SyncLane.Cli.Mcp;

/// <summary>
/// Reads the monitor of a running application, at the address <c>synclane mcp --server</c> was started with. It only ever
/// sends <c>GET</c>, only under that address, and follows no redirect, so neither an assistant nor an answer can point it
/// or its token anywhere else.
/// </summary>
internal sealed class ServerConnection : IDisposable
{
    /// <summary>
    /// The variable the token is read from. Not of the form <c>SYNCLANE_&lt;CREDENTIAL&gt;_TOKEN</c>, which a recipe could
    /// name as its credential and send to its own URL.
    /// </summary>
    public const string TokenVariable = "SYNCLANE_SERVER_BEARER";

    /// <summary>Far more than a page of the monitor, and little enough for an assistant's machine.</summary>
    public const int MaxAnswerBytes = 2 * 1024 * 1024;

    private readonly JsonSerializerOptions _json;
    private readonly HttpClient _http;
    private readonly Uri _address;
    private readonly AuthenticationHeaderValue? _authorization;

    private ServerConnection(HttpClient http, Uri address, AuthenticationHeaderValue? authorization, Shown shown)
    {
        Shown = shown;
        _json = AnswerJson.Options(shown);
        _http = http;
        _address = address;
        _authorization = authorization;
    }

    /// <summary>What the answers keep beyond keys, codes, counts and times.</summary>
    public Shown Shown { get; }

    public static SyncResult<ServerConnection> Create(CliHost host, string address, Shown shown = Shown.Nothing)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(address);

        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return SyncResult<ServerConnection>.Failure(CliErrors.ServerAddressInvalid());

        var token = host.Environment(TokenVariable)?.Trim();
        if (token is { Length: > 0 } && token.Any(character => character is <= ' ' or > '~'))
            return SyncResult<ServerConnection>.Failure(CliErrors.ServerTokenInvalid(TokenVariable));

        return SyncResult<ServerConnection>.Success(new ServerConnection(
            host.ServerClient(MaxAnswerBytes), uri, token is { Length: > 0 } ? new AuthenticationHeaderValue("Bearer", token) : null, shown));
    }

    /// <summary>
    /// The host the recipe tools get next to a server: the same, without the server's token. They send requests to
    /// addresses the conversation gives them, so what they can read from the environment can leave the machine.
    /// </summary>
    public static CliHost WithoutToken(CliHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Reading(name => name.Equals(TokenVariable, StringComparison.OrdinalIgnoreCase) ? null : host.Environment(name));
    }

    /// <summary>One read of the monitor, such as <c>freshness</c> with its query.</summary>
    public async Task<SyncResult<T>> GetAsync<T>(string path, CancellationToken cancellationToken, params (string Name, string? Value)[] query)
        where T : class
    {
        var pairs = query.Where(pair => pair.Value is not null).Select(pair => $"{pair.Name}={Uri.EscapeDataString(pair.Value!)}").ToList();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_address, pairs.Count == 0 ? path : $"{path}?{string.Join('&', pairs)}"));
        request.Headers.Authorization = _authorization;
        request.Headers.Accept.ParseAdd("application/json");

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            var status = (int)response.StatusCode;
            if (Refusal(status, _authorization is not null) is { } refusal)
                return SyncResult<T>.Failure(refusal);

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonSerializer.DeserializeAsync<T>(body, _json, cancellationToken) is { } answer
                ? SyncResult<T>.Success(answer)
                : SyncResult<T>.Failure(CliErrors.ServerNotSyncLane());
        }
        catch (JsonException)
        {
            return SyncResult<T>.Failure(CliErrors.ServerNotSyncLane());
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            return SyncResult<T>.Failure(CliErrors.ServerAnswerTooLarge(MaxAnswerBytes));
        }
        catch (HttpRequestException exception)
        {
            return SyncResult<T>.Failure(CliErrors.ServerUnreachable(exception.HttpRequestError));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return SyncResult<T>.Failure(CliErrors.ServerTimedOut(_http.Timeout));
        }
    }

    public void Dispose() => _http.Dispose();

    private static SyncError? Refusal(int status, bool tokenSent) => status switch
    {
        >= 200 and < 300 => null,
        (>= 300 and < 400) or 401 or 403 => CliErrors.ServerRefused(status, TokenVariable, tokenSent),
        404 or 405 => CliErrors.ServerNotSyncLane(),
        _ => CliErrors.ServerFailed(status)
    };
}
