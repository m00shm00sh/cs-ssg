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
request rate.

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

Users may choose permits but cannot set `permit_limit`, `window_seconds`, or `max_batch_size`. Only
`admin-users` may set limits or create keys for another user. Self-service keys therefore always use
`inherit`.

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

## Security and operations

- The plaintext token is never stored or logged.
- Only the SHA-256 hash and display prefix are persisted.
- Revocation and permit changes are immediate because API-key authentication is not cached.
- `last_used_at` is updated at most once per five minutes per key; a failed update does not fail authentication.
- Deleting a user cascades to that user's keys and permits.
- Keys cannot manage other keys; management routes remain JWT-only.
- `api-key-management` limits key management; `bulk-operations` is the default bucket for bulk consumers.

## Out of scope

- Per-key role/scoping beyond the permit allowlist.
- Durable or distributed rate-limit counters.
- Background bulk jobs, per-item partial success, and job status tracking.
- An HTML management UI.
