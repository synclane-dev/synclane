using System.Diagnostics;

namespace OneYear.World;

/// <summary>
/// The contestant's processes, as a process manager would run them: started with the database behind the proxy,
/// killed without warning, replaced in a deploy, and started again if one exits on its own. Their output goes to a
/// log file next to the report.
/// </summary>
internal sealed class Contestants(Settings settings, string database, string logPath, TimeProvider time) : IAsyncDisposable
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly List<Process> _running = [];
    private readonly List<double> _recovery = [];
    private readonly StreamWriter _log = new(logPath, append: true) { AutoFlush = true };
    private long _restartedAt;
    private bool _stopping;
    private bool _logClosed;
    private int _copies;

    public int Kills;
    public int Deploys;
    public int UnplannedExits;

    /// <summary>For each restart after a kill or an unplanned exit, the seconds until the API served the next page.</summary>
    public IReadOnlyList<double> Recovery
    {
        get
        {
            lock (_gate)
                return [.. _recovery];
        }
    }

    public void Start() => StartCopy(measure: false);

    /// <summary>Kills the newest copy without warning, mid-page or wherever it is, and starts a new one a few seconds later.</summary>
    public async Task KillAsync(CancellationToken cancellationToken)
    {
        Process? victim;
        lock (_gate)
        {
            victim = _running.LastOrDefault();
            if (victim is not null)
                _running.Remove(victim);
        }

        if (victim is null)
            return;

        Interlocked.Increment(ref Kills);
        victim.Kill(entireProcessTree: true);
        await Task.Delay(TimeSpan.FromSeconds(settings.RestartSeconds), time, cancellationToken);
        StartCopy(measure: true);
    }

    /// <summary>
    /// Starts a new copy, lets both run together for a while, then asks the older ones to stop, as a rolling deploy
    /// does. Which copies are older is decided at the end, so a kill in the meantime does not leave two running.
    /// </summary>
    public async Task DeployAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Deploys);
        StartCopy(measure: false);
        await Task.Delay(TimeSpan.FromSeconds(settings.DeployOverlapSeconds), time, cancellationToken);

        List<Process> older;
        lock (_gate)
        {
            older = _running.Count > 1 ? _running[..^1] : [];
            foreach (var process in older)
                _running.Remove(process);
        }

        await Task.WhenAll(older.Select(StopAsync));
    }

    /// <summary>Called for every page the API serves: the first one after a restart ends the time to recover.</summary>
    public void PageServed()
    {
        var since = Interlocked.Exchange(ref _restartedAt, 0);
        if (since == 0)
            return;

        lock (_gate)
            _recovery.Add((time.GetUtcNow() - new DateTimeOffset(since, TimeSpan.Zero)).TotalSeconds);
    }

    private void StartCopy(bool measure)
    {
        var copy = Interlocked.Increment(ref _copies);
        var start = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "exec " + Command() },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // What api.md promises every contestant, set here so the promise does not rest on the world's own defaults.
        start.Environment["API_URL"] = settings.ApiUrl;
        start.Environment["CLIENT_ID"] = settings.ClientId;
        start.Environment["CLIENT_SECRET"] = settings.ClientSecret;
        start.Environment["CONTESTANT_DB"] = database;
        start.Environment["POLL_SECONDS"] = settings.PollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["CONTESTANT_COPY"] = copy.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, line) => Write(copy, line.Data);
        process.ErrorDataReceived += (_, line) => Write(copy, line.Data);
        process.Exited += (_, _) => Exited(process, copy);
        lock (_gate)
        {
            if (_stopping)
                return;

            process.Start();
            _running.Add(process);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        Write(copy, $"-- copy {copy} started at {time.GetUtcNow():HH:mm:ss}");
        if (measure)
            Interlocked.Exchange(ref _restartedAt, time.GetUtcNow().UtcTicks);
    }

    /// <summary>A copy that exits without being asked to has crashed: a process manager starts it again.</summary>
    private void Exited(Process process, int copy)
    {
        bool unplanned;
        lock (_gate)
            unplanned = _running.Remove(process) && !_stopping;

        Write(copy, $"-- copy {copy} exited with {process.ExitCode} at {time.GetUtcNow():HH:mm:ss}{(unplanned ? ", unplanned" : "")}");
        if (!unplanned)
            return;

        Interlocked.Increment(ref UnplannedExits);
        _ = Task.Delay(TimeSpan.FromSeconds(settings.RestartSeconds), time).ContinueWith(_ => StartCopy(measure: true), TaskScheduler.Default);
    }

    /// <summary>Asks a copy to stop as a process manager would, with SIGTERM, and kills it if it has not stopped in time.</summary>
    private static async Task StopAsync(Process process)
    {
        if (process.HasExited)
            return;

        using (var signal = Process.Start("kill", ["-TERM", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
            await signal.WaitForExitAsync();

        using var grace = new CancellationTokenSource(StopGrace);
        try
        {
            await process.WaitForExitAsync(grace.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
        }
    }

    private string Command()
    {
        if (settings.ContestantCommand.Length > 0)
            return settings.ContestantCommand;

        var host = Environment.ProcessPath!;
        return Path.GetFileNameWithoutExtension(host) == "dotnet"
            ? $"{Quote(host)} {Quote(typeof(Contestants).Assembly.Location)} {settings.Contestant}"
            : $"{Quote(host)} {settings.Contestant}";

        static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private void Write(int copy, string? line)
    {
        if (line is null)
            return;

        lock (_log)
        {
            // A copy killed at the very end may still be talking after the log is closed.
            if (!_logClosed)
                _log.WriteLine($"[{copy}] {line}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Process> running;
        lock (_gate)
        {
            _stopping = true;
            running = [.. _running];
            _running.Clear();
        }

        await Task.WhenAll(running.Select(StopAsync));
        foreach (var process in running)
            process.Dispose();
        lock (_log)
        {
            _logClosed = true;
            _log.Dispose();
        }
    }
}
