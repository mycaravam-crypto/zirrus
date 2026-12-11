---
status: accepted
date: 2026-12-11
issue: https://github.com/mycaravam-crypto/zirrus/issues/1#issuecomment-7636449763
---

# ADR 0013: Asset approval and rating

## Context and decision drivers
ZIRRUS publishes an image to every catalog viewer as soon as the ingestion pipeline marks it `Active`. There is no editorial gate, and no way for users to say which images are good. Teams managing product and brand imagery have asked for both. ADR 0010 deferred "workflows" from the MVP and the roadmap lists "workflow engine" under "Won't initially", so this ADR is a deliberate, narrow post-MVP extension rather than a general workflow engine.

Drivers:
- catalogs that do not opt in must behave exactly as today;
- authorization rules from ADR 0009 still hold: an unapproved asset must never appear in a viewer's results, counts, facets or pages;
- the pipeline lifecycle (`AssetState`) stays a purely technical state machine driven by the worker;
- ratings must not interfere with metadata editing (ETag/If-Match on `Asset.Revision`);
- no new infrastructure; PostgreSQL only.

## Considered options
- **Extend `AssetState` with review states** (`PendingReview`, `Approved` …): one field, but mixes human decisions with worker-driven transitions and retries, and every lifecycle consumer (reconciliation, purge, stale reports) must learn the new states.
- **Separate `ReviewStatus` on the asset, opt-in per catalog:** a second, orthogonal field; visibility requires both conditions. Small, explicit, and the pipeline code is untouched.
- **Generic workflow engine** (configurable steps, assignees, transitions): flexible, but large, and explicitly out of scope per ADR 0010.

For ratings:
- **One editorial rating in schema metadata:** already possible today with a numeric schema field; one value per asset, no per-user input.
- **Per-user ratings table with denormalized aggregates on the asset:** one row per user and asset; `rating_count` and `rating_sum` on `assets` for indexed sorting and filtering.
- **Per-user ratings aggregated at query time:** no denormalization, but sorting and filtering by average needs a join and aggregation in every search.

## Decision outcome
**Separate `ReviewStatus`, opt-in per catalog; per-user ratings with denormalized aggregates.**

### Approval
- **Review status** is a new asset field, independent of `AssetState`:
  `NotRequired`, `Pending`, `Approved`, `ChangesRequested`, `Rejected`.
- **Visibility:** a viewer sees an asset only when `State == Active` **and** `ReviewStatus ∈ {NotRequired, Approved}`. Editors and approvers continue to see every non-deleted asset. The rule is applied in SQL before results, counts, facets and pagination, as ADR 0009 requires, and in `Asset.IsVisibleTo` for single-asset reads, downloads and renditions.
- **Catalog settings:** `RequiresApproval` (default false) and `AllowSelfApproval` (default false).
- **Transitions:**

  ```
  pipeline Active ─┬─ catalog does not require approval ─► NotRequired
                   └─ catalog requires approval ─────────► Pending
  Pending ──approve──────────► Approved
  Pending ──request changes──► ChangesRequested ──resubmit (editor)──► Pending
  Pending ──reject───────────► Rejected ──reopen (approver)──► Pending
  Approved ──revoke──────────► Pending
  ```

  Reject and request-changes require a comment. Every decision sends the asset's ETag in `If-Match` and increments `Asset.Revision`, so a decision based on a stale view fails with 412.
- **Roles:** new `CatalogRole.Approver`, a superset of `Editor`. Organization administrators may always decide. Unless `AllowSelfApproval` is set (phase 3), nobody — administrators included — can approve an asset they uploaded (`Asset.CreatedBy`; four-eyes rule).
- **Enabling approval** on a catalog leaves existing assets `NotRequired`; only assets activated afterwards start `Pending`.
- **Disabling approval** moves `Pending` and `ChangesRequested` assets to `Approved` in the same transaction as the setting change (eager, as in ADR 0012), so readers never consult the catalog setting to decide visibility. `Rejected` assets stay hidden.
- **Metadata edits after approval** do not reset the decision. Originals are immutable, so the approved image cannot change.
- **History:** table `asset_reviews(id, organization_id, catalog_id, asset_id, decision, comment, subject, created_at)`. Each decision also writes an audit event (`asset.review_<decision>`), so the signed audit digests cover reviews.

### Ratings
- **Table** `asset_ratings(organization_id, catalog_id, asset_id, subject, stars smallint CHECK 1–5, updated_at)`, primary key `(asset_id, subject)`, foreign key to the asset with cascade delete. Writes are upserts.
- **Aggregates** `rating_count int NOT NULL DEFAULT 0` and `rating_sum int NOT NULL DEFAULT 0` on `assets`, plus a stored generated `rating_average numeric(4,3)` (0 when unrated) for indexed sorting and filtering. A rating write locks the asset row, upserts or deletes the rating, and recomputes both aggregates from `asset_ratings` in the same transaction, so concurrent writes cannot make them drift. The API reports the average as null when the count is 0.
- **Who may rate:** any user who can see the asset, viewers included. Because visibility includes review status, unapproved assets cannot collect ratings from viewers.
- **No revision bump:** a rating does not change `Asset.Revision`, so ratings never cause 412s on metadata edits.
- **Audit:** `asset.rating_set` and `asset.rating_delete`, with the star value in the detail.
- **Revoked access:** ratings by users who later lose catalog access remain counted (owner decision, 2026-12-11). Removing a membership does not touch `asset_ratings`.
- This is distinct from a rating field in catalog metadata, which stays available for a single editorial value.

