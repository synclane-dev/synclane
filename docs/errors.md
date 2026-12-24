# Error codes

Every error SyncLane reports has a stable code. A code is never reused or renumbered, so it is safe to branch on, to alert on and to use as a localization key. The message that comes with it is English and may be reworded; the code does not change.

The first digit is the area:

| Range | Area | How it reaches you |
| --- | --- | --- |
| `SL1xxx` | Configuration | `SyncLaneException` from `AddSyncLane`, before the application starts. |
| `SL2xxx` | Schema and stored data | `SyncLaneException` at start-up, or when a row cannot be read. |
| `SL3xxx` | Calls to `ISyncLane` | A failed `SyncResult`, never an exception. |
| `SL4xxx` | Running jobs | Text in the job's `error` column, starting with the code. |
| `SL5xxx` | The HTTP source (`SyncLane.Http`) | `SL50xx`: a failed result when a recipe is loaded. `SL51xx`: a recipe that does not fit a job or a response, while running. |
| `SL6xxx` | The `synclane` command (`SyncLane.Cli`) | A curl or a recipe the command cannot work with. |

`SyncErrorCodes` and `HttpErrorCodes` hold every code as a constant. A test checks that each one is listed on this page.

## Handling an error in code

A call to `ISyncLane` or `ISyncLaneMonitor` returns its error. Branch on the code, not on the message:

```csharp
var result = await syncLane.EnqueueAsync(new NewJob
{
    Queue = "shop.stores",
    Owner = new JobOwner(shop.Id.ToString(), Name: shop.Name),
    Type = "invoice-upload",
    DedupKey = $"invoice:{invoice.Id}"
});

if (!result.Succeeded && result.Error!.Code != SyncErrorCodes.JobAlreadyExists)   // SL3101: asked twice, sent once
    Console.Error.WriteLine($"{result.Error.Code}: {result.Error.Message}");
```

A job that failed has its code in the `error` column. The monitor groups the jobs by code, and gives them all fresh attempts after a fix; they go on from their saved cursors:

```csharp
var problems = await monitor.GetProblemsAsync("shop.stores");

foreach (var problem in problems.GetValueOrThrow())
    Console.WriteLine($"{problem.Code}: {problem.Jobs} jobs of {problem.Owners} owners, such as: {problem.Example}");

// Once the cause is fixed. After SL5106, for example, when the shops' credentials are renewed:
await monitor.RequeueByCodeAsync("shop.stores", HttpErrorCodes.Unauthorized, by: user.Id);
```

A registration that avoids the errors a first recipe most often meets:

```csharp
builder.Services.AddSyncLane(lane =>
{
    lane.ConnectionString = builder.Configuration.GetConnectionString("Postgres")!;   // SL1001 without it

    // SL5023: the name must be the one in the recipe's "rate": { "budget": "example-shop" }.
    lane.AddBudget("example-shop", limit: 2, per: TimeSpan.FromSeconds(1), burst: 40);

    lane.AddQueue("shop.recipes", queue => queue
        .Owners<ConnectedShops>()
        // SL5101: a recipe with {{window.start}} needs Windowed; Snapshot has no window.
        .Windowed<HttpRecipeHandler>("orders", horizon: TimeSpan.FromDays(365), slice: TimeSpan.FromDays(30),
            every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(15), verify: true));
});

builder.Services.AddSyncLaneHttp(http =>
{
    http.Credentials<ShopCredentials>();
    http.Recipe("orders", File.ReadAllText("recipes/orders.jsonc"))
        // SL5026: verify needs a table SyncLane writes itself, not WriteTo or WriteToHttp.
        .WriteToPostgres("shop_orders", table => table.VersionedBy("$.updated_at"));
});
```

## Configuration

