using System.Net;
using System.Net.Sockets;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// The way one rehearsed process reaches the database: a port on this machine only, open while the rehearsal runs.
/// Shutting it cuts the process off in the middle of what it does, as its death or an outage of the database would,
/// without asking the server for the right to end connections.
/// </summary>
/// <remarks>
/// It also tells the clock while the database owes an answer. For that it counts messages: the ones that ask for an
/// answer, and the ones that say the server is done and waits for the next. Npgsql's own spans are no measure of it: one
/// whose connection is cut may never end, and a commit has none. The messages can be counted only without TLS.
/// <para>
/// A cut connection still counts as owing until the process has closed its end. A reset was tried and is now and then
/// never heard: the process then waits for its command timeout, half a minute of real time in which the clock lives
/// through days, and everything after the cut looks lost.
/// </para>
/// </remarks>
internal sealed class DatabaseDoor : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly RehearsalClock _clock;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Lock _gate = new();
    private readonly HashSet<Passage> _open = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private bool _shut;

    public DatabaseDoor(string host, int port, RehearsalClock clock)
    {
        (_host, _port, _clock) = (host, port, clock);
        _listener.Start();
        _accepting = AcceptAsync(_stop.Token);
    }

    public static string Address => IPAddress.Loopback.ToString();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Breaks every open connection and refuses new ones until <see cref="Open"/>.</summary>
    public void Shut()
    {
        List<Passage> open;
        lock (_gate)
        {
            _shut = true;
            open = [.. _open];
        }

        foreach (var passage in open)
            passage.Break();
    }

    public void Open()
    {
        lock (_gate)
            _shut = false;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        Shut();
        _stop.Dispose();
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        // Sequential: a listening loop; each connection is served on its own task.
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket process;
            try
            {
                process = await _listener.AcceptSocketAsync(cancellationToken);
            }
            catch (SocketException) when (!cancellationToken.IsCancellationRequested)
            {
                // This caller hung up before it was let in. The next one may not.
                continue;
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            var passage = new Passage(process, _host, _clock);
            bool shut;
            lock (_gate)
            {
                shut = _shut;
                if (!shut)
                    _open.Add(passage);
            }

            _ = ServeAsync(passage, shut, cancellationToken);
        }
    }

    private async Task ServeAsync(Passage passage, bool shut, CancellationToken cancellationToken)
    {
        try
        {
            if (!shut)
                await passage.RunAsync(_host, _port, cancellationToken);
        }
        catch (Exception exception) when (IsHangUp(exception))
        {
            // The door shut, or one side hung up: both sides are closed below either way.
        }

        lock (_gate)
            _open.Remove(passage);

        await passage.EndAsync(cancellationToken);
    }

    private static bool IsHangUp(Exception exception) => exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException;

    /// <summary>One connection: its two sides, and whether the server owes it an answer.</summary>
    private sealed class Passage
    {
        private readonly Socket _process;
        private readonly Socket _server;
        private readonly RehearsalClock _clock;
        private readonly Lock _gate = new();

        /// <summary>How many answers the server owes: the one to the opening of the connection from the start.</summary>
        private int _owed = 1;
        private bool _broken;
        private readonly WireMessages _asked = new(opensUntyped: true);
        private Task _passing = Task.CompletedTask;

        public Passage(Socket process, string host, RehearsalClock clock)
        {
            _process = process;
            _server = IsFile(host)
                ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            _clock = clock;
            _clock.Hold();
        }

        public async Task RunAsync(string host, int port, CancellationToken cancellationToken)
        {
            // Not in the constructor: it throws for a caller that has hung up, and that must not end the listening.
            _process.NoDelay = true;
            if (IsFile(host))
                await _server.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(host, $".s.PGSQL.{port}")), cancellationToken);
            else
                await _server.ConnectAsync(host, port, cancellationToken);

            // ReadyForQuery ends an answer.
            var answered = new WireMessages(opensUntyped: false);
            var there = PassAsync(_process, _server, Asked, null, cancellationToken);
            var back = PassAsync(_server, _process, null, bytes => Owe(-answered.Count(bytes, "Z"u8)), cancellationToken);
            _passing = Task.WhenAll(there, back);
            await Task.WhenAny(there, back);
        }

        /// <summary>Hangs up on both sides, as a server that went away does. What the process still owes is to notice.</summary>
        public void Break()
        {
            lock (_gate)
            {
                if (_broken)
                    return;

                _broken = true;
            }

            try
            {
                _process.Shutdown(SocketShutdown.Send);
            }
            catch (Exception exception) when (IsHangUp(exception))
            {
                // It hung up first.
            }

            _server.Dispose();
        }

        /// <summary>Hangs up and waits until the process has too. Until then time stands still, if it was waiting for an answer.</summary>
        public async Task EndAsync(CancellationToken cancellationToken)
        {
            Break();
            try
            {
                await _passing;
            }
            catch (Exception exception) when (IsHangUp(exception))
            {
                // What was on its way when the connection was cut.
            }

            try
            {
                var bytes = new byte[16 * 1024];
                int read;

                // Sequential: reading one stream. What the process still asks goes nowhere, and it waits for the answer.
                while ((read = await _process.ReceiveAsync(bytes, SocketFlags.None, cancellationToken)) > 0)
                    Asked(bytes.AsSpan(0, read));
            }
            catch (Exception exception) when (IsHangUp(exception))
            {
                // Closed the hard way, which is closed too.
            }

            _process.Dispose();
            if (_owed > 0)
                _clock.Release();
        }

        /// <summary>A question is counted before it goes on and an answer after, so the clock never sees neither.</summary>
        private static async Task PassAsync(Socket from, Socket to, Seen? before, Seen? after, CancellationToken cancellationToken)
        {
            var bytes = new byte[16 * 1024];
            int read;

            // Sequential: reading one stream.
            while ((read = await from.ReceiveAsync(bytes, SocketFlags.None, cancellationToken)) > 0)
            {
                before?.Invoke(bytes.AsSpan(0, read));
                var sent = 0;

                // Sequential: the bytes of one stream, in order.
                while (sent < read)
                    sent += await to.SendAsync(bytes.AsMemory(sent, read - sent), SocketFlags.None, cancellationToken);

                after?.Invoke(bytes.AsSpan(0, read));
            }
        }

        /// <summary>PostgreSQL's own convention: a host that is a folder means the socket file in it.</summary>
        private static bool IsFile(string host) => host.StartsWith('/');

        /// <summary>Query and Sync ask for an answer.</summary>
        private void Asked(ReadOnlySpan<byte> bytes) => Owe(_asked.Count(bytes, "QS"u8));

        private void Owe(int answers)
        {
            lock (_gate)
            {
                var owed = _owed > 0;
                _owed += answers;
                if (_owed > 0 && !owed)
                    _clock.Hold();
                else if (_owed <= 0 && owed)
                    _clock.Release();
            }
        }

        private delegate void Seen(ReadOnlySpan<byte> bytes);
    }
}
