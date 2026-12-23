# Planning

Planning decides which jobs exist. It is the part of a sync system that looks easiest and goes wrong most quietly, so it has one rule and this page explains where the rule comes from.

## The rule

> Planning compares the jobs that should exist with the jobs that exist, and adds only what is missing. It can be called at any time, any number of times.

Nothing in the planner remembers that it ran. There is no "already planned" flag, no early exit, no last-run timestamp. The tables are the only memory: the jobs, and `coverage`, a summary of what has been planned per owner and type. The statement that inserts jobs also writes the summary, so the two never disagree, and the planner reads one row per owner and type instead of every job ever created. Old jobs can then be deleted without changing what is planned.

## Two questions, two owners

Most planning bugs come from mixing these up:

| Question | Who answers it | What happens |
| --- | --- | --- |
| A job that should exist has **no row** | The planner | The row is inserted. |
| A row exists but the job **stopped** (failed, deferred, abandoned) | Retry and requeue | The row goes back to `pending`. |

This is why **coverage does not look at status**. A slice of history that was abandoned is still "planned". Bringing it back is the job of a requeue, which keeps its cursor. If the planner counted only healthy rows, it would insert a second row for the same slice while the first one is waiting for its retry, and the two would then fetch the same range.

**One exception: a recurring job that was abandoned is replaced by the next one.** When the next period comes, the planner deletes the abandoned recurring jobs of that owner and type in the same statement that inserts the new one, and the new window starts where the oldest of them started. An account whose credentials were revoked would otherwise add an abandoned row every period, and the windows they missed would stay missed after the credentials are fixed. The newest job always carries the current error. A requeue that comes first still wins: only rows that are still abandoned are deleted.

## What should exist

You declare each job type as one of two kinds. A queue can hold both:

```csharp
lane.AddQueue("shop.stores", queue => queue
    .Owners<ConnectedShops>()
    .Snapshot<ProductHandler>("products", every: TimeSpan.FromHours(6))
    .Windowed<OrderHandler>("orders", horizon: TimeSpan.FromDays(730), slice: TimeSpan.FromDays(30),
        every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(10), verify: true));
```

**Snapshot**: a type that reads everything on each run, like a product list.

- One `initial` job per owner.
- If `every` is set: one `recurring` job per period, as long as no job of the type is still outstanding for that owner.

**Windowed**: a type that reads a range of time, like orders.

