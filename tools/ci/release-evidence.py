#!/usr/bin/env python3
"""Release evidence for the Q1–Q10 gates (W8 #28, quality-mvp-roadmap.md).

  python3 -I tools/ci/release-evidence.py <owner/repo> <commit-sha> > release-evidence.md

Collects, through the GitHub API (`gh`, using GH_TOKEN), the CI check runs of the release commit (waiting up
to EVIDENCE_WAIT_SECONDS, default 45 minutes, for running ones to finish) and the latest completed runs of the scheduled workflows on main, and maps them to the quality gates. Gates that
need a person or the reference host are listed as pending, never as passed. The output is evidence for the
release review, not a gate: the reviewer fills in the review section and decides.
"""
import datetime
import json
import os
import subprocess
import sys
import time

repo, sha = sys.argv[1], sys.argv[2]


def api(path):
    return json.loads(subprocess.run(["gh", "api", "-H", "Accept: application/vnd.github+json", path],
                                     check=True, capture_output=True, text=True).stdout)


def load_checks():
    found = {}
    for run in api(f"repos/{repo}/commits/{sha}/check-runs?per_page=100")["check_runs"]:
        found.setdefault(run["name"], run)  # newest first: keep the latest attempt
    return found


# The release commit's own CI may still be running (a tag pushed right after a merge). Wait for it, so a
# check that has not finished is never reported as a result; the release job itself is excluded.
deadline = time.monotonic() + float(os.environ.get("EVIDENCE_WAIT_SECONDS", "2700"))
while True:
    checks = {name: run for name, run in load_checks().items() if name != os.environ.get("EVIDENCE_SELF", "release")}
    running = [name for name, run in checks.items() if run["status"] != "completed"]
    if not running or time.monotonic() > deadline:
        break
    print(f"waiting for {len(running)} CI check(s) on {sha[:7]}: {', '.join(n[:40] for n in running)}", file=sys.stderr)
    time.sleep(30)


def check(prefix):
    run = next((r for name, r in checks.items() if name.startswith(prefix)), None)
    if run is None:
        return (f"CI `{prefix}`", "missing", "")
    return (f"CI `{run['name'][:60]}`", run.get("conclusion") or run["status"], run["html_url"])


def workflow(file):
    try:
        runs = api(f"repos/{repo}/actions/workflows/{file}/runs?branch=main&status=completed&per_page=1").get("workflow_runs", [])
    except subprocess.CalledProcessError:  # workflow not on main yet
        runs = []
    if not runs:
        return (f"`{file}` (latest on main)", "missing", "")
    run = runs[0]
    return (f"`{file}` (latest on main, {run['head_sha'][:7]}, {run['created_at'][:10]})", run["conclusion"], run["html_url"])


def manual(what):
    return (what, "pending (manual)", "")


backend, compose = "backend", "compose smoke"
gates = [
    ("Q1", "Search latency: keyword p95 ≤ 500 ms, filter p95 ≤ 750 ms", [workflow("search-benchmark.yml")]),
    ("Q2", "Ingestion: ≥ 10 × 5 MiB JPEG/min for 15 min, no lost assets", [workflow("ingestion-soak.yml")]),
    ("Q3", "Zero unauthorized reads, writes, counts or previews", [check(backend), check(compose)]),
    ("Q4", "Restore: 100 % checksums, RPO ≤ 24 h, RTO ≤ 4 h", [check(compose), manual("Timed drill on the reference host (#28)")]),
    ("Q5", "Worker crash and retry give one result per stage", [check(compose)]),
    ("Q6", "WCAG 2.2 AA: zero critical or serious axe findings, keyboard review", [check(compose), manual("Manual keyboard review (#28)")]),
    ("Q7", "No unresolved release-blocking security findings", [check("supply chain"), check("images"), check(compose), workflow("dast.yml"), manual("Security review of accepted findings")]),
    ("Q8", "≥ 80 % branch coverage in core modules; critical scenarios pass", [check(backend), check("frontend"), check("check")]),
    ("Q9", "Failed migration recovery keeps access and checksums", [check(compose)]),
    ("Q10", "Audit mutation denied for the app identity; digest mismatch detected", [check(backend), check(compose)]),
]


def status(sources):
    results = [s[1] for s in sources]
    if any(r in ("in_progress", "queued", "waiting", "pending", "requested") for r in results):
        return "⏳ CI still running"
    if any(r not in ("success", "pending (manual)") for r in results):
        return "❌ not met"
    return "⏳ needs review" if "pending (manual)" in results else "✅ automated evidence passed"


lines = [
    "# Release evidence",
    "",
    f"- **Commit:** `{sha}`",
    f"- **Collected:** {datetime.datetime.now(datetime.timezone.utc):%Y-%m-%d %H:%M} UTC",
    "- **Environment:** GitHub-hosted runner (CI); reference host for manual gates",
    "- **Dataset:** CI fixtures; Q1 and Q2 use their workflows' generated datasets",
    "",
    "| Gate | Criterion | Status | Evidence |",
    "|---|---|---|---|",
]
for gate, criterion, sources in gates:
    evidence = "<br>".join(f"[{name}]({url}): {result}" if url else f"{name}: {result}" for name, result, url in sources)
    lines.append(f"| {gate} | {criterion} | {status(sources)} | {evidence} |")
lines += ["", "## Review", "", "- **Reviewer:**", "- **Date:**", "- **Exceptions approved (owner, expiry):**", "- **Decision:**", ""]
print("\n".join(lines))
