using System.Net;
using System.Net.Sockets;
using OneYear;
using OneYear.World;
using SyncLane.Tests.Support;

namespace SyncLane.Tests.OneYear;

public sealed class WorldTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_same_seed_makes_the_same_calendar()
    {
        var settings = new Settings { Seed = 7 };

        Assert.Equal(Calendar.Make(settings), Calendar.Make(settings));
        Assert.NotEqual(Calendar.Make(settings), Calendar.Make(settings with { Seed = 8 }));
    }

    [Fact]
    public void A_year_has_the_published_number_of_each_fault_and_a_short_run_at_least_one()
    {
        var year = Calendar.Make(new Settings { Days = 365 });
        var month = Calendar.Make(new Settings { Days = 30 });

        Assert.Equal(24, year.Count(happening => happening.Fault == Fault.Kill));
        Assert.Equal(12, year.Count(happening => happening.Fault == Fault.Deploy));
        Assert.Equal(5, year.Count(happening => happening.Fault == Fault.NewAccount));
        Assert.All(Enum.GetValues<Fault>(), fault => Assert.Contains(month, happening => happening.Fault == fault));
    }

    [Fact]
    public void Every_fault_is_over_a_day_before_the_year_ends_and_accounts_are_named_as_the_world_names_them()
    {
        var settings = new Settings { Days = 30, Accounts = 4, Disconnects = 3, NewAccounts = 2 };
        var calendar = Calendar.Make(settings);

        Assert.All(calendar, happening => Assert.True(happening.AtSeconds + happening.Seconds <= settings.Year.TotalSeconds - settings.DaySeconds));
        Assert.Equal(calendar.OrderBy(happening => happening.AtSeconds), calendar);
        var away = calendar.Where(happening => happening.Fault == Fault.Disconnect).Select(happening => happening.Account).ToList();
        Assert.Equal(away.Distinct(), away);
        Assert.All(away, account => Assert.Matches("^acct-0[1-4]$", account));
        Assert.Equal(["acct-05"], calendar.Where(happening => happening.Fault == Fault.NewAccount).Select(happening => happening.Account));
    }

    [Fact]
    public void A_quiet_year_has_no_faults()
    {
        Assert.Empty(Calendar.Make(new Settings { Faults = false }));
    }

    [Fact]
    public void A_late_change_shows_the_order_as_it_was_until_it_appears_at_the_time_it_was_made()
    {
        var shop = new Shop("acct-01");
        var random = new Random(1);
        shop.Add(Noon, random);
        var changed = shop.Change(Noon.AddSeconds(10), random, recent: 1, lateShare: 1, lateSeconds: 60)!;

        var before = shop.Find(Noon, null, 1, 10, Noon.AddSeconds(10));
        var after = shop.Find(Noon, null, 1, 10, Noon.AddSeconds(71));

        Assert.Equal(1, Assert.Single(before.Orders).Version);
        Assert.Equal(Noon, before.Orders[0].UpdatedAt);
        Assert.Equal(2, Assert.Single(after.Orders).Version);
        Assert.Equal(changed.UpdatedAt, after.Orders[0].UpdatedAt);
        Assert.Equal(1, shop.LateChanges);
    }

    [Fact]
    public void A_change_to_an_order_whose_last_change_is_still_late_brings_that_one_out_first()
    {
        var shop = new Shop("acct-01");
        var random = new Random(1);
        shop.Add(Noon, random);
        shop.Change(Noon.AddSeconds(1), random, recent: 1, lateShare: 1, lateSeconds: 60);
        shop.Change(Noon.AddSeconds(2), random, recent: 1, lateShare: 0, lateSeconds: 60);

        var shown = Assert.Single(shop.Find(null, null, 1, 10, Noon.AddSeconds(2)).Orders);

        Assert.Equal(3, shown.Version);
        Assert.Equal([("o1", 3)], shop.Truth());
    }

    [Fact]
    public void History_is_spread_over_the_days_before_the_account_was_connected()
    {
        var shop = new Shop("acct-05");
        shop.AddHistory(Noon.AddHours(-4), Noon, 100, new Random(1));

        var orders = shop.Find(null, null, 1, 100, Noon).Orders;

        Assert.Equal(100, orders.Count);
        Assert.Equal(Noon.AddHours(-4), orders[0].UpdatedAt);
        Assert.True(orders[^1].UpdatedAt < Noon);
        Assert.Equal(25, shop.Find(Noon.AddHours(-1), null, 1, 100, Noon).Orders.Count);
    }

    [Fact]
    public async Task The_proxy_passes_bytes_until_it_is_cut_then_breaks_open_connections_and_refuses_new_ones_until_the_cut_ends()
    {
        var clock = new ManualClock(Noon);
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        var echoing = EchoAsync(echo);
        await using var proxy = new DatabaseProxy("127.0.0.1", ((IPEndPoint)echo.LocalEndpoint).Port, 0, clock);
        proxy.Start();

        using var open = await ConnectAsync(proxy.Port);
        Assert.Equal("one", await RoundTripAsync(open, "one"));

        proxy.Cut(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAnyAsync<Exception>(() => RoundTripAsync(open, "two"));
        // A refused connection is reset as soon as it is accepted; how fast the reset arrives decides whether connecting
        // or the first round trip sees it, and either is a refusal.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var refused = await ConnectAsync(proxy.Port);
            await RoundTripAsync(refused, "three");
        });

        clock.Advance(TimeSpan.FromSeconds(31));
        using var again = await ConnectAsync(proxy.Port);
        Assert.Equal("four", await RoundTripAsync(again, "four"));
        Assert.Equal(1, proxy.Cuts);

        echo.Stop();
        await echoing;
    }

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        return client;
    }

    /// <summary>Sends a word and reads it back; a broken or closed connection throws.</summary>
    private static async Task<string> RoundTripAsync(TcpClient client, string word)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stream = client.GetStream();
        var bytes = System.Text.Encoding.ASCII.GetBytes(word);
        await stream.WriteAsync(bytes, timeout.Token);
        var buffer = new byte[bytes.Length];
        var read = 0;

        // Sequential: reading one stream until the word is back.
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token);
            if (n == 0)
                throw new IOException("closed");
            read += n;
        }

        return System.Text.Encoding.ASCII.GetString(buffer);
    }

    private static async Task EchoAsync(TcpListener listener)
    {
        try
        {
            // Sequential: a listening loop; each connection echoes on its own task.
            while (true)
            {
                var socket = await listener.AcceptTcpClientAsync();
                _ = Task.Run(async () =>
                {
                    using (socket)
                    {
                        try
                        {
                            await socket.GetStream().CopyToAsync(socket.GetStream());
                        }
                        catch (IOException)
                        {
                            // The proxy broke the connection, which is what the test makes it do.
                        }
                    }
                });
            }
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // The test stopped the listener.
        }
    }
}