| Code | Kind | Cause | Fix |
| --- | --- | --- | --- |
| `SL1001` | Configuration | No connection string was set. | Set `options.ConnectionString`, for example from configuration. |
| `SL1002` | Configuration | The schema name is not a plain lower-case identifier. It is placed into SQL as an identifier, so anything else is refused. | Use lower-case letters, digits and underscores, starting with a letter or underscore. |
| `SL1003` | Configuration | `PlanInterval` or `PollInterval` is zero or negative. | Use a positive interval. |
| `SL1004` | Configuration | Two queues have the same name. | Give each `AddQueue` call its own name. |
| `SL1005` | Configuration | Two job types of one queue have the same name. | Give each type of a queue its own name. |
| `SL1006` | Configuration | A queue setting cannot work, such as `Concurrency = 0` or a `RetryMaxDelay` below `RetryBaseDelay`. The message names the setting and the rule. | Change the setting as the message says. |
| `SL1007` | Configuration | A job type setting cannot work, such as a zero `slice` or an `offset` longer than `every`. | Change the setting as the message says. |
| `SL1008` | Configuration | A rate budget is declared twice with `AddBudget`. | Declare each budget once; every queue can draw from it. |
| `SL1009` | Configuration | A rate budget's setting is out of range: the name, `limit` or `burst` below 1, or `per` not longer than zero. | Change the setting the message names. |
| `SL1010` | Configuration | `options.Application`, or the host's application name it defaults to, is empty, longer than 100 characters, or holds a character other than letters, digits, dots, underscores, colons, slashes or hyphens. | Set `options.Application` to a name that fits. |
| `SL1011` | Configuration | At start-up, a live instance of another application already runs a queue this one runs, with its planner or its workers. Two applications on one queue would take each other's jobs and abandon the types they do not know. The message names the queue, the application and the instance. | Rename the queue in one of the applications, or give both the same `options.Application` if they are one application. A stopped instance never counts; one that died without stopping stops counting two minutes after its last heartbeat. |
| `SL1012` | Configuration | The section passed to `AddSyncLane(configuration, ...)` names a queue, job type or budget the code does not declare, or a setting SyncLane does not have there. Configuration overrides what the code declares and never adds to it. Names ignore case, as configuration keys do, unless the code declares two names that differ only in case. The message gives the full path and what can be set there. | Fix the name, or declare the queue, type or budget in code first. |
| `SL1013` | Configuration | A value in that section cannot be read as what its setting takes: a whole number, a time span such as `00:15:00` or `7.00:00:00`, `true` or `false`, or a number such as `0.25`. The message names the path and the expected kind, never the value, which could be a connection string. | Fix the value, or remove it to keep what the code sets. |
| `SL1014` | Configuration | `options.Role` (`SyncLane:Role` in configuration) is empty, longer than 100 characters, or holds a character other than letters, digits, dots, underscores, colons, slashes or hyphens. | Set it to a name that fits, such as `worker`, or leave it out. |

## Schema and stored data

| Code | Kind | Cause | Fix |
| --- | --- | --- | --- |
| `SL2001` | Configuration | `CreateSchema` is off and the database lacks a migration this version needs. | Run `SyncLaneSchema.Script()` in your own migration, or turn `CreateSchema` on. |
| `SL2002` | Internal | A row holds a status this version does not know. It was written by a newer version or by hand. | Run the same version on every instance, or correct the row. |
| `SL2003` | Internal | A row holds a mode this version does not know. | The same as `SL2002`. |
| `SL2004` | Internal | The row of a rate bucket was deleted while an instance was using it. | Do not delete rows from `rate_buckets` while instances run; SyncLane's own clean-up of idle buckets skips rows in use and never causes this. A deleted row is created again, full, on next use; the job is retried. |

## Calls to ISyncLane

