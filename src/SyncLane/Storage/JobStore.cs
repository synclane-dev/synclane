using Npgsql;
using NpgsqlTypes;
using SyncLane.Planning;

namespace SyncLane.Storage;

/// <summary>
/// Reads and writes the jobs table. Every write a worker makes to a job it holds is conditional on still holding it,
/// so a worker whose lease was taken over cannot overwrite the new holder.
/// </summary>
internal sealed class JobStore(NpgsqlDataSource dataSource, JobSql sql) : IAsyncDisposable
{
    private const int LeaseRaceRetries = 3;

    public ValueTask DisposeAsync() => dataSource.DisposeAsync();

    public string Schema => sql.Schema;

    /// <summary>The connection pool. This store owns it; the budget store borrows it, so SyncLane opens one pool.</summary>
    public NpgsqlDataSource DataSource => dataSource;

    /// <summary>
    /// Applies the steps this database is missing, in one transaction, under a lock that makes instances starting at
    /// the same time wait for each other. Returns the number of steps applied.
    /// </summary>
    public async Task<int> MigrateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await RunAsync($"{sql.LockSchema};\n{Migrations.HistoryTable(sql.Schema)}");
        var applied = await AppliedAsync(connection, transaction, cancellationToken);

        var missing = Migrations.All.Where(migration => !applied.Contains(migration.Version)).ToList();
        if (missing.Count > 0)
            await RunAsync(string.Join('\n', missing.Select(migration => $"{migration.Sql(sql.Schema)}\n{Migrations.Record(sql.Schema, migration)}")));

        await transaction.CommitAsync(cancellationToken);
        return missing.Count;

        async Task RunAsync(string statement)
        {
            await using var command = new NpgsqlCommand(statement, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>The versions this SyncLane knows that the database has not recorded, oldest first.</summary>
    public async Task<IReadOnlyList<int>> MissingMigrationsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        await using (var exists = new NpgsqlCommand(sql.HasMigrationTable, connection))
        {
            exists.Parameters.AddWithValue("name", $"{sql.Schema}.{Migrations.TableName}");
            if (await exists.ExecuteScalarAsync(cancellationToken) is not true)
                return Migrations.All.Select(migration => migration.Version).ToList();
        }

        var applied = await AppliedAsync(connection, null, cancellationToken);
        return Migrations.All.Select(migration => migration.Version).Where(version => !applied.Contains(version)).ToList();
    }

    private async Task<HashSet<int>> AppliedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.AppliedMigrations, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var versions = new HashSet<int>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
            versions.Add(reader.GetInt32(0));

        return versions;
    }

    /// <summary>
    /// Inserts the jobs that do not exist yet, in one statement. Returns how many were created.
    /// When the insert is large next to what PostgreSQL believes the table holds, the table is analysed straight away.
    /// </summary>
    /// <remarks>
    /// Without it, the first planning of a fresh installation (thousands of jobs into an empty table) leaves the
    /// statistics saying the table is empty until autovacuum comes round, up to a minute later. In that minute the
    /// planner reads and sorts every waiting job for each lease instead of walking <c>jobs_lease_fair</c>; under load
    /// the leases queued behind each other and the queue drained at half its speed (D67).
    /// </remarks>
    public async Task<int> EnqueueAsync(string queue, IReadOnlyList<PlannedJob> jobs, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (jobs.Count == 0)
            return 0;

        int created;
        long believed;
        await using (var command = EnqueueCommand(sql.Enqueue, queue, jobs, now))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            created = reader.GetInt32(0);
            believed = reader.GetInt64(1);
        }

        if (StatisticsAreStale(created, believed))
        {
            await using var analyze = dataSource.CreateCommand(sql.Analyze);
            await analyze.ExecuteNonQueryAsync(cancellationToken);
        }

