using System.Text.RegularExpressions;

namespace SyncLane.Http;

/// <summary>
/// Where and how a recipe's records are written to PostgreSQL, set in
/// <see cref="HttpRecipeBinding.WriteToPostgres"/>. Every setting has a default: the database and schema SyncLane
/// already uses, and records keyed by <c>$.id</c> when every record has a unique one.
/// </summary>
public sealed partial class PostgresSinkOptions
{
    private readonly RecordKeySettings _keys = new();

    internal PostgresSinkOptions(string table) => Table = table;

    /// <summary>The table, a lower-case identifier such as <c>shop_orders</c>. Created at first use when <c>CreateSchema</c> is on.</summary>
    public string Table { get; }

    /// <summary>The schema of the table. Defaults to the schema SyncLane keeps its jobs in.</summary>
    public string? Schema { get; set; }

    /// <summary>The database. Defaults to the one SyncLane keeps its jobs in.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Keys records by the values at <paramref name="paths"/>, such as <c>$.id</c>, or several for a composite key.</summary>
    public PostgresSinkOptions KeyedBy(params string[] paths)
    {
        _keys.KeyedBy(paths);
        return this;
    }

    /// <summary>Keys records by a hash of their content: for records that never change, such as events or ledger lines.</summary>
    public PostgresSinkOptions KeyedByContent()
    {
        _keys.KeyedByContent();
        return this;
    }

    /// <summary>
    /// Reads a version at <paramref name="path"/>, a number or an ISO 8601 time, so an older copy of a record never
    /// replaces a newer one. Use the field the API updates when a record changes, such as <c>$.updated_at</c>.
    /// </summary>
    public PostgresSinkOptions VersionedBy(string path)
    {
        _keys.VersionedBy(path);
        return this;
    }

    /// <summary>
    /// Marks the records the API's list no longer has: their row stays and gets the time in <c>gone_at</c>, so
    /// <c>WHERE gone_at IS NULL</c> gives the ones that are there. A record that comes back loses the mark. For job types
    /// declared with <c>Snapshot</c>, which read the whole list on each run; it sends no request of its own.
    /// </summary>
    /// <remarks>
    /// A record is marked when three runs in a row, over at least an hour, read the list to its end without it. SyncLane
    /// cannot tell a deleted record from one the list stopped showing, for example because a permission or a filter
    /// changed. When a run misses more than 20 records and more than <paramref name="atMost"/> of the owner's, or gets an
    /// empty list, nothing is marked and a warning says so. Not for lists paged by number or offset: a record can move to
    /// a page already read, and look gone.
    /// </remarks>
    /// <param name="atMost">
    /// The largest share of an owner's records that one run may miss and be believed. The default, 0.02, fits a list from
    /// which records are deleted now and then. Raise it for one that large parts leave at once, such as open orders; 1
    /// believes every answer, an empty list too.
    /// </param>
    public PostgresSinkOptions MarkGone(double atMost = 0.02)
    {
        GoneAtMost = atMost;
        return this;
    }

    /// <summary>The setting of <see cref="MarkGone"/>, or <c>null</c> when nothing is marked.</summary>
    internal double? GoneAtMost { get; private set; }

    internal RecordIdentity Identity => _keys.Identity;

    /// <summary>Whether an older copy of a record can never end up in the table: it has a version, or never changes.</summary>
    internal bool KeepsNewest => _keys.ByContent || Identity.Version is not null;

