# Bulk operation endpoints

This document proposes the shape for JSON API bulk endpoints. It covers the operations sketched in
[gh-101](https://github.com/m00shm00sh/cs-ssg/issues/101) and defines how further bulk operations should be
added. It is synchronous: background jobs and job status tracking are deliberately not part of this shape.

## Decision summary

- Bulk operations are JSON-only (`Features.JsonApi`) and use explicit resource/action routes under
  `/api/v1/bulk/{resource}/{action}`. There is no generic `/api/v1/bulk` endpoint carrying mixed operation
  types.
- Every bulk operation uses the same request envelope (`items`) and response envelope
  (`summary` + `results`).
- Each item is an independent operation equivalent to calling the corresponding single-item endpoint. One
  item failing does not roll back or prevent other items from succeeding.
- A well-formed batch returns `200 OK` even when some or all items fail. Per-item outcomes live in the
  response body with HTTP-style status codes and a stable error code. There is no `207 Multi-Status`.
- Content bulk routes accept JWT or API-key authentication, use the `bulk-operations` rate-limit bucket, and
  are subject to the API key's optional `max_batch_size` cap. User/role bulk routes are JWT-only and keep the
  same authorization and rate-limit bucket as their single-item counterparts.
- A server-side batch cap applies to all callers. An API key permit's `max_batch_size` can only lower the
  effective cap; it cannot raise it.
- Post operations are JSON. Media binary content uses `multipart/form-data` for create/update/upsert and
  `multipart/mixed` for fetch-with-content; metadata-only operations and results are JSON.

## Route shape

Routes reuse the existing JSON API vocabulary (`blog`, `media`, `user`) and mirror the single-item operation
names:

| Route | Target | Input (same shape as single endpoint unless noted) | Success data |
|---|---|---|---|
| `POST /api/v1/bulk/blog/create` | none | `Contents` | `{ "slug": "..." }` |
| `POST /api/v1/bulk/blog/update` | `{ "slug": "..." }` | `Contents` | none |
| `POST /api/v1/bulk/blog/upsert` | `{ "slug": "..." }` | `Contents` | `{ "slug": "...", "created": true/false }` |
| `POST /api/v1/bulk/blog/fetch` | `slug`, `revision`? | `include_revisions`? | content, revisions? |
| `POST /api/v1/bulk/blog/delete` | `{ "slug": "..." }` | none | none |
| `POST /api/v1/bulk/blog/list` | none | listing filters | entries |
| `POST /api/v1/bulk/blog/rename` | `{ "slug": "..." }` | `{ "rename_to": "..." }` | `{ "slug": "..." }` |
| `POST /api/v1/bulk/blog/tags` | `{ "slug": "..." }` | `IManageCommand.SetTags` | none |
| `POST /api/v1/bulk/blog/chauthor` | `{ "slug": "..." }` | `IManageCommand.SetAuthor` | none |
| `POST /api/v1/bulk/media/create` | none | manifest item + file part | `{ "slug": "..." }` |
| `POST /api/v1/bulk/media/update` | `{ "slug": "..." }` | manifest item + file part | none |
| `POST /api/v1/bulk/media/upsert` | `slug` | manifest + file part | `slug`, `created` |
| `POST /api/v1/bulk/media/fetch` | `slug`, `revision`? | content/revisions flags | content/metadata/revisions |
| `POST /api/v1/bulk/media/delete` | `{ "slug": "..." }` | none | none |
| `POST /api/v1/bulk/media/list` | none | listing filters | entries |
| `POST /api/v1/bulk/media/rename` | `{ "slug": "..." }` | `{ "rename_to": "..." }` | `{ "slug": "..." }` |
| `POST /api/v1/bulk/media/tags` | `{ "slug": "..." }` | `IManageCommand.SetTags` | none |
| `POST /api/v1/bulk/media/chauthor` | `{ "slug": "..." }` | `IManageCommand.SetAuthor` | none |
| `POST /api/v1/bulk/user/roles/list` | `{ "email": "..." }` | none | `{ "roles": RoleAssignment[] }` |
| `POST /api/v1/bulk/user/roles/replace` | `{ "email": "..." }` | `RoleAssignment[]` | none |
| `POST /api/v1/bulk/user/delete` | `{ "email": "..." }` | none | none |

Notes:

- `list` items with an explicit `user` preserve the single listing's rules: normal callers see their own or
  public entries; `admin-content` may list another user's entries where the single route allows it. Media
  listing for another user remains `admin-content` only.
- `upsert` is keyed by `target.slug`: update when that slug exists (requiring update permission), otherwise
  create with that slug (requiring create permission). Duplicate-slug resolution still follows the existing
  database trigger; the resulting slug is returned in `data.slug`. An existing item is never silently
  overwritten without update permission.
- `rename` returns the final slug because duplicate-slug resolution can append a UUID.
- `roles/replace` accepts the same raw `RoleAssignment[]` body as `PUT /api/v1/user/{name}/roles`; it is
  wrapped in the item's `input` field.
- `user/delete` bulk requires `admin-users`, matching the admin-only intent for bulk account deletion. The
  single-user `DELETE /api/v1/user/{name}` self-delete rule is not broadened by this route.

## Request envelope

Requests are JSON objects with an `items` array:

```json
{
  "items": [
    {
      "id": "update-hello",
      "target": { "slug": "hello-world" },
      "input": {
        "title": "Hello, world",
        "body": "# Updated"
      }
    },
    {
      "id": "delete-old",
      "target": { "slug": "old-post" }
    }
  ]
}
```

Rules:

- `items` is required, must be an array, and must be non-empty.
- `id` is an optional client-chosen opaque string (maximum 64 characters). If supplied, it must be unique
  within the request and is echoed in the result. Results are also matched by `index`, so callers may omit
  `id`.
- `target` selects the entity or filter target. It is omitted for operations that do not target an existing
  entity, such as `create` and `list`.
- `input` is the same DTO the single-item endpoint accepts, or omitted when the operation has no input. This
  keeps request models aligned instead of introducing parallel bulk-specific field names.
- Unknown members are rejected as a whole-request `400`, so a misspelled field cannot silently change a
  write.
- JSON media uploads are not accepted. Media create/update/upsert use `multipart/form-data` as described
  below.

## Response envelope

A processed batch returns `200 OK`:

```json
{
  "summary": {
    "total": 2,
    "succeeded": 1,
    "failed": 1
  },
  "results": [
    {
      "index": 0,
      "id": "update-hello",
      "status": 204
    },
    {
      "index": 1,
      "id": "delete-old",
      "status": 404,
      "error": {
        "code": "not_found",
        "message": "content not found"
      }
    }
  ]
}
```

Rules:

- `results` has one entry per request item, in request order. `index` is always present; `id` is present only
  when the request item supplied one.
- `status` is an HTTP-style status code. `2xx` entries may include `data`; `data` is omitted for no-content
  outcomes such as update, retag, change-author, and delete.
- Failure entries include `error.code` (stable machine-readable code) and `error.message` (human-readable,
  safe to return). Codes reuse the existing failure vocabulary:
  `invalid`, `not_found`, `not_permitted`, `conflict`, `too_long`, `no_handler`.
- `summary.succeeded` counts `2xx` results and `summary.failed` counts the rest.
- The envelope itself is not abbreviated on failure. Even if every item fails, the response is still `200`
  with a complete `results` array.

Whole-request errors do not use the results envelope:

| Status | Meaning |
|---|---|
| `400` | malformed JSON, missing/empty `items`, invalid envelope, duplicate item IDs, or unknown members |
| `401` | unauthenticated |
| `403` | authenticated but not allowed to use the route (including an API key without the `bulk-operations` permit) |
| `406` | unsupported `Accept` for a media fetch response mode |
| `413` | item count exceeds the effective batch cap |
| `415` | wrong `Content-Type` for the operation |
| `429` | route rate limit exceeded |

## Per-item semantics

Each item behaves as if it were a separate call to the corresponding single-item endpoint:

- Authorization is evaluated per item using the caller's current roles and the target's access rules.
  A batch never grants broader access, and a forbidden/missing item is reported only on that item.
- Access-level checks, optimistic concurrency (`PVer` checks), slug resolution, validation, cache
  invalidation, and audit/history writes are the same as for the single-item operation. A conflict on one
  item produces `409 conflict` for that item while the rest of the batch continues.
- Items are processed in request order. There is no cross-item transaction: successfully committed items
  stay committed if a later item fails. There is no `atomic` mode in this shape.
- Duplicate targets are not deduplicated. Two items targeting the same slug behave like two consecutive
  single requests, so the second sees the first item's committed effect or a conflict as appropriate.
- Request cancellation stops processing at the next safe point; already committed items remain committed.
- `create` remains non-idempotent (duplicate slugs resolve with a suffix). Callers that need retry-safe
  writes should use `upsert` and inspect per-item outcomes. Idempotency keys are not part of this shape.

Status mapping uses the same codes as single endpoints. Examples:

| Operation | Successful item result |
|---|---|
| `create` | `201` with `data.slug` |
| `update`, `tags`, `chauthor`, `delete` | `204` |
| `upsert` | `201` when created, `200` when updated, with `data.slug` and `data.created` |
| `fetch`, `list`, `rename`, `roles/list` | `200` with `data` |
| `roles/replace`, `user/delete` | `204` |

## Media transport

### Create, update, and upsert

Media content is binary and the existing single-item routes use the request body plus `Content-Type` and
`Content-Disposition`, so these bulk endpoints use `multipart/form-data`:

- One part named `manifest` with `Content-Type: application/json` contains the normal request envelope.
  Each media item has an `id` and, for update/upsert, a `target.slug`; create items also carry the intended
  filename and content type in the file part headers.
- One file part per item follows, with the part name equal to the item's `id`. The part's `Content-Type` and
  `Content-Disposition` filename replace the single-item request headers. For example:

```http
POST /api/v1/bulk/media/create
Content-Type: multipart/form-data; boundary=bulk

--bulk
Content-Disposition: form-data; name="manifest"
Content-Type: application/json

{ "items": [ { "id": "cover" }, { "id": "avatar" } ] }
--bulk
Content-Disposition: form-data; name="cover"; filename="cover.png"
Content-Type: image/png

<bytes>
--bulk
Content-Disposition: form-data; name="avatar"; filename="avatar.png"
Content-Type: image/png

<bytes>
--bulk--
```

The manifest is validated before processing. Missing file parts, extra file parts, duplicate part names, or
mismatched item IDs are whole-request `400` errors. Per-item storage, size-limit, permission, and conflict
failures use the normal results envelope; `too_long` maps to item status `400` (matching the existing single
endpoint's length failure mapping), and a missing storage handler maps to item status `503` with
`no_handler`. File parts are streamed per item just like single uploads; the service does not buffer the
entire multipart body in memory.

### Fetch

`POST /api/v1/bulk/media/fetch` uses a JSON request. Because media content is binary:

- When `include_content` is `true` (the default), the response is `multipart/mixed; boundary=bulk-result`.
  The first part is `application/json` containing the normal response envelope; each successful item's
  content is a later binary part with `Content-ID: <item-id>` (or `index` when no ID was supplied) and the
  stored content type. Failed items have only their manifest entry, no binary part. The response is streamed
  in result order.
- When `include_content` is `false`, the response is `application/json` with the normal envelope; successful
  item data contains media metadata (`content_type`, `size`, `last_modified`, revision details) and no
  bytes.
- `include_revisions` adds the revision metadata array to the item data in either mode. `revision` selects a
  specific stored revision for the content part; `0` means latest.

A client that wants only metadata should send `Accept: application/json` with `include_content: false`. A
content fetch with `Accept: application/json` returns `406`.

## Authentication, permissions, and limits

- Content bulk routes use `UseApiKeyOrJwtAuthentication` and the `bulk-operations` bucket. API keys must
  carry a `bulk-operations` permit; effective access is still the intersection of that permit and the owner's
  current roles. Per-item permission checks apply exactly as on the single content routes.
- User and role bulk routes are JWT-only and never accept API keys, preserving the rule that key management
  and user/role administration remain JWT-only. They keep the same rate-limit bucket as the corresponding
  single operation (`view-roles` for role listing, `admin-role-actions` for role replacement, and the
  existing user-write bucket for user deletion). `roles/replace` and `user/delete` require `admin-users`.
- Rate limiting counts one request per batch, not one request per item. The batch item cap bounds the work
  done under a single permit:
  - A server-side cap (configurable under `BulkOperations`, default 250 items) applies to every caller,
    including JWT requests.
  - An API key permit's positive `max_batch_size` is an independent per-key cap. The effective cap is
    `min(server cap, permit cap)`; permits without `max_batch_size` get the server cap.
  - Exceeding either cap returns `413` before any item is processed. This extends the existing
    `BulkOperationLimitFilter` behavior: the filter must count the request envelope's `items` and enforce
    the server cap for non-API-key callers as well.
- Batch operations are not a way around single-item limits: an item that exceeds a content size limit,
  validation rule, or storage constraint fails on that item with the same code as a single request.
- Authorization and permit checks happen once for the route before processing; authorization for each
  target still happens per item. A route-level failure returns a whole-request status with no partial
  results.

## Extension rule and deferred work

New bulk operations should:

1. Add an explicit resource/action route under `/api/v1/bulk/`.
2. Reuse the operation's existing single-item input DTO and domain logic rather than adding a parallel
   implementation.
3. Decide whether the input is JSON or multipart; if JSON, reuse the `items`/`target`/`input` envelope.
4. Define per-item result mapping using the existing status/failure vocabulary.
5. Declare authentication, rate-limit bucket, permit eligibility, and batch cap behavior up front.

Plausible follow-up operations fit this shape without envelope changes: blog comment create/reply/edit/
redact/delete/revisions (with a composite target such as `{ "slug": "...", "comment_id": "..." }`), role
history reads, and media list variants. API-key management is intentionally not planned for bulk endpoints
because it is low-volume and security-sensitive. Asynchronous batches (queueing, job IDs, polling, and
cancellation of in-flight jobs) and cross-item atomic transactions are separate designs and remain out of
scope for now.
