#!/bin/sh
# SPDX-License-Identifier: MIT
# Every check that needs neither game: both protocol halves, the mod, the
# plugin core, the fake peers through the unittest wrapper, and the docs.
# Needs cargo and dotnet on PATH; stops at the first failure.
set -e
cd "$(dirname "$0")/../.."

echo "== protocol rust =="
(cd protocol/rust && cargo fmt --check && cargo clippy --all-targets -- -D warnings && cargo test)

echo "== protocol csharp =="
dotnet run --project protocol/csharp/UKMC.Protocol.Tests

echo "== mod =="
(cd mod && cargo fmt --check && cargo clippy --all-targets -- -D warnings && cargo test)

echo "== plugin core =="
dotnet run --project plugin/UKMC.Plugin.Core.Tests

echo "== python tests and fake peers =="
python3 -m unittest discover -s tests -p 'test_*.py'

echo "== docs =="
python3 tools/ci/check_docs.py --strict

echo "all checks passed"
