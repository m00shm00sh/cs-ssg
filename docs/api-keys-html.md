# HTML API API-key management

This document proposes HTML API views and form actions for managing per-user API keys
([gh-103](https://github.com/m00shm00sh/mm-blog/issues/103)). It complements the existing JWT-only JSON
management API; it does not replace or change it.

## Decision summary

- Add cookie-authenticated HTML routes under `/user/api-keys`, gated by `Features.HtmlApi` and usable
  independently of `Features.JsonApi`.
- Authenticated users manage their own keys. Holders of `special:admin-users` may manage another user's keys
  with `?user=<email>`, mirroring the existing `/user/details?user=<email>` workflow.
- Provide list/create, metadata/detail, permit-replacement, and revoke actions using the existing
  `ApiKeyService` rules. No new database schema or migration is needed.
- The create action renders the new plaintext token directly from the POST response exactly once, with
  `no-store`/`no-referrer` headers and no redirect, so the secret never enters a URL, history entry, cache,
  log, or later GET response.
- Permits are edited with fixed checkboxes and explicit limit/window/max-batch fields for the buckets the
  service already allows. The service remains the single source of truth for permit allowlisting, limit
  bounds, admin-only looser limits, and revoked-permit tombstones.
- Link to the new page from `/user` and from the existing `/user/details` page (including an admin viewing
  another user), so key administration is discoverable without the JSON API.
- All routes use the existing `api-key-management` rate-limit bucket. Cookie authentication and CSRF
  protection are required; JWT and API-key credentials are not accepted by these HTML routes.

## Current state and scope

The JSON API already exposes key management:

| Route | Purpose |
|---|---|
| `GET /api/v1/user/api-keys` | list own keys |
| `POST /api/v1/user/api-keys` | create own key (returns token once) |
| `GET /api/v1/user/api-keys/{id}` | get own key metadata |
| `DELETE /api/v1/user/api-keys/{id}` | revoke own key |
| `PUT /api/v1/user/api-keys/{id}/permits` | replace own permit set |
| `GET /api/v1/user/{email}/api-keys` | admin: list another user's keys |
| `POST /api/v1/user/{email}/api-keys` | admin: create another user's key |
| `DELETE /api/v1/user/{email}/api-keys/{id}` | admin: revoke another user's key |
| `PUT /api/v1/user/{email}/api-keys/{id}/permits` | admin: replace another user's permits |

Those routes require a JWT and are intentionally not available to API keys. The HTML API currently has no
API-key views or navigation links, so users and administrators must obtain a JWT and call the JSON API to
inspect, create, re-scope, or revoke keys.

Out of scope for this change: changing the JSON API routes or payloads, renaming keys, changing an existing
key's expiry, hard-deleting keys, un-revoking keys, global permit-bucket revocation, an API-key-specific role
model, background key jobs, and JavaScript-only interactions.

## Dependency and feature gating

`ApiKeyService` is currently registered only inside the `Features.JsonApi` startup gate in
`CsSsg.Src/Program.cs`. The HTML API must work when only `Features.HtmlApi` is enabled (this is also the
configuration used by `CsSsg.Test.HtmlApi`). Move `AddScoped<ApiKeyService>()` out of the JSON feature gate
(or register it when either feature is enabled). `ApiKeyService` depends only on `AppDbContext`,
`RateLimitOptions`, and `IFusionCache`, all of which are registered independently of `Features.JsonApi`.
Leave the JSON-only `ApiKeyRoutes` registration and `ApiKeyLastUsedTracker` in the JSON gate.

The new HTML routes live in a new `CsSsg.Src/ApiKeys/ApiKeyHtmlRoutes.cs` (and its Razor slices/view models)
and are registered only when `Features.HtmlApi` is enabled. They must not require `Features.JsonApi`.

## Route and query contract

```text
GET  /user/api-keys
POST /user/api-keys
GET  /user/api-keys/{id:guid}
POST /user/api-keys/{id:guid}/permits
POST /user/api-keys/{id:guid}/revoke
```

`GET` list and key pages accept optional `?user=<url-encoded email>` for administrators targeting another
user, matching the existing `/user/details?user=<email>` convention:

```text
GET /user/api-keys
GET /user/api-keys?user=target%40example.com
GET /user/api-keys/0195a7e8-7e4c-7a53-8e6a-3f0c2d5b9a10
GET /user/api-keys/0195a7e8-7e4c-7a53-8e6a-3f0c2d5b9a10?user=target%40example.com
```

POST forms carry the resolved target in a hidden `owner_email` field (or an equivalent consistently named
field). A missing/empty value means the signed-in actor. The server resolves the target user from the email,
never trusts the hidden field for authorization, and requires `special:admin-users` whenever the resolved
target differs from the signed-in actor. Passing an administrator's own email through `owner_email`/`user` is
allowed and behaves like self-management.

Response statuses:

| Status | Condition |
|---|---|
| `200` | list/detail page rendered, including empty key list; successful key creation renders the one-time token page |
| `302` | successful permit replacement or revocation, redirecting to the key detail or key list as appropriate |
| `400` | invalid form values, missing/invalid revoke confirmation, malformed `id` (route miss), or antiforgery failure |
| `401` | no valid cookie session (cookie challenge is `401`, not a redirect) |
| `403` | authenticated non-admin targeting another user, non-admin requesting limits looser than defaults, or service `NotPermitted` |
| `404` | target user not found, key not found, or key does not belong to the resolved target |
| `409` | target already has the maximum number of active keys |
| `429` | rate limited by the `api-key-management` bucket |

JWT and API-key authentication are not accepted by these routes. Cookie authentication's existing `PVer`
validation continues to invalidate sessions after role changes.

### Target resolution and ownership

- Resolve `user` (GET) or `owner_email` (POST) with `AppDbContext.FindUserByEmailAsync`.
- If the form/query target is absent, the target is the signed-in actor's uid.
- If the resolved target is not the actor and the cookie lacks `special:admin-users`, return `403` before
  querying or mutating keys.
- For key-id routes, verify the key belongs to the resolved target (`ApiKeyService.BelongsToAsync`) before
  loading or mutating it. A key belonging to someone else under an administrator-targeted URL returns `404`,
  matching the JSON admin route behavior.
- Pass the actor uid and `auth.HasAdminUsersPermission()` to `ApiKeyService` so the service still enforces
  ownership and admin-only permit limits. An administrator managing their own key gets the admin limit rules,
  just like the JSON self route.

## Pages and behavior

### Navigation

- Add an "API keys" link to the `/user` home page and to `/user/details`. On `/user/details?user=<email>` for
  an administrator viewing another user, the link points to `/user/api-keys?user=<encoded email>`; for self it
  points to `/user/api-keys`.
- The `/user/api-keys` page links back to `/user` for self or `/user/details?user=<email>` for an admin
  target. Every key detail/list link preserves the target email query so administrators stay in the target
  user's context.
- No new admin-panel route is required; the existing per-user details page is the entry point for admin
  targets.

### Key list and create page (`GET /user/api-keys`)

- Heading identifies the target email (for example "API keys for user@example.com") and links back to the
  user details/home page.
- A create form contains:
  - `name` (text, required from the user's perspective, max 128 characters; service still trims/validates),
  - `expires_at` (optional text field accepting ISO-8601, preferably UTC such as `2027-01-01T00:00:00Z`;
    malformed values return `400`, expired values are rejected by the service),
  - a permit selector made of one row per allowed permit (see Permits below),
  - the hidden `owner_email` and `__RequestVerificationToken` fields.
- Existing keys are listed newest first, matching `ApiKeyService.ListAsync`:
  - display name, non-secret prefix, status (`active`, `expired`, or `revoked` derived from
    `ExpiresAt`/`RevokedAt` and `ApiKeyTime.UtcNow()`), created/expires/last-used/revoked timestamps, and
    permits with mode and limits,
  - each row links to `/user/api-keys/{id}` (with `?user=` for an admin target),
  - revoked keys remain listed with a clear status marker; mutations are not offered for them,
  - never display or query the hash or any plaintext token.
- An empty state explains that the user has no keys and points to the create form.
- An invalid create form returns `400` with a safe error message and a link back to the form; write/limit
  failures use the service status mapping (`400`, `403`, `409`). The page does not need to preserve secrets
  or re-render complex state on failure.

### One-time token response (`POST /user/api-keys`)

- On success, return the rendered result page directly from the POST with status `200` rather than
  redirecting. This avoids putting the token in a redirect URL or browser history and avoids a server-side
  cache/TempData copy.
- The page shows the plaintext token in an HTML-encoded `<code>` element with an explicit warning to copy it
  now because it will never be shown again, plus a link to the key detail page and back to the key list.
- The token is never included in a subsequent `GET`, cookie, URL, log message, or error response. The POST
  response must set `Cache-Control: no-store`, `Pragma: no-cache`, and `Referrer-Policy: no-referrer`.
- Applying `Cache-Control: no-store` and `Referrer-Policy: no-referrer` to all `/user/api-keys*` responses is
  preferred so key metadata and the token page are not cached or leaked through referrers.
- Refreshing the result page may cause the browser to warn about resubmitting the form; that is acceptable
  and is preferable to persisting the token server-side for a redirect/GET flow.

### Key detail page (`GET /user/api-keys/{id}`)

- Shows all non-secret metadata for the resolved target's key, including owner email, prefix, timestamps,
  derived status, permit summary, and whether the key was created by another user if available.
- For an active (or expired-but-not-revoked) key, shows:
  - a permit replacement form pre-populated with the current permit set;
  - a revoke form with a confirmation checkbox like the user delete form, posting to
    `/user/api-keys/{id}/revoke` with hidden `owner_email` and antiforgery token.
- For an already revoked key, shows the revoked timestamp and hides both mutation forms.
- `POST .../permits` replaces the complete permit set via
  `ApiKeyService.ReplacePermitsAsync(actorUid, actorIsAdmin, keyId, permits, token)` and redirects back to the
  detail page (preserving `?user=` for an admin target). On success the service's existing auth-cache
  invalidation makes the change immediately effective on the handling instance.
- `POST .../revoke` calls `ApiKeyService.RevokeAsync(actorUid, actorIsAdmin, keyId, token)` and redirects to the
  list (or detail) page. Revocation is the existing soft revoke (`RevokedAt` timestamp); missing confirmation
  returns `400`, and a second revoke stays successful/idempotent like the service.

### Permits form

The HTML form is a structured representation of the existing JSON `ApiKeyPermitInput` list:

| Field | Meaning |
|---|---|
| `permit` checkbox per allowed bucket | include this permit in the key; at least one is required |
| `permit_limit_<bucket>` | optional positive integer; supplying it requires `window_seconds_<bucket>` |
| `window_seconds_<bucket>` | optional positive integer; supplying it requires `permit_limit_<bucket>` |
| `max_batch_size_<bucket>` | optional positive integer independent of inherit/limit mode |

- Render one row per permit exposed by the service-owned allowlist (`ApiKeyPermitCatalog.AllowedPermits`).
  Show the bucket's effective default limit/window (from `RateLimitOptions.For(permit)`) as a hint so users can
  see what `inherit` means and what "stricter than default" requires. No `api-key-management`, login, or
  other JWT-only bucket appears.
- Read the allowed-permit list from `ApiKeyPermitCatalog` rather than duplicating the allowlist in Razor
  code, and use `RateLimitOptions.For(permit)` for default hints.
- Parse only form fields matching that server-owned catalog. A selected permit with neither limit field means
  `inherit`; a selected permit with both means `limit`; one-of-two or non-integer/non-positive values return
  `400` before calling the service. Unselected buckets are ignored.
- Construct `IReadOnlyCollection<ApiKeyPermitInput>` and call the existing service methods unchanged. The
  service remains responsible for allowed-permit checks, uniqueness, numeric bounds, revoked-permit tombstones,
  and rejecting non-admin limits looser than the bucket defaults (`403`).
- The same partial/view model renders the create form (unchecked defaults) and the detail replacement form
  (current selections and values), so create and re-scope syntax cannot drift.

## Authorization, CSRF, caching, and limits

- Register every route with `.UseCookieAuthentication()` and `.RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)`.
  `api-key-management` already grants `admin-users` holders the elevated `AdminPermitLimit` and shares the
  per-user partition with the JSON management routes.
- Bind form data in every POST handler (`IFormCollection` or `[FromForm]`) so ASP.NET Core's endpoints
  participate in the existing auto-antiforgery validation and `AntiforgeryFailureHandlerMiddleware` returns
  `400` on bad tokens. Every form includes `Model.Antiforgery.FormFieldName`/`RequestToken`.
- GET pages obtain an antiforgery token via `IAntiforgery.GetAndStoreTokens` and use the existing Razor slice
  layout.
- Do not add a new rate-limit bucket. Do not cache the key list/detail HTML; `ApiKeyService.ListAsync`
  already uses `AsNoTracking`, and rendering fresh data avoids adding HTML cache invalidation to key mutations.
- Reuse `ApiKeyService` for create/list/get/belongs/revoke/replace so ownership checks, active-key cap,
  permit validation, transaction/advisory-lock handling, and auth-cache invalidation stay centralized. No schema
  migration is needed; existing `api_keys_user_id` and permit indexes cover the queries.
- Log safe operational events (for example actor uid, target uid, key id, action, result/status) through a
  dedicated logger category. Never log plaintext tokens, hashes, request form bodies, or secret-bearing
  response content. No new metric/tag is required.
- Razor HTML-encodes all user-controlled fields and the one-time token. Do not use unencoded output helpers.

## View models and implementation map

| Area | Proposed change |
|---|---|
| Startup | `CsSsg.Src/Program.cs`: move `AddScoped<ApiKeyService>()` outside the `Features.JsonApi` gate; register `ApiKeyHtmlRoutes.AddApiKeyHtmlRoutes(app)` inside `flags.Gate(Features.HtmlApi, ...)`. |
| Routing/forms | New `CsSsg.Src/ApiKeys/ApiKeyHtmlRoutes.cs` with route constants, target resolution, list/create/detail/revoke/replace handlers, result-to-status mapping, and safe logging; new form/request parser helpers for permits and expiry. Keep `ApiKeyRoutes.cs` JSON-only. |
| Permit catalog | `CsSsg.Src/ApiKeys/ApiKeyService.cs` (or a small `ApiKeyPermits.cs` catalog): expose the existing allowed permit names and default-limit lookup to views/routes without changing validation behavior. |
| Constants/navigation | Add the `/user/api-keys` prefix to shared route constants; update `UserHome`/`UpdateDetails` view models and Razor views in `CsSsg.Src/Slices/User/` to include the API-keys link with the encoded target query. |
| View models | New records under `CsSsg.Src/Slices/ViewModels/ApiKeys/` for the key list/create page, key detail page, created-token page, permit rows, and permit form state. |
| Razor slices | New `CsSsg.Src/Slices/ApiKeys/ApiKeysView.cshtml`, `ApiKeyDetailView.cshtml`, `ApiKeyCreatedView.cshtml`, and shared `_ApiKeyPermitFields.cshtml` partial using `_Layout`. |
| Styling | Optional minimal additions in `public/index.css` for key status markers, permit rows, and the token warning; no JavaScript required. |
| Tests | New HTML API tests under `CsSsg.Test.HtmlApi/ApiKeys/` (for example `ApiTests_ApiKeyManagement.cs`) plus shared helpers if needed; existing HTML tests remain green. |
| Docs | Add this proposal to `README.md` and link it from `docs/api-keys.md`; no JSON API/OpenAPI contract change. |

## Test plan

Use the existing `CsSsg.Test.HtmlApi` cookie-test helpers and its HtmlApi-only `WebAppFactory` (which proves
the routes do not depend on `Features.JsonApi`). Grant `special:admin-users` through `AdminRoleTestSupport`.

1. Anonymous `GET /user/api-keys`, key detail, and all POST actions return `401` (no redirect); cookie auth
   succeeds for the owner.
2. A non-admin requesting `?user=<other>` or posting another user's `owner_email` gets `403`; an admin gets
   the target's list/detail and can create, re-scope, and revoke keys for that target; an unknown target
   returns `404`.
3. The list page shows metadata and permits, ordered newest first, distinguishes active/expired/revoked keys,
   never shows a token/hash, and renders an empty state when there are no keys.
4. Creating a key with `inherit` and explicit `limit`/`window`/`max_batch` permits returns `200` with a
   `cssg_...` plaintext token, `no-store`/`no-referrer` headers, and links to the detail/list; a subsequent
   GET list/detail shows only the prefix and never the token; persisted DB rows match the request.
5. Invalid create input returns the expected statuses: empty/overlong name, missing permits, malformed
   `expires_at`, partial limit/window, non-positive numbers, and unknown permit names (`400`); non-admin
   looser-than-default limits (`403`); reaching the active-key cap (`409`); missing/invalid antiforgery
   (`400`).
6. Permit replacement updates the key's permit rows, preserves admin arbitrary limits, rejects non-admin
   looser limits, and invalidates the key auth-cache entry; invalid/tombstoned permit input fails without
   partial replacement.
7. Revocation requires confirmation, sets `RevokedAt`, makes the revoked key unusable through the existing
   auth path/cache invalidation, is idempotent, and hides mutation forms on the detail page.
8. A key belonging to another user/target returns `404` on detail/mutation routes, including admin-targeted
   URLs where the key is not owned by the resolved target.
9. `/user` and `/user/details` show the API-keys link for self and include the correctly URL-encoded
   `?user=` target for an admin viewing another user; following links returns to the correct target context.
10. Existing JSON API key-management tests and existing HTML user tests still pass unchanged.

## Suggested implementation order

1. Move `ApiKeyService` registration out of the JSON gate and add route constants/catalog exposure.
2. Implement shared permit form parsing plus the list/create/one-time-token flow and tests.
3. Implement key detail, permit replacement, revoke flow, ownership/admin-target checks, and tests.
4. Add navigation links on `/user` and `/user/details`, styling, logging, and final acceptance pass
   (`dotnet test` and `./inspect-code.sh`).
5. Update README and `docs/api-keys.md` links.

## Acceptance criteria

- A signed-in user can list, create, inspect, re-scope permits on, and revoke their own API keys using only
  HTML forms in the HTML API, without enabling the JSON API.
- A holder of `special:admin-users` can perform the same operations for another existing user through the
  `?user=<email>` flow and from that user's details page; non-admins cannot target other users.
- The plaintext token is shown exactly once in the create POST response with no-store/no-referrer headers and
  never appears in URLs, redirects, later pages, logs, or browser-cacheable responses.
- All validation, ownership, permit rules, revoked-permit tombstones, active-key cap, and cache invalidation
  reuse `ApiKeyService`; the JSON API contract and existing tests are unchanged.
- All routes are cookie-only, CSRF-protected, rate-limited by `api-key-management`, gated by `Features.HtmlApi`,
  and covered by authorization, target-resolution, form, token-display, mutation, and navigation tests.
