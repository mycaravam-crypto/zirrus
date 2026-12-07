# Operations runbook
Issue #28 (W8). Day-to-day operation of a ZIRRUS Compose deployment: installing, upgrading, rolling back, watching and responding to incidents. Related runbooks: [backup-restore.md](backup-restore.md) and [audit-operations.md](audit-operations.md). Design background: [deployment-delivery.md](deployment-delivery.md).

## First installation
1. **Host:** Linux with Docker Engine and Compose v2, amd64. Reference sizing target: 4 vCPU, 16 GiB RAM, 1 TB asset storage plus separate backup capacity.
2. **Checkout:** the release tag you deploy, for example `git checkout v0.1.0`.
3. **Secrets:** run `deploy/init-secrets.sh`. Copy `deploy/secrets/` to the organization's secret store at once; the audit digest key and the Data Protection key cannot be recreated.
4. **Settings** (environment or a `.env` file next to `compose.yaml`):
   - `ZIRRUS_SITE_ADDRESS`: the public domain (Caddy obtains certificates automatically).
   - `ZIRRUS_OIDC_AUTHORITY` and the client secret (`Auth__ClientSecret`).
   - `ZIRRUS_IDP_ORIGIN`: the identity provider's origin, used by the Content Security Policy.
   - `ZIRRUS_IMAGE_PREFIX=ghcr.io/<owner>/` and `ZIRRUS_VERSION=<version>` to run published images.
   - `Retention__SoftDeletedAssets` is `30.00:00:00` in `compose.yaml` (approved in #67); soft-deleted assets are purged 30 days after deletion.
5. **Start:** `docker compose -f deploy/compose.yaml pull api worker migrate renderer web postgres db-roles`, then `docker compose -f deploy/compose.yaml build --no-cache clamav` and `docker compose -f deploy/compose.yaml up -d --no-build --wait`. Migrations run in the one-off `migrate` container; `db-roles` sets the application login.
6. **Check:** every container reports healthy (`docker compose ps`); `https://<site>/` serves the app and `/api/v1/catalogs` answers 401 without a session; an administrator can sign in.
7. **Schedule:** the daily backup and its off-host copy ([backup-restore.md](backup-restore.md#running-a-backup)), and the off-host copy of exported audit digests.

## Upgrading

PostgreSQL major versions require a separately reviewed migration and restore drill. The reference deployment remains on PostgreSQL 18. If a deployment already initialized or upgraded a PostgreSQL 19 volume, do not start PostgreSQL 18 against it or delete the volume. Keep the existing volume and verified backups; obtain a reviewed migration or restore plan before changing the database image. A clean-host smoke test does not establish existing-data upgrade compatibility.
1. Read the release notes and any migration notes for every version you skip.
2. Run a backup and keep it until the new version has run for a day ([backup-restore.md](backup-restore.md#failed-migration-recovery)).
3. Run `deploy/init-secrets.sh` again: it validates the complete existing set and refuses partial or inconsistent sets. Follow the documented migration procedure for newly required secrets; never regenerate existing keys.
4. Set `ZIRRUS_VERSION` to the new version, then repeat the pull, scanner build and startup commands from the first installation. The `migrate` container applies new migrations before the API and worker start.
5. Repeat the checks from the first installation, and watch the logs for an hour.

## Rolling back
- **Migration failed:** `migrate` exits non-zero and the API and worker stay stopped. Follow [failed migration recovery](backup-restore.md#failed-migration-recovery).
- **New version misbehaves, schema unchanged:** set `ZIRRUS_VERSION` back to the previous version, pull the compatible images and run `up -d --no-build --wait`. For versions before managed PostgreSQL was introduced, use the matching checkout and Compose definition; never downgrade the database major or schema in place. A release contains migrations if it adds files under `src/Zirrus.Infrastructure/Persistence/Migrations/` (`git diff --stat <old-tag> <new-tag> -- src/Zirrus.Infrastructure/Persistence/Migrations`).
- **New version misbehaves after migrations ran:** an older release cannot run against a newer schema. Fix forward with a patch release, or restore the pre-upgrade backup with the previous version, accepting the loss of changes since the backup (needs explicit approval).

## Watching the system
| Signal | Where | Meaning and action |
|---|---|---|
| Container health | `docker compose ps`; `/health/live`, `/health/ready` on the private network | Unhealthy API or worker: check database and logs |
| `Audit digest … does not match` | worker log, Critical | Audit records changed outside the application: [mismatch response](audit-operations.md#responding-to-a-mismatch) |
| `Audit digests disabled` | worker log, Warning | No valid digest key: restore `audit_digest_key` |
| Reconciliation findings | worker log every 6 h, Warning | Missing or resized blobs, stale uploads or expired job leases: investigate before cleaning up; the job never deletes |
| `could not be purged` | worker log, Warning | A soft-deleted asset's blob deletion failed; retried hourly; check the storage volume |
| Dead-lettered jobs | asset in `failed` or quarantined with a stopped scan | Editors retry from the UI; repeated failures point to ClamAV or the renderer |
| Access denied events | `audit_events` with action `access.denied` | A spike can mean probing or a misconfigured role |
| Disk usage | host | `pgdata` and `blobs` volumes; uploads fail when the store is full |

Alert on every Critical log entry, on unhealthy containers and on disk usage above 80 %.

## Incident response
1. **Contain:** for a suspected compromise, stop public access (`docker compose stop web`) but keep the database and worker running so evidence and digests stay intact.
2. **Preserve evidence:** snapshot the database and copy the `audit_digests` volume and container logs before changing anything.
3. **Assess** with the audit trail (actor, action, resource, correlation ID) and the identity provider's logs.
4. **Recover:** rotate affected secrets (database passwords: change both `app_db_password` and the connection string, then redeploy; digest key: [rotation](audit-operations.md#key-rotation); OIDC client secret at the provider). Restore from backup only if data was changed or lost.
5. **Record** the timeline, impact, data-loss window and follow-up actions.

Specific cases:
- **Malware found:** the asset is `rejected` and never served; no action is needed beyond informing the uploader. Repeated detections from one account warrant a review of that account.
- **ClamAV down:** uploads stay quarantined and scans retry; they continue once `clamav` is healthy (it needs outbound access for signature updates).
- **Identity provider down:** nobody can sign in; existing sessions keep working until they expire.
- **Database down:** the API reports not ready and the worker pauses; no uploads are accepted. Restart PostgreSQL; jobs resume from the queue.

## Known limitations
- **Deployment:** single host with Docker Compose; no high availability; images are built for linux/amd64 only; release artifacts are not signed.
- **Backups:** the API is stopped while a backup runs; the scripts cover the filesystem store, not S3; the timed reference-host drill (Q4) is still open (#28).
- **Formats:** JPEG, PNG and WebP up to 100 MiB and 50 megapixels. Embedded metadata covers the MVP field set and is not yet validated against real camera and agency files (#59).
- **Audit:** digests are verified with one key at a time; there is no offline verifier; the trail is not tamper-proof against someone holding both the database owner account and the digest key ([trust boundary](audit-operations.md#trust-boundary)).
- **Retention:** development defaults and manual audit maintenance are in [audit operations](audit-operations.md#retention); backup expiry is in [backup and restore](backup-restore.md). Production policy and operational checks remain in #28.
- **Web security:** the Content Security Policy allows inline styles because the UI library injects them at runtime; scripts are restricted to the site.
- **Out of MVP scope:** versioning, workflows, referenced NAS assets, multi-tenancy, public portals, AI tagging and Cumulus import (#57).

Third-party components and their licenses: [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).
