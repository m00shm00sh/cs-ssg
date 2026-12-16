# API keys

API keys authenticate machine clients against the JSON content API. They are user-owned, inherit the owner's
current roles, and are further constrained by an opt-in permit allowlist.

## Request format

```http
GET /api/v1/media
X-Api-Key: cssg_<prefix>_<secret>
```

The token is returned only by the create endpoint. The database stores a SHA-256 hash and a non-secret display
prefix. API keys are not accepted on user, role, admin, login, or API-key management routes.

## Permits

A permit is a rate-limit bucket name. A key may use an endpoint only when it has a matching permit. Permits are
opt-in. Only content and bulk buckets are valid key permits; user, role, admin, login, and key-management
buckets remain JWT-only.

| State | Result |
|---|---|
| no `api_key_permits` row | forbidden |
| `permit_mode = 'inherit'` | allowed; use the user/global bucket default |
| `permit_mode = 'limit'` | allowed; use the explicit positive limit and window |

`max_batch_size` is an optional independent cap used by bulk-operation endpoint filters. It does not change the
request rate. See [bulk-endpoints.md](bulk-endpoints.md) for the proposed bulk endpoint shape.

The existing permission model still applies: the key's effective permission is the intersection of its permit
allowlist and the owner's current roles. Changing the owner's roles therefore changes what the key can do.

## Management API

All management routes require a JWT, not an API key.

| Route | Purpose |
|---|---|
| `GET /api/v1/user/api-keys` | list own keys |
| `POST /api/v1/user/api-keys` | create own key |
| `GET /api/v1/user/api-keys/{id}` | get own key metadata |
| `DELETE /api/v1/user/api-keys/{id}` | revoke own key |
| `PUT /api/v1/user/api-keys/{id}/permits` | replace own permit set |
| `GET /api/v1/user/{email}/api-keys` | admin: list another user's keys |
| `POST /api/v1/user/{email}/api-keys` | admin: create another user's key |
| `DELETE /api/v1/user/{email}/api-keys/{id}` | admin: revoke another user's key |
| `PUT /api/v1/user/{email}/api-keys/{id}/permits` | admin: replace another user's permits |

Create request:

```json
{
  "name": "bulk worker",
  "expires_at": "2027-01-01T00:00:00Z",
  "permits": [
    { "permit": "bulk-operations", "permit_limit": 100, "window_seconds": 60, "max_batch_size": 250 }
  ]
}
```

Users may choose content/bulk permits. A non-admin may set `permit_limit` and `window_seconds` only when the
result is stricter than the bucket default: the limit must not exceed the default limit and the window must
not be shorter than the default window. A positive `max_batch_size` is also stricter than the uncapped
default. `admin-users` may set any limit or window and may create keys for another user.

Self-service keys may include write or bulk permits. A permit does not grant roles: effective access is the
intersection of the key permit and the owner's current roles. Write/bulk permits are intentionally allowed for
self-service keys because they cannot exceed the owner's permissions.

The create response is the only response containing the plaintext token:

```json
{
  "key": {
    "id": "...",
    "name": "bulk worker",
    "prefix": "cssg_ab12cd34",
    "created_at": "...",
    "expires_at": "...",
    "revoked_at": null,
    "last_used_at": null,
    "permits": [
      { "permit": "bulk-operations", "mode": "limit", "permit_limit": 100,
        "window_seconds": 60, "max_batch_size": 250 }
    ]
  },
  "token": "cssg_ab12cd34_..."
}
```

## Rate limiting

- Each key is partitioned as `apikey:<key-id>` in the `BulkWorker` tier.
- API keys do not automatically inherit the admin tier. If an admin-owned key needs a higher limit, use an
  explicit permit limit.
- `inherit` falls through to the normal bucket default.
- The bucket-wide global cap still applies.
- Live counters are in memory and per instance, as with other rate-limit buckets. A multi-instance deployment
  should use a gateway or shared counter store for a cluster-wide limit.

## Authentication cache

- Authenticated key snapshots are cached in FusionCache for 30 seconds. The snapshot contains the key ID,
  owner, PVer, roles, permits, expiry, and last-used time.
- A cache hit avoids the key/roles/permits join. The owner's current PVer is checked through the existing user
  snapshot cache; a role change causes the key snapshot to be discarded and reloaded.
- Revocation and permit replacement invalidate the specific key entry by tag.
- User deletion or role replacement clears all API-key auth snapshots.
- Expiry is checked on every request, even on a cache hit.
- Out-of-band database edits can remain visible until the 30-second TTL expires.
- `last_used_at` is throttled to at most one database update per key per five minutes per instance, even on
  cache hits.
- Invalid tokens are not negatively cached. Authentication failures are converted to 401 after the rate
  limiter, so invalid-token floods are still limited per IP, but each distinct token still reaches PostgreSQL.

## Security and operations

- The plaintext token is never stored or logged.
- Only the SHA-256 hash and display prefix are persisted.
- Revocation and permit changes from the API are immediate. Out-of-band changes are bounded by the cache TTL.
- `last_used_at` is updated at most once per five minutes per key; a failed update does not fail authentication.
- Deleting a user cascades to that user's keys and permits.
- Keys cannot manage other keys; management routes remain JWT-only.
- `api-key-management` limits key management; `bulk-operations` is the default bucket for bulk consumers.

## Out of scope

- Per-key role/scoping beyond the permit allowlist.
- Durable or distributed rate-limit counters.
- Background bulk jobs and job status tracking. The synchronous bulk shape with per-item results is described
  in [bulk-endpoints.md](bulk-endpoints.md).
- An HTML management UI.
