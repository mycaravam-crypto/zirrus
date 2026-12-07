---
status: accepted
date: 2026-11-29
issue: https://github.com/mycaravam-crypto/zirrus/issues/45
---

# ADR 0012: Metadata schema evolution

## Context and decision drivers
Each catalog has an immutable, versioned metadata schema (#37). Until now only version 1 could be created, so a catalog could never change its fields. Asset metadata is JSONB and is validated against the latest schema only when someone edits it (data-storage-search.md). Drivers:
- administrators must be able to add, retire and adjust fields;
- no stored value may be silently reinterpreted;
- an edit prepared against an older version must not write values the new version no longer accepts;
- no new infrastructure, and no long-running migration jobs at MVP scale.

## Considered options
- **Eager migration in the version's transaction, compatible changes only:** the new version and the rewrite of the catalog's metadata commit together. Simple, and consistent at every point in time. Cost: one UPDATE over the catalog per version.
- **Lazy migration on read or edit:** each asset records its schema version and is upgraded when touched. No bulk write, but every reader must handle every past version, and search and filters see mixed shapes.
- **Arbitrary changes with per-field transforms** (type casts, renames, splits): flexible, but needs a transform language, a dry run and failure handling for values that do not convert.

## Decision outcome
**Eager migration, compatible changes only.**

- **Creating a version:** `POST /catalogs/{id}/metadata-schema` without a schema creates version 1. After that, the request must send the current version's ETag in `If-Match`. A missing If-Match returns 409, a stale one returns 412, and of two concurrent requests only one becomes the next version.
- **Allowed changes:**
  - add fields, required or optional (required values are enforced on the next explicit edit, as for ingestion);
  - remove fields;
  - change labels and order;
  - make a field required or optional;
  - change a field from one value to multiple values.
- **Refused changes (400):**
  - a type change;
  - a change from multiple values to one.

  Both would lose or reinterpret values. To make such a change, add a new field, copy the values by editing, then remove the old field. A rename is the same: remove the old key and add the new one.
- **Migration:** in the same transaction as the new version, every asset of the catalog is updated:
  - values of removed fields are deleted;
  - a single value of a field that became multiple is wrapped in a one-element list;
  - the revision is incremented on every asset.

  The search index is an expression index and follows automatically. The audit event `schema.create` records the version and the removed and wrapped keys.
- **Concurrent edits made against an older version:** the migration increments the revision of every asset in the catalog, so an edit loaded before the new version fails its If-Match check with 412 and changes nothing. The client reloads the asset and the schema. An edit that loaded the new revision is validated against the new version.
- **Assets whose metadata does not conform:** after a migration, stored metadata matches the new version, except for missing required values. Metadata stored before version 1 existed may also have unknown keys or wrongly typed values. Such metadata stays readable and searchable as stored. The next explicit edit must make the whole object conform, and the API returns 400 with the failing field until it does.

### Consequences
- Removing a field deletes its values for good. Backups are the only way back ([backup-restore.md](../architecture/backup-restore.md)).
- A new version invalidates every open edit in the catalog, even edits to assets it does not change. This is acceptable for rare administrator changes.
- The migration is a single UPDATE per catalog. It will need batching if catalogs grow far beyond the #12 reference workload.
- Type changes stay manual until a product need justifies per-field transforms.

Implemented in #45/#76. Development architecture approved by the repository owner on 2026-12-07 following #94; no separate migration infrastructure is planned.
