# SPDX-License-Identifier: MIT
"""Scenarios that run the fake Horizon and fake ULTRAKILL peers together.

Each scenario starts the fake mod in its own process, waits for its rendezvous
file, runs one or more fake plugin processes against it and checks both
processes' JSON summaries. Some scenarios instead check the wire helpers
against the shared protocol fixtures or the session directory's security
checks. No game and no Rust or .NET toolchain is needed.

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
        self.token: str = ""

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


def _run_mod(runtime_dir: str, *extra: str) -> PeerProcess:
    command = [sys.executable, str(HORIZON), "--runtime-dir", runtime_dir, *extra]
    completed = subprocess.run(
        command, capture_output=True, text=True, timeout=PEER_TIMEOUT, cwd=str(HERE)
    )
    return {"returncode": completed.returncode, "stdout": completed.stdout, "stderr": completed.stderr}


def _wait_for_rendezvous(runtime_dir: str, mod: subprocess.Popen) -> bool:
    path = os.path.join(runtime_dir, "rendezvous.json")
    deadline = time.monotonic() + 15
    while not os.path.exists(path):
        if mod.poll() is not None:
            return False
        if time.monotonic() >= deadline:
            return False
        time.sleep(0.02)
    return True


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
        if not _wait_for_rendezvous(runtime_dir, mod):
            stdout, stderr = mod.communicate()
            result.mod = {"returncode": mod.returncode, "stdout": stdout, "stderr": stderr}
            return result.fail(
                "the fake mod did not write its rendezvous file\n" + _describe("mod", result.mod)
            )
        rendezvous_path = os.path.join(runtime_dir, "rendezvous.json")
        try:
            with open(rendezvous_path, encoding="utf-8") as handle:
                result.token = str(json.load(handle).get("token", ""))
        except (OSError, json.JSONDecodeError):
            result.token = ""
        for plugin_args in plugin_runs:
            result.plugins.append(_run_plugin(runtime_dir, plugin_args))
        stdout, stderr = mod.communicate(timeout=PEER_TIMEOUT)
        result.mod = {"returncode": mod.returncode, "stdout": stdout, "stderr": stderr}
    except subprocess.TimeoutExpired:
        mod.kill()
        stdout, stderr = mod.communicate()
        result.mod = {"returncode": mod.returncode, "stdout": stdout, "stderr": stderr}
        return result.fail(
            f"the fake mod did not finish in {PEER_TIMEOUT}s\n" + _describe("mod", result.mod)
        )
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
    if result.token:
        for label, process in [("mod", result.mod)] + [
            (f"plugin {index}", plugin) for index, plugin in enumerate(result.plugins)
        ]:
            leaked = result.token in process["stdout"] or result.token in process["stderr"]
            _check(not leaked, f"{label} logs contain the session token", problems)


def _finalize(result: ScenarioResult, problems: list[str]) -> ScenarioResult:
    if problems:
        detail = "; ".join(problems)
        detail += "\n" + _describe("mod", result.mod)
        for index, plugin in enumerate(result.plugins):
            detail += "\n" + _describe(f"plugin {index}", plugin)
        return result.fail(detail)
    return result.pass_()


class PairCase(TypedDict):
    label: str
    mod: list[str]
    plugin: list[str]
    check: Callable[[ScenarioResult, list[str]], None]


def _run_many(name: str, cases: list[PairCase], work_dir: str) -> ScenarioResult:
    problems: list[str] = []
    details: list[str] = []
    for case in cases:
        pair = run_pair(f"{name}/{case['label']}", case["mod"], [case["plugin"]], work_dir)
        local: list[str] = []
        _check_common(pair, local)
        case["check"](pair, local)
        if local:
            problems.extend(f"{case['label']}: {problem}" for problem in local)
            details.append(_describe("mod", pair.mod))
            for index, plugin in enumerate(pair.plugins):
                details.append(_describe(f"plugin {index}", plugin))
    result = ScenarioResult(name)
    if problems:
        return result.fail("; ".join(problems) + "\n" + "\n".join(details))
    return result.pass_()


def scenario(name: str) -> Callable[[Callable[[str], ScenarioResult]], Callable[[str], ScenarioResult]]:
    def register(function: Callable[[str], ScenarioResult]) -> Callable[[str], ScenarioResult]:
        SCENARIOS[name] = function
        return function

    return register


SCENARIOS: dict[str, Callable[[str], ScenarioResult]] = {}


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
        "shm_burst", ["--frames", "20"], [["--transport", "shm", "--frames", "20", "--pace", "off"]], work_dir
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


@scenario("full_message_set")
def full_message_set(work_dir: str) -> ScenarioResult:
    """Every mod-to-plugin message, all three section kinds and two worlds."""
    result = run_pair("full_message_set", ["--script", "full", "--frames", "5"], [["--frames", "5"]], work_dir)
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(mod.get("sections_sent") == 3, f"mod sent {mod.get('sections_sent')} sections", problems)
    _check(plugin.get("sections_loaded") == 3, f"plugin loaded {plugin.get('sections_loaded')} sections", problems)
    _check(plugin.get("sections_unloaded") == 1, f"plugin unloaded {plugin.get('sections_unloaded')} sections", problems)
    _check(plugin.get("worlds") == 2, f"plugin saw {plugin.get('worlds')} worlds", problems)
    _check(plugin.get("mode_changes") == 2, f"plugin applied {plugin.get('mode_changes')} switches", problems)
    _check(plugin.get("inputs", 0) >= 1, "plugin received no input snapshot", problems)
    _check(plugin.get("input_resets") == 1, f"plugin saw {plugin.get('input_resets')} input resets", problems)
    _check(mod.get("frames_verified") == 5, f"mod verified {mod.get('frames_verified')} frames", problems)
    return _finalize(result, problems)


@scenario("collision_drop")
def collision_drop(work_dir: str) -> ScenarioResult:
    """A slam-speed drop tunnels through a thin floor unless the move is swept."""
    result = run_pair(
        "collision_drop",
        ["--script", "collision", "--frames", "1"],
        [["--frames", "1", "--physics", "drop"]],
        work_dir,
    )
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    physics = plugin.get("physics", {})
    walk = physics.get("walk", {})
    slam = physics.get("slam", {})
    _check(mod.get("sections_sent") == 2, f"mod sent {mod.get('sections_sent')} sections", problems)
    _check(plugin.get("sections_loaded") == 2, f"plugin loaded {plugin.get('sections_loaded')} sections", problems)
    _check(walk.get("naive_tunneled") is False, f"the walk drop tunneled: {walk}", problems)
    _check(walk.get("swept_landed") is True, f"the swept walk did not land: {walk}", problems)
    _check(slam.get("naive_tunneled") is True, f"the slam clipping was not reproduced: {slam}", problems)
    wall = physics.get("wall", {})
    _check(wall.get("naive_tunneled") is True, f"the wall clipping was not reproduced: {wall}", problems)
    _check(wall.get("swept_stopped") is True, f"the swept slide did not stop: {wall}", problems)
    _check(slam.get("swept_landed") is True, f"the swept slam did not land: {slam}", problems)
    return _finalize(result, problems)


@scenario("plane_matrix")
def plane_matrix(work_dir: str) -> ScenarioResult:
    """All three plane purposes, R8 padding, bottom-left origin and premultiplied color."""
    result = run_pair(
        "plane_matrix",
        ["--max-planes", "3", "--frames", "3"],
        [["--plane-set", "all", "--origin", "1", "--premultiplied", "--frames", "3"]],
        work_dir,
    )
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(mod.get("frames_verified") == 3, f"mod verified {mod.get('frames_verified')} frames", problems)
    _check(plugin.get("planes") == 3, f"plugin sent {plugin.get('planes')} planes", problems)
    _check(plugin.get("origin") == 1, "plugin did not send bottom-left origin", problems)
    _check(plugin.get("premultiplied") is True, "plugin did not send premultiplied color", problems)
    _check(mod.get("frames_stale") == 0, f"mod saw {mod.get('frames_stale')} stale frames", problems)
    return _finalize(result, problems)


@scenario("frame_gaps")
def frame_gaps(work_dir: str) -> ScenarioResult:
    """Frame ids may have gaps when frames are skipped."""
    result = run_pair("frame_gaps", ["--frames", "15"], [["--frame-gap", "3", "--frames", "5"]], work_dir)
    problems: list[str] = []
    _check_common(result, problems)
    mod = _summary(result.mod)
    plugin = _summary(result.plugins[0]) if result.plugins else {}
    _check(mod.get("last_frame_id") == 15, f"mod last frame id {mod.get('last_frame_id')}", problems)
    _check(mod.get("frames_verified") == 5, f"mod verified {mod.get('frames_verified')} frames", problems)
    _check(plugin.get("last_frame_id") == 15, f"plugin last frame id {plugin.get('last_frame_id')}", problems)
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


@scenario("record_faults")
def record_faults(work_dir: str) -> ScenarioResult:
    faults = [
        ("record-magic", "bad_record"),
        ("record-flags", "bad_record"),
        ("record-reserved", "bad_record"),
        ("record-kind", "bad_record"),
        ("record-oversize", "message_too_large"),
        ("bad-json", "bad_message"),
    ]

    def check(pair: ScenarioResult, problems: list[str], code: str) -> None:
        mod = _summary(pair.mod)
        plugin = _summary(pair.plugins[0]) if pair.plugins else {}
        _check(mod.get("rejected") == 1, f"mod rejected {mod.get('rejected')} connections", problems)
        _check(plugin.get("rejected") == code, f"plugin saw {plugin.get('rejected')}", problems)

    cases: list[PairCase] = [
        {
            "label": fault,
            "mod": ["--sessions", "0", "--connections", "1", "--expect-rejections", "1"],
            "plugin": ["--fault", fault, "--expect-error", code],
            "check": lambda pair, problems, code=code: check(pair, problems, code),
        }
        for fault, code in faults
    ]
    return _run_many("record_faults", cases, work_dir)


@scenario("handshake_faults")
def handshake_faults(work_dir: str) -> ScenarioResult:
    faults = [
        ("hello-side", [], ["--fault", "hello-side", "--expect-error", "bad_message"]),
        ("hello-range", [], ["--fault", "hello-range", "--expect-error", "bad_message"]),
        ("ready-session", [], ["--fault", "ready-session", "--expect-error", "handshake_failed"]),
        ("missing-mapping", [], ["--fault", "missing-mapping", "--expect-error", "bad_message"]),
        (
            "mapping-on-tcp",
            [],
            ["--transport", "tcp", "--fault", "mapping-on-tcp", "--expect-error", "bad_message"],
        ),
        ("frame-on-shm", [], ["--fault", "frame-on-shm", "--expect-error", "bad_record"]),
    ]

    def check(pair: ScenarioResult, problems: list[str], code: str) -> None:
        mod = _summary(pair.mod)
        plugin = _summary(pair.plugins[0]) if pair.plugins else {}
        _check(mod.get("rejected") == 1, f"mod rejected {mod.get('rejected')} connections", problems)
        _check(plugin.get("rejected") == code, f"plugin saw {plugin.get('rejected')}", problems)

    cases: list[PairCase] = [
        {
            "label": label,
            "mod": ["--sessions", "0", "--connections", "1", "--expect-rejections", "1", *mod_extra],
            "plugin": plugin_args,
            "check": lambda pair, problems, code=plugin_args[-1]: check(pair, problems, code),
        }
        for label, mod_extra, plugin_args in faults
    ]
    return _run_many("handshake_faults", cases, work_dir)


@scenario("rendezvous_security")
def rendezvous_security(work_dir: str) -> ScenarioResult:
    result = ScenarioResult("rendezvous_security")
    problems: list[str] = []

    real = os.path.join(work_dir, "real-dir")
    os.makedirs(real, mode=0o700, exist_ok=True)
    link = os.path.join(work_dir, "link-dir")
    if not os.path.islink(link):
        os.symlink(real, link)
    process = _run_mod(link)
    _check(process["returncode"] != 0, "a symlinked runtime dir was accepted", problems)
    _check(
        str(_summary(process).get("error", "")).startswith("unsafe"),
        f"symlink error {_summary(process).get('error')}",
        problems,
    )

    loose = os.path.join(work_dir, "loose-dir")
    os.makedirs(loose, exist_ok=True)
    os.chmod(loose, 0o755)
    process = _run_mod(loose)
    _check(process["returncode"] != 0, "a 0755 runtime dir was accepted", problems)
    _check(
        str(_summary(process).get("error", "")).startswith("unsafe"),
        f"mode error {_summary(process).get('error')}",
        problems,
    )

    busy = os.path.join(work_dir, "busy-dir")
    holder = subprocess.Popen(
        [
            sys.executable,
            str(HORIZON),
            "--runtime-dir",
            busy,
            "--sessions",
            "0",
            "--connections",
            "1",
            "--accept-timeout",
            "2",
        ],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        cwd=str(HERE),
    )
    try:
        if not _wait_for_rendezvous(busy, holder):
            problems.append("the lock holder did not start")
        else:
            process = _run_mod(busy)
            _check(process["returncode"] != 0, "a second session took the lock", problems)
            _check(
                str(_summary(process).get("error", "")).startswith("busy"),
                f"lock error {_summary(process).get('error')}",
                problems,
            )
    finally:
        holder.communicate(timeout=PEER_TIMEOUT)
    if problems:
        return result.fail("; ".join(problems))
    return result.pass_()


@scenario("fixture_agreement")
def fixture_agreement(work_dir: str) -> ScenarioResult:
    import fixture_check

    result = ScenarioResult("fixture_agreement")
    try:
        summary = fixture_check.run()
    except fixture_check.FixtureFailure as exc:
        return result.fail(str(exc))
    problems: list[str] = []
    _check(
        summary["invalid"] == summary["invalid_agreed"],
        f"{summary['invalid'] - summary['invalid_agreed']} invalid JSON cases not enforced",
        problems,
    )
    _check(not summary["wrong_code"], f"wrong error codes: {summary['wrong_code']}", problems)
    _check(not summary["accepted_invalid"], f"accepted invalid: {summary['accepted_invalid']}", problems)
    if problems:
        return result.fail("; ".join(problems) + f"\n{json.dumps(summary, sort_keys=True)}")
    return result.pass_(json.dumps(summary, sort_keys=True))


@scenario("collision_and_pacing_guards")
def collision_and_pacing_guards(work_dir: str) -> ScenarioResult:
    """Guard protocol limits discovered during live movement and collision testing."""
    import wire

    _ = work_dir
    result = ScenarioResult("collision_and_pacing_guards")
    problems: list[str] = []

    valid_player = wire.player_message(1, [0.0, 64.0, 0.0], [0.0, 0.0], 1.0)
    valid_player["render_fps"] = 144
    try:
        wire.validate_message_shape(valid_player)
    except wire.MessageError as exc:
        problems.append(f"valid player.render_fps rejected: {exc}")

    for bad_fps in (0, 1001):
        bad_player = wire.player_message(1, [0.0, 64.0, 0.0], [0.0, 0.0], 1.0)
        bad_player["render_fps"] = bad_fps
        try:
            wire.validate_message_shape(bad_player)
            problems.append(f"invalid player.render_fps={bad_fps} was accepted")
        except wire.MessageError as exc:
            _check(exc.code == "bad_message", f"render_fps={bad_fps} gave {exc.code}", problems)

    unload_256 = wire.section_unload_message(1, [[i, 0, 0] for i in range(256)])
    try:
        wire.validate_message_shape(unload_256)
    except wire.MessageError as exc:
        problems.append(f"256-entry section_unload rejected: {exc}")

    unload_257 = wire.section_unload_message(1, [[i, 0, 0] for i in range(257)])
    try:
        wire.validate_message_shape(unload_257)
        problems.append("257-entry section_unload was accepted")
    except wire.MessageError as exc:
        _check(exc.code == "message_too_large", f"257-entry unload gave {exc.code}", problems)

    tall_box = {
        "t": "block_def",
        "id": 7,
        "name": "minecraft:oak_fence",
        "solid": True,
        "shape": "fence",
        "boxes": [[0.375, 0.0, 0.375, 0.625, 1.5, 0.625]],
    }
    try:
        wire.validate_message_shape(tall_box)
        problems.append("out-of-range block_def.boxes (>1.0) was accepted")
    except wire.MessageError as exc:
        _check(exc.code == "bad_message", f"tall box gave {exc.code}", problems)

    proton_ready = {
        "t": "ready",
        "session": "0" * 32,
        "transport": "shm",
        "mapping": {"dev": "0", "ino": "12345", "size": 4096},
    }
    try:
        wire.validate_message_shape(proton_ready)
    except wire.MessageError as exc:
        problems.append(f"Proton dev=0 ready mapping rejected: {exc}")

    if problems:
        return result.fail("; ".join(problems))
    return result.pass_()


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
