using Npgsql;
using NpgsqlTypes;
using SyncLane.Planning;

namespace SyncLane.Storage;

/// <summary>Runs the monitor's statements. It borrows the job store's connection pool.</summary>
internal sealed class MonitorStore(NpgsqlDataSource dataSource, MonitorSql sql)
{
    public async Task<List<QueueOverview>> OverviewAsync(DateTimeOffset now, TimeSpan goneAfter, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Overview);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("since", (now - TimeSpan.FromDays(1)).ToUniversalTime());
        command.Parameters.AddWithValue("alive_since", (now - goneAfter).ToUniversalTime());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var queues = new List<QueueOverview>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            queues.Add(new QueueOverview
            {
                Queue = reader.GetString(0),
                Owners = reader.GetInt32(1),
                Instances = reader.GetInt32(2),
                Due = reader.GetInt32(3),
                Postponed = reader.GetInt32(4),
                Running = reader.GetInt32(5),
                Retrying = reader.GetInt32(6),
                Deferred = reader.GetInt32(7),
                Abandoned = reader.GetInt32(8),
                CompletedLastDay = reader.GetInt32(9),
                RecordsLastDay = reader.GetInt64(10),
                FailuresLastDay = reader.GetInt32(11),
                Planners = reader.GetInt32(16),
                Workers = reader.GetInt32(17),
                DueSince = Moment(reader, 18),
                Pause = reader.IsDBNull(12) ? null : new PauseInfo
                {
                    Queue = reader.GetString(0),
                    By = reader.GetString(12),
                    Reason = reader.GetString(13),
                    PausedAt = reader.GetFieldValue<DateTimeOffset>(14),
                    Until = Moment(reader, 15)
                }
            });
        }

        return queues;
    }

    /// <summary>A page of owners, oldest data first, with each row's sort key for the next cursor.</summary>
    public async Task<List<(OwnerFreshness Row, DateTimeOffset SortKey)>> FreshnessAsync(
        string? queue, string? owner, string? search, (DateTimeOffset Key, string Queue, string Owner, string Type)? after, int limit,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Freshness);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.Add(Text("queue", queue));
        command.Parameters.Add(Text("owner", owner));
        command.Parameters.Add(Text("search", search is null ? null : JobStore.ContainsPattern(search)));
        command.Parameters.AddWithValue("never", MonitorSql.Never);
        command.Parameters.Add(new NpgsqlParameter("after_key", NpgsqlDbType.TimestampTz) { Value = (object?)after?.Key.ToUniversalTime() ?? DBNull.Value });
        command.Parameters.Add(Text("after_queue", after?.Queue));
        command.Parameters.Add(Text("after_owner", after?.Owner));
        command.Parameters.Add(Text("after_type", after?.Type));
        command.Parameters.AddWithValue("limit", limit);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<(OwnerFreshness, DateTimeOffset)>(limit);
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((ReadFreshness(reader), reader.GetFieldValue<DateTimeOffset>(11)));

        return rows;
    }

    /// <summary>
    /// A page of owners grouped across <paramref name="queues"/>, with the key of the last one for the next cursor and
    /// whether more follow, and the number of matching owners when <paramref name="countTotal"/> is set. Both statements
    /// go to the database in one round trip.
    /// </summary>
    public async Task<(List<OwnerFreshnessGroup> Groups, DateTimeOffset LastKey, bool More, long? Total)> FreshnessOwnersAsync(
        string[] queues, string? search, FreshnessShow show, DateTimeOffset staleBefore, (DateTimeOffset Key, string Owner)? after,
        int limit, bool countTotal, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();

        var page = new NpgsqlBatchCommand(sql.FreshnessOwners[show]);
        AddFilters(page.Parameters);
        page.Parameters.Add(new NpgsqlParameter("after_key", NpgsqlDbType.TimestampTz) { Value = (object?)after?.Key.ToUniversalTime() ?? DBNull.Value });
        page.Parameters.Add(Text("after_owner", after?.Owner));
        page.Parameters.AddWithValue("limit", limit);
        batch.BatchCommands.Add(page);

        if (countTotal)
        {
            var count = new NpgsqlBatchCommand(sql.FreshnessOwnersCount[show]);
            AddFilters(count.Parameters);
            batch.BatchCommands.Add(count);
        }

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var groups = new List<OwnerFreshnessGroup>(limit);
        List<OwnerFreshness>? rows = null;
        var lastKey = MonitorSql.Never;
        var more = false;
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = ReadFreshness(reader);
            if (rows is null || groups[^1].Owner != row.Owner)
            {
                rows = [];
                groups.Add(new OwnerFreshnessGroup { Owner = row.Owner, OwnerName = Text(reader, 28), Rows = rows });
            }

            rows.Add(row);
            lastKey = reader.GetFieldValue<DateTimeOffset>(11);
            more = reader.GetBoolean(29);
        }

        long? total = null;
        if (countTotal && await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
            total = reader.GetInt64(0);

        return (groups, lastKey, more, total);

        void AddFilters(NpgsqlParameterCollection parameters)
        {
            parameters.Add(new NpgsqlParameter("queues", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = queues });
            parameters.Add(Text("search", search is null ? null : JobStore.ContainsPattern(search)));
            parameters.AddWithValue("never", MonitorSql.Never);
            parameters.AddWithValue("stale_before", staleBefore.ToUniversalTime());
            parameters.AddWithValue("now", now.ToUniversalTime());
        }
    }

    /// <summary>One row of <see cref="MonitorSql.Freshness"/> or <see cref="MonitorSql.FreshnessOwners"/>, which share their first columns.</summary>
    private static OwnerFreshness ReadFreshness(NpgsqlDataReader reader)
    {
        var completedTo = Moment(reader, 3);
        var completedAt = Moment(reader, 4);
        return new OwnerFreshness
        {
            Queue = reader.GetString(0),
            Owner = reader.GetString(1),
            OwnerName = Text(reader, 13),
            Type = reader.GetString(2),
            DataUntil = completedTo ?? completedAt,
            LastCompletedAt = completedAt,
            Status = reader.IsDBNull(5) ? null : JobText.Status(reader.GetString(5)),
            Code = Text(reader, 6),
            Error = Text(reader, 7),
            NextRunAt = Moment(reader, 8),
            HistoryTotal = reader.GetInt32(9),
            HistoryCompleted = reader.GetInt32(10),
            Paused = reader.GetBoolean(12),
            ListedAt = Moment(reader, 14),
            LastLook = Moment(reader, 15) is { } lookedAt
                ? new LookResult
                {
                    LookedAt = lookedAt,
                    LookedTo = reader.GetFieldValue<DateTimeOffset>(16),
                    Finished = reader.GetBoolean(17),
                    Records = reader.GetInt64(18),
                    Missing = Count(reader, 19),
                    Outdated = Count(reader, 20)
                }
                : null,
            LastVerification = ReadVerification(reader, 21)
        };
    }

    private static Verification? ReadVerification(NpgsqlDataReader reader, int first) =>
        Moment(reader, first) is { } askedAt
            ? new Verification
            {
                AskedAt = askedAt,
                From = reader.GetFieldValue<DateTimeOffset>(first + 1),
                To = Moment(reader, first + 2),
                Finished = reader.GetBoolean(first + 3),
                Records = reader.GetInt64(first + 4),
                Missing = Count(reader, first + 5),
                Outdated = Count(reader, first + 6)
            }
            : null;

    /// <summary>
    /// Reads up to <paramref name="limit"/> owners after <paramref name="after"/>, newest job first, and the number of
    /// matching owners when <paramref name="countTotal"/> is set. Both statements go to the database in one round trip.
    /// </summary>
    public async Task<(List<JobOwnerSummary> Owners, long? Total)> JobOwnersAsync(
        string[] queues, JobStatus? status, string? type, string? search, (DateTimeOffset At, string Owner)? after, int limit,
        bool countTotal, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();

        var page = new NpgsqlBatchCommand(sql.JobOwners);
        AddFilters(page.Parameters);
        page.Parameters.Add(new NpgsqlParameter("after_at", NpgsqlDbType.TimestampTz) { Value = (object?)after?.At.ToUniversalTime() ?? DBNull.Value });
        page.Parameters.Add(Text("after_owner", after?.Owner));
        page.Parameters.AddWithValue("limit", limit);
        batch.BatchCommands.Add(page);

        if (countTotal)
        {
            var count = new NpgsqlBatchCommand(sql.JobOwnersCount);
            AddFilters(count.Parameters);
            batch.BatchCommands.Add(count);
        }

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var owners = new List<JobOwnerSummary>(limit);
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            owners.Add(new JobOwnerSummary
            {
                Owner = reader.GetString(0),
                OwnerName = Text(reader, 1),
                Pending = reader.GetInt32(2),
                Running = reader.GetInt32(3),
                Completed = reader.GetInt32(4),
                Failed = reader.GetInt32(5),
                Deferred = reader.GetInt32(6),
                Abandoned = reader.GetInt32(7),
                Total = reader.GetInt32(8),
                LastJobAt = reader.GetFieldValue<DateTimeOffset>(9)
            });
        }

        long? total = null;
        if (countTotal && await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
            total = reader.GetInt64(0);

        return (owners, total);

        void AddFilters(NpgsqlParameterCollection parameters)
        {
            parameters.Add(new NpgsqlParameter("queues", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = queues });
            parameters.Add(Text("status", status is { } value ? JobText.Of(value) : null));
            parameters.Add(Text("type", type));
            parameters.Add(Text("search", search is null ? null : JobStore.ContainsPattern(search)));
        }
    }

    public async Task<List<ProblemGroup>> ProblemsAsync(string? queue, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Problems);
        command.Parameters.Add(Text("queue", queue));
        command.Parameters.AddWithValue("missing_code", SyncErrorCodes.RecordsKeepMissing);
        command.Parameters.AddWithValue("days", SecondLook.RepeatDays);
        command.Parameters.AddWithValue("since", Slots.Day(now).AddDays(-SecondLook.RepeatOver));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var groups = new List<ProblemGroup>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            var code = reader.GetString(1);
            var types = reader.GetFieldValue<string[]>(8);
            groups.Add(new ProblemGroup
            {
                Queue = reader.GetString(0),
                Code = code,
                Types = types,
                Jobs = reader.GetInt32(2),
                Abandoned = reader.GetInt32(3),
                Owners = reader.GetInt32(4),
                FirstSeen = reader.GetFieldValue<DateTimeOffset>(5),
                LastSeen = reader.GetFieldValue<DateTimeOffset>(6),
                Example = code == SyncErrorCodes.RecordsKeepMissing
                    ? SyncLaneErrors.RecordsKeepMissing(types, SecondLook.RepeatDays, SecondLook.RepeatOver).Message
                    : Text(reader, 7)
            });
        }

        return groups;
    }

    public async Task<List<VolumeBucket>> VolumeAsync(VolumeQuery query, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Volume);
        command.Parameters.AddWithValue("unit", query.Unit == VolumeUnit.Day ? "day" : "hour");
        command.Parameters.AddWithValue("by_type", query.ByType);
        command.Parameters.AddWithValue("from", query.From.ToUniversalTime());
        command.Parameters.AddWithValue("to", to.ToUniversalTime());
        command.Parameters.Add(Text("queue", query.Queue));
        command.Parameters.Add(Text("type", query.Type));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var buckets = new List<VolumeBucket>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            buckets.Add(new VolumeBucket
            {
                Start = reader.GetFieldValue<DateTimeOffset>(0),
                Queue = Text(reader, 1),
                Type = Text(reader, 2),
                Completed = reader.GetInt64(3),
                Records = reader.GetInt64(4),
                Failures = reader.GetInt64(5),
                Abandoned = reader.GetInt64(6),
                Pages = reader.GetInt64(7),
                PageTime = TimeSpan.FromMilliseconds(reader.GetInt64(8)),
                Looks = reader.GetInt64(9),
                Missing = Count(reader, 10),
                Outdated = Count(reader, 11)
            });
        }

        return buckets;
    }

    /// <summary>Runs a change to one job. Returns the job's status before the change, or <c>null</c> when it does not exist.</summary>
    public async Task<(string? Status, bool Changed)> ChangeJobAsync(
        string statement, long id, string by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(statement);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(command.Parameters, by, null);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetInt32(1) == 1) : (null, false);
    }

    /// <summary>Deletes one job that is not running and logs it with the reason. Returns its status before, and whether it went.</summary>
    public async Task<(string? Status, bool Skipped)> SkipJobAsync(long id, string by, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.SkipJob);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(command.Parameters, by, reason);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetInt32(1) == 1) : (null, false);
    }

    public async Task<int> RequeueByCodeAsync(string queue, string code, string by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.RequeueByCode);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("code", code);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(command.Parameters, by, null);
        return await command.ExecuteScalarAsync(cancellationToken) is int changed ? changed : 0;
    }

    public async Task<int> PrioritizeOwnerAsync(string queue, string owner, string by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.PrioritizeOwner);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("boost", Planning.Priorities.Boost);
        command.Parameters.AddWithValue("movable", Planning.Priorities.Movable);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(command.Parameters, by, null);
        return await command.ExecuteScalarAsync(cancellationToken) is int changed ? changed : 0;
    }

    /// <summary>
    /// The waiting sync-now of an owner and type, made or stretched to now, and whether it already waited; <c>null</c>
    /// when the queue never planned that owner and type. Lock and statement go in one round trip and one transaction.
    /// </summary>
    public async Task<(long Id, bool Joined)?> SyncNowAsync(
        string queue, string owner, string type, int priority, string by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();
        batch.BatchCommands.Add(LockFor(queue, owner, type));

        var sync = new NpgsqlBatchCommand(sql.SyncNow);
        sync.Parameters.AddWithValue("queue", queue);
        sync.Parameters.AddWithValue("owner", owner);
        sync.Parameters.AddWithValue("type", type);
        sync.Parameters.AddWithValue("priority", priority);
        sync.Parameters.AddWithValue("prefix", Planning.DedupKeys.SyncNowPrefix);
        sync.Parameters.AddWithValue("key", Planning.DedupKeys.SyncNow(Guid.NewGuid()));
        sync.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(sync.Parameters, by, null);
        batch.BatchCommands.Add(sync);

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt64(0), reader.GetBoolean(1)) : null;
    }

    /// <summary>
    /// Asks for a look, or finds the one under way: whether the queue ever planned that owner and type, and the look,
    /// <c>null</c> when the type takes none. Lock and statement go in one round trip and one transaction.
    /// </summary>
    public async Task<(bool Planned, Verification? Look)> VerifyAsync(
        string queue, string owner, string type, DateTimeOffset from, string by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();
        batch.BatchCommands.Add(LockFor(queue, owner, type));

        var verify = new NpgsqlBatchCommand(sql.Verify);
        verify.Parameters.AddWithValue("queue", queue);
        verify.Parameters.AddWithValue("owner", owner);
        verify.Parameters.AddWithValue("type", type);
        verify.Parameters.AddWithValue("from", from.ToUniversalTime());
        verify.Parameters.AddWithValue("asked_at", DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()));
        verify.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(verify.Parameters, by, null);
        batch.BatchCommands.Add(verify);

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetBoolean(0), ReadVerification(reader, 1));
    }

    private NpgsqlBatchCommand LockFor(string queue, string owner, string type)
    {
        var command = new NpgsqlBatchCommand(sql.SyncNowLock);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("type", type);
        return command;
    }

    /// <summary>Sets or replaces the pause of a queue (owner empty) or an owner, logs it and announces it. Returns 1.</summary>
    public async Task<int> PauseAsync(
        string queue, string owner, string by, string reason, DateTimeOffset? until, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Pause);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = (object?)until?.ToUniversalTime() ?? DBNull.Value });
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("channel", sql.Channel);
        AddWho(command.Parameters, by, reason);
        return await command.ExecuteScalarAsync(cancellationToken) is int paused ? paused : 0;
    }

    /// <summary>Lifts the pause of a queue (owner empty) or an owner, logs it and announces it. Returns 1, or 0 when there was none.</summary>
    public async Task<int> ResumeAsync(string queue, string owner, string by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Resume);
        command.Parameters.AddWithValue("queue", queue);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("channel", sql.Channel);
        AddWho(command.Parameters, by, null);
        return await command.ExecuteScalarAsync(cancellationToken) is int resumed ? resumed : 0;
    }

    /// <summary>Sets or replaces an operator's limit on a budget (key empty for every key) and logs it. Returns 1.</summary>
    public async Task<int> LimitBudgetAsync(
        string budget, string key, double rate, DateTimeOffset? until, string by, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.LimitBudget);
        command.Parameters.AddWithValue("budget", budget);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("rate", rate);
        command.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = (object?)until?.ToUniversalTime() ?? DBNull.Value });
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(command.Parameters, by, reason);
        return await command.ExecuteScalarAsync(cancellationToken) is int set ? set : 0;
    }

    /// <summary>Removes an operator's limit and logs it. Returns 1, or 0 when there was none.</summary>
    public async Task<int> ClearBudgetLimitAsync(string budget, string key, string by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.ClearBudgetLimit);
        command.Parameters.AddWithValue("budget", budget);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(command.Parameters, by, null);
        return await command.ExecuteScalarAsync(cancellationToken) is int cleared ? cleared : 0;
    }

    /// <summary>Sets the switch of an application and role, logs it and announces it. Returns 1.</summary>
    public async Task<int> SetSwitchAsync(
        string application, string role, bool? runWorkers, bool? runPlanner, string target, string by, string reason, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.SetSwitch);
        command.Parameters.AddWithValue("application", application);
        command.Parameters.AddWithValue("role", role);
        command.Parameters.Add(new NpgsqlParameter("run_workers", NpgsqlDbType.Boolean) { Value = (object?)runWorkers ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("run_planner", NpgsqlDbType.Boolean) { Value = (object?)runPlanner ?? DBNull.Value });
        command.Parameters.AddWithValue("target", target);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("channel", sql.Channel);
        AddWho(command.Parameters, by, reason);
        return await command.ExecuteScalarAsync(cancellationToken) is int set ? set : 0;
    }

    /// <summary>Sets whether an application and role listens, logs it and announces it. Returns 1.</summary>
    public async Task<int> SetListeningAsync(
        string application, string role, bool? listen, string target, string by, string reason, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.SetListening);
        command.Parameters.AddWithValue("application", application);
        command.Parameters.AddWithValue("role", role);
        command.Parameters.Add(new NpgsqlParameter("listen", NpgsqlDbType.Boolean) { Value = (object?)listen ?? DBNull.Value });
        command.Parameters.AddWithValue("target", target);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("channel", sql.Channel);
        AddWho(command.Parameters, by, reason);
        return await command.ExecuteScalarAsync(cancellationToken) is int set ? set : 0;
    }

    /// <summary>Sets both retention periods of an application and logs it; returns 1.</summary>
    public async Task<int> SetRetentionAsync(
        string application, TimeSpan? keepCompleted, TimeSpan? keepAbandoned, string target, string by, string reason, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.SetRetention);
        command.Parameters.AddWithValue("application", application);
        command.Parameters.Add(new NpgsqlParameter("keep_completed", NpgsqlDbType.Interval) { Value = (object?)keepCompleted ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("keep_abandoned", NpgsqlDbType.Interval) { Value = (object?)keepAbandoned ?? DBNull.Value });
        command.Parameters.AddWithValue("target", target);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        AddWho(command.Parameters, by, reason);
        return await command.ExecuteScalarAsync(cancellationToken) is int set ? set : 0;
    }

    /// <summary>The schema's tables, each queue's oldest kept rows, the latest clean-ups and the periods set, in one round trip.</summary>
    public async Task<StorageReport> StorageAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();
        var tables = new NpgsqlBatchCommand(sql.StorageTables);
        tables.Parameters.AddWithValue("schema", sql.Schema);
        batch.BatchCommands.Add(tables);
        var queues = new NpgsqlBatchCommand(sql.StorageQueues);
        queues.Parameters.AddWithValue("missing_before", (now - StorageReport.MissingAfter).ToUniversalTime());
        batch.BatchCommands.Add(queues);
        batch.BatchCommands.Add(new NpgsqlBatchCommand(sql.StorageCleanUps));
        batch.BatchCommands.Add(new NpgsqlBatchCommand(sql.StorageRetention));

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var tableRows = new List<TableStorage>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            tableRows.Add(new TableStorage
            {
                Table = reader.GetString(0),
                EstimatedRows = reader.GetInt64(1),
                TotalBytes = reader.GetInt64(2),
                DeadRows = reader.GetInt64(3),
                LastVacuumAt = reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
            });
        }

        await reader.NextResultAsync(cancellationToken);
        var queueRows = new List<QueueStorage>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            queueRows.Add(new QueueStorage
            {
                Queue = reader.GetString(0),
                OldestCompletedAt = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
                OldestAbandonedAt = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                MissingOwners = reader.GetInt32(3),
            });
        }

        await reader.NextResultAsync(cancellationToken);
        var runs = new List<CleanUpRun>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(new CleanUpRun
            {
                Application = reader.GetString(0),
                RanAt = reader.GetFieldValue<DateTimeOffset>(1),
                Succeeded = reader.GetBoolean(2),
                CompletedDeleted = reader.GetInt32(3),
                AbandonedDeleted = reader.GetInt32(4),
                BucketsDeleted = reader.GetInt32(5),
                Failure = reader.IsDBNull(6) ? null : reader.GetString(6),
                KeepCompletedJobs = reader.IsDBNull(7) ? null : reader.GetFieldValue<TimeSpan>(7),
                KeepAbandonedJobs = reader.IsDBNull(8) ? null : reader.GetFieldValue<TimeSpan>(8),
            });
        }

        await reader.NextResultAsync(cancellationToken);
        var retention = new List<RetentionInfo>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            retention.Add(new RetentionInfo
            {
                Application = reader.GetString(0),
                KeepCompletedJobs = reader.IsDBNull(1) ? null : reader.GetFieldValue<TimeSpan>(1),
                KeepAbandonedJobs = reader.IsDBNull(2) ? null : reader.GetFieldValue<TimeSpan>(2),
                By = reader.GetString(3),
                Reason = reader.GetString(4),
                ChangedAt = reader.GetFieldValue<DateTimeOffset>(5),
            });
        }

        return new StorageReport { Tables = tableRows, Queues = queueRows, CleanUps = runs, Retention = retention };
    }

    /// <summary>The switches, and the applications and roles of instances alive since <paramref name="aliveSince"/>.</summary>
    public async Task<List<SwitchInfo>> SwitchesAsync(DateTimeOffset aliveSince, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Switches);
        command.Parameters.AddWithValue("alive_since", aliveSince.ToUniversalTime());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var switches = new List<SwitchInfo>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            switches.Add(new SwitchInfo
            {
                Application = reader.GetString(0),
                Role = reader.GetString(1),
                RunWorkers = reader.IsDBNull(2) ? null : reader.GetBoolean(2),
                RunPlanner = reader.IsDBNull(3) ? null : reader.GetBoolean(3),
                By = reader.IsDBNull(4) ? null : reader.GetString(4),
                Reason = reader.IsDBNull(5) ? null : reader.GetString(5),
                ChangedAt = Moment(reader, 6),
                LiveInstances = reader.GetInt32(7),
                RunningWorkers = reader.GetInt32(8),
                RunningPlanner = reader.GetInt32(9),
                IgnoringSwitch = reader.GetInt32(10),
                Listen = reader.IsDBNull(11) ? null : reader.GetBoolean(11),
                Listening = reader.GetInt32(12)
            });
        }

        return switches;
    }

    public async Task<List<BudgetLimitInfo>> BudgetLimitsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.BudgetLimits);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var limits = new List<BudgetLimitInfo>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            limits.Add(new BudgetLimitInfo
            {
                Budget = reader.GetString(0),
                Key = reader.GetString(1) is { Length: > 0 } key ? key : null,
                Rate = reader.GetDouble(2),
                Until = Moment(reader, 3),
                By = reader.GetString(4),
                Reason = reader.GetString(5),
                SetAt = reader.GetFieldValue<DateTimeOffset>(6)
            });
        }

        return limits;
    }

    public async Task<List<PauseInfo>> PausesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql.Pauses);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var pauses = new List<PauseInfo>();
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            pauses.Add(new PauseInfo
            {
                Queue = reader.GetString(0),
                Owner = reader.GetString(1) is { Length: > 0 } owner ? owner : null,
                By = reader.GetString(2),
                Reason = reader.GetString(3),
                PausedAt = reader.GetFieldValue<DateTimeOffset>(4),
                Until = Moment(reader, 5)
            });
        }

        return pauses;
    }

    /// <summary>
    /// Reads up to <paramref name="limit"/> actions older than <paramref name="before"/>, newest first, and how many
    /// match when <paramref name="countTotal"/> is set. Both statements go to the database in one round trip.
    /// </summary>
    public async Task<(List<OperatorAction> Actions, long? Total)> ActionsAsync(
        string? queue, string? owner, string? search, long? before, int limit, bool countTotal, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();

        var list = new NpgsqlBatchCommand(sql.Actions);
        AddFilters(list.Parameters);
        list.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.Bigint) { Value = (object?)before ?? DBNull.Value });
        list.Parameters.AddWithValue("limit", limit);
        batch.BatchCommands.Add(list);

        if (countTotal)
        {
            var count = new NpgsqlBatchCommand(sql.ActionsCount);
            AddFilters(count.Parameters);
            batch.BatchCommands.Add(count);
        }

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var actions = new List<OperatorAction>(limit);
        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
        {
            actions.Add(new OperatorAction
            {
                Id = reader.GetInt64(0),
                At = reader.GetFieldValue<DateTimeOffset>(1),
                By = reader.GetString(2),
                Action = reader.GetString(3),
                Queue = Text(reader, 4),
                Owner = Text(reader, 5),
                Target = Text(reader, 6),
                Reason = Text(reader, 7),
                Changed = reader.GetInt32(8)
            });
        }

        long? total = null;
        if (countTotal && await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
            total = reader.GetInt64(0);

        return (actions, total);

        void AddFilters(NpgsqlParameterCollection parameters)
        {
            parameters.Add(Text("queue", queue));
            parameters.Add(Text("owner", owner));
            parameters.Add(Text("search", search is null ? null : JobStore.ContainsPattern(search)));
        }
    }

    private static void AddWho(NpgsqlParameterCollection parameters, string by, string? reason)
    {
        parameters.AddWithValue("by", by);
        parameters.Add(Text("reason", reason));
    }

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static string? Text(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static long? Count(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static DateTimeOffset? Moment(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
}
