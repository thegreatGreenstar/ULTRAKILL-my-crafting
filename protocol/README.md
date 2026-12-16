<!-- SPDX-License-Identifier: MIT -->
# Protocol types and fixtures

## Index

* [What this is](#what-this-is)
* [Layout](#layout)
* [Fixtures](#fixtures)
* [Running the suites](#running-the-suites)
* [Status](#status)

## What this is

The version 1 wire contract in [docs/protocol.md](../docs/protocol.md), implemented twice: once in Rust for the Horizon mod and once in C# for the ULTRAKILL plugin. Both halves read the same fixtures, so a field name, byte offset or limit that changes on one side fails the other side's tests.

Neither game is needed. The suites run as plain unit tests over generated payloads.

## Layout

| Path | Contents |
| --- | --- |
| `fixtures/` | Shared JSON fixtures and the generator that writes them |
| `fixtures/generate.py` | Independent Python description of the contract, standard library only |
| `rust/` | `ukmc-protocol` crate: messages, section, record framing, rendezvous, frame headers |
| `rust/tests/fixtures.rs` | Runs the shared fixtures against the Rust types |
| `csharp/UKMC.Protocol/` | The matching C# library, targeting `netstandard2.0` so the .NET Framework 4.7.2 BepInEx plugin can reference it |
| `csharp/UKMC.Protocol.Tests/` | Console test runner that reads the same fixtures |

## Fixtures

Each file is a JSON array of cases. A case has a unique `name`, a `type`, a `valid` flag and one payload source:

| Field | Meaning |
| --- | --- |
| `payload_text` | UTF-8 text of the payload |
| `payload_hex` | Raw payload bytes as lowercase hex |
| `payload_repeat` | `{"byte": n, "count": n}` for oversized payloads |

Type-specific fields:

| Type | Extra fields |
| --- | --- |
| `json` | `expect` is a subset of the re-encoded JSON object, `round_trip` false when unknown fields are deliberately dropped |
| `record` | `slot_stride` for kind 3, `expect.kind` and `expect.payload_hex` |
| `section` | none |
| `segment_header` | none |
| `mailbox` | `expect.front`, `expect.back`, `expect.new` |
| `slot` | `limits` with `width_max`, `height_max`, `max_planes`, `slot_stride`, and `expect` fields such as `frame_id`, `color_width` |
| `rendezvous` | none |
| `version` | `range` and `peer` pairs, `expect.negotiated` or `error` |

Invalid cases carry `error`, the protocol error code both implementations must report.

The JSON depth limit counts containers: the outermost object or array is level 1, and four levels are allowed.

## Running the suites

```sh
cd protocol/rust && cargo fmt --check && cargo clippy --all-targets -- -D warnings && cargo test
dotnet run --project protocol/csharp/UKMC.Protocol.Tests
python3 protocol/fixtures/generate.py   # rewrite the fixtures after a contract change
```

## Status

Both suites exist and pass against the same fixtures. The link loops and the frame transport itself are issue [#24](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/24).