| Code | Kind | Cause | Fix |
| --- | --- | --- | --- |
| `SL3001` | NotFound | The call names a queue that was not declared. | Declare the queue in `AddSyncLane`, or check the name. |
| `SL3002` | NotFound | `EnqueueAsync` names a job type that is not declared on the queue. | Declare the type with `Snapshot`, `Windowed` or `Handle`. |
| `SL3003` | Validation | `JobQuery.Limit` is below 1 or above `JobQuery.MaxLimit`. | Ask for a smaller page and follow `NextCursor`. |
| `SL3004` | Validation | `JobQuery.Cursor` was not produced by SyncLane. | Pass the previous page's `NextCursor` unchanged. |
| `SL3005` | Configuration | `RateBudgets.WaitAsync` or `Throttled` was called with a budget that is not declared. | Declare it with `lane.AddBudget(...)`, or correct the name. |
| `SL3006` | Validation | `MarkLoadedAsync` was given a job type that is not declared with `Windowed`. A snapshot type reads everything on each run, so there is no history to mark. | Mark only windowed types; leave snapshot types to the planner. |
| `SL3007` | Validation | A range given to `MarkLoadedAsync` starts after it ends, ends in the future, or, for a type without `every`, ends before today (UTC), which would leave the days after it unloaded for good. Nothing is marked. | Correct the range. For a type without `every`, mark history up to today. |
| `SL3008` | NotFound | `RequeueJobAsync` or `RestartJobAsync` names a job that does not exist. Clean-up deletes completed jobs after `KeepCompletedJobs` and abandoned manual jobs after `KeepAbandonedJobs`, and `ForgetOwnerAsync` deletes an owner's jobs. | Check the id against `GetJobsAsync`. |
| `SL3009` | Validation | `PauseAsync` was given an end (`until`) that is not after now. Nothing was paused. | Give a later end, or none to keep the pause until `ResumeAsync`. |
| `SL3010` | Validation | `LimitBudgetAsync` was given a limit below 1, a period of zero or less, or an end (`until`) that is not after now. Nothing was changed. | Give at least 1 request per a positive period, and a later end or none. To lift a limit, use `ClearBudgetLimitAsync`. |
| `SL3011` | Validation | `JobQuery.Search`, `FreshnessQuery.Search`, `FreshnessOwnerQuery.Search`, `JobOwnerQuery.Search`, `ActionQuery.Search` or `BudgetQuery.Search` is empty, only spaces, or longer than `JobQuery.MaxSearchLength` (100) characters. Nothing was read. | Search for part of an owner's key or name (of an action's text for `ActionQuery`, a budget's name or key for `BudgetQuery`), or leave `Search` out to list everything. |
| `SL3012` | NotFound | `SyncNowAsync` or `VerifyAsync` was asked for an owner and job type that the queue has never planned, so there is no coverage to sync from. Nothing was created. | Check the queue, owner and type against `GetFreshnessAsync`. A new owner is planned by the application that runs the queue; call `PlanAsync` there, or wait for the next planning round. |
| `SL3013` | Validation | An owner's `Values` hold a name that is not letters, digits and underscores starting with a letter, the name `key`, more than 20 values, or a value with a control character or over 1,000 characters. The message names the value, never shows it. `EnqueueAsync` and `PlanAsync` return it; a planning round that meets it fails and is tried again. | Fix the values where they are made: the owner source, or the `NewJob`'s owner. |
| `SL3014` | Validation | `NewJob.RequestedBy` is longer than 200 characters or has a control character such as a line break. Nothing was enqueued. | Give a short identifier of who or what asked, such as a user's id or `scheduler`. |
| `SL3015` | Validation | `SetSwitchAsync` (or `POST /switch`) was given an application or role that is not a usable name: empty, longer than 100 characters, or with a character other than letters, digits, dots, underscores, colons, slashes or hyphens. An empty role is allowed. Nothing was changed. | Give the application and role as the instances list shows them (`GetInstancesAsync`, `GET /instances`). |
| `SL3016` | Validation | A read that groups owners across queues (`GetFreshnessOwnersAsync`, `GET /freshness/owners`, `GetJobOwnersAsync`, `GET /jobs/owners`) was given no `Queues`, or a queue name that is empty or only spaces. An owner is known by its key on one queue, so such a read needs to be told which queues share owner keys. Nothing was read. | Give the queues whose owners share keys, one or more, as `GetOverviewAsync` lists them (`?queues=a&queues=b` over HTTP). |
| `SL3017` | Validation | `FreshnessOwnerQuery.StaleAfter` (or `staleAfter`) is zero or negative. Nothing was read. | Give a positive time, such as `1.00:00:00` for a day, or leave it out for the default of 24 hours. |
| `SL3019` | Validation | `SetRetentionAsync` names an application that is not usable as a name, or a period shorter than one hour or longer than 400 days. Nothing was changed. | Use the application's name as `GetInstancesAsync` shows it, and a period from one hour to 400 days; `null` goes back to the application's `KeepCompletedJobs` or `KeepAbandonedJobs`. |
| `SL3020` | Validation | `VerifyAsync` was asked for a job type that takes no second looks. Nothing was created. | Declare the type with `verify: true` in `Windowed` and try again after the next planning round. A type without windows reads everything on each run: use `SyncNowAsync`. |
| `SL3021` | Validation | `VerifyAsync` was given a `from` in the future or more than 30 days ago. Nothing was created. | Give a moment of the last 30 days, or leave `from` out for the last seven. |
| `SL3018` | Validation | `NewJob.Arguments` is longer than 262,144 characters or holds a null character. Nothing was enqueued. | Keep in the arguments only what the handler cannot look up, such as the body of a delivery, and let it read the rest by the job's owner and dedup key. |
| `SL3101` | Conflict | `EnqueueAsync` found a job with the same owner, type and dedup key, or `EnqueueOrReplaceAsync` found a planned job with them. | Requeue the existing job, use another key, or call `EnqueueOrReplaceAsync` to let a job enqueued by hand take the new request's place. |
| `SL3102` | Conflict | The job's status does not allow the action: a requeue takes failed, deferred and abandoned jobs, a restart takes any job that is not running. Nothing was changed. | Wait for a running job to end, or use the action that fits its status. |

## Running jobs