        return created;
    }

    /// <summary>
    /// Whether an insert of <paramref name="created"/> jobs leaves the statistics too far behind to wait for autovacuum:
    /// at least <see cref="AnalyzeAfter"/> rows and more than a tenth of what the statistics say the table holds, the
    /// share at which autovacuum would analyse it too.
    /// </summary>
    internal static bool StatisticsAreStale(int created, long believed) =>
        created >= AnalyzeAfter && created * 10L > believed;

    internal const int AnalyzeAfter = 1_000;

    /// <summary>
    /// Inserts one job and remembers its owner, with <paramref name="ownerName"/> when given. Returns its id, or
    /// <c>null</c> when a job with the same dedup key exists.
    /// </summary>
    public async Task<long?> EnqueueOneAsync(
        string queue, PlannedJob job, string? ownerName, IReadOnlyDictionary<string, string>? ownerValues, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = EnqueueCommand(sql.EnqueueOne, queue, [job], now);
        command.Parameters.Add(Text("owner_key", job.Owner));
        command.Parameters.Add(Text("owner_name", ownerName));
        command.Parameters.Add(Text("owner_values", OwnerValues.ToJson(ownerValues)));
        return await command.ExecuteScalarAsync(cancellationToken) is long id ? id : null;
    }

    /// <summary>
    /// Enqueues one manual job, or lets the manual job with its key take its place, in one round trip. A completed job
    /// is deleted first and a new row inserted, so the request joins its lane at the back, where a new job would.
    /// Returns nothing when the key belongs to a planned job.
    /// </summary>
    public async Task<EnqueuedJob?> EnqueueOrReplaceAsync(
        string queue, PlannedJob job, string? ownerName, IReadOnlyDictionary<string, string>? ownerValues, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();

        var completed = new NpgsqlBatchCommand(sql.DeleteCompletedByKey);
        completed.Parameters.AddWithValue("queue", queue);
        completed.Parameters.AddWithValue("owner", job.Owner);
        completed.Parameters.AddWithValue("type", job.Type);
        completed.Parameters.Add(Text("dedup_key", job.DedupKey));
        batch.BatchCommands.Add(completed);

        var enqueue = new NpgsqlBatchCommand(sql.EnqueueOrReplace);
        enqueue.Parameters.AddWithValue("queue", queue);
        enqueue.Parameters.AddWithValue("now", now.ToUniversalTime());
        enqueue.Parameters.AddWithValue("owner", job.Owner);
        enqueue.Parameters.AddWithValue("lane", job.Lane);
        enqueue.Parameters.AddWithValue("type", job.Type);
        enqueue.Parameters.AddWithValue("priority", job.Priority);
        enqueue.Parameters.Add(Moment("window_start", job.WindowStart));
        enqueue.Parameters.Add(Moment("window_end", job.WindowEnd));
        enqueue.Parameters.Add(Text("dedup_key", job.DedupKey));
        enqueue.Parameters.Add(Text("requested_by", job.RequestedBy));
        enqueue.Parameters.Add(Text("arguments", job.Arguments));
        enqueue.Parameters.Add(Text("owner_key", job.Owner));
        enqueue.Parameters.Add(Text("owner_name", ownerName));
        enqueue.Parameters.Add(Text("owner_values", OwnerValues.ToJson(ownerValues)));
        batch.BatchCommands.Add(enqueue);

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var deleted = await reader.ReadAsync(cancellationToken);
        if (!await reader.NextResultAsync(cancellationToken) || !await reader.ReadAsync(cancellationToken))
            return null;

        return new EnqueuedJob(reader.GetInt64(0), deleted || !reader.GetBoolean(1));
    }

    /// <summary>Records ranges of history as loaded, in one statement. Returns how many were new.</summary>
    public async Task<int> MarkLoadedAsync(string queue, IReadOnlyList<PlannedJob> loaded, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (loaded.Count == 0)
            return 0;

        await using var command = dataSource.CreateCommand(sql.MarkLoaded);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("owners", loaded.Select(job => job.Owner).ToArray());
        command.Parameters.AddWithValue("lanes", loaded.Select(job => job.Lane).ToArray());
        command.Parameters.AddWithValue("types", loaded.Select(job => job.Type).ToArray());
        command.Parameters.AddWithValue("priorities", loaded.Select(job => job.Priority).ToArray());
        command.Parameters.Add(Moments("window_starts", loaded.Select(job => job.WindowStart)));
        command.Parameters.Add(Moments("window_ends", loaded.Select(job => job.WindowEnd)));
        command.Parameters.Add(Texts("dedup_keys", loaded.Select(job => job.DedupKey)));
        return await command.ExecuteScalarAsync(cancellationToken) is int created ? created : 0;
    }

    /// <summary>Deletes every job of the owner on the queue, and what planning knows about it. Returns how many jobs.</summary>
    public async Task<int> ForgetOwnerAsync(string queue, string owner, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.ForgetOwner);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Deletes hourly counts and logged actions older than <paramref name="before"/>, and pauses that have ended.</summary>
    public async Task<int> DeleteOldStatsAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.DeleteOldStats);
        command.Parameters.AddWithValue("before", before.ToUniversalTime());
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Deletes up to <paramref name="batch"/> completed recurring and manual jobs that completed before <paramref name="before"/>.</summary>
    public Task<int> DeleteCompletedAsync(IReadOnlyList<string> queues, DateTimeOffset before, int batch, CancellationToken cancellationToken) =>
        DeleteAsync(sql.DeleteCompleted, queues, before, batch, cancellationToken);

    /// <summary>Deletes one batch of manual jobs given up before <paramref name="before"/>, in the queues named.</summary>
    public Task<int> DeleteAbandonedAsync(IReadOnlyList<string> queues, DateTimeOffset before, int batch, CancellationToken cancellationToken) =>
        DeleteAsync(sql.DeleteAbandoned, queues, before, batch, cancellationToken);

    /// <summary>Records the latest clean-up of <paramref name="application"/>, over the one before.</summary>
    public async Task RecordCleanUpAsync(
        string application, DateTimeOffset ranAt, int completed, int abandoned, int buckets, string? failure,
        TimeSpan? keepCompleted, TimeSpan? keepAbandoned, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.RecordCleanUp);
        command.Parameters.AddWithValue("application", application);
        command.Parameters.AddWithValue("ran_at", ranAt.ToUniversalTime());
        command.Parameters.AddWithValue("succeeded", failure is null);
        command.Parameters.AddWithValue("completed", completed);
        command.Parameters.AddWithValue("abandoned", abandoned);
        command.Parameters.AddWithValue("buckets", buckets);
        command.Parameters.Add(new NpgsqlParameter("failure", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)failure ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("keep_completed", NpgsqlTypes.NpgsqlDbType.Interval) { Value = (object?)keepCompleted ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("keep_abandoned", NpgsqlTypes.NpgsqlDbType.Interval) { Value = (object?)keepAbandoned ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>How many owners of <paramref name="queue"/> its owner source has not listed since <paramref name="before"/>.</summary>
    public async Task<int> MissingOwnersAsync(string queue, DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.MissingOwners);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("before", before.ToUniversalTime());
        return await command.ExecuteScalarAsync(cancellationToken) is int missing ? missing : 0;
    }

    /// <summary>The periods an operator set for <paramref name="application"/>; nulls where none was set.</summary>
    public async Task<(TimeSpan? KeepCompleted, TimeSpan? KeepAbandoned)> RetentionAsync(string application, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Retention);
        command.Parameters.AddWithValue("application", application);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return (null, null);

        return (reader.IsDBNull(0) ? null : reader.GetFieldValue<TimeSpan>(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<TimeSpan>(1));
    }

    private async Task<int> DeleteAsync(string statement, IReadOnlyList<string> queues, DateTimeOffset before, int batch, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(statement);
        command.Parameters.AddWithValue("queues", queues.ToArray());
        command.Parameters.AddWithValue("before", before.ToUniversalTime());
        command.Parameters.AddWithValue("batch", batch);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Takes the next job of the queue, or returns <c>null</c> when nothing is due.
    /// Two workers can pick different jobs of one lane in the same instant. The index on running jobs lets one of them
    /// through; the other asks again and no longer sees that lane.
    /// </summary>
    public async Task<Job?> LeaseAsync(
        string queue, string worker, DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken, bool ordered = false)
    {
        // Sequential: a retry; the next try only happens when this one lost the race for a lane.
        for (var race = 0; race < LeaseRaceRetries; race++)
        {
            try
            {
                await using var command = dataSource.CreateCommand(ordered ? sql.LeaseOrdered : sql.Lease);
                command.Parameters.AddWithValue("queue", queue);
                command.Parameters.AddWithValue("worker", worker);
                command.Parameters.AddWithValue("now", now.ToUniversalTime());
                command.Parameters.AddWithValue("lease_expires_at", leaseExpiresAt.ToUniversalTime());

                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
            }
        }

        return null;
    }

    /// <summary>Saves a page of the job <paramref name="lease"/> holds, the job as its lease returned it.</summary>
    public async Task<Hold> CheckpointAsync(
        Job lease, string? cursor, int processed, DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        await using var command = Held(sql.Checkpoint, lease, now);
        command.Parameters.Add(Text("cursor", cursor));
        command.Parameters.AddWithValue("processed", processed);
        command.Parameters.AddWithValue("lease_expires_at", leaseExpiresAt.ToUniversalTime());
        return HoldOf(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>
    /// Saves a page of a second look with what it found. It wakes no other job after a failed attempt: a look has the
    /// lowest priority, so new data gets through before it does.
    /// </summary>
    public async Task<Hold> CheckpointLookAsync(
        Job lease, string? cursor, JobPage page, DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        var key = lease.DedupKey!;
        var asked = SecondLook.IsAsked(key);
        var scan = HistoryScan.IsKey(key);
        await using var command = Held(asked ? sql.CheckpointAskedLook : scan ? sql.CheckpointScan : sql.CheckpointLook, lease, now);
        command.Parameters.Add(Text("cursor", cursor));
        command.Parameters.AddWithValue("processed", page.Processed);
        command.Parameters.AddWithValue("lease_expires_at", leaseExpiresAt.ToUniversalTime());
        if (asked)
            command.Parameters.AddWithValue("asked_at", SecondLook.AskedAt(key));
        else if (scan)
            command.Parameters.AddWithValue("scan_at", HistoryScan.BeganAt(key));
        else
            command.Parameters.AddWithValue("day", SecondLook.DayOf(key));
        command.Parameters.Add(new NpgsqlParameter("missing", NpgsqlDbType.Bigint) { Value = Found(page.Missing) });
        command.Parameters.Add(new NpgsqlParameter("outdated", NpgsqlDbType.Bigint) { Value = Found(page.Outdated) });
        return HoldOf(await command.ExecuteScalarAsync(cancellationToken));

        // A page without records found nothing, whether or not its handler can tell.
        object Found(int? count) => count is { } known ? (long)known : page.Processed == 0 ? 0L : DBNull.Value;
    }

    /// <summary>
    /// Saves a page and wakes the jobs of the queue that failed before <paramref name="attemptStarted"/>. Returns whether
    /// the job is still held, and how many jobs were woken.
    /// </summary>
    public async Task<(Hold Hold, int Woken)> CheckpointWakingAsync(
        Job lease, string? cursor, int processed, DateTimeOffset now, DateTimeOffset leaseExpiresAt, DateTimeOffset attemptStarted,
        CancellationToken cancellationToken)
    {
        await using var command = Held(sql.CheckpointWaking, lease, now);
        command.Parameters.Add(Text("cursor", cursor));
        command.Parameters.AddWithValue("processed", processed);
        command.Parameters.AddWithValue("lease_expires_at", leaseExpiresAt.ToUniversalTime());
        command.Parameters.AddWithValue("attempt_started", attemptStarted.ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return (Hold.Lost, 0);

        return (reader.GetBoolean(0) ? Hold.Paused : Hold.Held, reader.GetInt32(1));
    }

    public async Task<Hold> HeartbeatAsync(Job lease, DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        await using var command = Held(sql.Heartbeat, lease, now);
        command.Parameters.AddWithValue("lease_expires_at", leaseExpiresAt.ToUniversalTime());
        return HoldOf(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>No row means the job is no longer this worker's; the returned flag says whether a pause covers it.</summary>
    private static Hold HoldOf(object? paused) => paused switch
    {
        true => Hold.Paused,
        false => Hold.Held,
        _ => Hold.Lost
    };

    public async Task<bool> CompleteAsync(Job lease, DateTimeOffset now, CancellationToken cancellationToken, PagesRun pages = default)
    {
        await using var command = Held(sql.Complete, lease, now);
        AddPages(command, pages);
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    /// <summary>
    /// Completes a job of a second look. Returns <c>null</c> when the lease was lost, and otherwise what the look has
    /// found up to here: all zero when the owner was forgotten meanwhile.
    /// </summary>
    public async Task<LookFound?> CompleteLookAsync(
        Job lease, DateTimeOffset now, CancellationToken cancellationToken, PagesRun pages = default)
    {
        var key = lease.DedupKey!;
        var asked = SecondLook.IsAsked(key);
        var scan = HistoryScan.IsKey(key);
        await using var command = Held(asked ? sql.CompleteAskedLook : scan ? sql.CompleteScan : sql.CompleteLook, lease, now);
        AddPages(command, pages);
        if (asked)
            command.Parameters.AddWithValue("asked_at", SecondLook.AskedAt(key));
        else
            command.Parameters.AddWithValue("few", SecondLook.FewRecords);
        if (scan)
            command.Parameters.AddWithValue("scan_at", HistoryScan.BeganAt(key));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.GetInt32(0) == 0
            ? null
            : new LookFound(Count(1) ?? 0, Count(2), Count(3), Moment(reader, 4));

        long? Count(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    /// <summary>Ends an attempt that did not complete: failed, deferred or abandoned.</summary>
    public async Task<bool> SettleAsync(
        Job lease, JobStatus status, string error, DateTimeOffset nextRunAt, DateTimeOffset now, CancellationToken cancellationToken,
        PagesRun pages = default)
    {
        await using var command = Held(sql.Settle, lease, now);
        AddPages(command, pages);
        command.Parameters.AddWithValue("status", JobText.Of(status));
        command.Parameters.AddWithValue("error", error);
        command.Parameters.AddWithValue("next_run_at", nextRunAt.ToUniversalTime());
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    private static void AddPages(NpgsqlCommand command, PagesRun pages)
    {
        command.Parameters.AddWithValue("pages", pages.Count);
        command.Parameters.AddWithValue("page_ms", (long)pages.Time.TotalMilliseconds);
    }

    /// <summary>Hands a job back untouched, because the worker is stopping. The attempt is not counted.</summary>
    public async Task<bool> ReleaseAsync(Job lease, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Held(sql.Release, lease, now);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// Hands back the jobs <paramref name="worker"/> left running when it could not record how they ended. They run again
    /// from their last saved page. Returns how many.
    /// </summary>
    public async Task<int> HandBackAsync(string queue, string worker, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.HandBack);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("worker", worker);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Hands a job back to run at <paramref name="nextRunAt"/>, because it has to wait. The attempt is not counted.</summary>
    public async Task<bool> PostponeAsync(
        Job lease, string reason, DateTimeOffset nextRunAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Held(sql.Postpone, lease, now);
        command.Parameters.AddWithValue("error", reason);
        command.Parameters.AddWithValue("next_run_at", nextRunAt.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<int> RequeueAsync(string queue, string? owner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Requeue);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.Add(Text("owner", owner));
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CompleteByKeyAsync(
        string queue, string owner, string type, IReadOnlyList<string> dedupKeys, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.CompleteByKey);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("type", type);
        command.Parameters.Add(Texts("dedup_keys", dedupKeys));
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CancelAsync(string queue, string owner, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Cancel);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("reason", reason);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Remembers the owners of a planning round with the names they were given, and reads what planning knows about
    /// them, in one round trip.
    /// </summary>
    public async Task<Dictionary<CoverageKey, TypeCoverage>> GetCoverageAsync(
        string queue, IReadOnlyList<JobOwner> owners, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var coverage = new Dictionary<CoverageKey, TypeCoverage>();
        if (owners.Count == 0)
            return coverage;

        // One row per key: a source that lists an owner twice keeps the last name and values it gave.
        var named = new Dictionary<string, string?>(StringComparer.Ordinal);
        var valued = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var owner in owners)
        {
            named[owner.Key] = owner.NameOrNull ?? named.GetValueOrDefault(owner.Key);
            valued[owner.Key] = OwnerValues.ToJson(owner.Values) ?? valued.GetValueOrDefault(owner.Key);
        }

        await using var batch = dataSource.CreateBatch();

        var remember = new NpgsqlBatchCommand(sql.RememberOwners);
        remember.Parameters.AddWithValue("queue", queue);
        remember.Parameters.AddWithValue("now", now.ToUniversalTime());
        remember.Parameters.Add(Texts("owner_keys", named.Keys));
        remember.Parameters.Add(Texts("owner_names", named.Values));
        remember.Parameters.Add(Texts("owner_values", named.Keys.Select(key => valued[key])));
        batch.BatchCommands.Add(remember);

        var read = new NpgsqlBatchCommand(sql.Coverage);
        read.Parameters.AddWithValue("queue", queue);
        read.Parameters.AddWithValue("owners", named.Keys.ToArray());
        batch.BatchCommands.Add(read);

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            coverage[new CoverageKey(reader.GetString(0), reader.GetString(1))] = new TypeCoverage(
                reader.GetBoolean(2),
                Moment(reader, 3),
                Moment(reader, 4),
                reader.GetBoolean(6),
                reader.GetBoolean(7),
                Moment(reader, 8),
                Moment(reader, 9),
                Moment(reader, 10),
                reader.IsDBNull(11) ? null : reader.GetFieldValue<long[]>(11))
            {
                CoveredBefore = Moment(reader, 5),
                CompletedTo = Moment(reader, 12),
                OpenRecurringFrom = Moment(reader, 13),
                OpenHistoryTo = Moment(reader, 20),
                Look = Moment(reader, 14) is { } seenTo
                    ? new LookState(seenTo, Moment(reader, 15)!.Value, Moment(reader, 16), reader.GetBoolean(17), reader.GetBoolean(18), reader.GetBoolean(19))
                    {
                        Ask = Moment(reader, 21) is { } askedAt
                            ? new LookAsk(askedAt, Moment(reader, 22)!.Value, reader.IsDBNull(23) ? null : reader.GetString(23))
                            : null,
                        Counts = reader.IsDBNull(24) ? null : reader.GetBoolean(24),
                        Scan = Moment(reader, 25) is { } began
                            ? new ScanState(
                                began, Moment(reader, 26)!.Value, Moment(reader, 27)!.Value,
                                reader.IsDBNull(28) ? null : reader.GetTimeSpan(28), reader.GetInt64(29), reader.GetBoolean(30), reader.GetBoolean(31))
                            : null
                    }
                    : null
            };
        }

        return coverage;
    }

    public async Task StartLooksAsync(
        string queue, IReadOnlyList<(string Owner, string Type)> looks, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.StartLooks);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("now", Slots.WholeSeconds(now).ToUniversalTime());
        command.Parameters.Add(Texts("owners", looks.Select(look => look.Owner)));
        command.Parameters.Add(Texts("types", looks.Select(look => look.Type)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task BeginScansAsync(string queue, IReadOnlyList<ScanStart> scans, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.BeginScans);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.Add(Texts("owners", scans.Select(scan => scan.Owner)));
        command.Parameters.Add(Texts("types", scans.Select(scan => scan.Type)));
        command.Parameters.Add(Moments("before", scans.Select(scan => scan.Before)));
        command.Parameters.Add(Moments("at", scans.Select(scan => (DateTimeOffset?)scan.At)));
        command.Parameters.Add(Moments("from", scans.Select(scan => (DateTimeOffset?)scan.From)));
        command.Parameters.Add(Moments("to", scans.Select(scan => (DateTimeOffset?)scan.To)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The windows marked as loaded elsewhere, oldest first, of those of the owners and types that have any.</summary>
    public async Task<Dictionary<CoverageKey, List<JobWindow>>> GetLoadedAsync(
        string queue, IReadOnlyList<CoverageKey> keys, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Loaded);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.Add(Texts("owners", keys.Select(key => key.Owner)));
        command.Parameters.Add(Texts("types", keys.Select(key => key.Type)));

        var loaded = new Dictionary<CoverageKey, List<JobWindow>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = new CoverageKey(reader.GetString(0), reader.GetString(1));
            if (!loaded.TryGetValue(key, out var windows))
                loaded[key] = windows = [];
            windows.Add(new JobWindow(Moment(reader, 2)!.Value, Moment(reader, 3)!.Value));
        }

        return loaded;
    }

    public async Task MarkAskedAsync(string queue, IReadOnlyList<AskedPlan> looks, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.MarkAsked);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.Add(Texts("owners", looks.Select(look => look.Owner)));
        command.Parameters.Add(Texts("types", looks.Select(look => look.Type)));
        command.Parameters.AddWithValue("asked_at", looks.Select(look => look.At).ToArray());
        command.Parameters.AddWithValue("from", looks.Select(look => look.From).ToArray());
        command.Parameters.AddWithValue("to", looks.Select(look => look.To).ToArray());
        command.Parameters.AddWithValue("jobs", looks.Select(look => look.Jobs.Count).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OwnerProgress> GetProgressAsync(string queue, string owner, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Progress);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new OwnerProgress(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    /// <summary>
    /// Reads up to <paramref name="limit"/> jobs older than <paramref name="before"/>, newest first, and the number of
    /// matching jobs when <paramref name="countTotal"/> is set. Both statements go to the database in one round trip.
    /// </summary>
    public async Task<(List<Job> Jobs, long? Total)> GetJobsAsync(
        JobQuery query, long? before, int limit, bool countTotal, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();

        var list = new NpgsqlBatchCommand(query.Search is null ? sql.List : sql.ListFound);
        AddFilters(list.Parameters, query);
        list.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.Bigint) { Value = (object?)before ?? DBNull.Value });
        list.Parameters.AddWithValue("limit", limit);
        batch.BatchCommands.Add(list);

        if (countTotal)
        {
            var count = new NpgsqlBatchCommand(sql.Count);
            AddFilters(count.Parameters, query);
            batch.BatchCommands.Add(count);
        }

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);

        var jobs = new List<Job>(limit);
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
            jobs.Add(Read(reader));

        long? total = null;
        if (countTotal && await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
            total = reader.GetInt64(0);

        return (jobs, total);

        static void AddFilters(NpgsqlParameterCollection parameters, JobQuery query)
        {
            parameters.Add(Text("queue", query.Queue));
            parameters.Add(Text("owner", query.Owner));
            parameters.Add(Text("status", query.Status is { } status ? JobText.Of(status) : null));
            parameters.Add(Text("type", query.Type));
            parameters.Add(Text("search", query.Search is { } search ? ContainsPattern(search) : null));
        }
    }

    public async Task<Job?> FindAsync(long id, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Find);
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>
    /// A statement that changes a running job only while <paramref name="lease"/> still holds it: the same worker and the
    /// same lease, so a worker that lost its lease writes nothing, whatever it is called.
    /// </summary>
    private NpgsqlCommand Held(string statement, Job lease, DateTimeOffset now)
    {
        var command = dataSource.CreateCommand(statement);
        command.Parameters.AddWithValue("id", lease.Id);
        command.Parameters.Add(Text("worker", lease.LeasedBy));
        command.Parameters.AddWithValue("generation", lease.LeaseGeneration);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return command;
    }

    private NpgsqlCommand EnqueueCommand(string statement, string queue, IReadOnlyList<PlannedJob> jobs, DateTimeOffset now)
    {
        var command = dataSource.CreateCommand(statement);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("owners", jobs.Select(job => job.Owner).ToArray());
        command.Parameters.AddWithValue("lanes", jobs.Select(job => job.Lane).ToArray());
        command.Parameters.AddWithValue("types", jobs.Select(job => job.Type).ToArray());
        command.Parameters.AddWithValue("modes", jobs.Select(job => JobText.Of(job.Mode)).ToArray());
        command.Parameters.AddWithValue("priorities", jobs.Select(job => job.Priority).ToArray());
        command.Parameters.Add(Moments("window_starts", jobs.Select(job => job.WindowStart)));
        command.Parameters.Add(Moments("window_ends", jobs.Select(job => job.WindowEnd)));
        command.Parameters.Add(Texts("dedup_keys", jobs.Select(job => job.DedupKey)));
        command.Parameters.Add(Texts("requested_bys", jobs.Select(job => job.RequestedBy)));
        command.Parameters.Add(Texts("arguments", jobs.Select(job => job.Arguments)));
        command.Parameters.AddWithValue("replaced", jobs.SelectMany(job => job.Replaces ?? []).ToArray());

        return command;
    }

    /// <summary>An ILIKE pattern that finds <paramref name="text"/> anywhere, with its own wildcards taken literally.</summary>
    internal static string ContainsPattern(string text) =>
        "%" + text.Trim().Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal) + "%";

    private static NpgsqlParameter Texts(string name, IEnumerable<string?> values) =>
        new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.ToArray() };

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Moments(string name, IEnumerable<DateTimeOffset?> values) =>
        new(name, NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
        {
            Value = values.Select(value => value?.ToUniversalTime()).ToArray()
        };

    private static NpgsqlParameter Moment(string name, DateTimeOffset? value) =>
        new(name, NpgsqlDbType.TimestampTz) { Value = (object?)value?.ToUniversalTime() ?? DBNull.Value };

    private static string? Text(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? Moment(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    private static Job Read(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Queue = reader.GetString(1),
        Owner = reader.GetString(2),
        Lane = reader.GetString(3),
        Type = reader.GetString(4),
        Mode = JobText.Mode(reader.GetString(5)),
        Status = JobText.Status(reader.GetString(6)),
        Priority = reader.GetInt32(7),
        WindowStart = Moment(reader, 8),
        WindowEnd = Moment(reader, 9),
        DedupKey = Text(reader, 10),
        Cursor = Text(reader, 11),
        ProcessedCount = reader.GetInt64(12),
        AttemptCount = reader.GetInt32(13),
        Error = Text(reader, 14),
        NextRunAt = reader.GetFieldValue<DateTimeOffset>(15),
        LeasedBy = Text(reader, 16),
        LeaseExpiresAt = Moment(reader, 17),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(18),
        StartedAt = Moment(reader, 19),
        HeartbeatAt = Moment(reader, 20),
        CompletedAt = Moment(reader, 21),
        RequestedBy = Text(reader, 22),
        LeaseGeneration = reader.GetInt64(23),
        Arguments = Text(reader, 24),
        OwnerName = Text(reader, 25),
        OwnerValues = OwnerValues.FromJson(Text(reader, 26))
    };
}
