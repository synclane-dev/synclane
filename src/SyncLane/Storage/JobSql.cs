namespace SyncLane.Storage;

/// <summary>Every statement SyncLane runs, built once for the configured schema.</summary>
internal sealed class JobSql
{
    public const string TableName = "jobs";

    public const string CleanUpsTableName = "cleanups";

    public const string RetentionTableName = "retention";

    public const string CoverageTableName = "coverage";

    public const string StatsTableName = "job_stats";

    public const string LooksTableName = "looks";

    public const string PausesTableName = "pauses";

    public const string ActionsTableName = "actions";

    public const string OwnersTableName = "owners";

    /// <summary>
    /// A pause in force over the job aliased <paramref name="job"/>: of its whole queue (owner '') or of its owner, and not
    /// expired. Served by the pauses primary key, on a table of a handful of rows.
    /// </summary>
    public static string PausedOver(string schema, string job) =>
        $"""
        EXISTS (SELECT 1 FROM {schema}.{PausesTableName} AS p
                WHERE p.queue = {job}.queue AND (p.owner = '' OR p.owner = {job}.owner)
                  AND (p.until IS NULL OR p.until > @now))
        """;

    /// <summary>Whether the job aliased <paramref name="job"/> belongs to a second look (<see cref="Planning.SecondLook"/>).</summary>
    public static string IsLook(string job) => $"starts_with(coalesce({job}.dedup_key, ''), '{Planning.SecondLook.KeyPrefix}')";

    /// <summary>Whether the job aliased <paramref name="job"/> belongs to a look somebody asked for.</summary>
    public static string IsAskedLook(string job) => $"starts_with(coalesce({job}.dedup_key, ''), '{Planning.SecondLook.AskedPrefix}')";

    /// <summary>Whether the job aliased <paramref name="job"/> belongs to a scan of the history.</summary>
    private static string IsScan(string job) => $"starts_with(coalesce({job}.dedup_key, ''), '{Planning.HistoryScan.KeyPrefix}')";

    public const string Outstanding = "('pending', 'running', 'failed', 'deferred')";

    private static readonly string[] ColumnNames =
    [
        "id", "queue", "owner", "lane", "type", "mode", "status", "priority", "window_start", "window_end", "dedup_key",
        "cursor", "processed_count", "attempt_count", "error", "next_run_at", "leased_by", "lease_expires_at",
        "created_at", "started_at", "heartbeat_at", "completed_at", "requested_by", "lease_generation", "arguments"
    ];

