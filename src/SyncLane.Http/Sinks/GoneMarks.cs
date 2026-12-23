using Npgsql;
using NpgsqlTypes;

namespace SyncLane.Http;

/// <summary>What a whole reading of an owner's list said about the records the table holds.</summary>
/// <param name="Live">The records of the owner that were not marked before.</param>
/// <param name="Missing">Those of them the list did not have.</param>
/// <param name="Held">Whether they were too many to believe, so nothing was written.</param>
/// <param name="Marked">How many were marked as gone.</param>
internal readonly record struct GoneVerdict(long Live, long Missing, bool Held, long Marked);

/// <summary>
/// The SQL that finds the records an API's list no longer has. Each page of a job that reads the list whole stores the
/// keys it saw, in the statement batch that writes its records; the last page compares them with the table.
/// </summary>
/// <remarks>
/// A record that is not in one reading may still be there: a list sorted by change time, newest first, hides a record that
/// changes while it is read. Simulated for a year of hourly readings of 5,000 records, up to 14 living records per owner
/// were missing twice in a row and none three times, hence <see cref="Runs"/>. An API that answers with half a list for a while
/// does so in every reading of that while, hence <see cref="Patience"/> and the share of records that may be missing.
/// </remarks>
internal sealed class GoneMarks
{
    /// <summary>How many readings in a row must miss a record.</summary>
    public const int Runs = 3;

    /// <summary>So few missing records are believed whatever their share is: in a small account one is already many percent.</summary>
    public const int AlwaysBelieved = 20;

    /// <summary>What the name of the table of readings adds to the destination's.</summary>
    public const string Suffix = "_reading";

    /// <summary>How long a record must have been missing, however often the list is read.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromHours(1);

    private readonly string _record;
    private readonly string _compare;
    private readonly string _forget;
    private readonly double _atMost;

    public GoneMarks(string table, double atMost)
    {
        var readings = table + Suffix;
        _atMost = atMost;
        _record =
            $"""
            INSERT INTO {readings} (owner, job, before, count, asked_at, keys)
            VALUES (@owner, @job, @before, @count, @asked, @keys)
            """;

        // A reading is whole when its pages form a chain from the first record to the last page: each one starts at the
        // count another ended at. A page written by a process without marks, or by one that cleaned up, breaks it.
        _compare =
            $"""
            WITH pages AS (
                SELECT before, count, asked_at, keys FROM {readings} WHERE owner = @owner AND job = @job
            ), reading AS (
                SELECT min(asked_at) AS started,
                       bool_and(before = 0 OR before IN (SELECT before + count FROM pages WHERE count > 0)) AS whole
                FROM pages
            ), seen AS (
                SELECT DISTINCT unnest(keys) AS key FROM pages
            ), held AS (
                SELECT t.key, s.key IS NULL AND t.changed_at < r.started AS missing
                FROM {table} t CROSS JOIN reading r LEFT JOIN seen s ON s.key = t.key
                WHERE t.owner = @owner AND t.gone_at IS NULL AND r.whole
            ), counted AS (
                SELECT count(*) AS live, count(*) FILTER (WHERE missing) AS missing FROM held
            ), verdict AS (
                SELECT live, missing,
                       @at_most < 1 AND missing > 0
                       AND (missing > {AlwaysBelieved} AND missing > @at_most * live OR NOT EXISTS (SELECT 1 FROM seen)) AS too_many
                FROM counted
            ), marked AS (
                UPDATE {table} t
                SET missing_since = coalesce(t.missing_since, @now),
                    missing_runs = t.missing_runs + 1,
                    gone_at = CASE WHEN t.missing_runs + 1 >= {Runs} AND t.missing_since <= @now - @patience THEN @now END
                FROM held h, verdict v
                WHERE t.owner = @owner AND t.key = h.key AND h.missing AND NOT v.too_many
                RETURNING t.gone_at
            )
            SELECT live, missing, too_many, (SELECT count(gone_at) FROM marked) FROM verdict
            """;
        _forget = $"DELETE FROM {readings} WHERE owner = @owner";
    }

    /// <summary>
    /// The columns and the table marks need, for a table that may already have rows. A new column with a constant default
    /// rewrites none of them.
    /// </summary>
    public static string Script(string table) =>
        $"""


            ALTER TABLE {table}
                ADD COLUMN IF NOT EXISTS gone_at       timestamptz,
                ADD COLUMN IF NOT EXISTS missing_since timestamptz,
                ADD COLUMN IF NOT EXISTS missing_runs  integer NOT NULL DEFAULT 0;

            CREATE TABLE IF NOT EXISTS {table}{Suffix} (
                owner    text        NOT NULL,
                job      bigint      NOT NULL,
                before   bigint      NOT NULL,
                count    integer     NOT NULL,
                asked_at timestamptz NOT NULL,
                keys     text[]      NOT NULL
            );

            CREATE INDEX IF NOT EXISTS {table.Split('.')[^1]}{Suffix}_owner ON {table}{Suffix} (owner, job);
            """;

    /// <summary>
    /// The upsert's end for a table with marks. A record that is read again is not missing, even when nothing in it
    /// changed; its content is still replaced only by a changed copy that is not older.
    /// </summary>
    public const string UpsertChange =
        """
        SET record = CASE WHEN t.version IS NULL OR EXCLUDED.version >= t.version THEN EXCLUDED.record ELSE t.record END,
            version = CASE WHEN t.version IS NULL OR EXCLUDED.version >= t.version THEN EXCLUDED.version ELSE t.version END,
            changed_at = CASE WHEN t.record IS DISTINCT FROM EXCLUDED.record AND (t.version IS NULL OR EXCLUDED.version >= t.version) THEN EXCLUDED.changed_at ELSE t.changed_at END,
            gone_at = NULL, missing_since = NULL, missing_runs = 0
        WHERE t.missing_since IS NOT NULL
           OR (t.record IS DISTINCT FROM EXCLUDED.record AND (t.version IS NULL OR EXCLUDED.version >= t.version))
        """;

    /// <summary>Stores which keys the page had.</summary>
    public NpgsqlBatchCommand Record(RecordPage page, string[] keys) => new(_record)
    {
        Parameters =
        {
            new("owner", page.Job.Owner),
            new("job", page.Job.Id),
            new("before", page.Job.ProcessedCount),
            new("count", page.Count),
            new("asked", page.AskedAt!.Value.ToUniversalTime()),
            new("keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = keys }
        }
    };

    /// <summary>Compares a reading that has just ended with the table. One row: a <see cref="GoneVerdict"/>.</summary>
    public NpgsqlBatchCommand Compare(RecordPage page, DateTimeOffset now) => new(_compare)
    {
        Parameters =
        {
            new("owner", page.Job.Owner), new("job", page.Job.Id), new("now", now), new("patience", Patience), new("at_most", _atMost)
        }
    };

    /// <summary>
    /// Forgets the owner's readings: this one is over, and one of another job that is still under way loses its start and
    /// says nothing in the end.
    /// </summary>
    public NpgsqlBatchCommand Forget(RecordPage page) => new(_forget) { Parameters = { new("owner", page.Job.Owner) } };
}
