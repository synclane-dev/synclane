using Npgsql;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// The database one world lives in: created on the server the person named, and dropped afterwards. The rehearsal
/// touches nothing else there.
/// </summary>
internal sealed class RehearsalDatabase : IAsyncDisposable
{
    /// <summary>Holds the connection string of a PostgreSQL server on which the rehearsal may create databases.</summary>
    public const string Variable = "SYNCLANE_REHEARSAL_DB";

    private readonly string _server;
    private readonly CliHost _host;

    private RehearsalDatabase(string server, string name, CliHost host)
    {
        (_server, Name, _host) = (server, name, host);
        Connection = new NpgsqlConnectionStringBuilder(server) { Database = name };
    }

    public string Name { get; }

    public NpgsqlConnectionStringBuilder Connection { get; }

    /// <summary>Whether this is a connection string at all. What is wrong with it is not said: the text can hold a password.</summary>
    public static bool CanRead(string server)
    {
        try
        {
            _ = new NpgsqlConnectionStringBuilder(server);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return false;
        }
    }

    public static async Task<RehearsalDatabase> CreateAsync(string server, CliHost host, CancellationToken cancellationToken)
    {
        var database = new RehearsalDatabase(server, $"synclane_rehearsal_{Guid.NewGuid():N}", host);
        await using var source = NpgsqlDataSource.Create(server);
        await using (var create = source.CreateCommand($"CREATE DATABASE {database.Name}"))
            await create.ExecuteNonQueryAsync(cancellationToken);

        // Nothing here outlives the rehearsal, so no commit has to wait for the disk.
        await using var hurry = source.CreateCommand($"ALTER DATABASE {database.Name} SET synchronous_commit = off");
        await hurry.ExecuteNonQueryAsync(cancellationToken);
        return database;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var source = NpgsqlDataSource.Create(_server);
            await using var drop = source.CreateCommand($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (NpgsqlException)
        {
            await _host.Error.WriteLineAsync($"The rehearsal's database {Name} could not be dropped. Drop it yourself: nothing else uses it.");
        }
    }
}
