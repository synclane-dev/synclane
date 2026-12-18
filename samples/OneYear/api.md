# The shop API

The API every contestant of the one-year test syncs. It is the only description a contestant gets: whoever writes a contestant, by hand or with an AI assistant, starts from this page.

## The task

Keep a copy of every account's orders in your own PostgreSQL database, as fresh as you can, and keep it right for a year. At the end, every order the API holds must be in your copy once, in the version the API has. The judge reads it through a view you create:

```sql
CREATE VIEW public.oneyear_orders AS
SELECT account, id, version FROM ...;   -- account text, id text, version integer
```

The test tells every contestant to look for changes every `POLL_SECONDS` seconds (10 by default). More often is not better: the limit below is per account, and a request refused for it counts against you in the report.

## Connected accounts

```http
GET /connections
Authorization: Basic base64(client_id:client_secret)
```

```json
[
  { "account": "acct-01", "refresh_token": "..." },
  { "account": "acct-02", "refresh_token": "..." }
]
```

This stands in for your application's own table of connected accounts: in a real application, an account is connected through an OAuth consent screen, and the refresh token is stored then. Read it at start and keep what you read; the refresh tokens here are only the first ones, and they stop working once used (see below). The client id and secret come from the environment, as `CLIENT_ID` and `CLIENT_SECRET`.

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
| `400` `{"error":"invalid_grant"}` | The refresh token is unknown or was already used. |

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
- **The data changes while you read it.** An order that changes after you read page 1 moves to the end of the list, so the orders behind it move up by one; page 2 then starts one order later than it would have. This is how most real APIs page.

| Answer | When |
| --- | --- |
| `401` `{"error":"invalid_token"}` | No bearer token, or one that is unknown or expired. |
| `403` | The token belongs to another account. |
| `404` | No such account. |
| `400` `{"error":"invalid_request"}` | A time that does not parse, a page below 1, or a limit outside 1 to 100. |
| `429` `{"error":"rate_limited"}`, `Retry-After: 1` | Over the limit. |
| `503` | The API failed for a reason you cannot know (1% of requests by default). Try again. |

## The limit

Each account may make 5 requests a second, with up to 10 at once after a quiet spell (a token bucket). A request over it is answered `429` and counted in the report. The token endpoint has no limit.
