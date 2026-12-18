<!-- SPDX-License-Identifier: MIT -->
# Protocol

## Index

* [Scope and status](#scope-and-status)
* [Version negotiation](#version-negotiation)
* [Control channel and discovery](#control-channel-and-discovery)
* [Message framing](#message-framing)
* [Handshake messages](#handshake-messages)
* [Input messages](#input-messages)
* [State and HUD messages](#state-and-hud-messages)
* [World messages](#world-messages)
* [Switch messages](#switch-messages)
* [Frame transport](#frame-transport)
* [Frame header and pixel layout](#frame-header-and-pixel-layout)
* [Horizon texture limits](#horizon-texture-limits)
* [Error and disconnect handling](#error-and-disconnect-handling)
* [Constants](#constants)
* [Verification](#verification)

This is the wire contract between the Horizon native mod and the ULTRAKILL BepInEx plugin for protocol versions 1 and 2. The mod is the control server and frame consumer. The plugin is the control client and frame producer. Both halves are on the same machine, and only loopback TCP and the shared frame mapping cross between them.

The protocol types exist under `protocol/` in Rust and C# (issue [#23](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/23)). The production link code does not exist yet; the fake peers under `tools/fake_peers/` exercise this contract as two processes without either game (issue [#24](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/24)). The dynamic texture limits, the shared file path under Proton, and the security controls come from the probes recorded in [docs/horizon.md](horizon.md), [docs/linux.md](linux.md) and [docs/security.md](security.md). The upstream reference is [UKP-HOW].

The frame transport decision is recorded in [docs/design.md](design.md#transport-and-protocol): a file-backed shared mapping with a three-slot exchange mailbox for frames, a loopback TCP control channel with a random token, and a TCP frame fallback behind the same frame header.

## Scope and status

Version 2 is version 1 plus the optional `effects` message that mirrors ULTRAKILL's world objects into Minecraft. Everything in version 1 keeps its meaning. Both halves advertise the range 1 to 2, so a version 1 peer still links and simply never receives effects.

Both versions define four things:

1. The control channel and its handshake, framing, size caps and authentication.
2. JSON control messages for input, state, HUD, effects, world and the V1/Steve switch, plus one binary record for block sections.
3. The shared frame segment layout, the three-slot mailbox, the frame header and plane layout.
4. Failure, timeout, disconnect and cleanup behaviour for both halves.

The video picture remains domain data of ULTRAKILL and Minecraft blocks remain domain data of Minecraft. Neither game's files or assets are part of this protocol or the repository.

Wire positions, velocities and orientations use a single canonical space so the contract does not depend on either game engine:

* Positions are world blocks in a right-handed, Y-up coordinate system. One block is one unit. Positive X is east, positive Y is up, positive Z is south.
* Orientations are degrees. Yaw 0 looks toward negative Z, positive yaw turns right (clockwise from above), positive pitch looks down. Roll is degrees clockwise around the forward axis. FOV is vertical degrees.
* Velocities are blocks per second in the same axes as positions.
* The plugin converts between this space and ULTRAKILL's Unity space using its own configured units-per-block value. The mod exchanges canonical world values with the plugin and converts them to Horizon's local player and camera calls. The internal conversion factor stays out of the wire format.

JSON numbers must be finite. A field typed as an integer is a JSON number with no fraction and no exponent, for example `12` and never `12.0` or `1.2e1`, and its value must be inside the stated range and inside the exact IEEE 754 range of -9007199254740991 to 9007199254740991. Fields that need the full 64-bit range use a decimal string with no sign, no leading zeros except `0`, and 1 to 20 digits. A field typed as a float is a finite JSON number that converts to a finite IEEE 754 `f32` unless the field says `f64`, and the range check runs on the converted value. Every range in this document is inclusive unless it says otherwise. Strings are valid UTF-8 without a BOM, and their length limits are in UTF-8 bytes. Arrays have the stated fixed length or bound. JSON objects are at most 4 levels deep and may not contain duplicate keys.

A field marked conditional, such as `mapping` when the transport is `shm` or the shared-mapping fields of a `welcome`, must be present exactly when its condition holds. A known field present when its condition does not hold is a protocol error, not an unknown field. Unknown object fields are ignored so an extension does not break an older reader. Missing required fields, wrong types, out-of-range values, duplicate array entries, duplicate keys, excessive nesting, unknown message types and unknown enum values are protocol errors and fail the session.

Test fixtures shared between the Rust and C# suites are compared as parsed values, not as text bytes. A tool that writes fixture text uses object keys sorted by UTF-8 byte order, no whitespace outside strings, integer fields as bare integers, float fields in shortest round-trip form and unescaped UTF-8 except where JSON requires an escape.

## Version negotiation

The protocol version is an unsigned 16-bit integer. Versions 1 and 2 are defined; 2 adds the `effects` message.

The plugin reads the rendezvous file, connects to the control port and sends a `hello` message carrying its inclusive supported range `protocol_min..protocol_max`. The mod intersects that range with its own inclusive supported range. If the ranges intersect, the mod chooses the highest common version and returns it in `welcome`. Both halves currently report `protocol_min = 1` and `protocol_max = 2`, so two current halves negotiate 2 and an older peer negotiates 1.

If the ranges do not intersect, the mod sends an `error` message with code `unsupported_version`, puts its own inclusive range in the `min` and `max` fields of that record, repeats it in the human-readable `message` text, and closes the connection. A range whose `protocol_min` is greater than its `protocol_max` is `bad_message`. The plugin logs the mismatch and does not continue with a best-effort link. A version mismatch refuses the whole link, including pictures, input, state and switch messages. This is deliberately stricter than upstream, which warns on a link protocol mismatch and only hard-errors the picture layer [UKP-HOW].

After `welcome`, the plugin must verify that the chosen `protocol` is inside its own range and supports the returned `transport` and frame descriptor. Any failure sends `error` with the matching code and closes the connection. A new protocol version is required for any incompatible change to a field, layout, magic or default constant. Adding an ignored optional JSON field does not require a new version. Changing a required field, adding a required field, changing a binary offset or changing a cap requires a new protocol version.

## Control channel and discovery

The mod listens on loopback (`127.0.0.1`) with an ephemeral port by default. The listener must never bind to a non-loopback address. A mod setting may request a fixed port, but the rendezvous file always contains the actual bound port. The listener serves one control connection at a time. A further connection while one is open or handshaking is refused with `error` code `busy` and closed.

On Linux the mod uses a private runtime directory `/dev/shm/ukmc-<uid>` with mode `0700`, where `<uid>` is the decimal Linux user id of the Horizon process. It creates the directory with mode `0700` if it does not exist, then opens it with `O_DIRECTORY`, `O_NOFOLLOW` and `O_CLOEXEC` and checks with `fstat` that it is a directory owned by the current effective user with owner read, write and execute bits set and no group or other permission bits set [OPEN]. If the path exists as a symlink, a non-directory, another user's directory or a directory with looser permissions, the mod logs an error and refuses to start. It opens `lock` inside the directory with `O_RDWR`, `O_CREAT`, `O_CLOEXEC` and `O_NOFOLLOW`, mode `0600`, requires the resulting descriptor to be a regular file with owner mode `0600` and owner match, and takes an exclusive non-blocking advisory lock with `flock` for the mod process lifetime [FLOCK]. If the lock is already held, the mod logs an error and does not start a second session. If the lock is free, no other mod session can be live, so the mod unlinks every `rendezvous.json`, `rendezvous.json.tmp` and `frame-*.bin` in the directory before creating the new session files. The lock spans link sessions, not one connection. `/dev/shm` is tmpfs [TMPFS], and this host's mount is shared with the Proton container (see [docs/linux.md](linux.md#our-linux-approach)).

The session identifier and token are independent random 128-bit values from a cryptographic random source, written as 32 lowercase hexadecimal characters. The mod creates the frame file with mode `0600` and opens it with `O_NOFOLLOW`, then checks with `fstat` that it is a regular file owned by the current user with the expected size. The rendezvous file has mode `0600` and is written atomically with a temporary file `rendezvous.json.tmp` in the same directory followed by rename.

On Linux the rendezvous file is `/dev/shm/ukmc-<uid>/rendezvous.json`. The plugin under Proton reaches the same directory as `Z:\dev\shm\ukmc-<uid>`. If the plugin cannot use the user id directly, it scans `Z:\dev\shm` for the one readable directory matching `ukmc-<digits>` and refuses to continue if there is none or more than one. The plugin must refuse symlinks and must verify the file modes and ownership through its host layer before opening the mapping.

The rendezvous file is UTF-8 JSON with these fields:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `magic` | string | exactly `UKMC` | Rendezvous file marker |
| `version` | uint8 | 1 | Rendezvous file format version |
| `protocol_min` | uint16 | 1 to 65535 | Lowest protocol version the mod supports |
| `protocol_max` | uint16 | `protocol_min` to 65535 | Highest protocol version the mod supports |
| `session` | string | 32 lowercase hex characters | Session identifier |
| `port` | uint16 | 1 to 65535 | Bound loopback control port |
| `token` | string | 32 lowercase hex characters | 128-bit control token |
| `pid` | uint32 | 1 to 4294967295 | Mod process id for logs and diagnostics |

The token is never logged, never placed in an error message, and never shown in a chat or HUD notice. The mod compares tokens in constant time before accepting a `hello`. A malformed, missing, stale or unreadable rendezvous file causes the plugin to log a diagnostic and retry, not to guess a port or token. The plugin treats the file as stale when the TCP connect is refused or the mod rejects the handshake with `auth_failed`. It re-reads the file after 1000 ms and never deletes it. A `busy` rejection is not stale, because the previous link may still be shutting down, so the plugin retries it with a backoff of 1 to 5 seconds. If `welcome.session` differs from the file it read, the mod restarted in between, so the plugin sends `handshake_failed`, closes and re-reads the file.

On Windows the control channel will also be loopback TCP, and the frame mapping will be a named pagefile-backed section because both halves are native there [MS-FILEMAP]. The Windows discovery path and named-section identity fields are not fixed by version 1 yet. The transport-neutral parts of this document remain the same.

## Message framing

The control channel is a TCP byte stream. Every record has a fixed 12-byte header followed by `length` bytes of payload. All binary integers and floats in record payloads and the frame mapping are little-endian.

Record header:

| Offset | Size | Type | Field | Meaning |
| --- | --- | --- | --- | --- |
| 0 | 4 | bytes | `magic` | ASCII `UKMC`, bytes `55 4B 4D 43` |
| 4 | 1 | uint8 | `kind` | 1 JSON, 2 binary section, 3 frame fallback |
| 5 | 1 | uint8 | `flags` | Must be 0 in version 1 |
| 6 | 2 | uint16 | `reserved` | Must be 0 in version 1 |
| 8 | 4 | uint32 | `length` | Payload length in bytes |
| 12 | `length` | bytes | `payload` | Record payload |

A reader checks the magic, kind, flags and reserved fields before allocating the payload. A wrong magic, nonzero flags or reserved field, unknown kind or a `length` outside the kind's range is a fatal protocol error. A length below the minimum is `bad_record` and a length above the maximum is `message_too_large`. The reader must enforce the per-kind cap before reading or allocating the payload. Kind 3 is valid only when the negotiated transport is `tcp`, and a kind 3 record on a `shm` session is `bad_record`. A JSON payload must hold one complete object, with trailing whitespace allowed and any other trailing byte a `bad_message`.

Payload kinds and caps:

| Kind | Payload | Minimum length | Maximum length | Encoding |
| --- | --- | --- | --- | --- |
| 1 | JSON control message | 2 | 16384 | UTF-8 JSON object, no BOM |
| 2 | Binary block section | 20 | 9240 | Layout in [World messages](#world-messages) |
| 3 | TCP frame fallback | `slot_stride` | `slot_stride` | One slot image, layout in [Frame header and pixel layout](#frame-header-and-pixel-layout) |

The `slot_stride` used by kind 3 is the value negotiated in `welcome`. A record with a length outside its kind's cap is rejected before parsing. There is no compression and no encryption. Loopback TCP and the shared mapping are local trust boundaries, and the token protects the control channel as described in [docs/security.md](security.md).

## Handshake messages

The handshake runs once per control connection in this order:

```text
plugin                         mod
  |  hello (JSON, kind 1)  -->  |
  |  <--  welcome (JSON)        |
  |  [open and fstat mapping]   |
  |  ready (JSON)          -->  |
  |  <--  ready_ack (JSON)      |
  |  active link                |
```

The first record on a connection must be a kind 1 JSON `hello` within 5000 ms of accept. The mod validates the token, side and version range before doing anything else. A failed handshake sends one `error` record when possible and closes the TCP connection. It releases only that connection's socket and buffers. The listener, the rendezvous file and the frame mapping belong to the mod session and stay available for the next connection, and they are removed when the session ends or the mod stops. The handshake timeout applies to each of `hello`, `welcome`, `ready` and `ready_ack`: a peer that does not send the next record within 5000 ms receives `error` code `timeout` or is closed if the socket is already gone. A `hello` or `welcome` received after `ready_ack` is `protocol_error`. A `bye` during the handshake is an orderly disconnect, not an error.

### `hello`

Plugin to mod, first record.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `hello` | Message type |
| `token` | string | 32 lowercase hex characters | Session token from the rendezvous file |
| `side` | string | exactly `ultrakill` | Peer role marker |
| `protocol_min` | uint16 | 1 to 65535 | Lowest protocol version the plugin supports |
| `protocol_max` | uint16 | `protocol_min` to 65535 | Highest protocol version the plugin supports |
| `transport` | string | `shm` or `tcp` | Requested frame transport |
| `plugin` | string | 1 to 64 bytes | Plugin version for logs |
| `game` | string | 1 to 64 bytes | ULTRAKILL version for logs |
| `pid` | uint32 | 1 to 4294967295 | Plugin process id for logs |

The plugin requests `shm` by default on Linux and `tcp` when the shared mapping is unavailable or explicitly configured as the fallback. The mod accepts `shm` only if it created a valid mapping for this session. If it did not, the mod sends `error` code `transport_unavailable` and closes. The mod never silently downgrades, so `welcome.transport` is always the transport the plugin requested. The plugin may open a new connection and request `tcp` if its settings allow the fallback.

### `welcome`

Mod to plugin, reply to `hello`.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `welcome` | Message type |
| `side` | string | exactly `horizon` | Peer role marker |
| `protocol` | uint16 | inside both negotiated ranges | Chosen protocol version |
| `session` | string | 32 lowercase hex characters | Session identifier, must match the rendezvous file |
| `transport` | string | `shm` or `tcp` | Chosen frame transport |
| `frame` | object | descriptor below | Frame mapping or TCP frame parameters |
| `heartbeat_ms` | uint16 | 100 to 5000 | Interval between pings in milliseconds |
| `timeout_ms` | uint16 | `2 * heartbeat_ms` to 30000 | Silence timeout in milliseconds |
| `mod` | string | 1 to 64 bytes | Mod version for logs |

The `frame` object always contains these fields:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `slot_count` | uint8 | exactly 3 | Number of slots in the exchange mailbox |
| `slot_header_size` | uint16 | exactly 128 | Size of one slot's frame header in bytes |
| `slot_stride` | uint32 | 192 to 4194432, multiple of 64 | Bytes reserved for one slot image |
| `width_max` | uint16 | 1 to 1024 | Plane width, exact for every plane |
| `height_max` | uint16 | 1 to 1024 | Plane height, exact for every plane |
| `max_planes` | uint8 | 1 to 3 | Largest allowed plane count per frame |

When `transport` is `shm`, `frame` also contains these fields:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `file` | string | `frame-<session>.bin`, 1 to 64 bytes | Filename inside the session directory |
| `size` | uint64 | 128 + 3 * `slot_stride` | Exact mapping file size in bytes |
| `dev` | string | decimal uint64, 0 to 18446744073709551615, 1 to 20 digits | Linux `st_dev` of the frame file from the mod `fstat` |
| `ino` | string | decimal uint64, 0 to 18446744073709551615, 1 to 20 digits | Linux `st_ino` of the frame file from the mod `fstat` |

When `transport` is `tcp`, the `file`, `size`, `dev` and `ino` fields are absent. The `slot_stride` still sizes kind 3 records.

The `width_max` and `height_max` are the exact size of every plane in every frame of the session, and `max_planes` is the largest allowed `plane_count`. The mod chooses them inside the Horizon limits in [Horizon texture limits](#horizon-texture-limits), and the plugin downscales ULTRAKILL to exactly that size before writing a frame. The mod sets `max_planes` to 1 for the version 1 picture, or higher when it will carry optional auxiliary planes. A purpose 1 or 3 plane is `RGBA8` and has `width_max * height_max * 4` bytes. A purpose 2 plane is `R8`, its row stride is `align4(width_max)`, and it has `align4(width_max) * height_max` bytes. The maximum plane payload is the purpose 1 size, plus the purpose 2 size when `max_planes` is at least 2, plus the purpose 3 size when `max_planes` is at least 3. Here `align4(n)` is `(n + 3) & ~3`, and `align_up(n, m)` is the least multiple of `m` at least `n`. The maximum plane payload must not exceed 4194304 bytes. The mod computes `slot_stride = align_up(128 + max_plane_payload, 64)`, creates the segment with `128 + 3 * slot_stride` bytes before sending `welcome`, and the same formula bounds every slot. A change of the drawable size ends the session, and the next session negotiates new values.

### `ready`

Plugin to mod, after it has opened and validated the mapping.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `ready` | Message type |
| `session` | string | 32 lowercase hex characters | Session identifier, must match `welcome` |
| `transport` | string | `shm` or `tcp` | Transport being acknowledged |
| `mapping` | object | required when `shm`, absent when `tcp` | Observed identity of the mapped file |

The `mapping` object has these fields:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `dev` | string | decimal uint64, 0 to 18446744073709551615, 1 to 20 digits | Linux `st_dev` observed by the plugin `fstat` |
| `ino` | string | decimal uint64, 0 to 18446744073709551615, 1 to 20 digits | Linux `st_ino` observed by the plugin `fstat` |
| `size` | uint64 | 128 + 3 * `slot_stride` | Observed file size in bytes |

For `shm`, the plugin maps the whole file read-write with `MAP_SHARED`, applies `MADV_DONTDUMP`, and requests `mlock` with a warning if the memory limit refuses it [MMAP], [MADVISE], [MLOCK]. The mod does the same on its own mapping. The mod compares the values in `ready.mapping` with its own `fstat` of the open file and with the values it sent in `welcome`, and `mapping.size` must equal `welcome.frame.size`. Any difference, a replacement path, a symlink, a wrong mode or a wrong size produces `error` code `mapping_mismatch` and closes the connection. Two mount namespaces that resolve the path to different files therefore fail before the first frame instead of showing a frozen picture.

For `tcp`, `ready` has no `mapping` field and the link proceeds directly to `ready_ack`. A `mapping` field on a `tcp` ready is a protocol error.

### `ready_ack`

Mod to plugin, last handshake record.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `ready_ack` | Message type |
| `session` | string | 32 lowercase hex characters | Session identifier |

After `ready_ack`, both sides reset all sequence numbers, clear input, start the heartbeat timer and may send normal messages. The mod may send `world`, `switch`, `input`, `pointer` and `focus` immediately. The plugin may send `state` and `hud` once its game is ready.

### `ping` and `pong`

Either side may send a ping. Both sides send a ping every `heartbeat_ms` while the link is active and reply with a pong immediately. A ping record does not require or imply a switch of roles.

| Message | Field | Type | Range | Meaning |
| --- | --- | --- | --- | --- |
| `ping` | `t` | string | exactly `ping` | Message type |
| `ping` | `id` | uint32 | 0 to 4294967295 | Sender's ping identifier, incremented per ping |
| `ping` | `ts` | uint64 | 0 to 9007199254740991 | Sender's opaque monotonic millisecond timestamp |
| `pong` | `t` | string | exactly `pong` | Message type |
| `pong` | `id` | uint32 | copied from ping | Ping identifier |
| `pong` | `ts` | uint64 | 0 to 9007199254740991, copied from ping | Opaque timestamp, copied unchanged |

The sender computes round-trip time only with its own clock. The two processes never compare clock domains. The `id` wraps modulo 2^32, and a peer ignores a pong whose id is not the id of its latest unanswered ping. The `ts` is a monotonic millisecond value from the sender's own clock, such as process uptime, and is copied unchanged. If no valid record of any kind arrives for `timeout_ms`, the side treats the link as dead and closes it. Ping and pong messages do not carry game data.

### `error`

Either side may send an error. Errors on an established session are fatal for that session. A handshake error on a rejected connection closes only that connection.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `error` | Message type |
| `code` | string | one of the error codes | Machine-readable failure reason |
| `min` | uint16 | 1 to 65535, required when `code` is `unsupported_version`, absent otherwise | Sender's lowest supported protocol version |
| `max` | uint16 | `min` to 65535, required when `code` is `unsupported_version`, absent otherwise | Sender's highest supported protocol version |
| `message` | string | 0 to 256 bytes | Diagnostic text, never a token or game content |

An error on an established session ends that session. An error during handshake before `ready_ack`, including `auth_failed`, `busy` and `unsupported_version`, rejects only that connection and leaves any other session and the listener unchanged. The sender writes the record, flushes within 1000 ms, and closes the TCP connection. The receiver logs the code and message, closes the connection and performs the cleanup in [Error and disconnect handling](#error-and-disconnect-handling). A peer that receives an error must not send any further record on that connection.

### `bye`

Either side may send a `bye` before an orderly close.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `bye` | Message type |
| `reason` | string | 0 to 64 bytes | Short reason for logs, never game content |

A `bye` is not an error. The receiver closes the connection and performs the same cleanup as for a disconnect. No reply is required. After sending `bye` the sender closes the connection and does not reuse the session.

## Input messages

Input is logical, not raw device events. The mod reads Horizon's host input hooks with GLFW-style key names and sends actions, axes, look deltas and pointer state. The plugin injects the logical input through its virtual input devices. Raw scancodes, Horizon key names, Unity key enums and compositor events never appear on the wire.

The mod sends `input` snapshots while the link is active. It sends on change and at least every 100 ms while the player is focused and playing. It sends no `input` while a screen is open, while `focused` is false or while `playing` is false, and sends `input_reset` with `screen_open` or `focus_lost` instead. Play resumes with a fresh snapshot. The mod may coalesce pending snapshots, but it must accumulate `look` and `wheel` deltas into the next `input` message instead of dropping them. If an accumulated delta would exceed the per-message bound, the mod splits it across consecutive `input` messages. The plugin applies every accepted snapshot in `seq` order and adds each snapshot's `look` and `wheel` deltas exactly once. It takes the latest accepted `move` and `actions` as the current state and ignores a snapshot whose `seq` is not newer than the last one it applied.

### `input`

Mod to plugin.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `input` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, starts at 1, increments per message | Input sequence number |
| `move` | array | 2 floats, each -1 to 1 | `[strafe, forward]`, positive right and forward |
| `look` | array | 2 floats, finite, each -3600 to 3600 | `[yaw_delta_deg, pitch_delta_deg]` since the previous `input` |
| `wheel` | int32 | -2147483648 to 2147483647 | Signed wheel notches since the previous `input` |
| `actions` | array of strings | 0 to 32 unique entries | Currently held logical actions from the table below |

The action names are a closed set in version 1. An unknown action name is a protocol error. Every action omitted from `actions` is released in that snapshot.

| Group | Action names |
| --- | --- |
| Movement | `forward`, `back`, `left`, `right`, `jump`, `dash`, `slide`, `slam` |
| Weapons | `fire`, `alt_fire`, `weapon_next`, `weapon_prev`, `weapon_1`, `weapon_2`, `weapon_3`, `weapon_4`, `weapon_5` |
| Arms and interaction | `punch`, `hook`, `parry`, `interact` |

### `input_reset`

Mod to plugin, releases all virtual input immediately.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `input_reset` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, starts at 1, increments per reset | Reset sequence number |
| `reason` | string | one of the reset reasons | Why input is released |

Reset reasons: `focus_lost`, `screen_open`, `switch_to_steve`, `world_unload`, `link_ready`, `shutdown`. On receipt the plugin releases every virtual key, mouse button and axis, discards `wheel` and hides the pointer. The mod also sends `input_reset` before switching to Steve or closing the link. A new `input` snapshot after a reset is applied normally. The plugin must also release all virtual input on any link disconnect even if no `input_reset` arrived.

### `pointer`

Mod to plugin, cursor state for ULTRAKILL menus and terminals.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `pointer` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, starts at 1, increments per message | Pointer sequence number |
| `x` | float | 0 to 1 | Normalized horizontal position from the left edge |
| `y` | float | 0 to 1 | Normalized vertical position from the top edge |
| `visible` | bool | true or false | Whether the cursor is shown |
| `left` | bool | true or false | Left button held |
| `middle` | bool | true or false | Middle button held |
| `right` | bool | true or false | Right button held |

The plugin ignores a pointer message whose `seq` is not newer than the last one. Pointer coordinates are normalized independently of window size and GUI scale. When `visible` is false the plugin hides the cursor and does not inject pointer clicks.

### `focus`

Mod to plugin, window and play focus state.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `focus` | Message type |
| `focused` | bool | true or false | Horizon window has input focus |
| `playing` | bool | true or false | A world is loaded and the player is playing |

The mod sends `focus` on every change and once after `ready_ack`. If `focused` or `playing` becomes false, the plugin releases all virtual input and hides the pointer the same way as an `input_reset`. This replaces the upstream foreground-window check [UKP-HOW].

### `pause`

Either side, that side's pause state. The intent is one shared pause: pausing either game pauses both, and unpausing either resumes both.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `pause` | Message type |
| `paused` | bool | true or false | The sender's game is paused |

Each side sends `pause` when its own pause state changes and once after `ready_ack`, and applies a received state it did not cause. Applying never simulates a pause: on the ULTRAKILL side the plugin saves `Time.timeScale` and sets it to 0, which stops fixed updates so nothing moves or falls, and restores it on resume. The game's own pause menu is deliberately not used, because it opens a menu the player cannot click while real input is off. On the Minecraft side the mod can only record the state: the Horizon API reports and can cancel a pause, but offers no way to open the pause screen or send the key that would, so ULTRAKILL pausing cannot force Minecraft to pause *(unverified until the API grows one)*. Minecraft pausing always reaches ULTRAKILL.

## State and HUD messages

The plugin sends state and HUD snapshots to the mod. They are separate messages because pose updates are high frequency and HUD updates are lower frequency. The plugin never sends raw game frames on the control channel, and frames are carried only by the frame transport in [Frame transport](#frame-transport).

### `state`

Plugin to mod, V1 camera and pose snapshot.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `state` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, starts at 1, increments per state | State sequence number |
| `world_id` | uint32 | matches an open `world` id | World this pose belongs to |
| `mode` | string | `v1` or `steve` | Active switch mode |
| `pos` | array | 3 finite f64, each -30000000 to 30000000 | V1 camera position `[x, y, z]` in world blocks |
| `rot` | array | 3 finite floats, yaw inside -180 to 180, pitch inside -90 to 90, roll inside -180 to 180 | Camera orientation `[yaw, pitch, roll]` in degrees |
| `fov` | float | 1 to 179 | Vertical field of view in degrees |
| `feet` | array | 3 finite f64, each -30000000 to 30000000 | V1 feet position `[x, y, z]` in world blocks |
| `velocity` | array | 3 finite f64, each -10000 to 10000 | V1 velocity `[x, y, z]` in blocks per second |
| `on_ground` | bool | true or false | V1 ground contact flag |

The mod discards a state whose `world_id` is not the current open world. Within one world it applies only states with a newer `seq`. Yaw and roll are normalized to -180 to 180 and pitch to -90 to 90 before sending, and the receiver rejects a value outside those ranges. A `state` with mode `steve` still reports V1's pose so enemies and effects can follow the hidden game. The plugin sends `state` at up to 60 Hz and at least every 250 ms while a world is open.

### `hud`

Plugin to mod, current V1 HUD values for the Horizon overlay.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `hud` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, starts at 1, increments per HUD snapshot | HUD sequence number |
| `visible` | bool | true or false | Whether the overlay should draw |
| `health` | float | 0 to 1000000 | Current health |
| `max_health` | float | 0.001 to 1000000 | Maximum health |
| `stamina` | float | optional, 0 to 1 | Stamina fraction, absent when the plugin cannot report it |
| `hard_damage` | float | optional, 0 to 1000000 | Health points locked by hard damage, absent when the plugin cannot report it |
| `style` | object | descriptor below | Style meter state |
| `weapon` | object | descriptor below | Active weapon state |
| `arm` | string | 0 to 16 bytes | Active arm name for the overlay |
| `parry` | object | descriptor below | Parry warning state |
| `notice` | object | descriptor below | Short player notice |

The `style` object:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `rank` | string | 0 to 4 bytes | Style rank label, empty when none |
| `meter` | float | 0 to 1 | Current rank meter fill |
| `score` | uint32 | 0 to 4294967295 | Current style score |

The `weapon` object:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `slot` | uint8 | 1 to 5 | Weapon slot |
| `name` | string | 0 to 32 bytes | Weapon display name for logs and fallback |
| `variation` | uint8 | 0 to 255 | Weapon variation index |
| `alt` | bool | true or false | Alternate fire selected |
| `ammo` | int32 | -1 to 2147483647 | Current ammo, -1 when not applicable |
| `max_ammo` | int32 | -1 to 2147483647 | Maximum ammo, -1 when not applicable |

The `parry` object:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `warning` | bool | true or false | Parry warning indicator is active |
| `window_ms` | uint32 | 0 to 4294967295 | Remaining parry window in milliseconds |

The `notice` object:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `text` | string | 0 to 128 bytes | Display text, empty for no notice |
| `ttl_ms` | uint32 | 0 to 4294967295 | Remaining display time in milliseconds |

The mod draws the HUD in `gui_render_post` from the latest snapshot and checks `playing()` or the open screen first, as recorded in [docs/design.md](design.md#picture-path-on-horizon). The mod ignores a `hud` whose `seq` is not newer than the last one it accepted. The plugin sends `hud` on change and at least every 250 ms while a world is open and the link is active, with `visible = false` in Steve mode. The plugin never sends chat logs, clipboard text or game file contents in `notice.text`.

The mod does not mirror the style meter. ULTRAKILL draws its own style element, so `style` stays on the wire for other readers but the Minecraft HUD does not draw it.

`stamina` and `hard_damage` are optional extension fields. A reader that does not know them ignores them, an older plugin leaves them out, and their absence does not change the protocol version. When present they follow the ranges above: `stamina` is the fraction of the stamina resource and `hard_damage` is the health points the player cannot currently heal, so the HUD draws it as the locked part of the health bar.

### `effects`

Plugin to mod, version 2 only: the ULTRAKILL world objects to mirror into Minecraft's world. The plugin sends it at most every 100 ms while V1 mode is active and the link negotiated protocol 2. A version 1 session never carries it.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `effects` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, starts at 1, increments per snapshot | Effect sequence number |
| `world_id` | uint32 | matches an open `world` id | World these objects belong to |
| `items` | array | 0 to 4096 entries | Mirrored objects, ids unique within the message |

Each entry of `items`:

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `id` | uint32 | 1 to 4294967295 | Stable for the object's lifetime |
| `kind` | string | `nail`, `rocket`, `grenade`, `coin`, `harpoon`, `black_hole`, `gasoline`, `blood`, `explosion`, `muzzle_flash`, `beam` or `poison_cloud` | Object kind |
| `pos` | array | 3 finite f64, each -30000000 to 30000000 | Position `[x, y, z]` in world blocks |
| `rot` | array | 4 finite floats, each -1 to 1 | Rotation quaternion `[x, y, z, w]` |
| `vel` | array | 3 finite floats, each -10000 to 10000 | Velocity `[x, y, z]` in blocks per second |
| `scale` | float | 0.001 to 100 | Relative size |
| `ttl_ms` | uint32 | 0 to 300000 | Remaining lifetime in milliseconds, 0 when it persists until destroyed |
| `stuck` | bool | true or false | The object has come to rest, such as a nail in a wall or an oil stain |

The mod discards an `effects` message whose `world_id` is not the current world and applies only a newer `seq`. It draws moving entries at `pos + vel * elapsed` for at most 250 ms after arrival and draws stuck entries exactly at `pos`, so a nailed object holds its place. ULTRAKILL stays authoritative for the objects' motion and collision: its projectiles collide with the streamed Minecraft section colliders, and this message only reports the result. The kind set is closed, and a kind outside it is a protocol error.

`ttl_ms` is bounded by 300000, Minecraft's default item despawn of 6000 ticks at 20 ticks per second. It is a wire cap, not a lifetime: the sender's real remaining lifetime can be shorter, and 0 means the object persists.

`poison_cloud` is prep work and not verified in game. The intended rule is that a poison source spawns a cloud instead of giving V1 a poison status, while lingering poison deals its damage outright inside its radius the way lava does.

#### Binary effects record

The production path carries the same effects as record kind 4, not as the JSON message above. JSON repeats a field name per object and is capped at 16 KiB, which a few hundred effects already exceed. The JSON message stays defined for readers and fixtures.

The payload is a 16-byte header and then fixed 64-byte entries, all little-endian:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | `seq`, uint64 |
| 8 | 4 | `world_id`, uint32 |
| 12 | 4 | `count`, uint32, 1 to 4096 |
| 16 | 64 * count | entries |

Each entry:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | `id`, uint32 |
| 4 | 1 | `kind`, uint8, 1 nail, 2 rocket, 3 grenade, 4 coin, 5 harpoon, 6 black hole, 7 gasoline, 8 blood, 9 explosion, 10 muzzle flash, 11 beam, 12 poison cloud |
| 5 | 1 | flags, bit 0 stuck |
| 6 | 2 | `ttl_10ms`, uint16, remaining lifetime in tens of milliseconds |
| 8 | 8 | `x`, float64 |
| 16 | 8 | `y`, float64 |
| 24 | 8 | `z`, float64 |
| 32 | 4 | `rx`, float32 |
| 36 | 4 | `ry`, float32 |
| 40 | 4 | `rz`, float32 |
| 44 | 4 | `rw`, float32 |
| 48 | 4 | `vx`, float32 |
| 52 | 4 | `vy`, float32 |
| 56 | 4 | `vz`, float32 |
| 60 | 4 | `scale`, float32 |

The payload length must be exactly `16 + 64 * count`, every field follows the JSON ranges above, and ids are unique. An unknown kind or a duplicate id is `bad_message`; a wrong count or length is `bad_record`, and a payload over the size cap is `message_too_large`. `ttl_ms` loses at most 9 milliseconds.

## World messages

World messages carry Minecraft world metadata and block sections to the plugin. The mod assigns a new nonzero `world_id` for each loaded world, dimension or reload epoch. The plugin drops cached sections and ignores state from any other world id. All block section geometry is in the canonical world space, where section coordinates are block coordinates divided by 16 with floor rounding. A section covers 16 by 16 by 16 blocks. Its block origin is `(sx * 16, sy * 16, sz * 16)`. Cell order inside a section is `index = (local_y * 16 + local_z) * 16 + local_x` with `local_x`, `local_y` and `local_z` in 0 to 15.

### `world`

Mod to plugin, opens or replaces the current world.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `world` | Message type |
| `id` | uint32 | 1 to 4294967295 | New world id, never reused in this mod process |
| `dimension` | string | 1 to 64 bytes | Namespaced dimension id, for example `minecraft:overworld` |
| `min_y` | int32 | -4096 to 4096 | Lowest world block Y |
| `max_y` | int32 | `min_y` to 4096 | Highest world block Y |
| `at` | array | 3 finite f64, each -30000000 to 30000000 | Initial player position `[x, y, z]` in world blocks |

`world` replaces any previous world. The plugin clears its block cache and old world state before accepting sections for the new id. The mod sends `world` after `ready_ack` if a world is already open, and on every world load or dimension change. A `world` whose `id` equals the current id is a protocol error. After `world_close` the next world also gets an id that was never used, so 0 and every earlier id are skipped.

### `world_close`

Mod to plugin, closes the current world.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `world_close` | Message type |
| `id` | uint32 | current world id | World being closed |

The plugin drops the world id and all cached sections. The link itself stays open so the mod can send another `world` when the player loads one. A `world_close` for an id other than the current world is ignored.

### `player`

Mod to plugin, the Minecraft player's position, look and sky exposure.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `player` | Message type |
| `world_id` | uint32 | current world id | World this snapshot belongs to |
| `pos` | array | 3 finite f64, each -30000000 to 30000000 | Player position `[x, y, z]` in world blocks |
| `rot` | array | 2 finite floats, yaw inside -180 to 180, pitch inside -90 to 90 | Player orientation `[yaw, pitch]` in degrees |
| `sky_light` | float | 0 to 1 | Normalized sky light at the player |
| `block_light` | float | optional, 0 to 1 | Normalized block light at the player, absent when the sender cannot read it |
| `render_fps` | uint16 | optional, 1 to 1000 | Horizon's measured render rate in frames per second, used to pace ULTRAKILL |

The mod sends `player` on change and at least every 250 ms while a world is open. The plugin ignores a `player` for a world id other than the current one.

### `section_unload`

Mod to plugin, removes cached block sections that left the view or unloaded.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `section_unload` | Message type |
| `world_id` | uint32 | current world id | World the sections belong to |
| `sections` | array | 0 to 256 entries | Array of `[sx, sy, sz]` int32 section coordinates |

Each entry is a three-element array of int32 section coordinates. The plugin removes those sections from its cache and ignores entries for unknown sections. A `section_unload` for a different world id is ignored.

### `block_def`

Mod to plugin, describes a block id used by section payloads.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `block_def` | Message type |
| `id` | uint32 | 1 to 4294967295 | Block id, unique per world, 0 is reserved for air |
| `name` | string | 1 to 128 bytes | Namespaced block name |
| `solid` | bool | true or false | Whether the block collides |
| `shape` | string | `empty`, `cube`, `slab`, `stairs`, `fence`, or `custom` | Collision shape class |
| `boxes` | array | 0 to 16 entries, each 6 finite floats from 0 to 1 | Optional block-local collision boxes `[min_x, min_y, min_z, max_x, max_y, max_z]` |

The mod sends `block_def` before the first section that uses the block id. A repeated id must have identical fields, and a difference is `bad_message`. Block ids are scoped to the current world and are reset when a new world id opens.

Block id 0 is air. It is always known, is never sent in a `block_def` and may appear as a uniform block id or as a palette entry. A palette holds it at most once. An all-air section uses kind 0.

Each `boxes` entry has `min <= max` on every axis and lies inside the block. Boxes may overlap. When `boxes` is present the plugin uses it for collision and treats `shape` as a log hint. When it is absent the plugin maps `empty` to no collision, `slab` to the bottom half, and `cube`, `stairs` and `fence` to one full block. `custom` requires `boxes`, and a `custom` without it is `bad_message`. Stairs, fences and other complex blocks get their exact collision from `boxes`, not from the class.

### `section`

Mod to plugin, binary record with kind 2. The layout is little-endian.

| Offset | Size | Type | Field | Meaning |
| --- | --- | --- | --- | --- |
| 0 | 4 | uint32 | `world_id` | Current world id |
| 4 | 4 | int32 | `sx` | Section X coordinate |
| 8 | 4 | int32 | `sy` | Section Y coordinate |
| 12 | 4 | int32 | `sz` | Section Z coordinate |
| 16 | 1 | uint8 | `kind` | 0 empty, 1 uniform, 2 palette |
| 17 | 1 | uint8 | `flags` | Must be 0 in version 1 |
| 18 | 2 | uint16 | `reserved` | Must be 0 in version 1 |

The remainder depends on `kind`:

* `kind = 0` (empty): no more bytes. The section has only air. Total length 20 bytes.
* `kind = 1` (uniform): an additional `block_id` at offset 20 as uint32, where 0 is air. Total length 24 bytes. Every block in the section has that id.
* `kind = 2` (palette): at offset 20 a `palette_count` uint16 in the range 1 to 256, at offset 22 a reserved uint16 that must be 0, then `palette_count` uint32 block ids starting at offset 24, then 4096 uint16 cell indices. Palette entries are unique within the section and at most one is 0 for air. Each cell index is less than `palette_count` and selects a palette block id. The cell order is the index formula above. Total length is `24 + 4 * palette_count + 8192` bytes.

All section coordinates must floor-divide into the open world's `min_y` and `max_y` section range: `floor_div(min_y, 16) <= sy <= floor_div(max_y, 16)`, with floor division rounding toward negative infinity. X and Z are unbounded int32. A section for a different world id, an unknown block id, a bad palette, a nonzero reserved field or a length that does not match the kind is a fatal `bad_message` error. A wrong world id is fatal for a binary section because it would otherwise enter the block cache with the wrong geometry, while JSON world references that cross in flight are ignored. Whether to keep upstream's exact section encoding is no longer open: version 1 uses this layout instead of the upstream shape and fluid format [UKP-HOW].

## Switch messages

The mod owns the F7 V1/Steve switch and the link fallback state. The plugin never initiates a mode change. The mod sends `switch` to request a mode, and the plugin acknowledges the mode it actually applied.

### `switch`

Mod to plugin.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `switch` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, starts at 1, increments per request | Switch request sequence number |
| `v1` | bool | true or false | True for V1 mode, false for Steve mode |
| `reason` | string | `link_ready`, `toggle`, or `fallback` | Why the mod requested the mode |

The plugin applies the requested mode and replies with `switch_ack`. It sends `state` and `hud` whenever a world is open in either mode, with `state.mode` and `hud.visible` reporting the active mode and whether the overlay should draw. When the requested mode is Steve, the plugin stops V1 input injection and sets `hud.visible` to false, and the mod releases Horizon input capture and uses its own camera. The initial mode after a handshake is Steve until the mod sends `switch` with `v1 = true`. A `state` message in Steve mode still carries V1's pose so enemies and effects can follow the hidden game.

### `switch_ack`

Plugin to mod.

| Field | Type | Range | Meaning |
| --- | --- | --- | --- |
| `t` | string | exactly `switch_ack` | Message type |
| `seq` | uint64 | 1 to 9007199254740991, copied from `switch` | Request sequence number |
| `v1` | bool | true or false | Mode the plugin actually applied |
| `ok` | bool | true or false | Whether the request succeeded |
| `error` | string | 0 to 128 bytes | Error detail, required when `ok` is false and absent when `ok` is true |

A failed switch acknowledges `ok = false` with `v1 = false` and the mode the plugin actually remains in, which must always be Steve on failure. The mod then stays or falls back to Steve, logs the error and does not capture V1 input. A `switch_ack` whose `seq` does not match the latest request is ignored as stale.

The mod sends at most one `switch` request at a time. It keeps the request `seq` and sends no further `switch` until it receives the matching `switch_ack` or the 1000 ms acknowledgement timeout expires. On timeout it treats the request as failed, sends `input_reset` with reason `switch_to_steve`, logs and stays in Steve. A `switch_ack` that arrives after the timeout or does not match the outstanding request is ignored. With one request in flight, the stale rule never discards a failure ack.

## Frame transport

Frames travel by one of two transports chosen in `hello` and confirmed in `welcome`: `shm` on Linux by default, or `tcp` as a fallback. Both use the same frame header and pixel layout in [Frame header and pixel layout](#frame-header-and-pixel-layout).

### Shared mapping

The mod creates one fixed-size file for the session, `frame-<session>.bin`, in the private runtime directory with mode `0600`. It opens the file with `O_NOFOLLOW`, checks `fstat` ownership, mode, regular-file type and size, maps the whole file read-write with `MAP_SHARED`, applies `MADV_DONTDUMP`, and requests `mlock` [OPEN], [MMAP], [MADVISE], [MLOCK]. The plugin opens the same file under `Z:\dev\shm\ukmc-<uid>\frame-<session>.bin`, repeats the checks, maps the same size, and exchanges `dev`, `ino` and `size` in `ready` and `welcome`. The mapping size is fixed for the session and must never be truncated while either side has it mapped because a write past the end of a mapped file raises `SIGBUS` [MMAP].

Both sides validate the segment header once after mapping and before trusting the mailbox: magic `UKMCSEG1`, `version = 1`, `header_size = 64`, `endian_marker = 0x01020304`, `layout_version = 1`, `slot_count = 3`, `slot_header_size = 128`, `slot_stride` equal to the value from `welcome`, `segment_size` equal to the mapped file size and to `128 + 3 * slot_stride`, `session_id` equal to the session and `reserved = 0`. Bytes 68 to 127 must be zero. `version` is the segment format version and `layout_version` is the slot and plane layout version, and both are 1 in protocol version 1. Any mismatch is `frame_invalid`.

The segment header is 64 bytes at offset 0:

| Offset | Size | Type | Field | Value or meaning |
| --- | --- | --- | --- | --- |
| 0 | 8 | bytes | `magic` | ASCII `UKMCSEG1` |
| 8 | 2 | uint16 | `version` | 1 |
| 10 | 2 | uint16 | `header_size` | 64 |
| 12 | 4 | uint32 | `endian_marker` | `0x01020304` stored little-endian as bytes `04 03 02 01` |
| 16 | 4 | uint32 | `layout_version` | 1 |
| 20 | 4 | uint32 | `slot_count` | 3 |
| 24 | 4 | uint32 | `slot_header_size` | 128 |
| 28 | 4 | uint32 | `slot_stride` | Negotiated slot image size, multiple of 64 |
| 32 | 8 | uint64 | `segment_size` | 128 + 3 * `slot_stride` |
| 40 | 16 | bytes | `session_id` | The 32 session hex characters decoded in pairs, first pair to byte 0, first nibble as the high half |
| 56 | 8 | uint64 | `reserved` | Must be 0 |

At offset 64 is the 32-bit `mailbox` atomic word. Offsets 68 to 127 are reserved zero bytes so that slot 0 starts at offset 128 aligned to 64 bytes. Slots are at `slot_base(i) = 128 + i * slot_stride` for `i` in 0, 1, 2.

The mailbox word layout is:

| Bits | Width | Field | Meaning |
| --- | --- | --- | --- |
| 0 to 1 | 2 | `front` | Slot the consumer last took, 0 to 2 |
| 2 to 3 | 2 | `back` | Slot the producer last published, 0 to 2 |
| 4 | 1 | `NEW` | 1 when `back` holds a frame the consumer has not taken |
| 5 to 31 | 27 | `reserved` | Must be 0 |

A `front` or `back` value of 3 is invalid and the reader rejects it with `frame_invalid`. The producer writes the reserved bits as zero. The consumer rejects a mailbox word with nonzero reserved bits as `frame_invalid`. The initial value is `front = 0`, `back = 0`, `NEW = 0`. All access uses aligned 32-bit address-free atomics on offset 64.

Producer algorithm:

1. Load the mailbox with acquire ordering. Choose a free slot that is neither `front` nor `back`. If `front == back`, choose `(front + 1) % 3`. The third slot is always free under this rule.
2. Write the complete slot header and all planes into the chosen slot. Assign the next `frame_id` before writing the header. The id increases for each captured frame, not each transmitted one, so a coalesced or skipped frame leaves a legal gap. Do not write beyond `slot_stride`. Pad unused bytes in the slot with zero when convenient, but the receiver validates only the header and declared planes.
3. Form a new mailbox word with the current `front`, `back = chosen slot`, `NEW = 1` and reserved bits zero. Publish it with compare-and-swap and release ordering. If the compare-and-swap fails because the consumer changed `front`, retry the publish with the same chosen slot and the new `front`. The chosen slot remains free because consumers only move `front` to the current `back`.

Consumer algorithm:

1. Load the mailbox with acquire ordering. If `NEW == 0`, keep the last uploaded texture and try again on the next tick.
2. Choose `slot = back`. Form a new mailbox word with `front = slot`, `back = slot`, `NEW = 0` and reserved bits zero. Publish it with compare-and-swap and acquire-release ordering. If the compare-and-swap fails, retry from step 1.
3. Validate the slot header at `slot_base(slot)` and every declared plane, then copy or upload the color plane. The producer never overwrites `front`, so the consumer can read the slot after the mailbox update without holding a lock.

A frame with `frame_id` not greater than the last accepted frame id is stale and discarded. Newest frame wins. If the slot header, plane descriptor or plane layout fails validation, the mod sends `frame_invalid` and ends the session. A slow consumer skips intermediate frames instead of blocking the producer. The producer must not write to `slot_stride` beyond the negotiated value, and the consumer must validate the whole header and every plane before uploading.

### TCP frame fallback

For `transport = tcp`, the producer sends kind 3 records on the control connection. The payload of a kind 3 record is exactly `slot_stride` bytes and has the same layout as one slot image at `slot_base(0)`, starting with the 128-byte frame header. There is no mailbox in TCP mode and the segment header is not sent. The receiver validates the slot with the same rules and uploads its color plane. The producer keeps at most one unsent frame record, coalesces to the newest frame, and writes pending control records before the next frame record. The receiver ignores a frame with a `frame_id` not greater than the last accepted frame id. The TCP fallback is for environments where the shared mapping cannot be used. It is slower and does not have a separate backpressure path, so version 1 does not require it for normal Linux operation.

## Frame header and pixel layout

Every slot starts with a 128-byte frame header. Offsets in the header are relative to the start of the slot, not to the start of the segment or file. All fields are little-endian.

Frame header base:

| Offset | Size | Type | Field | Value or meaning |
| --- | --- | --- | --- | --- |
| 0 | 8 | bytes | `magic` | ASCII `UKMCFR01` |
| 8 | 2 | uint16 | `version` | 1 |
| 10 | 2 | uint16 | `header_size` | 128 |
| 12 | 1 | uint8 | `plane_count` | 1 to `max_planes` |
| 13 | 1 | uint8 | `flags` | Must be 0 in version 1 |
| 14 | 2 | uint16 | `reserved` | Must be 0 |
| 16 | 8 | uint64 | `frame_id` | Producer frame counter. Starts at 1, strictly increases per captured frame and may have gaps when frames are coalesced or skipped |
| 24 | 8 | uint64 | `reserved2` | Must be 0 |
| 32 | 96 | array | `planes` | Three 32-byte plane descriptors |

Plane descriptor, repeated three times starting at offset 32, 64 and 96. Descriptors at index `plane_count` and above must be all zero on write and are rejected if nonzero.

| Offset | Size | Type | Field | Meaning |
| --- | --- | --- | --- | --- |
| 0 | 4 | uint32 | `offset` | Byte offset from slot start, at least 128, multiple of 4 |
| 4 | 4 | uint32 | `byte_length` | Exact plane byte length, equals `stride * height` |
| 8 | 4 | uint32 | `width` | Plane width in pixels, exactly `width_max` |
| 12 | 4 | uint32 | `height` | Plane height in pixels, exactly `height_max` |
| 16 | 4 | uint32 | `stride` | Bytes per row, exactly `align4(width * bytes_per_pixel)` |
| 20 | 1 | uint8 | `format` | Format code from the table below |
| 21 | 1 | uint8 | `origin` | `0` top-left row order, `1` bottom-left row order |
| 22 | 1 | uint8 | `color_space` | `0` sRGB, the only value in version 1. `1` linear is reserved |
| 23 | 1 | uint8 | `purpose` | `1` scene color, `2` stain mask, `3` oil layer |
| 24 | 4 | uint32 | `flags` | Bit 0 premultiplied alpha, other bits must be 0 |
| 28 | 4 | uint32 | `reserved` | Must be 0 |

Format codes:

| Code | Name | Bytes per pixel | Valid purposes | Meaning |
| --- | --- | --- | --- | --- |
| 1 | `RGBA8` | 4 | 1, 3 | Unsigned normalized red, green, blue, alpha bytes in that order |
| 2 | `R8` | 1 | 2 | Unsigned normalized single-channel mask byte |

The scene color plane with purpose 1 is required and must use `RGBA8`. A frame has at most one plane of each purpose and at most `max_planes` planes. Optional purpose 2 uses `R8` and purpose 3 uses `RGBA8`. The purpose names follow the upstream picture planes [UKP-HOW]. Version 1 validates all declared planes, but the mod uploads and draws only the purpose 1 color plane. Auxiliary planes still count toward the total frame cap and are not uploaded as Horizon textures in version 1. The `flags` bit 0 is valid only for `RGBA8`. Every plane is exactly `width_max` by `height_max`, and `color_space` must be 0 in version 1. The receiver rejects a `plane_count` above `max_planes`, duplicate purposes, a missing color plane, an unknown format, purpose, origin or color space, a nonzero reserved field, an unsupported flags bit, an offset below 128, an offset not divisible by 4, an offset plus `byte_length` that overflows uint32 or exceeds `slot_stride`, overlapping planes, `width` or `height` that differs from the negotiated size or exceeds 1024, a stride not equal to `align4(width * bytes_per_pixel)`, `byte_length` not equal to `stride * height`, or a plane byte length above 4194304 bytes. The sum of all plane lengths must be at most 4194304 bytes. That sum cap is a version 1 wire bound chosen to stay inside the Horizon per-mod texture budget. Only purpose 1 is uploaded, so the platform limit applies to it alone.

Pixel bytes are packed row by row. For `RGBA8`, each pixel is four bytes `R, G, B, A` with straight alpha when flags bit 0 is zero and premultiplied alpha when it is one. For `R8`, each pixel is one byte. Row 0 is the top row when `origin = 0` and the bottom row when `origin = 1`. `stride` is `align4(width * bytes_per_pixel)`, so an `R8` row whose width is not a multiple of 4 has up to three padding bytes, which are ignored. The mod converts the declared origin and stride into the packed top-down RGBA buffer passed to Horizon's dynamic texture API. Whether Horizon's dynamic texture upload expects straight or premultiplied alpha is not stated in the pinned API docs *(unverified)*. Version 1 producers send straight alpha with flags bit 0 clear, and the implementation must check the blend result in a probe before using the premultiplied flag. Upstream's picture planes are premultiplied [UKP-HOW], so the plugin converts them before sending. The producer writes the complete slot before publishing it, and the receiver does not trust any field until the mailbox or record framing proves the slot is complete.

## Horizon texture limits

The scene color plane is sized for Horizon's dynamic texture API. These limits are measured and documented in [docs/horizon.md](horizon.md#dynamic-textures-and-limits) from the pinned API [HORIZON-API] and modding guide [HORIZON-MOD].

| Limit or rule | Value | Effect on version 1 |
| --- | --- | --- |
| Longest texture side | 1024 pixels | `width_max` and `height_max` are at most 1024, and every plane dimension is at most 1024 |
| Per-mod texture pixel budget | 4194304 bytes (4 MiB) | The color plane is at most 4194304 bytes, and the mod must check `dynamic_texture_budget` before upload |
| Dynamic image count | 1024 images | The frame uses one dynamic texture, so one image slot is needed for the picture |
| Page slot limit | 528 strips of 1x1024 fill a half-page | The mod keeps one full-window texture and does not split the picture into many small images |
| Texture updates | Need `&mut dyn ClientHost` | Create, update and free happen in `client_tick_post`, not in a draw hook |
| Draw path | `DrawContext::sprite` reads an existing texture | Draw hooks only draw the texture created earlier |

A 1024x576 RGBA frame is 2359296 bytes and fits in one dynamic texture. A 1024x1024 RGBA frame is exactly 4194304 bytes and fills the per-mod pixel budget, leaving no room for any other dynamic texture. A 1920x1080 RGBA frame is 8294400 bytes, above the budget and above the 1024 side limit, so the plugin must downscale before sending. The mod negotiates `width_max` and `height_max` that fit its actual drawable and leaves room for HUD textures, for example 1024x576 for a 16:9 window. A frame whose plane size differs from the negotiated size, whose side is above 1024 pixels or whose color plane is above 4194304 bytes is rejected with `frame_invalid` and never uploaded.

If Horizon refuses a texture create or upload because of the budget, image count or page slot limit, the mod logs the refusal with the budget numbers and sends `error` code `display_failed`. It does not silently draw a stale frame as if the upload succeeded.

## Error and disconnect handling

Errors are fail-closed. A malformed record, wrong magic, wrong version, reserved-bit violation, out-of-range field, unknown message, unknown enum value, bad frame header, wrong mapping identity, failed authentication, wrong transport or timer expiry ends the session, except a handshake error on a rejected connection which closes only that connection. The failing side sends `error` with the matching code when the connection still permits it, flushes for at most 1000 ms, then closes. The receiving side closes on `error` and does not reply.

Error codes:

| Code | Meaning |
| --- | --- |
| `auth_failed` | Token missing, malformed or wrong |
| `unsupported_version` | No protocol version falls inside both ranges |
| `transport_unavailable` | Requested transport is not available for this session |
| `mapping_mismatch` | Frame file identity, size, type, mode or ownership did not match |
| `handshake_failed` | Handshake record was missing, out of order or had a wrong side, session or transport |
| `busy` | A session is already active on this listener |
| `unknown_message` | JSON `t` value is not defined in the chosen protocol version |
| `bad_message` | JSON or binary section field is missing, malformed, duplicated or out of range |
| `message_too_large` | Record length exceeds the cap for its kind or a string or array bound |
| `bad_record` | TCP record magic, flags, reserved bits or kind is invalid, or the length is below the kind's minimum |
| `frame_invalid` | Frame segment header, slot header, plane descriptor or plane layout is invalid |
| `display_failed` | Horizon refused the dynamic texture create or update |
| `timeout` | Handshake or heartbeat silence timeout expired |
| `protocol_error` | Unspecified protocol violation |
| `internal_error` | Local failure that ends the session |
| `shutting_down` | This side is stopping cleanly |

On any session end, graceful or not:

* The mod releases Horizon input capture and returns to Steve mode if V1 was active. It sends `input_reset` first when the connection is still writable.
* The mod clears the frame overlay, frees the frame dynamic texture in `client_tick_post` or the next host hook that has `&mut ClientHost`, and stops reading the old slot. It does not keep drawing a stale frame after the link is gone.
* The plugin releases every virtual key, mouse button and axis, hides the pointer and stops the capture writer. It never leaves a held action in ULTRAKILL.
* The mod owns the session files. A handshake rejection on one connection leaves the listener, rendezvous file and frame mapping in place for the next attempt. When an established session ends, or after a `bye`, the mod closes the connection, unlinks the frame file and rendezvous file, and creates a new session id, token and files. It keeps the directory lock for the process lifetime. On shutdown it unlinks the files and releases the lock. After a crash the next mod process cleans the stale files under the lock before trusting them.
* The plugin logs one diagnostic with the error code or close reason, never the token, and retries discovery every 1 to 5 seconds. A retry after a handshake rejection uses the same rendezvous file. A retry after an established session re-reads the new file. A `busy` rejection is retried with backoff and is normal while a crashed link times out. The plugin never reuses a stale mapping from a previous session.

Heartbeat silence of `timeout_ms` closes the link even if the TCP socket appears open. A peer that cannot send or receive a ping or pong within the timeout is gone. A TCP close without `bye` or `error` is treated as a disconnect and follows the same cleanup. The mod keeps the listener available for a new session after cleanup, with a new rendezvous file and session values.

## Constants

These constants are fixed in protocol version 1. Changing any of them requires a new protocol version.

| Constant | Value |
| --- | --- |
| Protocol version | 1 |
| TCP record header size | 12 |
| TCP record magic | `UKMC` |
| JSON record kind | 1 |
| Section record kind | 2 |
| Frame record kind | 3 |
| Maximum JSON record payload | 16384 bytes |
| Maximum section record payload | 9240 bytes |
| Segment header size | 64 |
| Segment magic | `UKMCSEG1` |
| Endian marker | `0x01020304` little-endian |
| Mailbox offset | 64 |
| Slot 0 offset | 128 |
| Slot count | 3 |
| Slot header size | 128 |
| Frame magic | `UKMCFR01` |
| Maximum plane bytes | 4194304 |
| Maximum total plane bytes per frame | 4194304 |
| Maximum slot stride | 4194432 |
| Maximum segment size | 12583424 |
| Maximum plane dimension | 1024 |
| Maximum plane count | 3 |
| Section cells | 4096 |
| Section palette maximum | 256 |
| Maximum action names per input | 32 |
| Maximum JSON object depth | 4 |
| Input snapshot interval | 100 ms |
| State rate | 60 Hz |
| State keepalive | 250 ms |
| HUD keepalive | 250 ms |
| Player keepalive | 250 ms |
| Switch acknowledgement timeout | 1000 ms |
| Rendezvous retry delay | 1000 ms |
| Plugin reconnect backoff | 1 to 5 s |
| Mailbox word size | 4 |
| Minimum slot stride | 192 |
| Maximum collision boxes per block | 16 |
| Handshake timeout | 5000 ms |
| Default heartbeat interval | 1000 ms |
| Heartbeat range | 100 to 5000 ms |
| Default silence timeout | 3000 ms |
| Silence timeout range | 2 * heartbeat to 30000 ms |
| Error flush timeout | 1000 ms |

## Verification

What is proven today:

* The dynamic texture limits in [Horizon texture limits](#horizon-texture-limits) were measured on Linux on 2026-12-15: longest side 1024, 4 MiB per-mod pixel budget, image count and page slot limit, and update cost. The probe source is `probes/native-runtime/src/texture.rs` and the results are in [docs/horizon.md](horizon.md#dynamic-textures-and-limits).
* A file-backed mapping on `/dev/shm` is visible to the native Linux process and the ULTRAKILL plugin inside Proton. The live mount check and capture probe are in [docs/linux.md](linux.md) and `probes/ultrakill-plugin/frame/`.
* The controls in [docs/security.md](security.md) were checked on 2026-12-15 by `probes/ultrakill-plugin/frame/security_checks.py`: tmpfs backing, `0700`/`0600` permissions, `O_NOFOLLOW`, path replacement detection, `MADV_DONTDUMP`, `mlock`, `SIGBUS` on truncation, strict header validation and the token handshake model. The three-slot mailbox and its atomics are not among them: no two-process stress probe has run, and [docs/security.md](security.md) records that as unproven.
* The frame probe and the security checks use a pre-version-1 format: magic `UKMCFRM1`, a 108-byte header, a footer and `origin = 0` for bottom-up rows in `probes/ultrakill-plugin/frame/`. The version 1 format here is magic `UKMCFR01`, a 128-byte header, no footer and `origin = 0` for top-left rows. The probe proves that a file in `/dev/shm` is visible across the Proton boundary, not that a version 1 frame parses. The implementation must update the probe or add a fixture before claiming version 1 frame conformance.
* This document is checked by `python3 tools/ci/check_docs.py --strict` for the SPDX line, heading shape, Index, README link, relative links and citation keys. `tests/test_protocol_doc.py` additionally checks that the required sections and message headings exist, that every H2 has an Index entry, that the error code table matches the errors, that the binary header and segment tables have contiguous offsets that match their declared sizes, that air is block id 0, that a version mismatch carries a structured range, that one switch is in flight, that frame ids may have gaps, that the slot stride minimum follows the formula and that world positions are f64.
* The Rust and C# protocol types under `protocol/` pass against the same shared fixtures, generated by `protocol/fixtures/generate.py` from this document: every JSON control message, the binary block section, TCP record framing and its per-kind caps, the rendezvous file, version negotiation, the segment header and prefix, the mailbox and frame slot validation. Valid cases round-trip and malformed cases are rejected with the documented error code. The version fixtures pick the highest common version and refuse disjoint ranges, and the record fixtures reject an oversized JSON record before parsing it. The commands are in `protocol/README.md`.
* The fake peers in `tools/fake_peers/` run the handshake, the whole control message set and the frame path as two processes without either game. The scenarios cover the shared mailbox, the TCP frame fallback, newest-frame coalescing, all three plane purposes, frame id gaps, a bad token followed by a good connection, a disjoint version range, a mismatched mapping identity, malformed records and handshake faults. They validate the segment header, the slot header, the plane descriptors, the binary sections and the generated pixels. Their wire helpers also agree with every shared fixture case, and the session token is checked to never appear in peer logs. The mailbox word is updated under an advisory lock because Python has no atomic compare-and-swap, so this proves the mailbox state machine and layouts, not the lock-free atomics. The command is `python3 tools/fake_peers/run_link_tests.py`.

What is not built yet:

* No production link loop exists in the Rust mod or the C# plugin. They do not open a socket or map a frame file yet. The fake peers prove the contract, not the shipped halves.
* The Windows named-section discovery path and any gameplay messages beyond the version 1 core are not fixed by this document.
