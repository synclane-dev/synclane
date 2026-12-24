namespace GuideExamples;

/// <summary>
/// The examples of docs/recipes.md (using all of the limit), docs/planning.md and docs/errors.md, each in the method that
/// gives it the names it uses.
/// </summary>
public static class PageExamples
{
    public static void Fast(WebApplicationBuilder builder)
    {
        builder.Services.AddSyncLane(lane =>
        {
            lane.ConnectionString = builder.Configuration.GetConnectionString("Postgres")!;

            // What the API's documentation says: 40 requests at once, then 2 a second.
            lane.AddBudget("example-shop", limit: 2, per: TimeSpan.FromSeconds(1), burst: 40);

            lane.AddQueue("shop.products", queue =>
            {
                queue.Concurrency = 4;   // slots for the slices read at once
                queue.Owners<ConnectedShops>()
                    .Windowed<HttpRecipeHandler>("products", horizon: TimeSpan.FromDays(3650), slice: TimeSpan.FromDays(90),
                        every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(15), parallel: 4);
            });
        });

        builder.Services.AddSyncLaneHttp(http =>
        {
            http.Credentials<ShopCredentials>();
            http.Recipe("products", File.ReadAllText("recipes/products.jsonc"))   // with "rate": { "budget": "example-shop" }
                .WriteToPostgres("shop_products", table => table.VersionedBy("$.updated_at"));   // parallel slices need the version
        });
    }

    public static void Faster(SyncLaneOptions lane)
    {
        lane.AddBudget("example-shop", limit: 20, per: TimeSpan.FromSeconds(1), burst: 400);

        lane.AddQueue("shop.products", queue =>
        {
            queue.Concurrency = 10;
            queue.Owners<ConnectedShops>()
                .Windowed<HttpRecipeHandler>("products", horizon: TimeSpan.FromDays(3650), slice: TimeSpan.FromDays(30),
                    every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(15), parallel: 10);
        });
    }

    public static async Task ProgressAsync(ISyncLane syncLane, Shop shop)
    {
        var progress = (await syncLane.GetProgressAsync("shop.products", shop.Id.ToString())).GetValueOrThrow();
        Console.WriteLine($"{progress.Completed} of {progress.Total} slices loaded");
    }

    public static void Kinds(SyncLaneOptions lane)
    {
        lane.AddQueue("shop.stores", queue => queue
            .Owners<ConnectedShops>()
            .Snapshot<ProductHandler>("products", every: TimeSpan.FromHours(6))
            .Windowed<OrderHandler>("orders", horizon: TimeSpan.FromDays(730), slice: TimeSpan.FromDays(30),
                every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(10), verify: true));
    }

    public static void Verified(QueueOptions queue)
    {
        queue.Windowed<HttpRecipeHandler>("orders", horizon: TimeSpan.FromDays(30), slice: TimeSpan.FromDays(7),
            every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(10), verify: true);
    }

    public static async Task LookAgainAsync(ISyncLaneMonitor monitor, Shop shop, User user)
    {
        // Leave out "from" for the last seven days.
        var look = await monitor.VerifyAsync("shop.stores", owner: shop.Id.ToString(), type: "orders",
            from: DateTimeOffset.UtcNow.AddDays(-20), by: user.Id);

        if (!look.Succeeded)   // SL3020: the type is declared without verify: true
            Console.Error.WriteLine($"{look.Error!.Code}: {look.Error.Message}");
    }

    public static void LongerHorizon(QueueOptions queue)
    {
        // It was horizon: TimeSpan.FromDays(60). The next round adds the 670 days that are missing, for every owner.
        queue.Windowed<OrderHandler>("orders", horizon: TimeSpan.FromDays(730), slice: TimeSpan.FromDays(30),
            every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(10));
    }

    public static async Task MovedAsync(ISyncLane syncLane, Shop shop)
    {
        var result = await syncLane.MarkLoadedAsync("shop.stores",
        [
            new LoadedRange
            {
                Owner = new JobOwner(shop.Id.ToString(), Name: shop.Name),
                Type = "orders",
                Start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
                End = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
            }
        ]);
        result.ThrowIfFailed();
    }

    public static async Task GoneAsync(ISyncLane syncLane, Shop shop)
    {
        await syncLane.ForgetOwnerAsync("shop.stores", shop.Id.ToString());   // leave it out of the owner source first
    }

    public static async Task CallAsync(ISyncLane syncLane, Shop shop, Invoice invoice)
    {
        var result = await syncLane.EnqueueAsync(new NewJob
        {
            Queue = "shop.stores",
            Owner = new JobOwner(shop.Id.ToString(), Name: shop.Name),
            Type = "invoice-upload",
            DedupKey = $"invoice:{invoice.Id}"
        });

        if (!result.Succeeded && result.Error!.Code != SyncErrorCodes.JobAlreadyExists)   // SL3101: asked twice, sent once
            Console.Error.WriteLine($"{result.Error.Code}: {result.Error.Message}");
    }

    public static async Task ProblemsAsync(ISyncLaneMonitor monitor, User user)
    {
        var problems = await monitor.GetProblemsAsync("shop.stores");

        foreach (var problem in problems.GetValueOrThrow())
            Console.WriteLine($"{problem.Code}: {problem.Jobs} jobs of {problem.Owners} owners, such as: {problem.Example}");

        // Once the cause is fixed. After SL5106, for example, when the shops' credentials are renewed:
        await monitor.RequeueByCodeAsync("shop.stores", HttpErrorCodes.Unauthorized, by: user.Id);
    }

    public static void Common(WebApplicationBuilder builder)
    {
        builder.Services.AddSyncLane(lane =>
        {
            lane.ConnectionString = builder.Configuration.GetConnectionString("Postgres")!;   // SL1001 without it

            // SL5023: the name must be the one in the recipe's "rate": { "budget": "example-shop" }.
            lane.AddBudget("example-shop", limit: 2, per: TimeSpan.FromSeconds(1), burst: 40);

            lane.AddQueue("shop.recipes", queue => queue
                .Owners<ConnectedShops>()
                // SL5101: a recipe with {{window.start}} needs Windowed; Snapshot has no window.
                .Windowed<HttpRecipeHandler>("orders", horizon: TimeSpan.FromDays(365), slice: TimeSpan.FromDays(30),
                    every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(15), verify: true));
        });

        builder.Services.AddSyncLaneHttp(http =>
        {
            http.Credentials<ShopCredentials>();
            http.Recipe("orders", File.ReadAllText("recipes/orders.jsonc"))
                // SL5026: verify needs a table SyncLane writes itself, not WriteTo or WriteToHttp.
                .WriteToPostgres("shop_orders", table => table.VersionedBy("$.updated_at"));
        });
    }
}
