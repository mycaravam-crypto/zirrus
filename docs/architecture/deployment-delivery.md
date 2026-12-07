# Deployment and engineering delivery
Issues #10, #11. Development reference deployment; production qualification remains in #28.

## Runtime
Docker Engine + Compose v2 on Linux, with Caddy as the only ingress (80/443) and private application/data networks.

- **Services:** web (Caddy and SPA), api, worker, managed PostgreSQL 18, renderer, ClamAV, plus one-off migrate and db-roles jobs. Keycloak is test-only; production uses a configured OIDC provider. No queue broker ([ADR 0002](../adr/0002-job-backend.md)). An optional S3-compatible service (SeaweedFS preferred, [ADR 0006](../adr/0006-storage.md)) runs in the test profile.
- **Persistent data:** PostgreSQL (including the job queue), the asset store volume (originals, quarantine, renditions), ClamAV signatures, identity data and Caddy certificates. Document volume ownership and backup coverage.
- **Configuration:** base Compose for deployment; compose.test.yaml adds test identity configuration; local overrides stay untracked. No default credentials in production.
- **Images:** base images pinned by version and digest, updated through Dependabot (the Keycloak image in the test override is pinned by version only); multi-stage builds on minimal .NET and Node base images; non-root where supported.
- **Hardening:** read-only root FS, dropped capabilities, no-new-privileges, resource limits. Caddy sends a Content Security Policy (own scripts only; inline styles allowed for Mantine; `form-action` limited to the site and `ZIRRUS_IDP_ORIGIN`), `X-Frame-Options DENY`, `nosniff` and `no-referrer`. The parser sandbox has no network; the worker orchestrator keeps the service network.

Observability: Compose healthchecks backed by ASP.NET Core health checks; readiness depends on the database and required services, worker liveness is separate. Structured redacted logs, queue age/failure, API latency/error metrics, disk alerts and OpenTelemetry traces.

