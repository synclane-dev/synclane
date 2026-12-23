using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace SyncLane.Http;

/// <summary>The Postgres destinations of the registered recipes: one writer per recipe, one connection pool per database.</summary>
internal sealed class PostgresSinks(SyncLaneOptions engine, TimeProvider time, ILoggerFactory loggers) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, NpgsqlDataSource> _sources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<PostgresSinkOptions, PostgresWriter> _writers = new();

    public PostgresWriter For(PostgresSinkOptions options) => _writers.GetOrAdd(options, Create);

    public async ValueTask DisposeAsync() =>
        await Task.WhenAll(_sources.Values.Select(source => source.DisposeAsync().AsTask()));

    private PostgresWriter Create(PostgresSinkOptions options)
    {
        var source = _sources.GetOrAdd(options.ConnectionString ?? engine.ConnectionString, NpgsqlDataSource.Create);
        return new PostgresWriter(options, source, options.Schema ?? engine.Schema, engine.CreateSchema, time, loggers.CreateLogger<PostgresWriter>());
    }
}

/// <summary>
/// Writes a recipe's pages to one table, one statement per page. A repeated page changes nothing: rows are keyed by
/// owner and key, a row is rewritten only when its record changed, and an older version never replaces a newer one.
/// </summary>
internal sealed partial class PostgresWriter : IRecordSink
{
    private readonly PostgresSinkOptions _options;
    private readonly NpgsqlDataSource _source;
    private readonly string _schema;
    private readonly bool _createTable;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly string _table;
    private readonly GoneMarks? _marks;
    private readonly SemaphoreSlim _ready = new(1, 1);
    private volatile bool _isReady;

    /// <summary>Whether the table has what marks need. Known once <see cref="_isReady"/> is set.</summary>
    private bool _canMark;
    private string _upsert = "";
    private string _countingUpsert = "";

    public PostgresWriter(PostgresSinkOptions options, NpgsqlDataSource source, string schema, bool createTable, TimeProvider time, ILogger logger)
    {
        _options = options;
        _source = source;
        _schema = schema;
        _createTable = createTable;
        _time = time;
        _logger = logger;

        // Both names were checked as plain identifiers when the recipe was registered.
        _table = $"{schema}.{options.Table}";
        _marks = options.GoneAtMost is { } atMost ? new GoneMarks(_table, atMost) : null;
    }

    public async Task WriteAsync(RecordPage page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);

        var records = Identify(page);

        // An empty last page still ends a reading of the whole list.
        var reads = _marks is not null && page.OfWholeList;
        if (records.Count == 0 && !reads)
            return;

        await EnsureTableAsync(page.Recipe, cancellationToken);
        reads &= _canMark;

        // One round trip and one transaction: a page's keys are stored exactly when its records are.
        var now = _time.GetUtcNow().ToUniversalTime();
        await using var batch = _source.CreateBatch();
        if (records.Count > 0)
        {
            var upsert = new NpgsqlBatchCommand(_upsert);
            AddRecords(upsert.Parameters, page, records, now);
            batch.BatchCommands.Add(upsert);
        }

        if (!reads)
        {
            if (records.Count > 0)
                await batch.ExecuteNonQueryAsync(cancellationToken);

            return;
        }

        batch.BatchCommands.Add(_marks!.Record(page, [.. records.Select(record => record.Key)]));
        if (page is { IsLast: true, ByPlace: false })
            batch.BatchCommands.Add(_marks.Compare(page, now));

        if (page.IsLast)
            batch.BatchCommands.Add(_marks.Forget(page));

        GoneVerdict? verdict = null;
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
                verdict = new GoneVerdict(reader.GetInt64(0), reader.GetInt64(1), reader.GetBoolean(2), reader.GetInt64(3));