    public JobSql(string schema)
    {
        Schema = schema;
        var table = $"{schema}.{TableName}";
        var leasedColumns = string.Join(", ", ColumnNames.Select(column => $"j.{column}"));
        // A list never carries arguments: they can be large, and a page of jobs is read to be looked at, not to be run.
        var listedColumns = string.Join(", ", ColumnNames.Select(column => column == "arguments" ? "NULL::text" : $"j.{column}"));
        // A write of a running job names the lease it holds, not only the worker: two workers can share a name (two
        // containers with one hostname and process id 1), and a worker that paused past its lease must lose it either way.
        const string held = "id = @id AND status = 'running' AND leased_by = @worker AND lease_generation = @generation";

        var coverage = $"{schema}.{CoverageTableName}";
        var looks = $"{schema}.{LooksTableName}";
        var stats = $"{schema}.{StatsTableName}";
        var owners = $"{schema}.{OwnersTableName}";

        // The name travels with every job read, the one a worker takes included: one primary-key lookup per job, never
        // per page.
        var ownerName =
            $"(SELECT o.name FROM {owners} AS o WHERE o.queue = j.queue AND o.owner = j.owner), " +
            $"(SELECT o.owner_values::text FROM {owners} AS o WHERE o.queue = j.queue AND o.owner = j.owner)";

        // Every owner gets a row, named or not, so search reads this small table and never the jobs. A name or values
        // replace different ones; missing ones keep what is stored, and unchanged ones write nothing. A planning round
        // also records that its owner source listed the owner (listed_at), at most once a day per owner so the round
        // stays cheap; an enqueue does not, since an owner it names may never be listed.
        string Remember(string keys, string names, string values, bool listing = false)
        {
            var listedAt = listing ? "@now" : "NULL";
            var stale = listing ? " OR o.listed_at IS NULL OR o.listed_at < @now - interval '1 day'" : "";
            var listed = listing
                ? ", listed_at = CASE WHEN o.listed_at IS NULL OR o.listed_at < @now - interval '1 day' THEN excluded.listed_at ELSE o.listed_at END"
                : "";
            return $"""
                INSERT INTO {owners} AS o (queue, owner, name, owner_values, updated_at, listed_at)
                SELECT @queue, t.owner, t.name, t.owner_values::jsonb, @now, {listedAt}::timestamptz
                FROM unnest({keys}, {names}, {values}) AS t(owner, name, owner_values)
                ON CONFLICT (queue, owner) DO UPDATE
                SET name = coalesce(excluded.name, o.name),
                    owner_values = coalesce(excluded.owner_values, o.owner_values),
                    updated_at = CASE WHEN (excluded.name IS NOT NULL AND o.name IS DISTINCT FROM excluded.name)
                                        OR (excluded.owner_values IS NOT NULL AND o.owner_values IS DISTINCT FROM excluded.owner_values)
                                      THEN excluded.updated_at ELSE o.updated_at END{listed}
                WHERE (excluded.name IS NOT NULL AND o.name IS DISTINCT FROM excluded.name)
                   OR (excluded.owner_values IS NOT NULL AND o.owner_values IS DISTINCT FROM excluded.owner_values){stale}
                """;
        }

        // Planning facts are fixed when a job is created, so the statement that creates jobs also keeps the summary the
        // planner reads. Proposals that already exist are counted too: a job an older instance inserted during a rolling
        // deploy reaches the summary the next time it is proposed. covered_before is the newest end short of covered_to,
        // so it moves only when covered_to does. A window that takes over from one given up is the first to read what that
        // one should have, so there it is the start of the one given up, whose end nobody has read up to.
        string Summarize(bool replaces) =>
            $"""
            taken_over AS (
                {(replaces
                    ? "SELECT owner, type, min(window_start) AS window_start FROM replaced GROUP BY owner, type"
                    : "SELECT NULL::text AS owner, NULL::text AS type, NULL::timestamptz AS window_start WHERE false")}
            ),
            existing AS (
                SELECT j.owner, j.type, j.mode, j.status, j.window_start, j.window_end, j.created_at, j.completed_at
                FROM {table} AS j
                JOIN proposed AS p ON j.owner = p.owner AND j.type = p.type AND j.dedup_key = p.dedup_key
                WHERE j.queue = @queue AND p.mode IN ('initial', 'recurring')
            ),
            summarized AS (
                INSERT INTO {coverage} AS c
                    (queue, owner, type, has_initial, initial_from, covered_to, covered_before, last_planned_at,
                     last_recurring_at, completed_to, completed_at)
                SELECT @queue, s.owner, s.type,
                       bool_or(s.mode = 'initial'),
                       min(s.window_start) FILTER (WHERE s.mode = 'initial'),
                       max(s.window_end),
                       GREATEST(max(s.window_end) FILTER (WHERE s.window_end < s.newest), min(t.window_start)),
                       max(s.created_at),
                       max(s.created_at) FILTER (WHERE s.mode = 'recurring'),
                       max(s.window_end) FILTER (WHERE s.status = 'completed'),
                       max(s.completed_at) FILTER (WHERE s.status = 'completed')
                FROM (SELECT u.*, max(u.window_end) OVER (PARTITION BY u.owner, u.type) AS newest
                      FROM (SELECT owner, type, mode, status, window_start, window_end, created_at, completed_at FROM inserted
                            UNION ALL
                            SELECT owner, type, mode, status, window_start, window_end, created_at, completed_at FROM existing) AS u
                      WHERE u.mode IN ('initial', 'recurring')) AS s
                LEFT JOIN taken_over AS t ON t.owner = s.owner AND t.type = s.type
                GROUP BY s.owner, s.type
                ON CONFLICT (queue, owner, type) DO UPDATE
                SET has_initial = c.has_initial OR excluded.has_initial,
                    initial_from = LEAST(c.initial_from, excluded.initial_from),
                    covered_to = GREATEST(c.covered_to, excluded.covered_to),
                    covered_before = CASE WHEN NOT coalesce(excluded.covered_to > c.covered_to, c.covered_to IS NULL) THEN c.covered_before
                                          WHEN (c.owner, c.type) IN (SELECT owner, type FROM taken_over) THEN excluded.covered_before
                                          ELSE GREATEST(c.covered_to, excluded.covered_before) END,
                    last_planned_at = GREATEST(c.last_planned_at, excluded.last_planned_at),
                    last_recurring_at = GREATEST(c.last_recurring_at, excluded.last_recurring_at),
                    completed_to = GREATEST(c.completed_to, excluded.completed_to),
                    completed_at = GREATEST(c.completed_at, excluded.completed_at)
            )
            """;

        // A recurring job that was given up is replaced by the next one, whose window reaches back over it. The delete
        // only takes rows still abandoned, so a job someone requeued in the meantime survives.
        string Insert(string result, string? remember = null) =>
            $"""
            WITH {(remember is null ? "" : $"remembered AS ({remember}),")}
            proposed AS (
                SELECT *
                FROM unnest(@owners, @lanes, @types, @modes, @priorities, @window_starts, @window_ends, @dedup_keys, @requested_bys, @arguments)
                    AS t(owner, lane, type, mode, priority, window_start, window_end, dedup_key, requested_by, arguments)
            ),
            replaced AS (
                DELETE FROM {table}
                WHERE id = ANY(@replaced) AND queue = @queue AND mode = 'recurring' AND status = 'abandoned'
                RETURNING owner, type, window_start
            ),
            inserted AS (
                INSERT INTO {table}
                    (queue, owner, lane, type, mode, priority, window_start, window_end, dedup_key, requested_by, arguments, next_run_at, created_at, updated_at)
                SELECT @queue, owner, lane, type, mode, priority, window_start, window_end, dedup_key, requested_by, arguments, @now, @now, @now
                FROM proposed
                ON CONFLICT (queue, owner, type, dedup_key) DO NOTHING
                RETURNING id, owner, type, mode, status, window_start, window_end, created_at, completed_at
            ),
            {Summarize(replaces: true)}
            {result}
            """;

        RememberOwners = Remember("@owner_keys", "@owner_names", "@owner_values", listing: true);

        // Owners of a queue its owner source has not listed since @before. An owner listed before this column existed
        // counts from the migration that added it. Served by the owners key, whose rows are one per owner.
        MissingOwners =
            $"""
            SELECT count(*)::int
            FROM {owners} AS o
            CROSS JOIN (SELECT applied_at FROM {schema}.{Migrations.TableName} WHERE version = 20) AS m
            WHERE o.queue = @queue AND coalesce(o.listed_at, m.applied_at) < @before
            """;
        // With the count comes how many rows the planner believes the table has, so a large insert can be followed by
        // an ANALYZE (see JobStore.EnqueueAsync). Never analysed reads as -1, which counts as empty.
        Enqueue = Insert($"SELECT count(*)::int, (SELECT greatest(reltuples, 0)::bigint FROM pg_class WHERE oid = '{table}'::regclass) FROM inserted");
        Analyze = $"ANALYZE (SKIP_LOCKED) {table}";
        EnqueueOne = Insert("SELECT id FROM inserted", Remember("ARRAY[@owner_key]", "ARRAY[@owner_name]", "ARRAY[@owner_values]"));

        // A completed job has no place in its lane any more: reset in its old row, it would run ahead of every job the
        // lane got since, which an ordered lane must not do. So it is deleted, and the statement after it in the batch
        // inserts a new row at the back. Retention would have deleted it anyway.
        DeleteCompletedByKey =
            $"""
            DELETE FROM {table}
            WHERE queue = @queue AND owner = @owner AND type = @type AND dedup_key = @dedup_key
              AND mode = 'manual' AND status = 'completed'
            RETURNING id
            """;

        // The latest request for a key wins. A job that has not completed keeps its row, so its id and its place in an
        // ordered lane stay, and starts over with what the new request brings. One that completes between the two
        // statements of the batch is reset in place too. A running job is not taken from its lane: raising
        // its lease generation makes every write of the attempt under way miss, the worker sees its lease lost at its
        // next heartbeat, and the lease takes the job again when it runs out, exactly as after a worker that died.
        // xmax is 0 only on a row this statement inserted. A planned job is left alone, and then no row comes back.
        EnqueueOrReplace =
            $"""
            WITH remembered AS ({Remember("ARRAY[@owner_key]", "ARRAY[@owner_name]", "ARRAY[@owner_values]")})
            INSERT INTO {table} AS j
                (queue, owner, lane, type, mode, priority, window_start, window_end, dedup_key, requested_by, arguments, next_run_at, created_at, updated_at)
            VALUES (@queue, @owner, @lane, @type, 'manual', @priority, @window_start, @window_end, @dedup_key, @requested_by, @arguments, @now, @now, @now)
            ON CONFLICT (queue, owner, type, dedup_key) DO UPDATE
            SET priority = excluded.priority,
                requested_by = excluded.requested_by,
                arguments = excluded.arguments,
                attempt_count = 0,
                error = NULL,
                cursor = NULL,
                processed_count = 0,
                completed_at = NULL,
                updated_at = excluded.updated_at,
                status = CASE WHEN j.status = 'running' THEN j.status ELSE 'pending' END,
                next_run_at = CASE WHEN j.status = 'running' THEN j.next_run_at ELSE excluded.next_run_at END,
                started_at = CASE WHEN j.status = 'running' THEN j.started_at END,
                leased_by = CASE WHEN j.status = 'running' THEN j.leased_by END,
                lease_expires_at = CASE WHEN j.status = 'running' THEN j.lease_expires_at END,
                lease_generation = j.lease_generation + (j.status = 'running')::int
            WHERE j.mode = 'manual'
            RETURNING j.id, (j.xmax = 0)
            """;

        MarkLoaded =
            $"""
            WITH proposed AS (
                SELECT t.*, 'initial'::text AS mode
                FROM unnest(@owners, @lanes, @types, @priorities, @window_starts, @window_ends, @dedup_keys)
                    AS t(owner, lane, type, priority, window_start, window_end, dedup_key)
            ),
            remembered AS (
                INSERT INTO {owners} (queue, owner, updated_at)
                SELECT DISTINCT @queue, owner, @now::timestamptz FROM proposed
                ON CONFLICT (queue, owner) DO NOTHING
            ),
            inserted AS (
                INSERT INTO {table}
                    (queue, owner, lane, type, mode, status, priority, window_start, window_end, dedup_key,
                     next_run_at, created_at, completed_at, updated_at)
                SELECT @queue, owner, lane, type, mode, 'completed', priority, window_start, window_end, dedup_key,
                       @now, @now, @now, @now
                FROM proposed
                ON CONFLICT (queue, owner, type, dedup_key) DO NOTHING
                RETURNING id, owner, type, mode, status, window_start, window_end, created_at, completed_at
            ),
            {Summarize(replaces: false)}
            SELECT count(*)::int FROM inserted
            """;

        // An ordered queue takes a lane's jobs strictly in the order they were created: a job waits while an older one
        // of its lane is unfinished, failed and abandoned ones included, until it completes or an operator skips it.
        // Its deferred job is then tried again when due, because the jobs it would wait for are waiting for it.
        string LeaseStatement(bool ordered)
        {
            var deferredWaits = ordered
                ? ""
                : $"""
                   AND NOT EXISTS (
                               SELECT 1
                               FROM {table} AS w
                               WHERE w.queue = c.queue AND w.lane = c.lane AND w.id <> c.id
                                 AND w.status IN ('pending', 'running', 'failed'))
                  """;
            // Only the head of each lane can run: its oldest unfinished job. The heads are found by skipping through
            // jobs_lane_order one lane at a time, so the cost grows with the lanes, not with the jobs waiting in them:
            // on 100,000 waiting jobs in 1,000 lanes, 6 ms, against 295 ms for checking every candidate's elders.
            var inOrder = ordered
                ? $"""
                  AND c.id IN (
                      WITH RECURSIVE heads AS (
                          (SELECT h.lane, h.id FROM {table} AS h
                           WHERE h.queue = @queue AND h.status <> 'completed'
                           ORDER BY h.lane, h.id
                           LIMIT 1)
                          UNION ALL
                          SELECT n.lane, n.id
                          FROM heads
                          CROSS JOIN LATERAL (
                              SELECT h.lane, h.id FROM {table} AS h
                              WHERE h.queue = @queue AND h.status <> 'completed' AND h.lane > heads.lane
                              ORDER BY h.lane, h.id
                              LIMIT 1) AS n)
                      SELECT id FROM heads)
                  """
                : "";

            return $"""
                UPDATE {table} AS j
                SET status = 'running',
                    leased_by = @worker,
                    lease_generation = j.lease_generation + 1,
                    lease_expires_at = @lease_expires_at,
                    attempt_count = j.attempt_count + 1,
                    started_at = COALESCE(j.started_at, @now),
                    heartbeat_at = @now,
                    updated_at = @now
                WHERE j.id = (
                    -- Pauses are read once per statement, not once per candidate: the paused owners of the queue become a
                    -- small array each row is compared with, and a paused queue becomes a one-time filter, so a paused queue
                    -- with many due jobs costs nothing to poll.
                    SELECT c.id
                    FROM {table} AS c
                    WHERE c.queue = @queue
                      AND c.next_run_at <= @now
                      AND (c.status IN ('pending', 'failed')
                           OR (c.status = 'running' AND c.lease_expires_at <= @now)
                           OR (c.status = 'deferred'{deferredWaits}))
                      AND NOT EXISTS (
                          SELECT 1
                          FROM {table} AS r
                          WHERE r.queue = c.queue AND r.lane = c.lane AND r.id <> c.id
                            AND r.status = 'running')
                      -- One second look at a time in the queue: they share its slots and rate budgets with new data. One whose
                      -- worker died is always taken over, since it holds its lane until then. The running ones are few
                      -- and read once per statement.
                      AND (NOT {IsLook("c")} OR c.status = 'running' OR NOT EXISTS (
                          SELECT 1 FROM {table} AS v WHERE v.queue = @queue AND v.status = 'running' AND {IsLook("v")}))
                      {inOrder}
                      AND c.owner <> ALL (ARRAY(
                          SELECT p.owner FROM {schema}.{PausesTableName} AS p
                          WHERE p.queue = @queue AND p.owner <> '' AND (p.until IS NULL OR p.until > @now)))
                      AND NOT EXISTS (
                          SELECT 1 FROM {schema}.{PausesTableName} AS q
                          WHERE q.queue = @queue AND q.owner = '' AND (q.until IS NULL OR q.until > @now))
                    -- Fresh recurring work first, the longest due before the others; then history, the newest window first.
                    -- An owner has one fresh window at a time, so taking the newest first would take the owner that is
                    -- furthest behind last, and with every slot busy, not at all. The older parts of a cut window, the
                    -- ones with a slash in their key, are history. jobs_lease_fair has this very expression.
                    ORDER BY (c.status = 'deferred'), c.priority,
                             (CASE WHEN c.mode = 'recurring' AND c.dedup_key NOT LIKE '%/%' THEN 'infinity'::timestamptz ELSE c.window_start END) DESC NULLS LAST,
                             c.next_run_at, c.id
                    LIMIT 1
                    FOR UPDATE OF c SKIP LOCKED)
                RETURNING {leasedColumns}, {ownerName}
                """;
        }

        Lease = LeaseStatement(ordered: false);
        LeaseOrdered = LeaseStatement(ordered: true);

        // A saved page proves the attempt works: the count starts again at this one, so a long job that fails now and
        // then, with progress in between, is never abandoned for failures spread over its whole life.
        // Both say, in the same round trip, whether a pause now covers the job: the way a worker that missed the pause's
        // announcement still stops, at its next page or heartbeat.
        Checkpoint =
            $"""
            UPDATE {table} AS j
            SET cursor = @cursor,
                processed_count = j.processed_count + @processed,
                attempt_count = 1,
                heartbeat_at = @now,
                lease_expires_at = @lease_expires_at,
                updated_at = @now
            WHERE {held}
            RETURNING {PausedOver(schema, "j")}
            """;

        // A page of a second look also adds what it found, in the same statement: a look can be handed back between pages
        // and go on in another process.
        string CheckpointLookStatement(string noted) =>
            $"""
            WITH kept AS (
                UPDATE {table} AS j
                SET cursor = @cursor,
                    processed_count = j.processed_count + @processed,
                    attempt_count = 1,
                    heartbeat_at = @now,
                    lease_expires_at = @lease_expires_at,
                    updated_at = @now
                WHERE {held}
                RETURNING j.queue, j.owner, j.type, j.window_start, {PausedOver(schema, "j")} AS paused
            ),
            noted AS (
                {noted}
            )
            SELECT paused FROM kept
            """;

        // An empty page says nothing about whether the handler can tell what the destination lacks.
        const string counts = "CASE WHEN @processed > 0 THEN @missing IS NOT NULL ELSE v.counts END";

        // The first page of a day's look starts its counts and its way again.
        CheckpointLook = CheckpointLookStatement(
            $"""
            UPDATE {looks} AS v
                SET day = @day,
                    counts = {counts},
                    looked_to = CASE WHEN v.day = @day THEN v.looked_to ELSE k.window_start END,
                    looked_at = @now,
                    records = CASE WHEN v.day = @day THEN v.records ELSE 0 END + @processed,
                    missing = CASE WHEN v.day = @day THEN v.missing ELSE 0 END + @missing,
                    outdated = CASE WHEN v.day = @day THEN v.outdated ELSE 0 END + @outdated
                FROM kept AS k
                WHERE v.queue = k.queue AND v.owner = k.owner AND v.type = k.type
            """);

        // The counts of a look somebody asked for began when it was asked, which names it: a job left over from an
        // earlier one adds nothing.
        CheckpointAskedLook = CheckpointLookStatement(
            $"""
            UPDATE {looks} AS v
                SET counts = {counts},
                    asked_records = v.asked_records + @processed,
                    asked_missing = v.asked_missing + @missing,
                    asked_outdated = v.asked_outdated + @outdated
                FROM kept AS k
                WHERE v.queue = k.queue AND v.owner = k.owner AND v.type = k.type AND v.asked_at = @asked_at
            """);

        // A page of a scan is counted, since the scan rests for each.
        CheckpointScan = CheckpointLookStatement(
            $"""
            UPDATE {looks} AS v
                SET counts = {counts},
                    scan_pages = v.scan_pages + 1,
                    scan_records = v.scan_records + @processed,
                    scan_missing = v.scan_missing + @missing,
                    scan_outdated = v.scan_outdated + @outdated
                FROM kept AS k
                WHERE v.queue = k.queue AND v.owner = k.owner AND v.type = k.type AND v.scan_at = @scan_at
            """);

        // The first page a job saves after a failed attempt shows the API answers again, so the jobs of its queue that
        // failed before this attempt began run now instead of sleeping out their delay: after an outage they would wake
        // one by one, minutes apart. Only jobs that failed before it began, so each is woken once per recovery, not again
        // by every job that recovers beside it. Served by jobs_due; announced by the status trigger, which wakes idle
        // workers at once.
        CheckpointWaking =
            $"""
            WITH kept AS (
                UPDATE {table} AS j
                SET cursor = @cursor,
                    processed_count = j.processed_count + @processed,
                    attempt_count = 1,
                    heartbeat_at = @now,
                    lease_expires_at = @lease_expires_at,
                    updated_at = @now
                WHERE {held}
                RETURNING j.queue, {PausedOver(schema, "j")} AS paused
            ),
            woken AS (
                UPDATE {table} AS w
                SET status = 'pending', next_run_at = @now, updated_at = @now
                FROM kept
                WHERE w.queue = kept.queue AND w.status = 'failed' AND w.next_run_at > @now AND w.updated_at < @attempt_started
                RETURNING w.id
            )
            SELECT kept.paused, (SELECT count(*)::int FROM woken) FROM kept
            """;

        Heartbeat =
            $"""
            UPDATE {table} AS j
            SET heartbeat_at = @now, lease_expires_at = @lease_expires_at, updated_at = @now
            WHERE {held}
            RETURNING {PausedOver(schema, "j")}
            """;

        // Finishing a job also records how far its owner's data now reaches and counts it in its hour, in the same
        // statement: the monitor reads both without scanning jobs, and the counts outlive the rows clean-up deletes. A
        // manual job counts only when its window starts within what is complete, so it never hides a gap, and never past
        // now. The pages are those of this attempt, added up by the worker, so a page costs no write here.
        string CompleteStatement(string noted, string result) =>
            $"""
            WITH done AS (
                UPDATE {table}
                SET status = 'completed',
                    completed_at = @now,
                    error = NULL,
                    cursor = NULL,
                    leased_by = NULL,
                    lease_expires_at = NULL,
                    updated_at = @now
                WHERE {held}
                RETURNING queue, owner, type, mode, window_start, window_end, processed_count
            ),
            {noted},
            counted AS (
                INSERT INTO {stats} AS s (queue, type, hour, completed, records, failures, abandoned, pages, page_ms)
                SELECT queue, type, date_trunc('hour', @now::timestamptz, 'UTC'), 1, processed_count, 0, 0, @pages, @page_ms
                FROM done
                ON CONFLICT (queue, type, hour) DO UPDATE
                SET completed = s.completed + 1, records = s.records + excluded.records,
                    pages = s.pages + excluded.pages, page_ms = s.page_ms + excluded.page_ms
            )
            {result}
            """;

        Complete = CompleteStatement(
            $"""
            noted AS (
                UPDATE {coverage} AS c
                SET completed_to = GREATEST(c.completed_to, CASE WHEN d.mode = 'manual' THEN LEAST(d.window_end, @now) ELSE d.window_end END),
                    completed_at = @now
                FROM done AS d
                WHERE c.queue = d.queue AND c.owner = d.owner AND c.type = d.type
                  AND (d.mode IN ('initial', 'recurring') OR (d.mode = 'manual' AND d.window_start <= c.completed_to))
            )
            """,
            "SELECT count(*)::int FROM done");

        // A second look read again what coverage already counts, so it moves only its own row: how far it looked, and, if
        // it saw a record, from where the next one goes on. Its last job knows whether the owner's looks are small, and
        // counts what the whole look found, once, on the last day it looked at: that hour is over, so it is never the row
        // the job itself is counted in. No row comes back when the lease was lost, or when the owner's looks were
        // forgotten meanwhile.
        CompleteLook = CompleteStatement(
            $"""
            noted AS (
                UPDATE {looks} AS v
                SET looked_to = d.window_end,
                    seen_to = CASE WHEN d.processed_count > 0 THEN GREATEST(v.seen_to, d.window_end) ELSE v.seen_to END,
                    small = CASE WHEN d.window_end = v.day AND v.records > 0 THEN v.records <= @few ELSE v.small END
                FROM done AS d
                WHERE v.queue = d.queue AND v.owner = d.owner AND v.type = d.type
                RETURNING v.day, v.records, v.missing, v.outdated
            ),
            found AS (
                INSERT INTO {stats} AS s (queue, type, hour, looks, missing, outdated)
                SELECT d.queue, d.type, n.day - interval '24 hours', 1, n.missing, n.outdated
                FROM done AS d
                JOIN noted AS n ON n.day = d.window_end
                ON CONFLICT (queue, type, hour) DO UPDATE
                SET looks = s.looks + 1,
                    missing = coalesce(s.missing + excluded.missing, s.missing, excluded.missing),
                    outdated = coalesce(s.outdated + excluded.outdated, s.outdated, excluded.outdated)
            )
            """,
            """
            SELECT (SELECT count(*)::int FROM done), n.records, n.missing, n.outdated, (SELECT d.window_end FROM done AS d WHERE d.window_end = n.day)
            FROM (SELECT 1) AS one LEFT JOIN noted AS n ON true
            """);

        // A look somebody asked for is counted for them only. It says nothing about how often the first reading misses
        // records, since it reads days a daily look has read or is about to.
        CompleteAskedLook = CompleteStatement(
            $"""
            noted AS (
                UPDATE {looks} AS v
                SET asked_done = v.asked_done + 1
                FROM done AS d
                WHERE v.queue = d.queue AND v.owner = d.owner AND v.type = d.type AND v.asked_at = @asked_at
                RETURNING v.asked_to, v.asked_jobs, v.asked_done, v.asked_records, v.asked_missing, v.asked_outdated
            )
            """,
            """
            SELECT (SELECT count(*)::int FROM done), n.asked_records, n.asked_missing, n.asked_outdated,
                   CASE WHEN n.asked_done >= n.asked_jobs THEN n.asked_to END
            FROM (SELECT 1) AS one LEFT JOIN noted AS n ON true
            """);

        // A job of a scan says how far it has read and how long the next one may be. Like a look that was asked for, it is
        // not counted per day: what history missed says nothing about the overlap.
        CompleteScan = CompleteStatement(
            $"""
            noted AS (
                UPDATE {looks} AS v
                SET scanned_to = GREATEST(v.scanned_to, d.window_end),
                    scan_step = (d.window_end - d.window_start) * LEAST({Planning.HistoryScan.MostGrowth}, @few::float8 / GREATEST(d.processed_count, 1))
                FROM done AS d
                WHERE v.queue = d.queue AND v.owner = d.owner AND v.type = d.type AND v.scan_at = @scan_at
                RETURNING v.scan_to, v.scanned_to, v.scan_records, v.scan_missing, v.scan_outdated
            )
            """,
            """
            SELECT (SELECT count(*)::int FROM done), n.scan_records, n.scan_missing, n.scan_outdated,
                   CASE WHEN n.scanned_to >= n.scan_to THEN n.scan_to END
            FROM (SELECT 1) AS one LEFT JOIN noted AS n ON true
            """);

        BeginScans =
            $"""
            UPDATE {looks} AS v
            SET scan_at = b.at, scan_to = b.to_, scanned_to = b.from_, scan_step = NULL,
                scan_pages = 0, scan_records = 0, scan_missing = 0, scan_outdated = 0
            FROM unnest(@owners, @types, @before, @at, @from, @to) AS b(owner, type, before, at, from_, to_)
            WHERE v.queue = @queue AND v.owner = b.owner AND v.type = b.type AND v.scan_at IS NOT DISTINCT FROM b.before
            """;

        // Served by jobs_dedup, one owner and type at a time.
        Loaded =
            $"""
            SELECT t.owner, t.type, j.window_start, j.window_end
            FROM unnest(@owners, @types) AS t(owner, type)
            JOIN {table} AS j ON j.queue = @queue AND j.owner = t.owner AND j.type = t.type
            WHERE j.mode = 'initial' AND starts_with(j.dedup_key, '{Planning.DedupKeys.LoadedPrefix}')
            ORDER BY t.owner, t.type, j.window_start
            """;

        MarkAsked =
            $"""
            UPDATE {looks} AS v
            SET asked_from = a.from_, asked_to = a.to_, asked_jobs = a.jobs
            FROM unnest(@owners, @types, @asked_at, @from, @to, @jobs) AS a(owner, type, at, from_, to_, jobs)
            WHERE v.queue = @queue AND v.owner = a.owner AND v.type = a.type AND v.asked_at = a.at AND v.asked_to IS NULL
            """;

        StartLooks =
            $"""
            INSERT INTO {looks} (queue, owner, type, seen_to, looked_to)
            SELECT @queue, t.owner, t.type, @now, @now
            FROM unnest(@owners, @types) AS t(owner, type)
            ON CONFLICT (queue, owner, type) DO NOTHING
            """;

        Settle =
            $"""
            WITH settled AS (
                UPDATE {table}
                SET status = @status,
                    error = @error,
                    next_run_at = @next_run_at,
                    completed_at = CASE WHEN @status = 'abandoned' THEN @now END,
                    leased_by = NULL,
                    lease_expires_at = NULL,
                    updated_at = @now
                WHERE {held}
                RETURNING queue, type, status
            ),
            counted AS (
                INSERT INTO {stats} AS s (queue, type, hour, completed, records, failures, abandoned, pages, page_ms)
                SELECT queue, type, date_trunc('hour', @now::timestamptz, 'UTC'), 0, 0, 1, (status = 'abandoned')::int, @pages, @page_ms
                FROM settled
                ON CONFLICT (queue, type, hour) DO UPDATE
                SET failures = s.failures + 1, abandoned = s.abandoned + excluded.abandoned,
                    pages = s.pages + excluded.pages, page_ms = s.page_ms + excluded.page_ms
            )
            SELECT count(*)::int FROM settled
            """;

        DeleteOldStats =
            $"""
            DELETE FROM {stats} WHERE hour < @before;
            DELETE FROM {schema}.{ActionsTableName} WHERE at < @before;
            DELETE FROM {schema}.{PausesTableName} WHERE until < @now;
            DELETE FROM {schema}.{BudgetSql.LimitsTableName} WHERE until < @now;
            """;

        Release =
            $"""
            UPDATE {table}
            SET status = 'pending',
                next_run_at = @now,
                attempt_count = GREATEST(attempt_count - 1, 0),
                leased_by = NULL,
                lease_expires_at = NULL,
                updated_at = @now
            WHERE {held}
            """;

        // A worker slot runs one job at a time, so a row still running under its name once the slot moves on is one it
        // could not end: the database went away while it wrote how the attempt ended, or before the lease's answer
        // arrived. The attempt stays counted, as after a takeover. Served by jobs_one_running_per_lane.
        HandBack =
            $"""
            UPDATE {table}
            SET status = 'pending',
                next_run_at = @now,
                leased_by = NULL,
                lease_expires_at = NULL,
                updated_at = @now
            WHERE queue = @queue AND status = 'running' AND leased_by = @worker
            """;

        Postpone =
            $"""
            UPDATE {table}
            SET status = 'pending',
                next_run_at = @next_run_at,
                attempt_count = GREATEST(attempt_count - 1, 0),
                error = @error,
                leased_by = NULL,
                lease_expires_at = NULL,
                updated_at = @now
            WHERE {held}
            """;

        Requeue =
            $"""
            UPDATE {table}
            SET status = 'pending',
                attempt_count = 0,
                next_run_at = @now,
                error = NULL,
                completed_at = NULL,
                leased_by = NULL,
                lease_expires_at = NULL,
                updated_at = @now
            WHERE queue = @queue
              AND status IN ('failed', 'deferred', 'abandoned')
              AND (@owner::text IS NULL OR owner = @owner)
            """;

        // Work done some other way closes its job without a run, so nothing is counted in the hour and no coverage moves.
        // A running job is closed too: clearing its lease and raising the generation makes the late write of the attempt
        // under way miss, so it cannot reopen the job. Planned jobs record what history was loaded and are never closed
        // this way. The rows are found through jobs_dedup.
        CompleteByKey =
            $"""
            UPDATE {table}
            SET status = 'completed',
                completed_at = @now,
                error = NULL,
                cursor = NULL,
                leased_by = NULL,
                lease_expires_at = NULL,
                lease_generation = lease_generation + 1,
                updated_at = @now
            WHERE queue = @queue AND owner = @owner AND type = @type AND dedup_key = ANY(@dedup_keys)
              AND mode = 'manual' AND status <> 'completed'
            """;

        Cancel =
            $"""
            UPDATE {table}
            SET status = 'abandoned', error = @reason, completed_at = @now, updated_at = @now
            WHERE queue = @queue AND owner = @owner AND status IN ('pending', 'failed', 'deferred')
            """;

        // The summary answers what was planned; only the open rows, which retention never deletes, say what is still
        // under way. Those are few, and the jobs_open index finds them per owner and type.
        Coverage =
            $"""
            SELECT c.owner,
                   c.type,
                   c.has_initial,
                   c.initial_from,
                   c.covered_to,
                   c.covered_before,
                   coalesce(o.any_outstanding, false),
                   coalesce(o.recurring_outstanding, false),
                   c.last_planned_at,
                   c.last_recurring_at,
                   o.abandoned_from,
                   o.abandoned,
                   c.completed_to,
                   o.open_recurring_from,
                   v.seen_to,
                   v.looked_to,
                   v.day,
                   v.small,
                   coalesce(o.looking, false),
                   coalesce(o.look_given_up, false),
                   o.open_history_to,
                   CASE WHEN v.asked_to IS NULL THEN v.asked_at END,
                   v.asked_from,
                   v.asked_by,
                   v.counts,
                   v.scan_at,
                   v.scan_to,
                   v.scanned_to,
                   v.scan_step,
                   v.scan_pages,
                   coalesce(o.scanning, false),
                   coalesce(o.scan_given_up, false)
            FROM {coverage} AS c
            LEFT JOIN {looks} AS v ON v.queue = c.queue AND v.owner = c.owner AND v.type = c.type
            LEFT JOIN LATERAL (
                SELECT bool_or(j.mode <> 'manual' AND j.status IN {Outstanding}) AS any_outstanding,
                       bool_or(j.mode = 'recurring' AND j.status IN {Outstanding}) AS recurring_outstanding,
                       min(j.window_start) FILTER (WHERE j.mode = 'recurring' AND j.status = 'abandoned') AS abandoned_from,
                       array_agg(j.id) FILTER (WHERE j.mode = 'recurring' AND j.status = 'abandoned') AS abandoned,
                       min(j.window_start) FILTER (WHERE j.mode = 'recurring') AS open_recurring_from,
                       bool_or(j.mode = 'manual' AND NOT {IsScan("j")} AND j.status IN {Outstanding}) AS looking,
                       bool_or(j.mode = 'manual' AND NOT {IsScan("j")} AND j.status = 'abandoned') AS look_given_up,
                       bool_or(j.mode = 'manual' AND {IsScan("j")} AND j.status IN {Outstanding}) AS scanning,
                       bool_or(j.mode = 'manual' AND {IsScan("j")} AND j.status = 'abandoned') AS scan_given_up,
                       max(j.window_end) FILTER (WHERE j.mode = 'initial' AND j.status IN {Outstanding}) AS open_history_to
                FROM {table} AS j
                WHERE j.queue = c.queue AND j.owner = c.owner AND j.type = c.type
                  AND j.status <> 'completed' AND (j.mode IN ('initial', 'recurring') OR {IsLook("j")} AND NOT {IsAskedLook("j")})
            ) AS o ON true
            WHERE c.queue = @queue AND c.owner = ANY(@owners)
            """;

        ForgetOwner =
            $"""
            WITH forgotten AS (
                DELETE FROM {coverage} WHERE queue = @queue AND owner = @owner
            ),
            unlooked AS (
                DELETE FROM {looks} WHERE queue = @queue AND owner = @owner
            ),
            unnamed AS (
                DELETE FROM {owners} WHERE queue = @queue AND owner = @owner
            )
            DELETE FROM {table} WHERE queue = @queue AND owner = @owner
            """;

        // Initial jobs stay: they are bounded by the horizon, progress counts them, and they record what history was
        // loaded. Recurring and manual jobs are what grows with time.
        DeleteCompleted =
            $"""
            DELETE FROM {table}
            WHERE id IN (
                SELECT id
                FROM {table}
                WHERE queue = ANY(@queues) AND status = 'completed' AND mode <> 'initial' AND completed_at < @before
                LIMIT @batch
                FOR UPDATE SKIP LOCKED)
            """;

        // Only manual jobs: an abandoned slice of history waits for a requeue and is bounded, and an abandoned recurring job
        // is replaced by the next period's. Ordered queues are left out by the caller: there an abandoned job holds its lane
        // until a person skips it. Served by jobs_open, whose rows are the few jobs not completed.
        DeleteAbandoned =
            $"""
            DELETE FROM {table}
            WHERE id IN (
                SELECT id
                FROM {table}
                WHERE queue = ANY(@queues) AND status = 'abandoned' AND mode = 'manual' AND completed_at < @before
                LIMIT @batch
                FOR UPDATE SKIP LOCKED)
            """;

        RecordCleanUp =
            $"""
            INSERT INTO {schema}.{CleanUpsTableName} AS c
                (application, ran_at, succeeded, completed_deleted, abandoned_deleted, buckets_deleted, failure,
                 keep_completed, keep_abandoned)
            VALUES (@application, @ran_at, @succeeded, @completed, @abandoned, @buckets, @failure,
                    @keep_completed, @keep_abandoned)
            ON CONFLICT (application) DO UPDATE
            SET ran_at = excluded.ran_at, succeeded = excluded.succeeded, completed_deleted = excluded.completed_deleted,
                abandoned_deleted = excluded.abandoned_deleted, buckets_deleted = excluded.buckets_deleted,
                failure = excluded.failure, keep_completed = excluded.keep_completed, keep_abandoned = excluded.keep_abandoned
            """;

        // What an operator set for this application; no row, or a null period, keeps the application's settings.
        Retention =
            $"""
            SELECT keep_completed, keep_abandoned FROM {schema}.{RetentionTableName} WHERE application = @application
            """;

        Progress =
            $"""
            SELECT count(*)::int,
                   (count(*) FILTER (WHERE status = 'completed'))::int,
                   (count(*) FILTER (WHERE status IN {Outstanding}))::int,
                   (count(*) FILTER (WHERE status = 'abandoned'))::int
            FROM {table}
            WHERE queue = @queue AND owner = @owner AND mode = 'initial'
            """;

        const string filters =
            """
            (@queue::text IS NULL OR j.queue = @queue)
              AND (@owner::text IS NULL OR j.owner = @owner)
              AND (@status::text IS NULL OR j.status = @status)
              AND (@type::text IS NULL OR j.type = @type)
            """;

        var found =
            $"""
            SELECT o.queue, o.owner, o.name, o.owner_values FROM {owners} AS o
            WHERE (@queue::text IS NULL OR o.queue = @queue)
              AND (o.owner ILIKE @search OR o.name ILIKE @search)
            """;

        List =
            $"""
            SELECT {listedColumns}, {ownerName}
            FROM {table} AS j
            WHERE {filters}
              AND (@before::bigint IS NULL OR j.id < @before)
            ORDER BY j.id DESC
            LIMIT @limit
            """;

        // Owners first, from their small table, then each one's newest jobs through jobs_owner. Filtering the jobs by a
        // search instead walked the whole table backwards when few or none matched: 190 ms on a million jobs, against
        // under a millisecond this way and 18 ms when every owner matches.
        ListFound =
            $"""
            SELECT {listedColumns}, o.name, o.owner_values::text
            FROM ({found}) AS o
            CROSS JOIN LATERAL (
                SELECT *
                FROM {table} AS j
                WHERE j.queue = o.queue AND j.owner = o.owner AND {filters}
                  AND (@before::bigint IS NULL OR j.id < @before)
                ORDER BY j.id DESC
                LIMIT @limit
            ) AS j
            ORDER BY j.id DESC
            LIMIT @limit
            """;

        Count =
            $"""
            SELECT count(*) FROM {table} AS j
            WHERE {filters}
              AND (@search::text IS NULL OR (j.queue, j.owner) IN (SELECT f.queue, f.owner FROM ({found}) AS f))
            """;

        Find = $"SELECT {leasedColumns}, {ownerName} FROM {table} AS j WHERE j.id = @id";

        LockSchema = "SELECT pg_advisory_xact_lock(hashtext('synclane.schema'))";
        AppliedMigrations = $"SELECT version FROM {schema}.{Migrations.TableName}";
        HasMigrationTable = "SELECT to_regclass(@name) IS NOT NULL";
    }

