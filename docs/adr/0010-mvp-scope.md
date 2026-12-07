---
status: proposed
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
Use image-focused managed DAM: import, metadata, categories, permission-aware search, previews, retrieval, audit and reliable deployment. Defer NAS, versions, workflows, publishing and AI. Cumulus import is deferred from the development MVP to #57, subject to product-owner scope review. Use the Q1–Q10 baseline in the roadmap as development targets; production acceptance remains in #28.

## Consequences
- Smaller initial format and feature scope; document limitations and extension points.
- Release cannot bypass security, integrity or recovery gates for speed.
- No production release owner, date or budget assumed; release is quality-gate driven.

## Acceptance evidence
Approve scope and quality thresholds, resolve/defer ADRs under #1 exception rules, record risks, create native #14 implementation subissues with acceptance criteria and dependencies. See [scope](../architecture/quality-mvp-roadmap.md#scope-proposal) and [work packages](../architecture/quality-mvp-roadmap.md#proposed-implementation-work-packages-not-yet-native-subissues).

W1–W7 implementation is merged; W8 and production evidence remain in #28. See the [decision review](../architecture/quality-mvp-roadmap.md#decision-review) for outstanding approvals and risks. No formal owner review is claimed.
