#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Run the fake-peer link and frame scenarios.

    python3 tools/fake_peers/run_link_tests.py
    python3 tools/fake_peers/run_link_tests.py --only shm_link --only tcp_link
"""
from __future__ import annotations

import argparse
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import link_tests


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Fake Horizon and ULTRAKILL peer scenarios")
    parser.add_argument(
        "--only",
        action="append",
        choices=sorted(link_tests.SCENARIOS),
        help="run one scenario, repeatable",
    )
    parser.add_argument("--work-dir", default=None, help="keep runtime directories under this path")
    parser.add_argument("--verbose", action="store_true", help="print peer logs for passing runs too")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    names = args.only or list(link_tests.SCENARIOS)
    work_dir = args.work_dir
    created = None
    if work_dir is None:
        created = tempfile.mkdtemp(prefix="ukmc-fake-work-")
        work_dir = created
    failures = 0
    try:
        for name in names:
            result = link_tests.run_scenario(name, work_dir)
            print(f"{result.status} {name}")
            if result.status != "PASS":
                failures += 1
                print(result.detail)
            elif args.verbose:
                print(result.detail)
    finally:
        if created is not None:
            import shutil

            shutil.rmtree(created, ignore_errors=True)
    print(f"{len(names) - failures}/{len(names)} scenarios passed")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