    public string Schema { get; }

    /// <summary>Adds the owners of a planning round and the names they were given. Runs with the coverage read.</summary>
    public string RememberOwners { get; }

    /// <summary>
    /// Inserts planned jobs, replaces abandoned recurring ones and updates the summary. Returns how many were created
    /// and how many rows the planner's statistics say the table had.
    /// </summary>
    public string Enqueue { get; }

    /// <summary>
    /// Refreshes the statistics of the jobs table. Skips it, instead of waiting, when autovacuum is busy with it; a
    /// user that does not own the table gets a warning and nothing else.
    /// </summary>
    public string Analyze { get; }

    /// <summary>The same as <see cref="Enqueue"/> for one job. Returns its id, or nothing when it exists.</summary>
    public string EnqueueOne { get; }

    /// <summary>Deletes the completed manual job with a key, before <see cref="EnqueueOrReplace"/> inserts its successor.</summary>
    public string DeleteCompletedByKey { get; }

    /// <summary>
    /// Enqueues one manual job, or lets the manual job with its key take its place. Returns the id and whether the row
    /// is new, or nothing when the key belongs to a planned job.
    /// </summary>
    public string EnqueueOrReplace { get; }

    /// <summary>Records history loaded elsewhere as completed initial jobs, and updates the summary.</summary>
    public string MarkLoaded { get; }

