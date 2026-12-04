# Third-party notices
ZIRRUS is licensed under Apache-2.0 (`LICENSE`). It ships with, or runs next to, the third-party components below. This file summarizes them; the authoritative, version-exact list is the set of CycloneDX SBOMs that CI produces (`sbom` and `image-sbom` artifacts) and that each release attaches (`image-sbom.tar.gz`). License policy and review notes: `tools/ci/license-policy.json`, [ADR 0003](docs/adr/0003-dependency-policy.md) and the [license inventory](docs/architecture/third-party-license-inventory.md).

## Linked into the ZIRRUS images
| Component | License | Notes |
|---|---|---|
| .NET runtime, ASP.NET Core, Entity Framework Core and `Microsoft.*` packages | MIT | Runtime of the API, worker, renderer and migration bundle |
| Npgsql, Npgsql.EntityFrameworkCore.PostgreSQL | PostgreSQL License | Database driver and EF Core provider |
| AWS SDK for .NET (`AWSSDK.S3`) | Apache-2.0 | Used only with the S3 storage adapter |
| SkiaSharp and `SkiaSharp.NativeAssets.Linux.NoDependencies` | MIT | Bundles permissively licensed libraries and two tri-licensed files (GIF decoder, `mozzconf.h`) for which MPL-1.1 is elected; their notices are kept and the source is upstream Skia. The election awaits a named reviewer (ADR 0003) |
| React, React DOM | MIT | Web app bundle |
| Mantine (`@mantine/core`, `@mantine/dropzone`, `@mantine/hooks`) | MIT | Web app UI library |
| Tabler Icons (`@tabler/icons-react`) | MIT | Web app icons |
| TanStack Query (`@tanstack/react-query`) | MIT | Web app data fetching |

Embedded metadata is read by first-party code; MetadataExtractor and XmpCore are not shipped (#20, #59).

## Base images and separate services
| Component | License | Notes |
|---|---|---|
| .NET chiseled base images (Ubuntu packages) | MIT (images); package licenses per SBOM | `mcr.microsoft.com/dotnet/*`, pinned by digest |
| Caddy | Apache-2.0 | Reverse proxy and static file server in the `web` image |
| PostgreSQL | PostgreSQL License | Official `postgres` image, unmodified |
| ClamAV | GPL-2.0 | Official digest-pinned `clamav/clamav` base with Alpine package security updates applied locally (not published by the ZIRRUS release workflow), run as a separate service reached over the clamd TCP protocol; ZIRRUS links no ClamAV code. Source: https://github.com/Cisco-Talos/clamav |

## Build and test tools (not shipped)
Node.js, pnpm, TypeScript, Vite, Vitest, Testing Library, Playwright, axe-core, xUnit, Testcontainers, SeaweedFS, Keycloak (test realm), Trivy, ZAP, CycloneDX tools and DocWizz are used only to build and test ZIRRUS and are not part of the release images.
