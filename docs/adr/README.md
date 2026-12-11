# Architecture Decision Records

| ID | Decision | Status |
|---|---|---|
| 0001 | [Core application stack](0001-core-stack.md) | accepted |
| 0002 | [Background job backend](0002-job-backend.md) | accepted |
| 0003 | [Dependency licensing policy](0003-dependency-policy.md) | accepted |
| 0004 | [Operating budget and cost model](0004-operating-budget.md) | proposed (production decision deferred to #28) |
| 0005 | [Persistence and migrations](0005-persistence.md) | accepted |
| 0006 | [Asset storage and lifecycle](0006-storage.md) | accepted |
| 0007 | [Identity and tenant isolation](0007-identity-tenancy.md) | accepted |
| 0008 | [Container runtime and deployment](0008-deployment.md) | accepted |
| 0009 | [Search implementation](0009-search.md) | accepted |
| 0010 | [MVP scope and quality baseline](0010-mvp-scope.md) | accepted |
| 0011 | [Repository structure, CI and supply-chain controls](0011-repository-ci.md) | accepted |
| 0012 | [Metadata schema evolution](0012-schema-evolution.md) | accepted |
| 0013 | [Asset approval and rating](0013-approval-and-rating.md) | proposed (phases 1–2 and phase 3 backend implemented on owner instruction) |

Register each new ADR here and keep its status synchronized with its YAML front matter. Use MADR-style metadata (status, date, issue URL). Acceptance requires documented evidence and approving PR review or explicit repository-owner decision recorded with its scope under [#1](https://github.com/mycaravam-crypto/zirrus/issues/1). On 2026-12-07 the owner approved the development architecture, scope and Q1–Q10 targets following #94. This is not a GitHub approving-review event or production authorization. Deferred decisions follow that issue's exception process. The implemented development baseline and outstanding owner decisions are summarized in [the MVP roadmap](../architecture/quality-mvp-roadmap.md#decision-review); a proposed ADR is not production approval. Do not treat a proposed ADR as an implementation authorization.
