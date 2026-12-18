using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using SyncLane;
using SyncLane.Http;

namespace OneYear.WithSyncLane;

/// <summary>
/// The connected accounts. An application has them in its own table already; here the world hands them over, and a
/// new one is kept with the refresh token it came with. A known one keeps the token it has, the latest of its rotation.
/// </summary>
internal sealed class Connections(HttpClient http, Settings settings, ContestantDb db) : IOwnerSource
{
    public async Task<IReadOnlyList<JobOwner>> GetOwnersAsync(string queue, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connections");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ClientId}:{settings.ClientSecret}")));
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var connected = await response.Content.ReadFromJsonAsync<List<Connection>>(World.ShopApi.Json, cancellationToken) ?? [];

        await using var command = db.Source.CreateCommand(
            "INSERT INTO public.connections (account, refresh_token) SELECT * FROM unnest(@accounts, @tokens) ON CONFLICT (account) DO NOTHING");
        command.Parameters.AddWithValue("accounts", connected.Select(connection => connection.Account).ToArray());
        command.Parameters.AddWithValue("tokens", connected.Select(connection => connection.RefreshToken).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);

        return connected.Select(connection => new JobOwner(connection.Account)).ToList();
    }

    private sealed record Connection(string Account, string RefreshToken);
}

/// <summary>Where the rotating refresh tokens live: saved the moment a new one is issued, so a restart picks up the latest.</summary>
internal sealed class TokenStore(Settings settings, ContestantDb db) : ICredentialStore
{
    public async ValueTask<Credential?> GetAsync(CredentialKey key, CancellationToken cancellationToken)
    {
        await using var command = db.Source.CreateCommand("SELECT refresh_token FROM public.connections WHERE account = @account");
        command.Parameters.AddWithValue("account", key.Owner);
        return await command.ExecuteScalarAsync(cancellationToken) is string token
            ? new Credential { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret, RefreshToken = token }
            : null;
    }

    public async ValueTask SaveRefreshTokenAsync(CredentialKey key, string refreshToken, CancellationToken cancellationToken)
    {
        await using var command = db.Source.CreateCommand("UPDATE public.connections SET refresh_token = @token WHERE account = @account");
        command.Parameters.AddWithValue("account", key.Owner);
        command.Parameters.AddWithValue("token", refreshToken);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
