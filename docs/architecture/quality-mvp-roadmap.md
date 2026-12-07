# MVP quality baseline and delivery plan
Issues #12, #13, #14. Development baseline approved by the repository owner on 2026-12-07 following #94; figures are targets unless explicitly measured. Production acceptance and outstanding production decisions are tracked in #28.

## Reference workload
100,000 catalog records, 10,000 representative binary images (remaining records synthetic for query benchmark), median 5 MiB / p95 25 MiB, max 100 MiB, 10 concurrent users, 3 catalogs with mixed permissions; 4 vCPU/16 GiB reference host. Backup capacity separate; size full binary corpus explicitly for recovery drill. Seed deterministic metadata and generated non-sensitive images; include corrupt/oversize and safe EICAR samples.

| ID | Release gate | Method / owner |
|---|---|---|
| Q1 | keyword p95 <= 500ms; filter p95 <= 750ms at 10 concurrent users, <1% unexpected errors | k6 representative queries (test-tool exception, ADR 0003), #6/#12 |
| Q2 | >= 10 valid 5 MiB JPEG assets/min sustained 15 min; no lost assets | ingestion load harness #7 |
| Q3 | zero unauthorized reads/writes/counts/previews in role matrix | integration + E2E #9 |
| Q4 | 100% original checksum match after restore; RPO <=24h, RTO <=4h | full-size recovery drill #10 |
| Q5 | worker crash/retry produces one logical result per stage, no premature publication | fault injection #7 |
| Q6 | critical workflows WCAG 2.2 AA, zero critical/serious axe findings plus manual keyboard review | Playwright/axe #8 |
| Q7 | zero unresolved release-blocking security findings; severity and exception approval defined by #9 | SCA, Trivy, ZAP, review |
| Q8 | >=80% branch coverage in core domain/application modules; all critical acceptance scenarios pass | xUnit (backend), Vitest (web), integration/E2E #12 |
| Q9 | failed migration recovery preserves authorized asset access and checksums within RTO/RPO | recovery test #10 |
| Q10 | audit mutation denied for application identity; digest mismatch detected | security integration #9 |

Map Q1/Q2 to performance efficiency, Q3/Q7/Q10 security, Q4/Q5/Q9 reliability, Q6 interaction capability, Q8 maintainability (coverage is supporting evidence only). Unit tests domain, integration real DB/queue/storage, API contract OpenAPI, E2E user journeys, performance/security/recovery release suite. Evidence includes commit, environment, dataset seed, result and reviewer. Historical evidence: [spike](spike-results.md), [search benchmark](search-benchmark.md), W1–W7 in #14 and the CI runs referenced in #28. Current release evidence remains pending; do not treat historical runs as current passes.

## Development scope
Must: authenticated catalog-scoped roles; managed image import/quarantine/scan, metadata, categories, search/list/preview/download, deletion/audit, deployment/restore and CI. Should: bulk selection, retry UX, basic operational dashboard. Could: German translation, saved searches. Won't initially: NAS references, versions, workflow engine, public portal, AI, semantic search, OpenSearch, video, multi-tenant SaaS, Cumulus catalog migration (#57, post-MVP).

## Delivery increments
| Work package | Depends on | Acceptance evidence | Rough size |
|---|---|---|---|
| W1 walking skeleton/CI (.NET solution + React app) | #2/#11 approval | clean Compose boot, CI build, DocWizz layer rules pass | M |
| W2 identity/catalog permissions | W1 | Q3 role tests | M |
| W3 data schema/storage adapter | W1/W2 | migration, round-trip, hashes | M |
| W4 ingestion worker/scan/preview | W3 | Q2/Q5 pipeline tests | L |
| W5 metadata/categories/search | W2/W3 | Q1/Q3 queries | L |
| W6 asset explorer/edit/upload UX | W4/W5 | critical E2E Q6 | L |
| W7 audit/retention/recovery | W2–W5 | Q4/Q9/Q10 | L |
| W8 release hardening/docs | W1–W7 | all gates, release evidence | M |

S/M/L relative sizing only. Native W1–W8 subissues already exist under #14; W1–W7 are merged. #28 owns remaining release verification. No duplicate backlog is needed.

## Decision review

On 2026-12-07 the repository owner approved the development architecture, scope and Q1–Q10 targets following #94, and authorized transferring production-specific decisions and verification to #28. The review consists of the merged PR, the documented trade-offs and this explicit owner decision; no additional participants or test executions are asserted.

| Area | Development disposition | Remaining owner decision / evidence |
|---|---|---|
| Core, queue, persistence, storage, identity, CI | Accepted ADRs 0001, 0002, 0005–0007, 0011 | Revisit only on changed requirements |
| Dependency policy (0003) | First-party/permissive first; license gate stays | Named MPL-1.1 reviewer and distribution obligations (#28) |
| Budget (0004) | Existing resources; no additional spend assumed | Budget owner and production cost (#28) |
| Deployment (0008) | Linux amd64, Compose, managed PostgreSQL 18; no Kubernetes | Supported host versions, capacity and timed restore (#28) |
| Search (0009) | PostgreSQL FTS; historical Q1/Q3 evidence | Current release check (#28) |
| Scope (0010) | Image DAM; JPEG/PNG/WebP, 100 MiB, 50 MP; Cumulus import deferred | Production acceptance (#28) |
| Schema evolution (0012) | Compatible eager migration; implemented #45/#76 | Current release regression (#28) |
| Retention | Approved development decisions #67; see [audit operations](audit-operations.md#retention) and [backup expiry](backup-restore.md) | Production policy, key recovery and verification (#28) |

## Risks and release boundary

| Risk | Existing control / remaining work |
|---|---|
| Host outage or data loss | Backup/restore runbook; full-scale RPO/RTO and failed-migration drills in #28 |
| Authorization, parser or audit defects | Existing isolation and tests; current regression including #92 in #28 |
| Metadata interoperability | Bounded first-party reader, synthetic regressions; representative corpus plan #59, execution tracked in #28 |
| Unreviewed redistribution / vulnerability exceptions | License gate, SBOM, notices and expiry-controlled exceptions; owner review #28 |
| Capacity and accessibility | Q1/Q2 and Q6 reference-host/keyboard checks in #28 |
| Privacy and restored expired data | Approved development retention; production policy and reconciliation #28 |

The approved development decisions close the design baseline; the production budget (ADR 0004) remains proposed, explicitly deferred to the budget owner in #28 because there is no production deployment yet. Production license review, host qualification, release ownership/date and verification are assigned to the respective product, security and operations roles in #28. Development retention decisions are approved in #67; production policy and verification are transferred to #28. Existing historical evidence supports design, not release acceptance. #28 remains the single acceptance campaign.

Post-MVP sequence: qualify Cumulus import (#57) when a real source catalog exists; prioritize NAS, richer metadata formats, workflow/versioning, publishing and AI only from user feedback. Revisit scaling when measured thresholds are missed after tuning.

Development MVP completion: the repository owner approved closure of the functional implementation scope on 2026-12-07. W1–W7 and W8 implementation/tooling are merged; outstanding release-specific acceptance criteria from #14 and #67 are owned by #28. This is not a production release or fresh validation result. #57 remains post-MVP.