### API
```
PUT    /catalogs/{catalogId}/assets/{assetId}/rating          { "stars": 1–5 }  → 200 rating summary
DELETE /catalogs/{catalogId}/assets/{assetId}/rating                            → 200 rating summary
POST   /catalogs/{catalogId}/assets/{assetId}/review          { "decision": "approve|reject|request-changes|revoke|reopen", "comment"? }  If-Match
POST   /catalogs/{catalogId}/assets/{assetId}/review/submit   If-Match (editor, after ChangesRequested)
GET    /catalogs/{catalogId}/assets/{assetId}/reviews         (history; editors and approvers)
GET    /catalogs/{catalogId}/review-queue                     (Pending, oldest first, cursor-paged)
PATCH  /catalogs/{catalogId}                                  { "requiresApproval", "allowSelfApproval" } (administrators)
```

Rating summary: `{ "count": n, "average": x.x | null, "mine": 1–5 | null }`. Asset details and list items gain `rating` (that summary; `mine` only on details) and `reviewStatus`. Search gains `minRating` (1–5) and `sort=rating` (average descending, then newest), and `reviewStatus` for editors and approvers.

### Web UI
Star widget in the details panel (keyboard operable, WCAG 2.2 AA per Q6), average and count on tiles, minimum-rating filter and rating sort; review badge, approver review queue with approve/reject shortcuts and a required reason dialog; English and German strings.

### Delivery phases
1. Ratings: table, aggregates, endpoints, read-model fields, search filter and sort, UI.
2. Approval core: `ReviewStatus`, catalog settings, `Approver` role, visibility in SQL and domain, decisions and history, audit.
3. Review queue UI, request-changes/resubmit, self-approval setting.
4. Later, on feedback: notifications, multi-step approval, expiring approvals.

## Consequences
- A second status field means two conditions in every visibility check; the search authorization tests and the Q1 "no unauthorized result or count" check gain review-status cases.
- Denormalized aggregates must only change through the rating store; a reconciliation query can recompute them if they ever drift.
- `Approver` widens the role matrix in [security.md](../architecture/security.md); membership administration and the IdP mapping must offer it.
- No notifications (owner decision, 2026-12-11): approvers work from the review queue. Notifications stay a phase 4 candidate.

## Resolved questions
Decided by the repository owner on 2026-12-11:
- Ratings from users who lose catalog access still count.
- No notifications for now; approvers use the review queue.
- Self-approval stays blocked by default for everyone, administrators included; an administrator can allow it per catalog with `AllowSelfApproval` (phase 3).

## Status
Accepted. On 2026-12-11 the repository owner asked for this ADR and for implementation to begin; phases 1–3 (ratings, approval core, review queue, request-changes and resubmit, self-approval setting) and the members tab for granting the approver role are implemented and merged (#103, #105). The owner accepted the ADR the same day, recorded with its scope under [#1](https://github.com/mycaravam-crypto/zirrus/issues/1#issuecomment-7636449763). Like the 2026-12-07 approval, acceptance covers the development architecture and is not production authorization. Notifications, multi-step approval and expiring approvals remain deferred.

### Phase 2 implementation notes
- API names of review statuses are kebab-case: `not-required`, `pending`, `approved`, `changes-requested`, `rejected`. `changes-requested` exists in the schema but no phase 2 decision produces it (phase 3).
- Editors and approvers can preview and download assets held for review; viewers get 404 on every route (details, content, renditions, rating, history).
- The four-eyes rule is always on in phase 2; `AllowSelfApproval` arrives with phase 3. It applies to administrators too.
- Known window: activation reads the catalog setting before its commit. If an administrator turns approval off in that moment, the asset stays pending in a catalog that no longer requires approval. It is listed in the review queue and approvers or administrators can approve it; no trigger or lock was added for this rare case.

### Phase 3 implementation notes
- `request-changes` (approver, comment required) moves a pending asset to `changes-requested`, which leaves the review queue and stays hidden from viewers. An editor resubmits with `POST …/review/submit` and If-Match; the asset returns to `pending` and to the queue. Both are recorded in the history (`request-changes`, `resubmit`) and audited (`asset.review_request_changes`, `asset.review_resubmit`).
- `PATCH /catalogs/{id}` takes `requiresApproval` and `allowSelfApproval`, each optional; at least one is required. Each change has its own audit entry (`catalog.approval_update`, `catalog.self_approval_update`). Only turning `requiresApproval` off publishes held assets; changing self-approval alone publishes nothing.
- Asset details carry `uploadedByYou`, computed for the caller, so the UI can disable Approve on one's own upload. The uploader's identity is not returned.
- `allowSelfApproval` is off by default and appears in the catalog list.
- Administrators grant the approver role in the explorer's Members tab, which lists members (`GET /catalogs/{id}/members`), changes roles in place and adds or removes members. When on, the uploader may approve their own asset; every other rule (approver role, If-Match, history, audit) is unchanged.