- `initial` jobs that cover the range from the horizon to today in slices, newest first. Each slice is read once. One owner's slices are read one after another, or up to `parallel` at once: they are dealt over the owner's lane and `parallel - 1` lanes beside it, named after it with `/history-1` and so on. Slices planned before `parallel` was raised stay in the lane they have.
- If `every` is set: one `recurring` job per period whose window starts where coverage ends (minus `overlap`) and ends at the time of planning. When the API pages by number or offset, set `overlap` to at least `every`: records that change while a window is read move the ones after them, and only a second read finds the one skipped. A recipe that does so with less logs a warning at start-up. With such an overlap, a window planned late is read twice as well: a slow page, a rate budget's pause or a restart makes the next window longer than the overlap, so the window after it reaches back to where that one's new part began. After a window that took over from abandoned ones, it reaches back to where the oldest of them started, since nothing they covered had been read. Once: the window that reads it again is new for only a period.
- A recurring window longer than a slice (and the overlap) is cut into parts at multiples of `slice` since 1970, newest first: the first window of a new owner, which starts at midnight, or the one after an outage. A slice is the most one job should read, so a window that grew past it would otherwise run into the page limit, be given up, and hand the same window to the next one. Like history, the older parts are read once.
- A recipe that pages by number or offset reads a window that is read once from the last page to the first, so that records changing meanwhile make it skip none. For that it must send `{{window.end}}`; one that does not logs a warning at start-up, and pages better by `changeTime` ([Pagination](recipes.md#pagination)).
- If `verify` is set: a second look at finished days, one `manual` job per owner and day, and now and then the next job of a scan of the whole history, both described [below](#a-second-look-at-finished-days).

```
today    = midnight UTC of the current day
covered  = the oldest window_start among the owner's initial jobs, or today if there are none
horizon  = today - Horizon

for each slice from covered back to horizon:      # stops exactly at the horizon
    insert initial job (slice.start, slice.end)

if no recurring job of this type is outstanding and none was created in the current period:
    from  = the newest window_end among all the owner's jobs of this type
    start = from - Overlap, or the oldest start of abandoned recurring jobs if that is earlier
    if Overlap >= every: start = the newest window_end before from, if that is earlier
                         (the start of the abandoned jobs instead, when the newest window replaced some)
    if now - start <= max(Slice, every) + Overlap:
        insert recurring job (start, now), deleting those abandoned recurring jobs
    else:
        cut (start, now) at multiples of max(Slice, every), newest first
        insert the newest part as the recurring job, deleting those abandoned recurring jobs
        insert each older part as a recurring job of its own
```

`covered`, `from`, the window end before it and the creation times come from the summary; whether a job is outstanding or abandoned comes from the open rows, which clean-up never deletes.

The inserts go through `INSERT ... ON CONFLICT DO NOTHING` on the unique index `(queue, owner, type, dedup_key)`. The key is `initial` for a snapshot, `initial:<window start>` for a slice of history and `recurring:<period start>` for a recurring job, with `/<part start>` added for the older parts of one that was cut. So even if two instances compute the same plan at the same moment, each job is created once.

### A second look at finished days

A window is read, stored and never asked about again, so whatever the API left out of its answer that moment is missing for good, and nothing fails: a list that came back empty with a `200`, or a change that showed up later than `overlap` covers. `verify: true` reads each finished day once more and stores what it finds.

```csharp
queue.Windowed<HttpRecipeHandler>("orders", horizon: TimeSpan.FromDays(30), slice: TimeSpan.FromDays(7),
    every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(10), verify: true);
```

- **What it reads.** From where the last look that saw a record ended up to the end of the day before. A look that got an empty list has confirmed nothing, so the next one covers its days too, up to 30 days back.
- **What it costs.** One request per page of records changed since the last look, at least one, for each owner and day. An owner whose last look read more than 1,000 records gets one job per `slice` instead of one per day.
- **When it runs.** Between one and 23 hours after the day and the `overlap` have ended, always at the same time for an owner, so that owners sharing a rate limit do not start together. It waits until the regular windows are through with the day. It has a low priority, one runs at a time per queue, and after ten seconds it lets the owner's new data go first.
- **What it says.** A warning in the log when records were missing or outdated, with how many. A recipe has to send `{{window.end}}` for that: without an end the list also holds what changed a moment ago, so records are stored and not counted. Without `VersionedBy`, a record counts as outdated whenever its JSON differs, also when only a field that changes with every answer does. The monitor shows the latest look of every owner and type (`LastLook` of `GetFreshnessAsync`) and what was missing from each day (`Missing` of `GetVolumeAsync`); an owner nobody looked at has no `LastLook`, and a look that read no records has confirmed nothing.
- **Asked for.** `monitor.VerifyAsync(queue, owner, type)` looks at one owner now, at the last seven days or from a moment you give, at most 30 days ago. It reads up to where the regular windows are through, this morning included. The planner makes its jobs in its next round, one per `slice` (per week for an owner of few records), at normal priority, and new data still goes first. While history of that time is loading it waits, since a record that has not been read yet is not missing. One is under way at a time per owner and type; another call returns it. `LastVerification` of `GetFreshnessAsync` has what it found. It leaves the daily look and its counts as they are.

  ```csharp
  // Leave out "from" for the last seven days.
  var look = await monitor.VerifyAsync("shop.stores", owner: shop.Id.ToString(), type: "orders",
      from: DateTimeOffset.UtcNow.AddDays(-20), by: user.Id);

  if (!look.Succeeded)   // SL3020: the type is declared without verify: true
      Console.Error.WriteLine($"{look.Error!.Code}: {look.Error.Message}");
  ```

- **All of history, slowly.** The daily look starts with the day it is switched on. What the first load of history missed lies further back, so the whole history is read again too, oldest first, one job at a time. After each page it lets five periods of `every` pass, so it adds at most a fifth to the requests of the owner's regular windows, however large the account: with `every` at 15 minutes and 100 records a page, 1,000 records take half a day, 10,000 about five days and 100,000 about 52. The next scan begins once that is done, a week after the last one began at the earliest. Jobs cover several slices where there is little to read, and one where there is much. A scan begins when history has loaded and the first daily look is through, runs behind everything else, daily looks included, and leaves out what you marked with `MarkLoadedAsync`. It needs a recipe that sends `{{window.end}}`, or a handler that sets `JobPage.Missing`. The log says at its end how many records were missing.
- **What it does not see.** Records the API deleted, and what the API still leaves out when it is read again. Where daily looks keep finding records, the cause is usually an `overlap` that is too short: raise it, since a record a look finds arrives up to two days late. `GetProblemsAsync` says so with `SL4004` once a type lacked records on three or more of the last seven days. An API with one bad day does not reach that, and neither may a single small account whose records are rarely late.
- **Where it works.** Windowed types with `every`, on queues that are not ordered, with records written by `WriteToPostgres` or by a handler of your own. A handler does what it always does; it can say what it found in `JobPage.Missing` and `JobPage.Outdated` when `job.IsVerification` is true.

## What that gives you

These are the numbers from `PlanningTests`, which runs the planner against PostgreSQL with a clock it controls:

| Situation | Jobs created |
| --- | --- |
| New owner, 60 days of history in 30-day slices | 2 |
| Planned again the same day | 0 |
| Planned again five hours later | 0 |
| Horizon raised from 60 to 730 days | 23, only the gap |
| Planned again after raising | 0 |
| Planned the next day | 0 |
| In total | 25 slices, 730 days, no hole and no overlap |

And for what is new:

- After an outage of any length, the next recurring round covers everything since coverage ended: one window, or slices of it newest first when it is longer than a slice. Nothing has to be "caught up" by hand.
- While a recurring job is still pending or running, no second one is stacked behind it. The window of the next one simply starts where this one ends.
- A new job type added to a queue is planned for every owner that is already connected, on the next round.

## Three mistakes this design exists to prevent

All three were made in the system this design comes from. Each one looked reasonable when it was written.

### 1. The "already planned" latch

```csharp
if (await jobs.AnyAsync(job => job.Owner == owner && job.Mode == Initial))
    return;
```

One initial row blocked all further planning for that owner, forever. It was harmless until the history horizon was raised from 60 days to two years: new accounts got two years, and every account that was already connected silently stayed at 60 days. Nothing failed. Reports that needed last year's numbers were simply empty for the older accounts.

The planner has no early exit now. If you find yourself adding one, the generator underneath is probably not repeatable, which is the next mistake.

### 2. Slices anchored to the time of the call

```csharp
foreach (var slice in Slices(end: DateTime.UtcNow, days: 60))
```

Slices that start from "now" are different every time: called an hour later, every `window_start` has moved by an hour. Duplicates are recognised by `window_start`, so planning twice produced a second, overlapping set of slices. The latch above was there to hide exactly this.

The two were locked together: the latch existed because the generator was not repeatable. The order of the fix matters. **First anchor the slices to a fixed point, then remove the latch.** In SyncLane slices are anchored to midnight UTC, and the generator takes an explicit end point: it continues from the edge of what is covered and stops exactly at the horizon.

### 3. Deduplicating recurring jobs by their window

A recurring job also carries a window, so it is tempting to recognise a duplicate the same way as for history: same type, same `window_start`.

In that system the start of the recurring window was derived from the data: the latest "updated at" already stored, minus a few minutes of lag. Now consider a day on which a job brings nothing new. The latest "updated at" does not move. The next day the same window start is computed, it is found to be a duplicate, and nothing is planned. From that day on the account never gets a recurring job again, because the only thing that could move the data forward is the job that is no longer being planned. The lag made it worse: the last run had re-read a few boundary records, so its processed count was not zero and the account looked alive.

Six accounts stopped this way, one after the other, over several weeks, before anyone connected the dots.

So the two modes are deduplicated by different things, on purpose:

- `initial`: by window start. The set of slices is fixed and must not be planned twice.
- `recurring`: by period. "Has this owner had its job for this period?" has nothing to do with which range the job covers.

And the window of a recurring job is derived from the jobs table (where coverage ends), not from the data, so it moves forward even when a run finds nothing.

## Before you change something

- **A new job type**: declare it. Owners that are already connected get it on the next round.
- **A longer horizon**: change the number. The gap is filled, existing slices are untouched.

  ```csharp
  // It was horizon: TimeSpan.FromDays(60). The next round adds the 670 days that are missing, for every owner.
  queue.Windowed<OrderHandler>("orders", horizon: TimeSpan.FromDays(730), slice: TimeSpan.FromDays(30),
      every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(10));
  ```

- **A different slice length**: existing slices stay as they are; only ranges that are not covered yet are cut with the new length.
- **Do not add an early return to the planner.** It is the one thing that breaks repeatability.
- **Do not filter coverage by status.** It collides with retry and requeue.
- **Do not deduplicate recurring jobs by window.** It can lock an owner out for good.
- **Moving from another system**: call `MarkLoadedAsync` with the ranges it already loaded, before the planner runs for those owners. Only what is older and what came after is fetched. See [operations.md](operations.md#moving-from-another-system).

  ```csharp
  var result = await syncLane.MarkLoadedAsync("shop.stores",
  [
      new LoadedRange
      {
          Owner = new JobOwner(shop.Id.ToString(), Name: shop.Name),
          Type = "orders",
          Start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
          End = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
      }
  ]);
  result.ThrowIfFailed();
  ```

- **An owner that is gone for good**: call `ForgetOwnerAsync`. Deleting its rows by hand leaves the summary behind, and if the owner came back its history would never be loaded again.

  ```csharp
  await syncLane.ForgetOwnerAsync("shop.stores", shop.Id.ToString());   // leave it out of the owner source first
  ```
