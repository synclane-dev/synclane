using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SyncLane.Http;

/// <summary>
/// Compares the recipes with the declared job types and rate budgets before any hosted service starts, so a missing or
/// misspelt recipe or budget stops the application at start-up instead of failing jobs later. A combination that runs
/// but can lose records is a warning.
/// </summary>
internal sealed partial class RecipeCheck(IEnumerable<SyncLaneOptions> engine, RecipeRegistry recipes, ILogger<RecipeCheck> logger) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (engine.FirstOrDefault() is not { } options)
            return Task.CompletedTask;

        var declared = options.Describe()
            .SelectMany(queue => queue.JobTypes
                .Where(type => type.Handler == typeof(HttpRecipeHandler))
                .Select(type => (Queue: queue.Name, Type: type.Name, Description: type)))
            .ToList();

        var errors = declared
            .Where(type => !recipes.TryGet(type.Type, out _))
            .Select(type => HttpErrors.RecipeMissing(type.Queue, type.Type))
            .Concat(recipes.JobTypes
                .Where(type => declared.TrueForAll(found => found.Type != type))
                .Select(HttpErrors.RecipeUnused))
            .Concat(BudgetsMissing(options))
            .Concat(declared
                .Where(type => type.Description.Verify && recipes.TryGet(type.Type, out var binding) && binding.Postgres is null)
                .Select(type => HttpErrors.VerifyNeedsPostgres(type.Queue, type.Type)))
            .ToList();

        if (errors.Count > 0)
            throw new SyncLaneException(errors);

        WarnOfHistoryReadForward(declared.Select(type => (type.Queue, type.Description)));
        WarnOfNumberedWindows(declared.Select(type => (type.Queue, type.Description)));
        WarnOfLateChanges(declared.Select(type => (type.Queue, type.Description)));
        WarnOfMarksNeverMade(declared.Select(type => (type.Queue, type.Description)));
        WarnOfParallelWithoutVersion(declared.Select(type => (type.Queue, type.Description)));
        return Task.CompletedTask;
    }

    /// <summary>
    /// A record that changes while history is read can be in two slices. Read one after the other, the copy stored last
    /// is the newer one; read at once, either can be last.
    /// </summary>
    private void WarnOfParallelWithoutVersion(IEnumerable<(string Queue, JobTypeDescription Type)> declared)
    {
        foreach (var (queue, type) in declared)
        {
            if (type.Parallel > 1 && recipes.TryGet(type.Name, out var binding) && binding.Postgres is { KeepsNewest: false })
                LogParallelWithoutVersion(type.Name, queue, type.Parallel);
        }
    }

    /// <summary>
    /// No later window reads history again, so a record its pages skipped is lost whatever the overlap is. Read from the
    /// last page to the first nothing is skipped, but only a list that the API ends at the window's end can be read so.
    /// </summary>
    private void WarnOfHistoryReadForward(IEnumerable<(string Queue, JobTypeDescription Type)> declared)
    {
        foreach (var (queue, type) in declared)
        {
            // Only a windowed type has an overlap.
            if (type.Overlap is not null && recipes.TryGet(type.Name, out var binding) && binding.Recipe.SkipsInHistory)
                LogHistoryReadForward(type.Name, queue);
        }
    }

    /// <summary>
    /// A page number points at a place in a list, not at a record. When a record of the window changes while the job
    /// pages, it leaves its place and the records after it move up, so the next page starts one late and a record is
    /// skipped; unless it changes again, no later window reads it. A window that starts an <c>every</c> earlier reads
    /// each record a second time, a period later, which closes that hole.
    /// </summary>
    private void WarnOfNumberedWindows(IEnumerable<(string Queue, JobTypeDescription Type)> declared)
    {
        foreach (var (queue, type) in declared)
        {
            if (type is { Every: { } every, Overlap: { } overlap } && overlap < every
                && recipes.TryGet(type.Name, out var binding) && binding.Recipe.Paginator is NumberedPagination)
                LogNumberedWindow(type.Name, queue, overlap, every);
        }
    }

    /// <summary>
    /// A change that shows up late keeps the time it was made, so it lands in a window that may already have been read.
    /// Only a window that starts at least that much before the last one ended reads it.
    /// </summary>
    private void WarnOfLateChanges(IEnumerable<(string Queue, JobTypeDescription Type)> declared)
    {
        foreach (var (queue, type) in declared)
        {
            if (type is { Every: not null, Overlap: { } overlap }
                && recipes.TryGet(type.Name, out var binding) && binding.Recipe.Recipe.Window?.LateBy is { } seconds
                && TimeSpan.FromSeconds(seconds) is var lateBy && overlap < lateBy)
                LogLateChanges(type.Name, queue, lateBy, overlap);
        }
    }

    /// <summary>Only a run that is planned again and again and reads the whole list can say that a record is gone.</summary>
    private void WarnOfMarksNeverMade(IEnumerable<(string Queue, JobTypeDescription Type)> declared)
    {
        foreach (var (queue, type) in declared)
        {
            if (type is not { Every: not null, Overlap: null } && recipes.TryGet(type.Name, out var binding) && binding.Postgres?.GoneAtMost is not null)
                LogMarksNeverMade(type.Name, queue);
        }
    }

    private IEnumerable<SyncError> BudgetsMissing(SyncLaneOptions options)
    {
        var budgets = options.DescribeBudgets().Select(budget => budget.Name).ToHashSet(StringComparer.Ordinal);
        return recipes.Recipes
            .Where(recipe => recipe.Rate is { } rate && !budgets.Contains(rate.Budget))
            .Select(recipe => HttpErrors.BudgetMissing(recipe.Name, recipe.Rate!.Budget));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job type {JobType} on queue {Queue} pages by number or offset, and its recipe does not send {{{{window.end}}}}, so each slice of history is read once, from the first page to the last. A record that changes meanwhile moves the records after it up a place, and one of them can be skipped for good. Send {{{{window.end}}}} if the API takes an end: history is then read from the last page to the first, which skips none. If it does not, page by changeTime if the list can be sorted by when records changed, or by a cursor if the API has one, or set pagination.order to forward to accept this.")]
    private partial void LogHistoryReadForward(string jobType, string queue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job type {JobType} on queue {Queue} pages by number or offset over windows whose overlap, {Overlap}, is shorter than every, {Every}. A record that changes while a window is read moves the records after it up a place, and one of them can be skipped for good. Set overlap to at least {Every} in Windowed(...), so each record is read by two windows.")]
    private partial void LogNumberedWindow(string jobType, string queue, TimeSpan overlap, TimeSpan every);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job type {JobType} on queue {Queue} has a table with MarkGone, but it is not declared as a Snapshot with every, so no run reads the whole list again and nothing is ever marked as gone. Declare it with Snapshot(..., every: ...), or remove MarkGone.")]
    private partial void LogMarksNeverMade(string jobType, string queue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job type {JobType} on queue {Queue} reads a list in which a change can take {LateBy} to show up, as its recipe's window.lateBy says, but its windows overlap by {Overlap}. A change that shows up after the window it belongs to was read is never read, unless it changes again. Set overlap to at least {LateBy} in Windowed(...).")]
    private partial void LogLateChanges(string jobType, string queue, TimeSpan lateBy, TimeSpan overlap);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job type {JobType} on queue {Queue} reads {Parallel} slices of an owner's history at once, but its table does not compare versions. Of a record that changes meanwhile, the older copy can be stored last. Name the field that says when a record changed with VersionedBy(...).")]
    private partial void LogParallelWithoutVersion(string jobType, string queue, int parallel);
}