    /// <summary>Checks the settings for <paramref name="type"/>, and builds the identity when they can work.</summary>
    internal List<SyncError> Validate(string type, CompiledRecipe? recipe = null)
    {
        var errors = new List<SyncError>();
        if (!Identifier().IsMatch(Table))
            errors.Add(HttpErrors.SinkSettingInvalid(type, "table", $"'{Table}' must be a lower-case identifier: letters, digits and underscores, starting with a letter or underscore, at most 63"));

        if (Schema is not null && !Identifier().IsMatch(Schema))
            errors.Add(HttpErrors.SinkSettingInvalid(type, "schema", $"'{Schema}' must be a lower-case identifier: letters, digits and underscores, starting with a letter or underscore, at most 63"));

        if (ConnectionString is not null && string.IsNullOrWhiteSpace(ConnectionString))
            errors.Add(HttpErrors.SinkSettingInvalid(type, "connection string", "must not be empty; leave it out to use SyncLane's database"));

        _keys.Validate(type, errors);
        if (GoneAtMost is { } atMost)
            errors.AddRange(WhyNotMark(atMost, recipe).Select(rule => HttpErrors.SinkSettingInvalid(type, nameof(MarkGone), rule)));

        return errors;
    }

    private IEnumerable<string> WhyNotMark(double atMost, CompiledRecipe? recipe)
    {
        if (atMost is not (> 0 and <= 1))
            yield return "takes a share above 0 and up to 1, such as 0.02 for two in a hundred";

        if (Identifier().IsMatch(Table) && !Identifier().IsMatch(Table + GoneMarks.Suffix))
            yield return $"needs a table name of at most {63 - GoneMarks.Suffix.Length} characters, because it keeps what it has read in {Table}{GoneMarks.Suffix}";

        if (_keys.ByContent)
            yield return "cannot be used with KeyedByContent: a record that changes gets another key, and would look gone under the old one. Key records by an id";

        if (recipe is null)
            yield break;

        if (recipe.UsesWindow)
            yield return "needs a recipe that reads the whole list, and this one asks for a window of time. Declare a second recipe without {{window.start}} and {{window.end}}, on a table of its own, with Snapshot(...)";

        if (recipe.Recipe.Pagination is { Type: PaginationType.Page or PaginationType.Offset })
            yield return "cannot be used with paging by number or offset: a record that moves to a page already read would look gone. Page by a cursor if the API has one, or leave MarkGone out";
    }

    internal static bool IsIdentifier(string name) => Identifier().IsMatch(name);

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identifier();
}

/// <summary>
/// The SQL of a Postgres destination's table, for teams that apply migrations themselves. Put <see cref="Script"/> in
/// your own migration and set <c>CreateSchema</c> to <c>false</c>.
/// </summary>
public static class PostgresSinkSchema
{
    /// <summary>
    /// Creates the table if it is missing. One row per owner and key: the latest record, its version, when the key was
    /// first seen and when the record last changed. Safe to run more than once.
    /// </summary>
    /// <param name="schema">The schema, as in <see cref="PostgresSinkOptions.Schema"/>.</param>
    /// <param name="table">The table, as in <see cref="PostgresSinkOptions.Table"/>.</param>
    /// <param name="markGone">
    /// Whether to add what <see cref="PostgresSinkOptions.MarkGone"/> needs, to a new table or to one that has rows: the
    /// columns <c>gone_at</c>, <c>missing_since</c> and <c>missing_runs</c>, and a small table for the run under way.
    /// </param>
    public static string Script(string schema, string table, bool markGone = false)
    {
        if (!PostgresSinkOptions.IsIdentifier(schema))
            throw new ArgumentException(HttpErrors.SinkSettingInvalid(null, "schema", $"'{schema}' must be a lower-case identifier").ToString(), nameof(schema));

        if (!PostgresSinkOptions.IsIdentifier(table))
            throw new ArgumentException(HttpErrors.SinkSettingInvalid(null, "table", $"'{table}' must be a lower-case identifier").ToString(), nameof(table));

        return $"""
            CREATE SCHEMA IF NOT EXISTS {schema};

            CREATE TABLE IF NOT EXISTS {schema}.{table} (
                owner         text        NOT NULL,
                key           text        NOT NULL,
                record        jsonb       NOT NULL,
                version       numeric,
                first_seen_at timestamptz NOT NULL,
                changed_at    timestamptz NOT NULL,
                PRIMARY KEY (owner, key)
            );
            """ + (markGone ? GoneMarks.Script($"{schema}.{table}") : "");
    }
}