    public string Lease { get; }

    /// <summary>The lease of an ordered queue: a lane's jobs in the order they were created.</summary>
    public string LeaseOrdered { get; }

    public string Checkpoint { get; }

    /// <summary>Saves a page as <see cref="Checkpoint"/> does, and runs now the jobs of the queue that failed before the attempt began.</summary>
    public string CheckpointWaking { get; }

    /// <summary>Saves a page of a second look as <see cref="Checkpoint"/> does, with what the page found.</summary>
    public string CheckpointLook { get; }

    /// <summary><see cref="CheckpointLook"/> for a look somebody asked for.</summary>
    public string CheckpointAskedLook { get; }

    /// <summary><see cref="CheckpointLook"/> for a scan of the history.</summary>
    public string CheckpointScan { get; }

    public string Heartbeat { get; }

    public string Complete { get; }

    /// <summary>Ends a job of a second look as <see cref="Complete"/> does, and returns what the look has found so far.</summary>
    public string CompleteLook { get; }

    /// <summary><see cref="CompleteLook"/> for a look somebody asked for.</summary>
    public string CompleteAskedLook { get; }

    /// <summary><see cref="CompleteLook"/> for a scan of the history.</summary>
    public string CompleteScan { get; }

    /// <summary>Begins scans of the history, each only if no other planner has.</summary>
    public string BeginScans { get; }

