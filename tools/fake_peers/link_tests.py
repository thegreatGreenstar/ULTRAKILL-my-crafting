# SPDX-License-Identifier: MIT
"""Scenarios that run the fake Horizon and fake ULTRAKILL peers together.

Each scenario starts the fake mod in its own process, waits for its rendezvous
file, runs one or more fake plugin processes against it and checks both
processes' JSON summaries. No game and no Rust or .NET toolchain is needed.

Run all scenarios with ``python3 tools/fake_peers/run_link_tests.py`` or through
``tests/test_fake_peers.py`` in the normal unittest command.
"""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any, Callable, NotRequired, TypedDict

HERE = Path(__file__).resolve().parent
HORIZON = HERE / "fake_horizon.py"
ULTRAKILL = HERE / "fake_ultrakill.py"
PEER_TIMEOUT = 60


class PeerProcess(TypedDict):
    returncode: int
    stdout: str
    stderr: str
    args: NotRequired[list[str]]


class ScenarioResult:
    def __init__(self, name: str) -> None:
        self.name: str = name
        self.status: str = "FAIL"
        self.detail: str = ""
        self.mod: PeerProcess = {"returncode": 0, "stdout": "", "stderr": ""}
        self.plugins: list[PeerProcess] = []

    def fail(self, detail: str) -> "ScenarioResult":
        self.status = "FAIL"
        self.detail = detail
        return self

    def pass_(self, detail: str = "") -> "ScenarioResult":
        self.status = "PASS"
        self.detail = detail
        return self


def _tail(text: str, lines: int = 30) -> str:
    rows = [row for row in text.strip().splitlines() if row]
    return "\n".join(rows[-lines:])


def _summary(process: PeerProcess) -> dict[str, Any]:
    for line in reversed(process["stdout"].strip().splitlines()):
        line = line.strip()
        if line.startswith("{"):
            try:
                return json.loads(line)
            except json.JSONDecodeError:
                continue
    return {}


def _describe(peer: str, process: PeerProcess) -> str:
    summary = _summary(process)
    text = f"{peer}: exit={process['returncode']} summary={json.dumps(summary, sort_keys=True)}"
    if process["stderr"]:
        text += f"\n{peer} log tail:\n{_tail(process['stderr'])}"
    return text


def _run_plugin(runtime_dir: str, args: list[str]) -> PeerProcess:
    command = [sys.executable, str(ULTRAKILL), "--runtime-dir", runtime_dir, *args]
    completed = subprocess.run(
        command, capture_output=True, text=True, timeout=PEER_TIMEOUT, cwd=str(HERE)
    )
    return {
        "returncode": completed.returncode,
        "stdout": completed.stdout,
        "stderr": completed.stderr,
        "args": args,
    }


def run_pair(
    name: str, mod_args: list[str], plugin_runs: list[list[str]], work_dir: str
) -> ScenarioResult:
    result = ScenarioResult(name)
    runtime_dir = tempfile.mkdtemp(prefix="ukmc-fake-", dir=work_dir)
    command = [sys.executable, str(HORIZON), "--runtime-dir", runtime_dir, *mod_args]
    mod = subprocess.Popen(
        command,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        cwd=str(HERE),
    )
    try:
        rendezvous = os.path.join(runtime_dir, "rendezvous.json")
        deadline = time.monotonic() + 15
        while not os.path.exists(rendezvous):
            if mod.poll() is not None:
                stdout, stderr = mod.communicate()
                result.mod = {"returncode": mod.returncode, "stdout": stdout, "stderr": stderr}
                return result.fail(f"fake mod exited before writing the rendezvous file\n{_describe('mod', result.mod)}")
            if time.monotonic() >= deadline:
                mod.kill()
                stdout, stderr = mod.communicate()
                result.mod = {"returncode": mod.returncode, "stdout": stdout, "stderr": stderr}
                return result.fail(f"timed out waiting for the rendezvous file\n{_describe('mod', result.mod)}")
            time.sleep(0.02)
        for plugin_args in plugin_runs:
            result.plugins.append(_run_plugin(runtime_dir, plugin_args))
        stdout, stderr = mod.communicate(timeout=PEER_TIMEOUT)
        result.mod = {"returncode": mod.returncode, "stdout": stdout, "stderr": stderr}
    except subprocess.TimeoutExpired:
        mod.kill()
        stdout, stderr = mod.communicate()
        result.mod = {"returncode": mod.returncode, "stdout": stdout, "stderr": stderr}
        return result.fail(f"fake mod did not finish in {PEER_TIMEOUT}s\n{_describe('mod', result.mod)}")
    finally:
        if mod.poll() is None:
            mod.kill()
            mod.communicate()
        shutil.rmtree(runtime_dir, ignore_errors=True)
    return result


def _check(condition: bool, problem: str, problems: list[str]) -> None:
    if not condition:
        problems.append(problem)


def _check_common(result: ScenarioResult, problems: list[str]) -> None:
    mod = result.mod
    _check(mod.get("returncode") == 0, f"fake mod exited {mod.get('returncode')}", problems)
    for index, plugin in enumerate(result.plugins):
        _check(
            plugin.get("returncode") == 0,
            f"plugin run {index} exited {plugin.get('returncode')}",
            problems,
        )


def _finalize(result: ScenarioResult, problems: list[str]) -> ScenarioResult:
    if problems:
        detail = "; ".join(problems)
        detail += "\n" + _describe("mod", result.mod)
        for index, plugin in enumerate(result.plugins):
            detail += "\n" + _describe(f"plugin {index}", plugin)
        return result.fail(detail)
    return result.pass_()