These are written to the `error` column of the job, which ends `abandoned`, except where the row says otherwise.

| Code | Kind | Cause | Fix |
| --- | --- | --- | --- |
| `SL4001` | Configuration | A worker took a job whose type has no handler in that process, usually because instances run different versions or configurations. | Declare the type on every instance that runs workers, then requeue. |
| `SL4002` | Internal | The job was taken more often than its attempts allow without ever reporting a result. Its worker most likely dies while running it. | Look for crashes or out-of-memory kills during this job, fix them, then requeue. |
| `SL4003` | Throttled | A request would have waited for a rate budget's token longer than `MaxBudgetWait`, so the job gave its slot back. The attempt does not count, the job keeps its cursor and runs again when the token is due. Written to the `error` column while the job waits. | Nothing, if it is rare. If it is common, the budget is smaller than the work: raise its limit if the API allows, or plan fewer jobs. |
| `SL4004` | Configuration | On three or more of the last seven days, second looks (`verify`) found records that the first reading of a job type had missed. Nothing failed, and the records are stored now, up to two days late. Shown by `GetProblemsAsync`, never written to a job. Most likely the API shows some changes later than `overlap` covers. | Raise the type's `overlap` above the delay the API's documentation states, and give a recipe that delay as `window.lateBy`. A list paged by `page` or `offset` also needs an `overlap` of at least `every`. The entry goes away once fewer than three of the last seven days lacked records. |

## The HTTP source

Recipes are checked when they are loaded, and every problem is reported at once. Messages name the recipe and the field, never a header value or a credential.

