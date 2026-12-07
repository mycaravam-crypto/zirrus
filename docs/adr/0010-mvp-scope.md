---
status: accepted
date: 2026-11-26
issue: https://github.com/mycaravam-crypto/zirrus/issues/13
---

# ADR 0010: MVP scope and quality baseline

## Context and decision drivers
Deliver user value early while preserving security, integrity and recoverability.

## Considered options
- Image-focused MVP: validates core DAM workflow with manageable media scope.
- Broad Cumulus parity: larger initial value for migrations but substantially more feature and test complexity.
- Minimal upload-only prototype: fastest demo but insufficient catalog/search/security value.

## Development scope
Use image-focused managed DAM: import, metadata, categories, permission-aware search, previews, retrieval, audit and reliable deployment. Defer NAS, versions, workflows, publishing and AI. Cumulus import is out of MVP scope and deferred to #57. Use the Q1–Q10 baseline in the roadmap as development targets; production acceptance remains in #28.

## Consequences
- Smaller initial format and feature scope; document limitations and extension points.
- Release cannot bypass security, integrity or recovery gates for speed.
- No production release owner, date or budget assumed; release is quality-gate driven.

## Acceptance evidence
Approve scope and quality thresholds, resolve/defer ADRs under #1 exception rules, record risks, review the existing native #14 implementation subissues with acceptance criteria and dependencies. See [scope](../architecture/quality-mvp-roadmap.md#development-scope) and [work packages](../architecture/quality-mvp-roadmap.md#delivery-increments).

W1–W7 implementation is merged; W8 and production evidence remain in #28. See the [decision review](../architecture/quality-mvp-roadmap.md#decision-review) for outstanding approvals and risks. Development scope and Q1–Q10 approved by the repository owner on 2026-12-07 following #94. Production qualification is not approved.
