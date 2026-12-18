using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace OneYear.World;

/// <summary>
/// OAuth 2.0 with a rotating refresh token: each exchange returns a new refresh token and retires the one it used, so
/// a client that loses the new one has lost the account.
/// </summary>
internal sealed class Tokens(Settings settings, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, string> _refresh = new();
    private readonly ConcurrentDictionary<string, (string Account, DateTimeOffset Until)> _access = new();
    private readonly ConcurrentDictionary<string, string> _first = new();

    public long Exchanges;
    public long Refused;

    /// <summary>The refresh token each account was connected with, as the application's own table of connections holds it.</summary>
    public IReadOnlyDictionary<string, string> Connect(IEnumerable<string> accounts)
    {
        foreach (var account in accounts)
        {
            var token = New();
            _refresh[token] = account;
            _first[account] = token;
        }

        return _first;
    }

    public bool IsClient(string? id, string? secret) =>
        id == settings.ClientId && secret is { Length: > 0 } && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(secret), System.Text.Encoding.UTF8.GetBytes(settings.ClientSecret));

    /// <summary>A new access token and refresh token for a refresh token, which is spent; null when it is not one.</summary>
    public (string Access, string Refresh)? Exchange(string refreshToken)
    {
        if (!_refresh.TryRemove(refreshToken, out var account))
        {
            Interlocked.Increment(ref Refused);
            return null;
        }

        Interlocked.Increment(ref Exchanges);
        var access = New();
        var refresh = New();
        _access[access] = (account, time.GetUtcNow().AddSeconds(settings.TokenSeconds));
        _refresh[refresh] = account;
        return (access, refresh);
    }

    /// <summary>The account an access token belongs to, while it lives.</summary>
    public string? Account(string accessToken)
    {
        if (!_access.TryGetValue(accessToken, out var entry))
            return null;
        if (entry.Until > time.GetUtcNow())
            return entry.Account;

        _access.TryRemove(accessToken, out _);
        return null;
    }

    private static string New() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
}
