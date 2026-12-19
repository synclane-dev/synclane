using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace OneYear.World;

/// <summary>A connected account as the application's own table holds it: the refresh token it was connected with, and when.</summary>
internal sealed record Connection(string Account, string RefreshToken, DateTimeOffset ConnectedAt);

/// <summary>
/// OAuth 2.0 with a rotating refresh token: each exchange returns a new refresh token and retires the one it used, so
/// a client that loses the new one has lost the account. An owner can disconnect an account, which retires all its
/// tokens, and connect it again, which issues a new refresh token.
/// </summary>
internal sealed class Tokens(Settings settings, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, string> _refresh = new();
    private readonly ConcurrentDictionary<string, (string Account, DateTimeOffset Until)> _access = new();
    private readonly ConcurrentDictionary<string, Connection> _connections = new();
    private readonly ConcurrentDictionary<string, byte> _revoked = new();

    public long Exchanges;
    public long Refused;
    public long RevokedSent;
    public long Unavailable;

    /// <summary>The accounts connected now, as the application's own table would list them.</summary>
    public IEnumerable<Connection> Connections => _connections.Values;

    /// <summary>Connects an account, or connects it again: a new refresh token, and a later time of connection.</summary>
    public void Connect(string account)
    {
        var token = New();
        _refresh[token] = account;
        _connections[account] = new Connection(account, token, time.GetUtcNow());
    }

    /// <summary>The owner disconnects an account: every token of it stops working, and it leaves the table of connections.</summary>
    public void Disconnect(string account)
    {
        _connections.TryRemove(account, out _);
        foreach (var (token, holder) in _refresh)
        {
            if (holder == account && _refresh.TryRemove(token, out _))
                _revoked[token] = 0;
        }

        foreach (var (token, entry) in _access)
        {
            if (entry.Account == account)
                _access.TryRemove(token, out _);
        }
    }

    public bool IsClient(string? id, string? secret) =>
        id == settings.ClientId && secret is { Length: > 0 } && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(secret), System.Text.Encoding.UTF8.GetBytes(settings.ClientSecret));

    /// <summary>A new access token and refresh token for a refresh token, which is spent; null when it is not one.</summary>
    public (string Access, string Refresh)? Exchange(string refreshToken)
    {
        if (!_refresh.TryRemove(refreshToken, out var account))
        {
            // A token its owner revoked is the owner's doing; any other unknown token is the client's mistake.
            if (_revoked.ContainsKey(refreshToken))
                Interlocked.Increment(ref RevokedSent);
            else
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