| Code | Kind | Cause | Fix |
| --- | --- | --- | --- |
| `SL5001` | Validation | The recipe is not valid JSON, misses `name` or `request`, has a field the format does not know (often a typo), or a value of the wrong type. The message says which. | Correct the JSON; see [recipes.md](recipes.md). |
| `SL5002` | Validation | A required field is empty, such as `name` or `request.url`. | Fill it in. |
| `SL5003` | Validation | `request.url` is not absolute, does not use https, or contains a user name or password. | Use an absolute https URL. Put credentials in headers. Set `allowHttp` only for a local test server. |
| `SL5004` | Validation | A placeholder names a value that does not exist. The message lists the ones that do. | Use `{{window.start}}`, `{{window.end}}` or `{{owner.key}}`. |
| `SL5005` | Validation | A placeholder appears in the scheme, host or port of the URL, and the recipe lists no `request.hosts`. A recipe may only call the hosts it names. | Write the host out, and use the path or the query for values that change. For a host per owner, list every host it may be in `request.hosts` and make it from the owner's values. |
| `SL5006` | Validation | `records` is not `$` or `$.name.name`. Filters, indexes and `..` are not supported. | Point the path at the array of records by property names. |
| `SL5007` | Validation | `window.format` is not a known format. | Use `iso8601`, `unix`, `unixMilliseconds` or `date`. |
| `SL5008` | Validation | `request.method` is not GET or POST. | Use GET or POST. |
| `SL5009` | Validation | A header name is not an HTTP token, is one SyncLane sets itself (`Host`, `Content-Length`, `Transfer-Encoding`, `Connection`), or a value has a line break. | Correct or remove the header. |
| `SL5010` | Validation | `request.body` is set on a GET. | Use POST, or remove the body. |
| `SL5011` | Validation | A placeholder is unclosed or empty, such as `{{window.start` or `{{}}`. | Close it: `{{window.start}}`. |
| `SL5012` | Configuration | A setting of `AddSyncLaneHttp` cannot work, such as a zero `Timeout`. | Change the setting as the message says. |
| `SL5013` | Configuration | A recipe was registered without a sink. | Add `.WriteTo<TSink>()` or `.WriteTo((page, cancellationToken) => ...)` after `Recipe(...)`. |
| `SL5014` | Configuration | A job type runs with `HttpRecipeHandler` and has no recipe. Found at start-up, or by the handler if it runs outside a host. | Register a recipe for the type in `AddSyncLaneHttp`. |
| `SL5015` | Configuration | A recipe is registered for a job type that no queue declares with `HttpRecipeHandler`, usually a typo. | Correct the type name on one side. |
| `SL5016` | Configuration | Two recipes are registered for one job type. | Keep one. |
| `SL5017` | Validation | The pagination cannot work as written: a required field is missing, a field does not apply to the type, a size or start is out of range, a path is not supported, or the paging parameter is also set in `request.query` or `request.body`, or is a place the body cannot hold. The message names the field. | Change the field as the message says; see the pagination types in [recipes.md](recipes.md#pagination). |
| `SL5018` | Validation | The authentication cannot work as written: a required field is missing, a field does not apply to the type, the token URL is not an absolute https URL or has a placeholder, or the API key's name clashes with a header, query or paging parameter. The message names the field. | Change the field as the message says; see [Authentication](recipes.md#authentication). |
| `SL5019` | Validation | `request.headers` sets `Authorization` or `Proxy-Authorization`. A recipe is meant to be shared and committed, so it never holds a credential. | Remove the header and use `auth`; the credential store gives the value for each owner. |
| `SL5020` | Configuration | A recipe uses `auth` and no credential store is registered. | Add `http.Credentials<TStore>()` with a class that implements `ICredentialStore`. |
| `SL5021` | Configuration | A recipe has `auth.type` `signed` and names a signer that is not registered. | Add `http.Signer<TSigner>("name")` with a class that implements `IRequestSigner`, or correct `auth.signer`. |
| `SL5022` | Validation | The recipe's `rate` cannot work as written: `budget` is not a valid name, or `key` is malformed or uses a placeholder other than `{{owner.key}}`. | Change the field as the message says; see [Rate budgets](recipes.md#rate-budgets). |
| `SL5023` | Configuration | A recipe draws from a budget that is not declared. Found at start-up. | Add `lane.AddBudget("name", ...)` in `AddSyncLane`, or correct `rate.budget`. |
| `SL5024` | Configuration | A Postgres destination's setting cannot work: the table or schema is not a lower-case identifier, the connection string is empty, a key or version path is not written as `$.name`, or `MarkGone` could not be right: the recipe pages by number or offset or has a window, records are keyed by content, or another job type writes to the table. | Correct the setting in `WriteToPostgres`; the message says which and why. |
| `SL5025` | Validation | The recipe's `window` cannot work as written: `lateBy` is negative or more than a day. The message names the field. | Write the seconds a change can take to appear in the API's list, from its documentation; see [Changes that show up late](recipes.md#changes-that-show-up-late). |
| `SL5026` | Configuration | A job type with `verify` writes its records with `WriteTo` or `WriteToHttp`. Only a table SyncLane writes itself can say which records it lacked. | Write the records with `WriteToPostgres`, or leave `verify` out. |
| `SL5101` | Configuration | The recipe uses `{{window.start}}` or `{{window.end}}`, and the job has no window. | Declare the job type with `Windowed`, or remove the window placeholders. |
| `SL5102` | Validation | A header would contain a line break once its placeholders were filled, usually from an owner key. The request is not sent. | Remove line breaks from the owner key. |
| `SL5103` | Configuration | The response has nothing at the `records` path, but holds something else. An answer that is only `{}` is not an error: it has no records. | Compare the path with a real response. |
| `SL5104` | Configuration | The `records` path leads to an object or a value, not an array. | Point the path at the list itself. |
| `SL5105` | Throttled | The API answered 429, or 403 with `Retry-After` or with a declared remaining header of 0. The job waits for `Retry-After`, cut to `MaxRetryAfter`, or for the reset the recipe's rate headers give, or for the queue's throttle delay. With a rate budget the job is postponed for the budget's pause and the attempt does not count. | Nothing, unless it keeps happening: then lower `Concurrency` or widen `every`. |
| `SL5106` | Unauthorized | The API answered 401, or 403 without a sign of a spent limit. The job is abandoned at once: the same credentials will not work on the next try. | Fix the owner's credentials, then requeue. |
| `SL5107` | Unavailable | The API answered 408 or a 5xx status. A 408, 500, 502, 503 or 504 was first sent again twice in the page. The job is retried with the queue's growing delay. | Nothing, unless it keeps happening. |
| `SL5108` | Unavailable | The API did not answer within `Timeout`. The job is retried. | Ask for smaller pages, or raise `Timeout`. |
| `SL5109` | Unavailable | The API could not be reached. The message says what failed: the host name, the connection, TLS, the proxy, or the HTTP exchange. The exception's own message is not kept, because it may hold the URL or a proxy's password. The job is retried. | Check the host name, the network and the proxy. |
| `SL5110` | Configuration | The API answered another 4xx, such as 400, 404 or 422. Retrying would get the same answer, so the job is abandoned. With `page` or `offset` paging it can also be a limit on how deep the API pages. | Compare the recipe with the API's documentation, then requeue. If the first pages work, cut smaller slices so that a window stays under the API's depth limit. |
| `SL5111` | Configuration | The API answered with a redirect. SyncLane follows none, so a recipe only calls the host it names and headers never reach another host. | Put the final URL in the recipe. |
| `SL5112` | Configuration | The response is larger than `MaxResponseBytes`. The job is abandoned. | Ask for smaller pages, or raise `MaxResponseBytes`. |
| `SL5113` | Unavailable | The response is not valid JSON, often because it was cut off. The job is retried. The body is not quoted in the message. | Nothing, unless it keeps happening: then check what the API returns. |
| `SL5114` | Configuration | The next page's URL, from the answer, the `Link` header or the job's cursor, points to another scheme, host or port. It is not called, so the recipe's headers never reach another host. The job is abandoned. | If the API really moves between hosts, write a recipe per host. |
| `SL5115` | Configuration | The job's cursor is not one the recipe's pagination can read, usually because the pagination type changed while the job was halfway. | Clear the job's cursor and requeue it; it starts from the first page. |
| `SL5116` | Configuration | The cursor, next URL or has-more flag in the answer has the wrong JSON type. | Compare the pagination paths with a real response. |
| `SL5117` | Configuration | The answer points to the page that was just read. Following it would loop forever. | Check that the recipe sends the cursor in the parameter the API reads. |
| `SL5118` | Configuration | A job needs more than `MaxPagesPerJob` pages with page or offset paging. The API may ignore the page parameter. | Check the parameter, cut smaller slices, or raise `MaxPagesPerJob`. |
| `SL5119` | Unauthorized | The credential store returned no credential for the job's owner and the recipe's `auth.credential`. The job is abandoned. | Connect the owner's account, then requeue the job. |
| `SL5120` | Configuration | The owner's credential lacks a value the auth type needs, such as `Token` for `bearer` or `ClientSecret` for client credentials, or holds one a header cannot carry, such as a line break. The message names the value, never shows it. The job is abandoned. | Fix the credential in the store, then requeue the job. |
| `SL5121` | Unauthorized | The OAuth 2.0 token endpoint refused to issue a token (400, 401, 403 or another 4xx). The message adds the RFC 6749 error code, such as `invalid_grant`, when the endpoint gave one; nothing else from its answer. The job is abandoned. | Fix the client id, secret or refresh token, or the scope; for a revoked refresh token, have the owner connect again. Then requeue the job. |
| `SL5122` | Unavailable | The OAuth 2.0 token endpoint answered 408, 429 or 5xx, did not answer within `Timeout`, or could not be reached. The job is retried; after 429 it waits as `Retry-After` asks. | Usually nothing; it passes. If it keeps happening, check `auth.tokenUrl` and the network. |
| `SL5123` | Configuration | The token endpoint answered 2xx, but not with a usable bearer token: no `access_token`, a `token_type` other than bearer, a token a header cannot carry, an answer larger than 64 KiB or not JSON. The job is abandoned. | Check `auth.tokenUrl` and `auth.grant` against the API's documentation. |
| `SL5124` | Configuration | An `IRequestSigner` changed the method, scheme, host or port of the request. The request was not sent and the job is abandoned. | Change the signer to add headers or query parameters only. |
| `SL5125` | Validation | A record has no value its destination can key it by: the key is missing, not a string or a number, or, for the inferred `$.id`, not unique in the page. The message lists fields that could serve. Nothing of the page is written. | Name the key with `KeyedBy(...)`, or use `KeyedByContent()` for records that never change; then requeue. |
| `SL5126` | Validation | A record's version is neither a number nor an ISO 8601 time, so an older copy could not be told from a newer one. Nothing of the page is written. | Name another field with `VersionedBy(...)`, or leave the version out; then requeue. |
| `SL5127` | Configuration | A destination table does not exist, and `CreateSchema` is off, so SyncLane does not create it. | Run `PostgresSinkSchema.Script(schema, table)` in your own migration, or turn `CreateSchema` on; then requeue. |
| `SL5128` | Validation | An HTTP destination refused a page and will keep refusing: it answered with a redirect (not followed), `410` (endpoint gone) or another 4xx. | Fix the receiver, the URL or the configured headers; then requeue. |
| `SL5129` | Unavailable | An HTTP destination did not take a page after three tries: a 5xx, a timeout or a network failure. When it kept asking to slow down (`429`, `502`, `503`, `504`), the job is postponed without using an attempt. | Nothing, unless it lasts: then check the receiver. The job runs again from the same page. |
| `SL5130` | Validation | A single record is larger than an HTTP destination accepts: it answered `413` for that record alone, or the record is over `MaxBytes`. | Raise the receiver's limit or `MaxBytes`; then requeue. |
| `SL5131` | Validation | A sink failed a scenario of `SinkConformance.CheckAsync`: a page written again, a page with changed records, duplicates in a page, an older copy after a newer one, or the same key under two owners left the wrong records stored. Reported by the check, never at run time. | Write by key (`RecordIdentity` helps), replace a record only with a version that is not lower, and keep owners apart. |
| `SL5132` | Configuration | The recipe uses `{{owner.<value>}}` and the job's owner has no value of that name. Nothing was sent; the job is abandoned. The message names the value, never shows another. | Give the owner the value in `JobOwner.Values` from the owner source, then requeue the job. |
| `SL5133` | Configuration | The host made from the owner's values is not in the recipe's `request.hosts`, or is not a host name at all, for example a value with a `/`, `@` or `:`. Nothing was sent; the job is abandoned. | Correct the owner's value. If the API really uses that host, add it to `request.hosts`. |
| `SL5134` | Configuration | A recipe with `changeTime` paging got a page that is not sorted by the property in `fromLastRecord`, oldest first. Going on from its last record would skip others. Nothing was written; the job is abandoned. | Ask the API for that order in `request.query`, such as `sort=updated_at&direction=asc`. If it has none, use another [pagination type](recipes.md#pagination). |
| `SL5135` | Configuration | A recipe with `changeTime` paging got a full page, and the next one would start no later. Every record of the page changed in the same second, or the API ignores the parameter with `{{window.start}}`. The job is abandoned. | Check the parameter. Raise `pagination.size` to the most the API gives. If more records than that can change in one second, page by a cursor, or by number with `{{window.end}}`. |

## Errors that are not on this page

- **Exceptions your handler throws** are stored in the `error` column as they are, type and message, and drive the retry policy. They have no SyncLane code.
- **A `null` argument** throws `ArgumentNullException`. It is a bug in the calling code, not a condition to handle.
- **A database that cannot be reached** throws the `NpgsqlException` that Npgsql raised. Inside a worker it ends the attempt and the job is retried.
- **Cancellation** throws `OperationCanceledException`. It is never reported as a failure.

## The synclane command

| Code | Kind | What happened | What to do |
| --- | --- | --- | --- |
| `SL6001` | Validation | `synclane init` got no curl command with an http or https URL. | Type `synclane init` and paste the curl after it, as copied from the documentation or the browser's "Copy as cURL"; or pipe it in: `pbpaste \| synclane init`. |
| `SL6002` | Unavailable | The API refused the request of the curl given to `synclane init`, so there was no answer to learn from. The message says what the status usually means; a redirect is refused because recipes do not follow redirects. | Run the curl itself; copy a fresh one if the credential expired; for a redirect, put the address it redirects to in the curl. |
| `SL6003` | Validation | The API answered the curl's request with something that is not JSON. | Ask for JSON, for example with `-H 'Accept: application/json'`. |
| `SL6004` | Unavailable | The curl's request did not reach the API: the host name, the connection or TLS failed, or no answer came in time. The message names which, never the URL. | Check the URL and the connection; run the curl itself. |
| `SL6005` | Conflict | The file `synclane init` would write exists already. | Name another file with `--out`, or pass `--force` to replace it. |
| `SL6006` | NotFound | There is no recipe file at the path given to `synclane test`. | Give the path of a recipe file. |
| `SL6007` | Configuration | The recipe needs a credential, it is not in the environment, and there is no terminal to ask for it in (as in CI). | Set the variables the message names: `SYNCLANE_<CREDENTIAL>_TOKEN`, or `_USERNAME`/`_PASSWORD`, or `_CLIENT_ID`/`_CLIENT_SECRET`/`_REFRESH_TOKEN`. An assistant whose environment has them under other names passes those to `synclane_test` in `variables`. |
| `SL6008` | Configuration | The recipe signs its requests with an `IRequestSigner` of your application, which `synclane test` cannot load. | Run the job from your application, for example with `EnqueueAsync` and a test owner. |
| `SL6009` | Validation | The recipe uses the owner's values (`{{owner.key}}`), and no owner was given. | Pass `--owner` with the key of an owner to test with. |
| `SL6010` | Validation | Page 2 brought the same records as page 1: the API did not read the paging parameter the recipe sends. The test fails. | Check the parameter's name in the API's documentation, correct the recipe's `pagination`, and test again. |
| `SL6011` | Validation | The value of `--since` is neither a length of time nor a date. | Give a length such as `7d`, `12h` or `30m`, or a date such as `2026-10-01`. |
| `SL6012` | Validation | A tool of `synclane mcp` was given a file outside the folder the server was started in. The tools read and write recipes only there, so an assistant cannot be talked into touching other files. Nothing was read or written. | Give a path inside that folder, or start `synclane mcp` in the folder that holds the recipes (most assistants start it in the open project). |
| `SL6013` | Validation | The folder given to `synclane mcp --folder` does not exist. The server did not start. | Give the path of an existing folder, relative to where the assistant starts the server or absolute, or leave `--folder` out. |
| `SL6014` | Validation | The recipe uses values of the owner (`{{owner.marketplaceId}}` and the like), and `synclane test` was not given them. Nothing was sent. | Pass each as `--value name=value`; the message lists the names. In `synclane mcp`, give them in the test tool's `values`. |
| `SL6015` | Validation | The address given to `synclane mcp --server`, or the token in `SYNCLANE_SERVER_BEARER`, cannot be used: the address is not https (http is only for localhost) or holds a user name, query or fragment, or the token holds a space or line break. The server did not start. | Give the address `MapSyncLane` is mapped at, such as `https://app.example.com/synclane`, and set the variable to the token alone, without `Bearer`. |
| `SL6016` | Unavailable | The application given to `synclane mcp --server` was not reached, did not answer within 30 seconds, or answered with a server error. The message says which, never the address. | Check that the application runs and reaches its database, and the address in the assistant's MCP settings. |
| `SL6017` | Unauthorized | The application refused the request: no token, an expired one, or a policy that does not accept it. A redirect counts as a refusal, since it is usually a login page. | Set `SYNCLANE_SERVER_BEARER` to a token the policy on `MapSyncLane` accepts. A mapping without authorization answers only its own machine: reach it through `kubectl port-forward` or `ssh -L`. |
| `SL6018` | NotFound | The address answers, but not as SyncLane's monitor. | Give the prefix passed to `MapSyncLane`. If only one part is named, the application runs an older SyncLane without that endpoint: update its packages. |
| `SL6019` | Unavailable | The application's answer is larger than 2 MB, more than a page of the monitor, so it was not read. | Check that the address is the prefix passed to `MapSyncLane`. |
| `SL6020` | Configuration | `synclane rehearse` runs a recipe on a real PostgreSQL, and `SYNCLANE_REHEARSAL_DB` is not set. | Set it to the connection string of a server on which it may create databases, such as a local one ([how to get one](recipes.md#rehearsing-before-you-go-live)). For an assistant, set it in the environment of `synclane mcp`. It creates its own and drops them afterwards. |
| `SL6021` | Unavailable | The PostgreSQL server in `SYNCLANE_REHEARSAL_DB` cannot be used: it was not reached, the connection string cannot be read, it refused the user or the new database, or it takes only encrypted connections. The message says which, or names the SQLSTATE. | Check the server and the connection string. The user needs `CREATEDB`, and the server must be PostgreSQL 14 or newer itself, not a connection pooler. |
| `SL6022` | Validation | `synclane rehearse` has no twin for the API this recipe describes: its window is written as dates without a time, and whether such a window includes its last day differs from one API to the next. | Write the window with a time if the API takes one (`window.format`). `synclane test` runs every recipe. |
| `SL6023` | Validation | An option of `synclane rehearse` cannot be read. The message names it. | Give a length such as `90s`, `15m`, `1h` or `7d`, or the path of one field such as `'$.id'`, in quotes. |
| `SL6024` | Unavailable | A rehearsal stopped because something it waited for took longer than 20 seconds; the message says what, most likely the database. It says nothing about the recipe. | Run it again when the machine and the server are less busy. |
| `SL6025` | Validation | `--overlap` or `--slice` was given to `synclane rehearse` for a recipe without a time window, where each run reads the whole list. | Leave the option out, or write `{{window.start}}` into the request if the API can list what changed since a time. |
| `SL6026` | Validation | The API gives fewer records per page than the recipe's `pagination.size`, and more follow on the next page. A job takes a page shorter than its size for the last, so it would stop there and lose the rest. The test fails. | Set `pagination.size` to the number the message names, or to the most the API's documentation says it gives, and test again. |

## The HTTP endpoints

Codes of `SyncLane.AspNetCore`. They come back as problem details, with the code as `title` and in `code`.

| Code | Kind | What happened | What to do |
| --- | --- | --- | --- |
| `SL7001` | Unauthorized | A request from another machine reached endpoints mapped by `MapSyncLane` that do not require authorization. They answer only local requests until they do, and a request that came through a proxy is not local. The answer is 403. | Add `.RequireAuthorization(...)` to `MapSyncLane(...)`, with the policy your operators sign in with. |
| `SL7002` | Validation | A repair was posted without the `X-SyncLane-Action` header. The header shows the request came from your own script or page: another site cannot make a browser send it. | Send the header with any value. |
