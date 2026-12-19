using System.Net;
using System.Net.Sockets;

namespace OneYear.World;

/// <summary>
/// Stands between the contestant and its database, so the world can take the database away: a cut breaks every open
/// connection and refuses new ones until it ends. It passes bytes and reads none of them.
/// </summary>
internal sealed class DatabaseProxy(string host, int port, int listenPort, TimeProvider time) : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, listenPort);
    private readonly Lock _gate = new();
    private readonly HashSet<Socket> _open = [];
    private readonly CancellationTokenSource _stop = new();
    private long _downUntil;
    private Task _accepting = Task.CompletedTask;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Cuts { get; private set; }

    public void Start()
    {
        _listener.Start();
        _accepting = AcceptAsync(_stop.Token);
    }

    /// <summary>Breaks every open connection and refuses new ones for <paramref name="lasting"/>.</summary>
    public void Cut(TimeSpan lasting)
    {
        Interlocked.Exchange(ref _downUntil, (time.GetUtcNow() + lasting).UtcTicks);
        Cuts++;
        List<Socket> open;
        lock (_gate)
            open = [.. _open];
        foreach (var socket in open)
            Drop(socket);
    }

    private bool IsDown => time.GetUtcNow().UtcTicks < Interlocked.Read(ref _downUntil);

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        // Sequential: a listening loop; each connection is served on its own task.
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptSocketAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            if (IsDown)
                Drop(client);
            else
                _ = ServeAsync(client, cancellationToken);
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken cancellationToken)
    {
        var server = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        client.NoDelay = true;
        lock (_gate)
        {
            _open.Add(client);
            _open.Add(server);
        }

        try
        {
            await server.ConnectAsync(host, port, cancellationToken);
            await using var fromClient = new NetworkStream(client, ownsSocket: false);
            await using var toServer = new NetworkStream(server, ownsSocket: false);
            await Task.WhenAny(fromClient.CopyToAsync(toServer, cancellationToken), toServer.CopyToAsync(fromClient, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A cut, or one side hung up: both sides are closed below either way.
        }
        finally
        {
            lock (_gate)
            {
                _open.Remove(client);
                _open.Remove(server);
            }

            Drop(client);
            Drop(server);
        }
    }

    /// <summary>Closes at once with a reset, as a database that went away would look to the client.</summary>
    private static void Drop(Socket socket)
    {
        try
        {
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // Already closed.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        List<Socket> open;
        lock (_gate)
            open = [.. _open];
        foreach (var socket in open)
            Drop(socket);
        _stop.Dispose();
    }
}
