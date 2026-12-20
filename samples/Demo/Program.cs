using System.Text.Json.Serialization;
using Demo;
using Demo.Shop;
using Npgsql;
using SyncLane;
using SyncLane.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Set ConnectionStrings__Postgres to the database the demo may use.");

builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<DemoData>();
builder.Services.AddSingleton<PretendShop>();
builder.Services.AddSingleton<ConnectedAccounts>();

builder.Services.AddAuthorization();
builder.Services.AddSyncLane(lane =>
{
    lane.ConnectionString = connectionString;
    lane.PlanInterval = TimeSpan.FromSeconds(10);
    lane.PollInterval = TimeSpan.FromSeconds(1);

    lane.AddQueue(Dashboard.Queue, queue =>
    {
        queue.Concurrency = 3;
        queue.LeaseDuration = TimeSpan.FromSeconds(30);
        // Short waits and fewer attempts than the defaults, so the slice that always fails gives up within a minute.
        queue.MaxAttempts = 5;
        queue.RetryBaseDelay = TimeSpan.FromSeconds(2);
        queue.RetryMaxDelay = TimeSpan.FromSeconds(15);
        queue.ThrottleBaseDelay = TimeSpan.FromSeconds(3);
        queue.ThrottleMaxDelay = TimeSpan.FromSeconds(10);

        queue.Owners<ConnectedAccounts>();

        queue.Snapshot<ProductHandler>("products", every: TimeSpan.FromMinutes(2));

        queue.Windowed<OrderHandler>(
            "orders",
            horizon: TimeSpan.FromDays(365),
            slice: TimeSpan.FromDays(30),
            every: TimeSpan.FromSeconds(30),
            overlap: TimeSpan.FromSeconds(5));
    });
});

var app = builder.Build();

await app.Services.GetRequiredService<DemoData>().CreateTablesAsync(CancellationToken.None);
app.MapDashboard();

// What an assistant reads with `synclane mcp --server http://localhost:8080/synclane`. Everyone may, because a request
// through Docker's port does not come from this machine, and the data is pretend. Your application names a real policy.
app.MapSyncLane("/synclane", options => options.ReadOnly = true).RequireAuthorization(policy => policy.RequireAssertion(_ => true));

app.Run();
