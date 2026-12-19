namespace OneYear.World;

/// <summary>
/// The API as api.md describes it, with live data and nothing else: no calendar of faults, no contestant, no judge.
/// It is where a contestant is written and tried, by hand or by an AI assistant, as a developer tries an integration
/// against a provider's sandbox. Late changes, the occasional <c>503</c> and the limit are the API's own behaviour and
/// stay; slow answers are a fault of the year and do not. The last account is connected with its history.
/// </summary>
internal static class Sandbox
{
    public static async Task<int> RunAsync(Settings settings)
    {
        if (settings.ClientSecret.Length == 0)
        {
            Console.Error.WriteLine("CLIENT_SECRET is not set. generate.sh makes one up for each sandbox.");
            return 2;
        }

        settings = settings with { SlowShare = 0 };
        var time = TimeProvider.System;
        var generator = new Generator(settings, judge: null, time);
        var faults = new Faults(time);
        var tokens = new Tokens(settings, time);
        var limits = new Limits(settings, faults, time);
        for (var n = 1; n <= settings.Accounts; n++)
        {
            generator.Open(Settings.Account(n), n, withHistory: n == settings.Accounts && n > 1);
            tokens.Connect(Settings.Account(n));
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls(settings.ApiListen);
        var app = builder.Build();
        new ShopApi(settings, generator.Shops, tokens, limits, faults, contestants: null, time).Map(app);
        await app.StartAsync();
        Console.WriteLine($"The sandbox listens on {settings.ApiListen} for client {settings.ClientId}: {settings.Accounts} accounts, days of {settings.DaySeconds} s.");

        var changing = ChangeAsync(generator, time, app.Lifetime.ApplicationStopping);
        await app.WaitForShutdownAsync();
        await changing;
        return 0;
    }

    private static async Task ChangeAsync(Generator generator, TimeProvider time, CancellationToken stopping)
    {
        try
        {
            await generator.RunAsync(time.GetUtcNow(), stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The sandbox is stopping, and the data stops changing with it.
        }
    }
}
