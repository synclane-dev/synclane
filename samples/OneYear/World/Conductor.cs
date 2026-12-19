namespace OneYear.World;

/// <summary>Makes the calendar happen: each fault at its moment, each on its own, so a long one does not hold up the next.</summary>
internal sealed class Conductor(
    Settings settings, IReadOnlyList<Happening> calendar, Contestants contestants, Faults faults, DatabaseProxy database,
    Tokens tokens, Limits limits, Generator generator, TimeProvider time)
{
    public async Task RunAsync(DateTimeOffset start, CancellationToken cancellationToken)
    {
        var doing = new List<Task>();
        var apiOutages = 0;

        // Sequential: a timer loop; each fault starts at its moment and runs on its own.
        foreach (var happening in calendar)
        {
            var wait = start + TimeSpan.FromSeconds(happening.AtSeconds) - time.GetUtcNow();
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, time, cancellationToken);

            Console.WriteLine($"Day {(int)(happening.AtSeconds / settings.DaySeconds)}: {Describe(happening)}");
            doing.Add(DoAsync(happening, happening.Fault == Fault.ApiDown && apiOutages++ % 2 == 1, cancellationToken));
        }

        await Task.WhenAll(doing);
    }

    private async Task DoAsync(Happening happening, bool dropConnections, CancellationToken cancellationToken)
    {
        var lasting = TimeSpan.FromSeconds(happening.Seconds);
        switch (happening.Fault)
        {
            case Fault.Kill:
                await contestants.KillAsync(cancellationToken);
                break;
            case Fault.Deploy:
                await contestants.DeployAsync(cancellationToken);
                break;
            case Fault.DatabaseDown:
                database.Cut(lasting);
                break;
            case Fault.ApiDown:
                faults.ApiDown(lasting, dropConnections);
                break;
            case Fault.HiddenLimit:
                faults.HiddenLimit(lasting);
                break;
            case Fault.TokenDown:
                faults.TokenDown(lasting);
                break;
            case Fault.Disconnect:
                tokens.Disconnect(happening.Account!);
                await Task.Delay(lasting, time, cancellationToken);
                tokens.Connect(happening.Account!);
                limits.Connected(happening.Account!);
                Console.WriteLine($"Day {(int)((happening.AtSeconds + happening.Seconds) / settings.DaySeconds)}: {happening.Account} is connected again.");
                break;
            case Fault.NewAccount:
                generator.Open(happening.Account!, int.Parse(happening.Account![5..], System.Globalization.CultureInfo.InvariantCulture), withHistory: true);
                tokens.Connect(happening.Account!);
                limits.Connected(happening.Account!);
                break;
        }
    }

    private string Describe(Happening happening) => happening.Fault switch
    {
        Fault.Kill => "the contestant is killed.",
        Fault.Deploy => $"a new copy of the contestant starts; the old one stops {settings.DeployOverlapSeconds} s later.",
        Fault.DatabaseDown => $"the contestant's database is out of reach for {happening.Seconds} s.",
        Fault.ApiDown => $"the API is down for {happening.Seconds} s.",
        Fault.HiddenLimit => $"the API allows {settings.HiddenLimit} requests a second for {happening.Seconds} s, and does not say so.",
        Fault.TokenDown => $"the token endpoint is down for {happening.Seconds} s.",
        Fault.Disconnect => $"the owner of {happening.Account} disconnects it for {happening.Seconds / settings.DaySeconds:0} days.",
        Fault.NewAccount => $"{happening.Account} is connected, with {settings.HistoryDays} days of orders.",
        _ => happening.Fault.ToString()
    };
}