Reference sizing target: 4 vCPU, 16 GiB RAM, 1 TB usable asset storage plus separate backup capacity (see [workload](quality-mvp-roadmap.md#reference-workload)). Linux amd64 is the supported development target; arm64 and Podman are unqualified, not promised. Docker Desktop is optional per ADR 0003. Use vendor-supported Docker Engine and Compose v2; record the exact tested minimum in #28 rather than inventing a version floor. Kubernetes is deferred until multi-host HA or sustained scaling demands exceed the Compose operating model.

## Database roles and secrets
`deploy/init-secrets.sh` creates every secret file:
- **Owner account** (`postgres_password`, `zirrus_db_connection`): used only by migrations and the `db-roles` job.
- **Application account** (`app_db_password`, `zirrus_app_db_connection`): used by the API and worker.
- **Audit digest key** (`audit_digest_key`).
- **Data Protection key** (`dataprotection_key`).

On every deployment, `db-roles` runs after `migrate` and sets the login and password of `zirrus_app`. This also covers existing volumes and password rotation: change `app_db_password` and `zirrus_app_db_connection` together, then redeploy. The worker writes signed audit digests to the `audit_digests` volume. Back up that volume and a copy of `audit_digest_key` off-host, so digests can be verified independently of the host. Key rotation, retention and failure handling: [audit-operations.md](audit-operations.md).

## Backup/recovery
Development recovery targets: RPO 24h, RTO 4h on reference dataset; owner approval and measurement remain in #28. Quiesce asset writes/workers or establish consistent backup checkpoint; snapshot DB and asset originals, manifest of IDs/checksums, IdP/config/secrets via secure backup, encrypt and store off-host with retention and restore access control. Restore isolated instance, replay/reconcile pending jobs, verify counts, authorization, original hashes and previews; log duration and data-loss window. Rebuild renditions when needed. Preflight upgrades with schema compatibility, verified backup checkpoint, one-off migration container; roll back image only if schema compatible, otherwise forward fix or tested restore with explicit data-loss approval. Run failed migration/recovery drill.

Implemented as `deploy/backup/backup.sh` and `restore.sh`, exercised in CI; procedure, encryption and failed-migration recovery: [backup-restore.md](backup-restore.md). The timed drill on the reference host is still open.

## Repo layout
Decision and details: [ADR 0011](../adr/0011-repository-ci.md).

- `Zirrus.slnx` with `src/Zirrus.Domain`, `src/Zirrus.Application`, `src/Zirrus.Infrastructure`, `src/Zirrus.Api`, `src/Zirrus.Worker`, and `tests/Zirrus.*.Tests`. The names match DocWizz's default C# layer rules.
- `Directory.Build.props` (nullable, analyzers, warnings as errors) and `Directory.Packages.props` (central versions); NuGet lock files; `global.json` pins the SDK.
- `apps/web`: pnpm workspace for the React SPA and the generated API client (`packages/api-client`); `packages/ui`.
- `docs/architecture`, `docs/adr`, `docs/diagrams`, `tests/e2e`, `poc/`.

Short-lived branches; each PR references its issues; conventional commits; CODEOWNERS roles pending actual owners; one approving review before merge. Group related issues in a PR with per-issue acceptance evidence, and keep unresolved items open. No auto-close for partial design.

## CI gates
- **Every PR:**
  - DocWizz documentation and architecture check (#16);
  - `dotnet build` with analyzers, `dotnet test` (unit and integration with a PostgreSQL Testcontainer);
  - pnpm lint, strict TypeScript and Vitest for the web app;
  - OpenAPI contract diff and regeneration check for the TS client;
  - coverage gate #12;
  - NuGet/npm dependency and license scan and SBOM; CycloneDX SBOMs of every container image (Trivy, `image-sbom` artifact, attached to releases as `image-sbom.tar.gz`);
  - container image scan: Trivy (Apache-2.0, run as a pinned CI container, not shipped) on every image in `deploy/compose.yaml`, in the `images` job (parallel to the compose job), failing on fixable HIGH or CRITICAL findings. Accepted exceptions go in `deploy/trivyignore.yaml` with reason, owner and an expiry date, after which they fail the gate again.
  - DAST: a passive ZAP baseline scan (2.17.0, pinned) of the public site through Caddy in the compose job, failing on Medium or High alerts unless accepted in `tools/ci/zap-accepted.tsv` with owner and expiry. The HTML and JSON reports are kept as the `zap-report` artifact. The authenticated active scan is `dast.yml`: weekly, on demand and on PRs that change it, it signs in through Keycloak as the administrator and runs ZAP's API scan against every operation in the checked-in OpenAPI document, gated the same way with `tools/ci/zap-api-accepted.tsv`. Run it on each release candidate.
- **Release candidate:** E2E critical paths, accessibility and security tests, with report artifacts.
- **Pipeline security:** least-privilege CI permissions, no secrets in untrusted PR jobs, protected release publishing.
- **Releases:** pushing a tag `vMAJOR.MINOR.PATCH[-pre]` runs `release.yml`. It builds the six ZIRRUS images (including managed PostgreSQL) with OCI labels (version, revision, created, source, license), runs the same Trivy gate as CI, pushes them to `ghcr.io/<owner>/zirrus-<service>:<version>` and creates a GitHub release listing each image's immutable digest (`images.txt`); versions with a pre-release suffix are marked as pre-releases. A manual run builds and scans a version without publishing unless asked. Images are built for linux/amd64 only; release artifacts are not signed yet.
- **Release evidence:** each release run writes `release-evidence.md` (`tools/ci/release-evidence.py`): the Q1–Q10 gates with the CI results of the release commit and the latest benchmark, soak and DAST runs on main. Gates needing a person or the reference host (Q4 drill, Q6 keyboard review, Q7 review) stay pending until reviewed; the file is attached to the release and has a review section to fill in.
- **Deploying a release:** set `ZIRRUS_IMAGE_PREFIX=ghcr.io/<owner>/` and `ZIRRUS_VERSION=<version>`, then follow the pull, local ClamAV build and startup commands in [operations.md](operations.md#first-installation). Without these variables Compose builds local `zirrus-*:local` images as before. Take a backup first ([backup-restore.md](backup-restore.md#failed-migration-recovery)). Full procedure, rollback and incident handling: [operations.md](operations.md).

Implementation is merged (W1–W7, #14); W8 release qualification is tracked in #28. See [system views](../diagrams/system-views.md), [operations](operations.md) and [local validation](local-validation.md).