    /// <summary>The windows marked as loaded elsewhere, of some owners and types.</summary>
    public string Loaded { get; }

    /// <summary>Notes what the planned looks somebody asked for cover, and in how many jobs.</summary>
    public string MarkAsked { get; }

    /// <summary>Starts the second look of owners that have none yet, from now on.</summary>
    public string StartLooks { get; }

    public string Settle { get; }

    public string Release { get; }

    /// <summary>Hands back every job still running under a worker slot's name, which that slot could not end.</summary>
    public string HandBack { get; }

    /// <summary>Hands a job back to run later, without counting the attempt: it only had to wait.</summary>
    public string Postpone { get; }

    public string Requeue { get; }

    /// <summary>Completes an owner's unfinished manual jobs of one type by their dedup keys, a running one included.</summary>
    public string CompleteByKey { get; }

    public string Cancel { get; }

    public string Coverage { get; }

    public string ForgetOwner { get; }

    public string DeleteCompleted { get; }

    public string DeleteAbandoned { get; }

    public string RecordCleanUp { get; }

    public string MissingOwners { get; }

    public string Retention { get; }

    public string DeleteOldStats { get; }

    public string Progress { get; }

    public string List { get; }

    /// <summary>The same as <see cref="List"/> for the owners whose key or name matches <c>@search</c>.</summary>
    public string ListFound { get; }

    public string Count { get; }

    public string Find { get; }

    public string LockSchema { get; }

    public string AppliedMigrations { get; }

    public string HasMigrationTable { get; }
}
