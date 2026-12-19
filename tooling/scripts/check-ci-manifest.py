#!/usr/bin/env python3
"""Verify that .github/workflows/ci.yml schedules every test and benchmark project in Hermjoll.slnx."""

from __future__ import annotations

import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
SLNX_PATH = ROOT / "Hermjoll.slnx"
CI_PATH = ROOT / ".github" / "workflows" / "ci.yml"


def main() -> int:
    slnx_text = SLNX_PATH.read_text(encoding="utf-8")
    ci_text = CI_PATH.read_text(encoding="utf-8")

    slnx_projects = sorted(set(re.findall(r'Path="([^"]+\.csproj)"', slnx_text)))
    slnx_tests = {p for p in slnx_projects if p.endswith(".Tests.csproj")}
    slnx_benches = {
        p
        for p in slnx_projects
        if p.endswith(".Benchmarks.csproj") or p.endswith(".Benchmarks.Runner.csproj")
    }

    ci_projects = set(re.findall(r"([A-Za-z0-9_./-]+\.csproj)", ci_text))
    ci_tests = {p for p in ci_projects if p.endswith(".Tests.csproj")}
    ci_benches = {
        p
        for p in ci_projects
        if p.endswith(".Benchmarks.csproj") or p.endswith(".Benchmarks.Runner.csproj")
    }

    missing_tests = sorted(slnx_tests - ci_tests)
    stale_tests = sorted(ci_tests - slnx_tests)
    missing_benches = sorted(slnx_benches - ci_benches)
    stale_benches = sorted(ci_benches - slnx_benches)

    ok = True
    if missing_tests:
        ok = False
        print("ERROR: Test projects in Hermjoll.slnx missing from .github/workflows/ci.yml:", file=sys.stderr)
        for p in missing_tests:
            print(f"  - {p}", file=sys.stderr)
    if stale_tests:
        ok = False
        print("ERROR: Stale test projects in .github/workflows/ci.yml not in Hermjoll.slnx:", file=sys.stderr)
        for p in stale_tests:
            print(f"  - {p}", file=sys.stderr)
    if missing_benches:
        ok = False
        print("ERROR: Benchmark projects in Hermjoll.slnx missing from .github/workflows/ci.yml:", file=sys.stderr)
        for p in missing_benches:
            print(f"  - {p}", file=sys.stderr)
    if stale_benches:
        ok = False
        print("ERROR: Stale benchmark projects in .github/workflows/ci.yml not in Hermjoll.slnx:", file=sys.stderr)
        for p in stale_benches:
            print(f"  - {p}", file=sys.stderr)

    # Also confirm every referenced project file actually exists on disk.
    for p in sorted(ci_projects):
        if not (ROOT / p).is_file():
            ok = False
            print(f"ERROR: Project referenced in CI does not exist on disk: {p}", file=sys.stderr)

    if not ok:
        return 1

    print(
        f"CI manifest OK: {len(slnx_tests)}/{len(slnx_tests)} test projects and "
        f"{len(slnx_benches)}/{len(slnx_benches)} benchmark projects scheduled."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
