# ZIRRUS

**Store, find and share your organization's images in one place — on infrastructure you control.**

ZIRRUS is a self-hosted, web-based digital asset management (DAM) application for teams managing product photography, brand imagery and other image collections. It combines a searchable asset library with controlled access, structured metadata and an isolated ingestion pipeline.

| You get | |
|---|---|
| **Asset library** | Catalogs, hierarchical categories, search, thumbnail grid, previews and original downloads |
| **Metadata** | Configurable catalog schemas, typed fields and extraction of selected EXIF, IPTC and XMP attributes |
| **Ingestion** | Drag-and-drop upload, SHA-256 duplicate detection, malware scanning, automatic thumbnails and previews |
| **Access control** | OpenID Connect sign-in, organization administration and per-catalog editor/viewer roles |
| **Storage** | Managed filesystem or S3-compatible object storage |
| **Operations** | Background processing with retries, audit events and signed digests, backup and restore tooling |

The browser interface supports English and German, light and dark themes. Supported image formats are JPEG, PNG and WebP, up to 100 MiB and 50 megapixels per file.

## Quick start

Try ZIRRUS locally with Docker Engine and Compose v2 on a Linux/amd64 host. The demo uses a test identity provider; do not expose this configuration publicly or reuse its credentials in production.

```bash
git clone https://github.com/mycaravam-crypto/zirrus.git
cd zirrus
deploy/init-secrets.sh
```

Add `127.0.0.1 keycloak` to your local hosts file so the browser and API use the same identity-provider hostname. Start the demo stack:

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.test.yaml up -d --build --wait
```

Open [http://localhost](http://localhost) and sign in as `alice` with password `ci-test-only-alice`.

To populate the demo with two catalogs, categories, a metadata schema and 24 generated images, install Python 3 with `requests` and `Pillow` in a virtual environment and run:

```bash
python3 tools/demo-seed.py
```

Stop the demo with the same Compose files and `down`. Persistent volumes are retained unless explicitly removed.

## What it does

- **Organize and discover:** browse catalogs, assign assets to categories, search the library and inspect image previews and file properties.
- **Manage metadata:** edit custom fields using a catalog schema; revision checks prevent silent overwrites when two users edit the same asset.
- **Process uploads:** originals enter quarantine before malware scanning and isolated image decoding. The worker creates thumbnails and previews, records processing status and retries transient failures.
- **Control access:** administrators manage catalog memberships; editors upload and edit, while viewers browse and download. The API enforces the same permissions as the UI.
- **Integrate:** a versioned REST API under `/api/v1` and a generated TypeScript client expose catalog and asset operations.

## Deployment

For a managed deployment, configure your own OpenID Connect provider, site address and secrets. Caddy is the public entry point and can obtain TLS certificates for a configured domain.

| Setting | Purpose |
|---|---|
| `ZIRRUS_SITE_ADDRESS` | Public site address |
| `ZIRRUS_OIDC_AUTHORITY` | Identity provider issuer |
| `Auth__ClientSecret` | OIDC client secret, supplied securely |
| `ZIRRUS_IDP_ORIGIN` | Identity provider origin for the logout redirect policy |
| `Storage__Provider` | Filesystem (default) or S3-compatible storage |

See the [operations runbook](docs/architecture/operations.md) for installation, upgrades, rollback and monitoring. Keep database and asset backups consistent, and store secrets and exported audit digests separately as described in the [backup guide](docs/architecture/backup-restore.md).

## Architecture and security

ZIRRUS uses an ASP.NET Core/.NET 10 backend, React and Vite frontend, PostgreSQL 18 for metadata and background jobs, Caddy for HTTP/TLS, ClamAV for malware scanning and SkiaSharp for image renditions.

- Catalog-scoped authorization and database relationships isolate asset access.
- The scanner fails closed: unscanned files remain quarantined.
- Image decoding runs in a separate restricted service without secrets or database access.
- Application database credentials are separated from migration credentials.
- Append-only audit records and signed digests support detection of unauthorized changes within the documented trust boundary.

The reference deployment runs on a single host; it is not a high-availability configuration. The supplied backup scripts cover filesystem storage, not S3. See [operational limitations](docs/architecture/operations.md#known-limitations) and [audit operations](docs/architecture/audit-operations.md).

## Documentation

- [Installation, upgrades and operations](docs/architecture/operations.md)
- [Backup and restore](docs/architecture/backup-restore.md)
- [Ingestion and API design](docs/architecture/ingestion-api-ui.md)
- [Security and audit](docs/architecture/security.md)
- [Architecture documentation](docs/architecture/)
- [Architecture decisions](docs/adr/README.md)
- [Third-party notices](THIRD-PARTY-NOTICES.md)

## Development

Requires the .NET 10 SDK (see `global.json`), Node.js 26 (see `.nvmrc`), Corepack and Docker with Compose v2.

```bash
dotnet restore Zirrus.slnx --locked-mode
dotnet build Zirrus.slnx
dotnet test --solution Zirrus.slnx

npm install -g corepack@0.36.0
corepack enable
pnpm install --frozen-lockfile
pnpm generate
pnpm typecheck && pnpm lint && pnpm test
```

The backend build regenerates the OpenAPI contract; commit it and the generated client with API changes. Integration tests use PostgreSQL 18 through Testcontainers. For an existing test database, set `ZIRRUS_TEST_DB` to a connection string with permission to create and drop test databases.

Run browser tests against the demo stack with `pnpm --filter @zirrus/web e2e`.

| Path | Content |
|---|---|
| `src/Zirrus.*` | Backend services and domain |
| `apps/web` | React browser application |
| `packages/api-client` | OpenAPI contract and generated TypeScript client |
| `tests/` | Backend tests |
| `deploy/` | Container deployment and operational scripts |
| `docs/` | Architecture and operational reference |

CI checks documentation and architecture with [docwizz](https://github.com/mycaravam-crypto/docwizz), locked dependency restore, backend and frontend tests, API contract consistency, end-to-end flows, accessibility, container vulnerabilities, SBOMs and dependency licenses.

## License

Apache-2.0. See [LICENSE](LICENSE).
