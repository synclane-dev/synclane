namespace SyncLane.Http;

/// <summary>Settings and recipes of the HTTP source, given to <see cref="HttpSourceServiceCollectionExtensions.AddSyncLaneHttp"/>.</summary>
public sealed class HttpSourceOptions
{
    private readonly List<HttpRecipeBinding> _bindings = [];
    private readonly List<SyncError> _errors = [];
    private readonly List<(string Name, Type Type)> _signers = [];

    /// <summary>
    /// How long one request may take, from sending it to reading the last byte: a page, or a token from an OAuth 2.0
    /// token endpoint. Default 100 seconds.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>The largest response read, in bytes. A larger one fails the job. Default 16 MiB.</summary>
    public long MaxResponseBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// The longest wait taken from a <c>Retry-After</c> header. A longer one, by mistake or by design of the other side,
    /// is cut to this. Default one hour.
    /// </summary>
    public TimeSpan MaxRetryAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The most pages a job's window may hold with page or offset paging. A job that needs more is abandoned, which stops an API that
    /// ignores the page parameter from being read forever. Default 1,000.
    /// </summary>
    public int MaxPagesPerJob { get; set; } = 1000;

    /// <summary>The <c>User-Agent</c> sent when a recipe sets none. Some APIs refuse requests without one.</summary>
    public string UserAgent { get; set; } = $"SyncLane.Http/{typeof(HttpSourceOptions).Assembly.GetName().Version?.ToString(3)}";

    /// <summary>The pauses before a page's request is sent again after a 408, 500, 502, 503 or 504; tests make them zero.</summary>
    internal TimeSpan[] Pauses { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];

    internal IReadOnlyList<HttpRecipeBinding> Bindings => _bindings;

    internal Type? CredentialStore { get; private set; }

    internal IReadOnlyList<(string Name, Type Type)> Signers => _signers;

    /// <summary>
    /// Uses <typeparamref name="TStore"/> to look up owners' credentials for recipes with <c>auth</c>. It is resolved from
    /// the scope of each page, so it may use a scoped database context.
    /// </summary>
    public HttpSourceOptions Credentials<TStore>() where TStore : class, ICredentialStore
    {
        CredentialStore = typeof(TStore);
        return this;
    }

    /// <summary>
    /// Registers <typeparamref name="TSigner"/> for recipes whose <c>auth.signer</c> is <paramref name="name"/>. It is
    /// resolved from the scope of each page.
    /// </summary>
    public HttpSourceOptions Signer<TSigner>(string name) where TSigner : class, IRequestSigner
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _signers.Add((name, typeof(TSigner)));
        return this;
    }

    /// <summary>Registers a recipe for a job type. Every problem with the recipe is reported when the application starts.</summary>
    /// <param name="jobType">The job type, as declared on the queue with <c>HttpRecipeHandler</c>.</param>
    /// <param name="recipe">The recipe.</param>
    public HttpRecipeBinding Recipe(string jobType, HttpRecipe recipe)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentNullException.ThrowIfNull(recipe);

        var compiled = CompiledRecipe.Compile(recipe);
        if (!compiled.Succeeded)
            _errors.AddRange(compiled.Errors);

        return Bind(jobType, compiled.Value);
    }

    /// <summary>Registers a recipe written as JSON for a job type. Every problem is reported when the application starts.</summary>
    /// <param name="jobType">The job type, as declared on the queue with <c>HttpRecipeHandler</c>.</param>
    /// <param name="json">The recipe as JSON; see docs/recipes.md.</param>
    public HttpRecipeBinding Recipe(string jobType, string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentNullException.ThrowIfNull(json);

        var parsed = HttpRecipe.Parse(json);
        if (!parsed.Succeeded)
        {
            _errors.AddRange(parsed.Errors);
            return Bind(jobType, null);
        }

        return Recipe(jobType, parsed.Value!);
    }

    /// <summary>Every problem with the settings and recipes, in the order found.</summary>
    internal IReadOnlyList<SyncError> Validate()
    {
        var errors = new List<SyncError>(_errors);

        if (Timeout <= TimeSpan.Zero)
            errors.Add(HttpErrors.OptionInvalid(nameof(Timeout), "must be longer than zero"));

        if (MaxResponseBytes < 1024)
            errors.Add(HttpErrors.OptionInvalid(nameof(MaxResponseBytes), "must be at least 1024"));

        if (MaxPagesPerJob < 1)
            errors.Add(HttpErrors.OptionInvalid(nameof(MaxPagesPerJob), "must be at least 1"));

        if (MaxRetryAfter <= TimeSpan.Zero)
            errors.Add(HttpErrors.OptionInvalid(nameof(MaxRetryAfter), "must be longer than zero"));

        if (string.IsNullOrWhiteSpace(UserAgent) || UserAgent.AsSpan().ContainsAny('\r', '\n'))
            errors.Add(HttpErrors.OptionInvalid(nameof(UserAgent), "must be one line of text"));

        errors.AddRange(_bindings
            .GroupBy(binding => binding.JobType, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => HttpErrors.RecipeDeclaredTwice(group.Key)));

        errors.AddRange(_bindings.Where(binding => !binding.HasSink).Select(binding => HttpErrors.SinkMissing(binding.JobType)));
        errors.AddRange(_bindings.Where(binding => binding.Postgres is not null).SelectMany(binding => binding.Postgres!.Validate(binding.JobType, binding.Recipe)));

        // Each of two types on one table would find the other's records missing from its own list.
        errors.AddRange(_bindings
            .Where(binding => binding.Postgres is not null)
            .GroupBy(binding => (binding.Postgres!.ConnectionString, binding.Postgres.Schema, binding.Postgres.Table))
            .Where(group => group.Count() > 1)
            .SelectMany(group => group)
            .Where(binding => binding.Postgres!.GoneAtMost is not null)
            .Select(binding => HttpErrors.SinkSettingInvalid(binding.JobType, nameof(PostgresSinkOptions.MarkGone),
                $"needs a table that no other job type writes to, and another one writes to '{binding.Postgres!.Table}' too: the records of one would look gone to the other. Give each its own table")));
        errors.AddRange(_bindings.Where(binding => binding.Http is not null).SelectMany(binding => binding.Http!.Validate(binding.JobType)));

        errors.AddRange(_signers
            .GroupBy(signer => signer.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => HttpErrors.OptionInvalid($"Signer(\"{group.Key}\")", "is registered twice; register one signer per name")));

        var authenticated = _bindings
            .Select(binding => binding.Recipe)
            .Where(recipe => recipe?.Auth is not null)
            .DistinctBy(recipe => recipe.Name, StringComparer.Ordinal)
            .ToList();

        if (CredentialStore is null)
            errors.AddRange(authenticated.Select(recipe => HttpErrors.CredentialStoreMissing(recipe.Name)));

        errors.AddRange(authenticated
            .Where(recipe => recipe.Auth is SignedAuth signed && !_signers.Any(signer => signer.Name == signed.Signer))
            .Select(recipe => HttpErrors.SignerMissing(recipe.Name, ((SignedAuth)recipe.Auth!).Signer)));

        return errors;
    }

    private HttpRecipeBinding Bind(string jobType, CompiledRecipe? recipe)
    {
        // A recipe with errors still gets a binding, so the chained WriteTo works and every error is reported together.
        var binding = new HttpRecipeBinding(jobType, recipe!);
        _bindings.Add(binding);
        return binding;
    }
}
