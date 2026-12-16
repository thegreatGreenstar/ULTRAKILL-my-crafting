# Fake peers for link and frame tests

Python 3 standard library scripts that play the two halves of the version 1
protocol in [docs/protocol.md](../../docs/protocol.md) without launching
Minecraft, ULTRAKILL or either game toolchain. They are test code, not the
shipped implementation: the Rust mod and the C# plugin stay the real halves,
and this harness deliberately shares no code with them so a mistake in one half
cannot hide in the other.

## Commands

```sh
python3 tools/fake_peers/run_link_tests.py
python3 tools/fake_peers/run_link_tests.py --only shm_link --only tcp_link
python3 -m unittest discover -s tests -p 'test_*.py'   # includes tests/test_fake_peers.py
```

Each peer can also be run by hand against a runtime directory. Start the fake
mod first, then the fake plugin:

```sh
python3 tools/fake_peers/fake_horizon.py --runtime-dir /tmp/ukmc-fake --frames 5
python3 tools/fake_peers/fake_ultrakill.py --runtime-dir /tmp/ukmc-fake --frames 5
```

Useful flags: `--transport tcp` on the plugin for the TCP fallback, `--max-planes 3`
on the mod, `--pace off` for a burst producer, `--token-override`,
`--protocol-min`/`--protocol-max`, `--mapping-ino-override` for negative runs and
`--expect-error CODE` on the plugin when a rejection is the expected result.

Both peers print a JSON summary on stdout and a readable log on stderr. Exit
code 0 with `"status": "PASS"` means the scripted session completed.

## Scenarios

| Scenario | What it proves |
| --- | --- |
| `shm_link` | Rendezvous discovery, token handshake, version negotiation, shared mapping identity (`st_dev`, `st_ino`, size), the segment header, the three-slot mailbox, five generated frames with verified pixels, ping/pong and the V1 switch. |
| `tcp_link` | The same handshake over the TCP frame fallback, with frames as kind 3 records instead of the mailbox. |
| `shm_burst` | An unpaced producer: the consumer sees the newest frame each time and the last frame id always arrives, so coalescing and newest-wins are exercised. |
| `auth_failed_then_link` | A wrong token is rejected with `auth_failed`, the listener and session files survive, and the next connection completes a full session. |
| `version_mismatch` | A disjoint version range is refused with `unsupported_version`, and the error carries the mod's own range. |
| `mapping_mismatch` | A `ready` mapping identity that does not match the mod's `fstat` is refused with `mapping_mismatch`. |

## Files

| File | Contents |
| --- | --- |
| `wire.py` | Record framing, strict JSON, message builders and validators, segment and frame headers, mailbox word, slot validation |
| `runtime.py` | Private directory, lock, rendezvous file, frame file, mapping, mailbox with lock stand-in |
| `fake_horizon.py` | Mod peer: control server, handshake checker, frame consumer |
| `fake_ultrakill.py` | Plugin peer: control client, state/HUD sender, frame producer |
| `link_tests.py` | The scenarios, shared by the CLI and the unittest wrapper |
| `run_link_tests.py` | Scenario command line |

## Design notes

* **Why Python.** Upstream's fake peers are Python scripts ([UKP-HOW](../../docs/refs.md)),
  and this repository already uses Python for the fixture generator and
  documentation checks. A script needs no cargo or dotnet build, so the
  scenarios run in the existing CI job and on any Linux host with Python 3.
* **Mailbox stand-in.** Python has no atomic compare-and-swap. The mailbox word
  is read and written under an advisory `flock` on the frame file, which
  serializes the producer's publish and the consumer's take. The word layout,
  slot choice, `NEW` transitions and staling rules are the protocol ones; only
  the CAS step is replaced. This proves the state machine across two processes,
  not the lock-free atomics.
* **Runtime directory.** The peers take `--runtime-dir` and never assume
  `/dev/shm/ukmc-<uid>`. The test runner creates a temporary directory, so a
  real Horizon session is never touched.
* **POSIX only for now.** The peers use `mmap`, `flock` and Unix file modes.
  The Windows named-section path is not implemented by the harness.

## What it proves and what it does not

Proven by the scenarios: two processes complete the version 1 handshake and
error paths, exchange messages, and move frames through both the shared
mailbox and the TCP fallback with validated headers and pixels.

Not proven here: the Rust and C# halves themselves, hardware-level atomics
under contention, `mlock` behaviour under memory pressure, and the real
native-Linux to Proton boundary. Those stay with [docs/testing.md](../../docs/testing.md)
test levels 3 to 5 and [docs/security.md](../../docs/security.md).