            // Sequential: an error of a later statement shows only when its result is reached.
            while (await reader.NextResultAsync(cancellationToken))
            {
            }
        }

        if (page is { IsLast: true, ByPlace: true })
            LogPagedByPlace(page.Recipe, _schema, _options.Table);
        else if (verdict is { Held: true } held)
            LogTooManyMissing(page.Job.Id, page.Recipe, held.Missing, held.Live, _schema, _options.Table);
        else if (verdict is { Marked: > 0 } found)
            LogMarked(found.Marked, page.Recipe, _schema, _options.Table);
    }

    /// <summary>
    /// Writes a page of a window that was read before, and says how many of its records the table did not have and how
    /// many it had as they were. A page written twice counts once, as the second time nothing changes.
    /// </summary>
    public async Task<(int Missing, int Outdated)> WriteCountingAsync(RecordPage page, CancellationToken cancellationToken)
    {
        var records = Identify(page);
        if (records.Count == 0)
            return (0, 0);

        await EnsureTableAsync(page.Recipe, cancellationToken);
        await using var command = _source.CreateCommand(_countingUpsert);
        AddRecords(command.Parameters, page, records, _time.GetUtcNow().ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private IReadOnlyList<IdentifiedRecord> Identify(RecordPage page)
    {
        var identified = _options.Identity.Identify(page);
        return identified.Succeeded ? identified.Value! : throw new JobAbandonedException(string.Join("; ", identified.Errors));
    }

    private static void AddRecords(NpgsqlParameterCollection parameters, RecordPage page, IReadOnlyList<IdentifiedRecord> records, DateTimeOffset now)
    {
        var keys = new string[records.Count];
        var bodies = new string[records.Count];
        var versions = new decimal?[records.Count];
        for (var index = 0; index < records.Count; index++)
        {
            keys[index] = records[index].Key;
            bodies[index] = records[index].Record.GetRawText();
            versions[index] = records[index].Version;
        }

        parameters.Add(new("owner", page.Job.Owner));
        parameters.Add(new("now", now));
        parameters.Add(new("keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = keys });
        parameters.Add(new("records", NpgsqlDbType.Array | NpgsqlDbType.Jsonb) { Value = bodies });
        parameters.Add(new("versions", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = versions });
    }

    /// <summary>Creates the table on the first page, or checks it exists when <c>CreateSchema</c> is off. Once per process.</summary>
    private async Task EnsureTableAsync(string recipe, CancellationToken cancellationToken)
    {
        if (_isReady)
            return;

        await _ready.WaitAsync(cancellationToken);
        try
        {
            if (_isReady)
                return;

            if (_createTable)
            {
                await using var create = _source.CreateCommand(PostgresSinkSchema.Script(_schema, _options.Table));
                await create.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await using var exists = _source.CreateCommand("SELECT to_regclass(@name) IS NOT NULL");
                exists.Parameters.AddWithValue("name", $"{_schema}.{_options.Table}");
                if (await exists.ExecuteScalarAsync(cancellationToken) is not true)
                    throw new JobAbandonedException(HttpErrors.SinkTableMissing(_schema, _options.Table).ToString());
            }

            if (_marks is not null)
                await EnsureMarksAsync(cancellationToken);

            _upsert = Upsert(_table, _canMark);
            _countingUpsert = Counting(_upsert);
            LogReady(recipe, _schema, _options.Table, _options.Identity.Description, _options.Identity.Version ?? "none");
            _isReady = true;
        }
        finally
        {
            _ready.Release();
        }
    }

    /// <summary>
    /// Adds what marks need, unless it is there: adding a column locks the table for a moment, which must not happen at
    /// every start. With <c>CreateSchema</c> off, records go on being written and only the marks wait for the migration.
    /// </summary>
    private async Task EnsureMarksAsync(CancellationToken cancellationToken)
    {
        await using var exists = _source.CreateCommand(
            "SELECT to_regclass(@readings) IS NOT NULL AND EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass(@name) AND attname = 'missing_runs' AND NOT attisdropped)");
        exists.Parameters.AddWithValue("name", _table);
        exists.Parameters.AddWithValue("readings", _table + GoneMarks.Suffix);
        _canMark = await exists.ExecuteScalarAsync(cancellationToken) is true;
        if (_canMark)
            return;

        if (!_createTable)
        {
            LogMarksMissing(_schema, _options.Table);
            return;
        }

        await using var add = _source.CreateCommand(PostgresSinkSchema.Script(_schema, _options.Table, markGone: true));
        await add.ExecuteNonQueryAsync(cancellationToken);
        _canMark = true;
    }

    private static string Upsert(string table, bool marks) =>
        $"""
        INSERT INTO {table} AS t (owner, key, record, version, first_seen_at, changed_at)
        SELECT @owner, u.key, u.record, u.version, @now, @now
        FROM unnest(@keys, @records, @versions) AS u(key, record, version)
        ON CONFLICT (owner, key) DO UPDATE
        {(marks ? GoneMarks.UpsertChange : UpsertChange)}
        """;

    /// <summary><c>xmax</c> is 0 only on a row the statement inserted; a row it leaves alone is not returned.</summary>
    private static string Counting(string upsert) =>
        $"""
        WITH stored AS (
            {upsert}
            RETURNING t.xmax = 0 AS added
        )
        SELECT (count(*) FILTER (WHERE added))::int, (count(*) FILTER (WHERE NOT added))::int FROM stored
        """;

    private const string UpsertChange =
        """
        SET record = EXCLUDED.record, version = EXCLUDED.version, changed_at = EXCLUDED.changed_at
        WHERE t.record IS DISTINCT FROM EXCLUDED.record
          AND (t.version IS NULL OR EXCLUDED.version >= t.version)
        """;

    [LoggerMessage(Level = LogLevel.Information, Message = "{Marked} records of {Schema}.{Table} were marked in gone_at: the list recipe {Recipe} reads no longer has them.")]
    private partial void LogMarked(long marked, string recipe, string schema, string table);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} read the whole list of recipe {Recipe}, and {Missing} of the owner's {Live} records in {Schema}.{Table} were not in it. That is more than MarkGone believes, so none was marked as gone. If the API answered with a part of the list, nothing needs to be done: the next run looks again. If the records are really gone, raise MarkGone(atMost: ...).")]
    private partial void LogTooManyMissing(long jobId, string recipe, long missing, long live, string schema, string table);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recipe {Recipe} follows links or cursors that hold a page number or an offset, so a run can miss records that are still there, and MarkGone marks nothing in {Schema}.{Table}. Ask the API for cursors if it has them, or remove MarkGone.")]
    private partial void LogPagedByPlace(string recipe, string schema, string table);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Schema}.{Table} lacks what MarkGone needs, and CreateSchema is off, so records are written and none is marked as gone. Run the SQL from PostgresSinkSchema.Script(\"{Schema}\", \"{Table}\", markGone: true) in your own migration, then restart.")]
    private partial void LogMarksMissing(string schema, string table);

    [LoggerMessage(Level = LogLevel.Information, Message = "Records of recipe {Recipe} go to {Schema}.{Table}, keyed by {Key}, versioned by {Version}.")]
    private partial void LogReady(string recipe, string schema, string table, string key, string version);
}
