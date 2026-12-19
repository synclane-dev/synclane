# The shop API

The API every contestant of the one-year test syncs. It is the only description a contestant gets: whoever writes a contestant, by hand or with an AI assistant, starts from this page.

## The task

Keep a copy of every account's orders in your own PostgreSQL database, as fresh as you can, and keep it right for a year. At the end, every order the API holds must be in your copy once, in the version the API has. The judge reads it through a view you create:

```sql
CREATE VIEW public.oneyear_orders AS
SELECT account, id, version FROM ...;   -- account text, id text, version integer
```

The test tells every contestant to look for changes every `POLL_SECONDS` seconds (10 by default). More often is not better: the limit below is per account, and a request refused for it counts against you in the report.

## Running your program

The test runs your program as a process manager runs a service in production:

- It is a long-running service. It starts, works for as long as it is left running, and does not end on its own; if it exits, it is started again.
- It is stopped with `SIGTERM`, and killed if it is still running 30 seconds later.
- A deploy starts the new copy before it stops the old one, so for a while two copies run at once, against the same database.
- What it writes to standard output and standard error is kept in a log.

Everything it needs comes from the environment:

| Variable | What it is |
| --- | --- |
| `API_URL` | The address of this API, such as `http://world:8080`. |
| `CLIENT_ID`, `CLIENT_SECRET` | Your client's id and secret, for the token endpoint and the list of connected accounts. |
| `CONTESTANT_DB` | Your PostgreSQL database, as an Npgsql connection string (`Host=...;Port=...;Username=...;Database=...`). It is empty the first time your program starts; create in it what you need, and the view above. |
| `POLL_SECONDS` | How often to look for changes, in seconds. |

## Connected accounts

```http
GET /connections
Authorization: Basic base64(client_id:client_secret)
```

```json
[
  { "account": "acct-01", "refresh_token": "...", "connected_at": "2026-12-18T10:00:00.1234567+00:00" },
  { "account": "acct-02", "refresh_token": "...", "connected_at": "2026-12-18T10:00:00.1234567+00:00" }
]
```

This stands in for your application's own table of connected accounts: in a real application, an account is connected through an OAuth consent screen, and the refresh token is stored then. The refresh tokens here are those an account was connected with; they stop working once used (see below), so keep the ones you get after that. The client id and secret come from the environment, as `CLIENT_ID` and `CLIENT_SECRET`.

Accounts come and go while you run, so read this list again from time to time:

- **A new account** can appear at any moment. It brings its orders from before it was connected, up to two years of them, and those must be in your copy too. The test's days are short (`DAY_SECONDS`, 20 by default), so two years of them reach about four hours back.
- **An owner can disconnect an account.** It leaves the list, and every token of it stops working: the token endpoint answers `invalid_grant` for its refresh tokens, the orders endpoint `401` for its access tokens.
- **An account connected again** is back in the list with a new refresh token and a later `connected_at`. That token replaces the one you kept; nothing it missed while it was away is lost, as its orders kept changing and are all still there.

## Tokens

```http
POST /oauth/token
Content-Type: application/x-www-form-urlencoded

grant_type=refresh_token&refresh_token=...&client_id=...&client_secret=...
```

The client may authenticate in the body, as above, or with `Authorization: Basic`. The answer:

```json
{ "access_token": "...", "token_type": "Bearer", "expires_in": 120, "refresh_token": "..." }
```

- An access token belongs to one account and lives `expires_in` seconds (120 by default).
- **Refresh tokens rotate.** Every exchange returns a new refresh token, and the one you sent stops working at once. Store the new one before you use the access token; a refresh token you lose is an account you lose.

| Answer | When |
| --- | --- |
| `401` `{"error":"invalid_client"}` | The client id or secret is wrong. |
| `400` `{"error":"unsupported_grant_type"}` | The grant is not `refresh_token`, or no refresh token was sent. |
| `400` `{"error":"invalid_grant"}` | The refresh token is unknown, was already used, or its account was disconnected. |
| `503` | The token endpoint failed. Nothing was rotated: send the same refresh token again later. |

## Orders

```http
GET /v1/accounts/{account}/orders?updated_min=2026-12-18T10:00:00Z&updated_max=2026-12-18T10:00:10Z&page=1&limit=100
Authorization: Bearer <access token of that account>
```

| Parameter | Meaning | Default |
| --- | --- | --- |
| `updated_min` | Orders last changed at or after this time (ISO 8601). | no lower bound |
| `updated_max` | Orders last changed before this time. | no upper bound |
| `page` | The page, from 1. | 1 |
| `limit` | Orders per page, 1 to 100. | 50 |

```json
{
  "orders": [
    {
      "id": "o1",
      "version": 3,
      "created_at": "2026-12-18T10:00:01.2345678+00:00",
      "updated_at": "2026-12-18T10:00:07.6543210+00:00",
      "status": "shipped",
      "total": 125.40,
      "items_count": 2
    }
  ],
  "page": 1,
  "has_more": true
}
```

- Orders come oldest change first. No two changes of one account share an `updated_at`.
- Every change raises `version` by one and moves `updated_at` to the time of the change. An order is never deleted.
- **A change can take up to a minute to reach the list.** Until it does, the list shows the order as it was. When it appears, it has the `updated_at` of the moment it was made, which by then may be up to a minute ago: a list read in the meantime for that time range did not have it.
- **The data changes while you read it.** An order that changes after you read page 1 moves to the end of the list, so the orders behind it move up by one; page 2 then starts one order later than it would have. This is how most real APIs page.

| Answer | When |
| --- | --- |
| `401` `{"error":"invalid_token"}` | No bearer token, or one that is unknown or expired. |
| `403` | The token belongs to another account. |
| `404` | No such account. |
| `400` `{"error":"invalid_request"}` | A time that does not parse, a page below 1, or a limit outside 1 to 100. |
| `429` `{"error":"rate_limited"}`, `Retry-After: 1` | Over the limit. |
| `503` | The API failed for a reason you cannot know (1% of requests by default). Try again. |
| `502`, or the connection dropped | The API is down. Try again later. |

## The limit

Each account may make 5 requests a second, with up to 10 at once after a quiet spell (a token bucket). A request over it is answered `429` and counted in the report. The token endpoint has no limit.
