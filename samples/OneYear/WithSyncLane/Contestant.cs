using Npgsql;
using SyncLane;
using SyncLane.Http;

namespace OneYear.WithSyncLane;

/// <summary>
/// The SyncLane contestant: one recipe, the published limit as a budget, and the two classes an application writes
/// anyway, where its connected accounts and their tokens are kept. Everything else is SyncLane's.
/// </summary>
internal static class Contestant
{
    public const string Queue = "shop.orders";

    public static async Task<int> RunAsync(Settings settings)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(new ContestantDb(NpgsqlDataSource.Create(settings.ContestantDatabase)));
        builder.Services.AddHttpClient<Connections>(client => client.BaseAddress = new Uri(settings.ApiUrl));

        builder.Services.AddSyncLane(lane =>
        {
            lane.ConnectionString = settings.ContestantDatabase;
            lane.Application = "one-year";
            lane.PlanInterval = TimeSpan.FromSeconds(5);
            lane.PollInterval = TimeSpan.FromSeconds(1);
            lane.AddBudget("shop", limit: settings.Limit, per: TimeSpan.FromSeconds(1), burst: settings.Burst);
            lane.AddQueue(Queue, queue =>
            {
                queue.Concurrency = 8;
                queue.Owners<Connections>();
                // The horizon reaches back over the history an account brings when it is connected. It counts from
                // midnight UTC, so it is a day longer.
                queue.Windowed<HttpRecipeHandler>("orders",
                    horizon: TimeSpan.FromSeconds(settings.HistoryDays * settings.DaySeconds) + TimeSpan.FromDays(1), slice: TimeSpan.FromHours(1),
                    every: TimeSpan.FromSeconds(settings.PollSeconds), overlap: TimeSpan.FromSeconds(settings.OverlapSeconds));
            });
        });

        var recipe = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "WithSyncLane", "orders.jsonc"))).Replace("API_URL", settings.ApiUrl.TrimEnd('/'));
        builder.Services.AddSyncLaneHttp(http =>
        {
            http.Credentials<TokenStore>();
            http.Recipe("orders", recipe).WriteToPostgres("shop_orders", table => table.VersionedBy("$.version"));
        });

        var app = builder.Build();
        await app.Services.GetRequiredService<ContestantDb>().PrepareAsync(CancellationToken.None);
        await app.RunAsync();
        return 0;
    }
}

/// <summary>The contestant's own database: its connections, and the view the judge reads.</summary>
internal sealed class ContestantDb(NpgsqlDataSource source)
{
    public NpgsqlDataSource Source { get; } = source;

    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        await using var command = Source.CreateCommand(
            $"""
            CREATE TABLE IF NOT EXISTS public.connections (account text PRIMARY KEY, refresh_token text NOT NULL, connected_at timestamptz NOT NULL);
            {PostgresSinkSchema.Script("synclane", "shop_orders")}
            CREATE OR REPLACE VIEW public.oneyear_orders AS
                SELECT owner AS account, key AS id, (record ->> 'version')::int AS version FROM synclane.shop_orders;
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
