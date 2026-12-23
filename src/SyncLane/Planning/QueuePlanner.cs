using SyncLane.Storage;

namespace SyncLane.Planning;

/// <summary>
/// Plans a queue for a set of owners: one round trip that remembers them and reads what exists, one insert for what is
/// missing.
/// The unique index on the dedup key makes the insert safe when several instances plan at once.
/// </summary>
internal sealed class QueuePlanner(JobStore store, TimeProvider time)
{
    public async Task<int> PlanAsync(QueueOptions queue, IReadOnlyList<JobOwner> owners, CancellationToken cancellationToken)
    {
        if (owners.Count == 0)
            return 0;

        // An owner source that gives values a recipe cannot use fails the round, which the log and the health check show.
        var invalid = owners.Select(OwnerValues.Check).OfType<SyncError>().ToList();
        if (invalid.Count > 0)
            throw new SyncLaneException(invalid);

        var now = time.GetUtcNow();
        var coverage = await store.GetCoverageAsync(queue.Name, owners, now, cancellationToken);

        var missing = owners
            .SelectMany(owner => JobPlanner.Plan(
                queue,
                owner,
                type => coverage.GetValueOrDefault(new CoverageKey(owner.Key, type), TypeCoverage.None),
                now))
            .ToList();

        var asked = owners
            .SelectMany(owner => queue.Types.Select(type => type.Rule is WindowedRule rule
                ? SecondLook.PlanAsked(owner, type, rule, coverage.GetValueOrDefault(new CoverageKey(owner.Key, type.Name), TypeCoverage.None))
                : null))
            .OfType<AskedPlan>()
            .ToList();
        missing.AddRange(asked.SelectMany(look => look.Jobs));

        var planned = await store.EnqueueAsync(queue.Name, missing, now, cancellationToken);

        // A second look starts from now on: what was read before is not looked at again. Once per owner and type.
        var starting = owners
            .SelectMany(owner => queue.Types
                .Where(type => type.Rule is WindowedRule { Verify: true }
                    && coverage.GetValueOrDefault(new CoverageKey(owner.Key, type.Name))?.Look is null)
                .Select(type => (owner.Key, type.Name)))
            .Distinct()
            .ToList();
        if (starting.Count > 0)
            await store.StartLooksAsync(queue.Name, starting, now, cancellationToken);

        // After their jobs: a round that dies in between plans the same jobs again, which the unique index drops.
        if (asked.Count > 0)
            await store.MarkAskedAsync(queue.Name, asked, cancellationToken);

        return planned;
    }
}