ScenarioFunction = Callable[[str], ScenarioResult]


def scenario(name: str) -> Callable[[ScenarioFunction], ScenarioFunction]:
    def register(function: ScenarioFunction) -> ScenarioFunction:
        SCENARIOS[name] = function
        return function

    return register


SCENARIOS: dict[str, ScenarioFunction] = {}


@scenario("shm_link")
def shm_link(work_dir: str) -> ScenarioResult:
    result = run_pair("shm_link", ["--frames", "5"], [["--transport", "shm", "--frames", "5"]], work_dir)
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(mod.get("transport") == "shm", "mod did not negotiate shm", problems)
    _check(mod.get("frames_verified") == 5, f"mod verified {mod.get('frames_verified')} frames", problems)
    _check(plugin.get("frames_sent") == 5, f"plugin sent {plugin.get('frames_sent')} frames", problems)
    _check(mod.get("last_frame_id") == plugin.get("last_frame_id"), "frame ids differ", problems)
    _check(mod.get("frames_stale") == 0, f"mod saw {mod.get('frames_stale')} stale frames", problems)
    return _finalize(result, problems)


@scenario("tcp_link")
def tcp_link(work_dir: str) -> ScenarioResult:
    result = run_pair("tcp_link", ["--frames", "5"], [["--transport", "tcp", "--frames", "5"]], work_dir)
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(mod.get("transport") == "tcp", "mod did not negotiate tcp", problems)
    _check(mod.get("frames_verified") == 5, f"mod verified {mod.get('frames_verified')} frames", problems)
    _check(plugin.get("frames_sent") == 5, f"plugin sent {plugin.get('frames_sent')} frames", problems)
    _check(mod.get("last_frame_id") == plugin.get("last_frame_id"), "frame ids differ", problems)
    return _finalize(result, problems)


@scenario("shm_burst")
def shm_burst(work_dir: str) -> ScenarioResult:
    """Unpaced producer: newest frame wins, the last id always arrives."""
    result = run_pair(
        "shm_burst",
        ["--frames", "20"], [["--transport", "shm", "--frames", "20", "--pace", "off"]], work_dir
    )
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(mod.get("last_frame_id") == 20, f"mod last frame id {mod.get('last_frame_id')}", problems)
    _check(plugin.get("last_frame_id") == 20, f"plugin last frame id {plugin.get('last_frame_id')}", problems)
    _check(mod.get("frames_verified", 0) >= 1, "mod verified no frames", problems)
    _check(mod.get("frames_stale") == 0, f"mod saw {mod.get('frames_stale')} stale frames", problems)
    return _finalize(result, problems)


@scenario("auth_failed_then_link")
def auth_failed_then_link(work_dir: str) -> ScenarioResult:
    result = run_pair(
        "auth_failed_then_link",
        ["--frames", "5", "--connections", "2", "--expect-rejections", "1"],
        [
            ["--token-override", "0" * 32, "--expect-error", "auth_failed"],
            ["--transport", "shm", "--frames", "5"],
        ],
        work_dir,
    )
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    first = _summary(result.plugins[0]) if result.plugins else {}
    second = _summary(result.plugins[1]) if len(result.plugins) > 1 else {}
    _check(first.get("rejected") == "auth_failed", "bad token was not rejected with auth_failed", problems)
    _check(second.get("status") == "PASS", "the good connection did not complete", problems)
    _check(mod.get("sessions") == 1, f"mod served {mod.get('sessions')} sessions", problems)
    _check(mod.get("rejected") == 1, f"mod rejected {mod.get('rejected')} connections", problems)
    _check(mod.get("frames_verified") == 5, f"mod verified {mod.get('frames_verified')} frames", problems)
    return _finalize(result, problems)


@scenario("version_mismatch")
def version_mismatch(work_dir: str) -> ScenarioResult:
    result = run_pair(
        "version_mismatch",
        ["--sessions", "0", "--connections", "1", "--expect-rejections", "1"],
        [["--protocol-min", "2", "--protocol-max", "3", "--expect-error", "unsupported_version"]],
        work_dir,
    )
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(
        plugin.get("rejected") == "unsupported_version",
        "disjoint version range was not rejected with unsupported_version",
        problems,
    )
    _check(mod.get("rejected") == 1, f"mod rejected {mod.get('rejected')} connections", problems)
    return _finalize(result, problems)


@scenario("mapping_mismatch")
def mapping_mismatch(work_dir: str) -> ScenarioResult:
    result = run_pair(
        "mapping_mismatch",
        ["--sessions", "0", "--connections", "1", "--expect-rejections", "1"],
        [["--mapping-ino-override", "12345", "--expect-error", "mapping_mismatch"]],
        work_dir,
    )
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(
        plugin.get("rejected") == "mapping_mismatch",
        "wrong mapping identity was not rejected with mapping_mismatch",
        problems,
    )
    _check(mod.get("rejected") == 1, f"mod rejected {mod.get('rejected')} connections", problems)
    return _finalize(result, problems)


def run_scenario(name: str, work_dir: str | None = None) -> ScenarioResult:
    if name not in SCENARIOS:
        raise KeyError(f"unknown scenario {name!r}; choose from {sorted(SCENARIOS)}")
    if work_dir is None:
        work_dir = tempfile.mkdtemp(prefix="ukmc-fake-work-")
        try:
            return SCENARIOS[name](work_dir)
        finally:
            shutil.rmtree(work_dir, ignore_errors=True)
    return SCENARIOS[name](work_dir)


def run_all(work_dir: str | None = None) -> list[ScenarioResult]:
    return [run_scenario(name, work_dir) for name in SCENARIOS]
