using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SyncLane.Cli.Mcp;
using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// One process of the rehearsed application: the engine and the recipe as an application registers them, on the
/// rehearsal's clock, with the twin as its network and a door of its own to the database.
/// </summary>
internal sealed class RehearsedProcess : IAsyncDisposable
{
    public const string Table = "rehearsal";

    private const string Queue = "rehearsal";
    private const string JobType = "rehearsal";

    private readonly ServiceProvider _services;
    private readonly IReadOnlyList<IHostedService> _hosted;
    private bool _stopped;

    private RehearsedProcess(ServiceProvider services, DatabaseDoor door, ProcessClock clock)
    {
        (_services, Door, Clock) = (services, door, clock);
        _hosted = [.. services.GetServices<IHostedService>()];
    }

    public DatabaseDoor Door { get; }

    public ProcessClock Clock { get; }

    /// <summary>Starts the process as a host does: every check first, then each service in the order it was registered.</summary>
    public static async Task<RehearsedProcess> StartAsync(
        HttpRecipe recipe, RehearsalSettings settings, OneOwner owner, NpgsqlConnectionStringBuilder database, Twin twin, RehearsalClock clock, CancellationToken cancellationToken)
    {
        var door = new DatabaseDoor(database.Host ?? "localhost", database.Port, clock);
        var time = new ProcessClock(clock);
        var process = new RehearsedProcess(Services(recipe, settings, owner, Through(door, database), twin, time, clock), door, time);
        try
        {
            // Sequential: a service may rely on the ones before it, as the workers do on the schema.
            foreach (var service in process._hosted.OfType<IHostedLifecycleService>())
                await service.StartingAsync(cancellationToken);

            // Sequential: as above.
            foreach (var service in process._hosted)
                await service.StartAsync(cancellationToken);
        }
        catch
        {
            await process.DisposeAsync();
            throw;
        }

        return process;
    }

    /// <summary>Ends the process as <c>kill -9</c> does: nothing of it runs again, and the database loses it in the middle of what it does.</summary>
    public void Kill()
    {
        Clock.Kill();
        Door.Shut();
    }

    /// <summary>Ends the process as a deploy does: it is asked to stop and hands its jobs back.</summary>
    public async Task StopAsync()
    {
        _stopped = true;

        // Sequential: in the reverse order of the start.
        foreach (var service in _hosted.Reverse())
            await service.StopAsync(CancellationToken.None);
    }

    /// <summary>The error codes of the jobs the engine gave up on, most frequent first.</summary>
    public async Task<IReadOnlyList<string>> GivenUpAsync(CancellationToken cancellationToken)
    {
        var jobs = await _services.GetRequiredService<ISyncLane>().GetJobsAsync(
            new JobQuery { Status = JobStatus.Abandoned, Limit = JobQuery.MaxLimit }, cancellationToken);

        return [.. jobs.Items.Select(job => ErrorAnswer.CodeOf(job.Error ?? "no reason")).GroupBy(code => code).OrderByDescending(group => group.Count()).Select(group => $"{group.Count()} x {group.Key}")];
    }

    public async ValueTask DisposeAsync()
    {
        // A killed process waits for timers that never come; its services are left as they are.
        if (_stopped)
            await _services.DisposeAsync();

        await Door.DisposeAsync();
    }

    private static string Through(DatabaseDoor door, NpgsqlConnectionStringBuilder database) =>
        new NpgsqlConnectionStringBuilder(database.ConnectionString) { Host = DatabaseDoor.Address, Port = door.Port, SslMode = SslMode.Disable, GssEncryptionMode = GssEncryptionMode.Disable }.ConnectionString;

    private static ServiceProvider Services(
        HttpRecipe recipe, RehearsalSettings settings, OneOwner owner, string connection, Twin twin, ProcessClock time, RehearsalClock clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton(owner);
        services.AddSyncLane(lane =>
        {
            lane.ConnectionString = connection;
            lane.Application = "rehearsal";
            lane.PlanInterval = settings.Plan;
            lane.PollInterval = settings.Poll;
            if (recipe.Rate is { } rate)
                lane.AddBudget(rate.Budget, limit: Twin.RequestsPerSecond, per: TimeSpan.FromSeconds(1), burst: Twin.Burst);

            lane.AddQueue(Queue, queue =>
            {
                queue.Concurrency = 2;
                queue.Owners<OneOwner>();
                if (settings.HasWindow)
                    queue.Windowed<HttpRecipeHandler>(JobType, horizon: settings.Horizon, slice: settings.Slice, every: settings.Every, overlap: settings.Overlap, verify: settings.Verify);
                else
                    queue.Snapshot<HttpRecipeHandler>(JobType, every: settings.Every);
            });
        });
        services.AddSyncLaneHttp(http => http.Recipe(JobType, recipe).WriteToPostgres(Table, table =>
        {
            table.KeyedBy(settings.KeyedBy);
            if (settings.VersionedBy is { } version)
                table.VersionedBy(version);
            if (settings.MarkGone)
                table.MarkGone();
        }));
        services.AddHttpClient(HttpSource.ClientName).ConfigurePrimaryHttpMessageHandler(() => new TwinNetwork(twin, time, clock));
        return services.BuildServiceProvider();
    }
}

/// <summary>The one account of a rehearsal, with a made-up value for each the recipe asks of an owner.</summary>
internal sealed class OneOwner(IEnumerable<string> values) : IOwnerSource
{
    private readonly JobOwner _owner = new("rehearsal") { Values = values.ToDictionary(name => name, _ => "rehearsal", StringComparer.Ordinal) };

    public Task<IReadOnlyList<JobOwner>> GetOwnersAsync(string queue, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<JobOwner>>([_owner]);
}
