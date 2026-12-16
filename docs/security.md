<!-- SPDX-License-Identifier: MIT -->
# Security

## Index

* [Threat model](#threat-model)
* [Trust boundaries](#trust-boundaries)
* [Compared with upstream and Horizon](#compared-with-upstream-and-horizon)
* [Controls and evidence](#controls-and-evidence)
* [What is not proven yet](#what-is-not-proven-yet)
* [Verdict](#verdict)

Security audit of the frame transport between the ULTRAKILL plugin and the Horizon mod. It covers what can be proven before the transport code exists: the platform behaviour, the design requirements and the evidence from `probes/ultrakill-plugin/frame/security_checks.py`.

## Threat model

Assets are the player's machine and data, the integrity of the picture and control data, and the storage device.

Adversaries and hazards:

1. **Another local user or sandbox.** It must not read frames, inject frames or drive the control channel. This is the boundary the file permissions and the token protect.
2. **A malicious or buggy peer process of the same user.** It is not isolated, because one user can already ptrace, read `/proc/<pid>/mem` and modify files. The protocol still validates its data so that a bug cannot become memory corruption or an out-of-bounds access.
3. **Network attackers.** None. Both channels are loopback only.
4. **Accidental corruption.** Stale files, a crashed peer, a truncated file, a partial write, or two mount namespaces resolving one path to different files.
5. **Device wear.** Disk writeback, core dumps and swap.

Out of scope: root, same-user malware, and a compromised game or mod process. Native Horizon mods run unsandboxed with the player's rights [HORIZON-TRUST], so the transport cannot defend the machine from the mod itself.

## Trust boundaries

* The Horizon mod and the ULTRAKILL plugin run as the same user on the same machine.
* The frame file is the only shared object. Its directory and its mode are the boundary against other users.
* The control channel is loopback TCP, reachable by every local process, so it carries its own authentication.
* The Proton container is not a security boundary between the game and the host user. It shares the host `/dev/shm` and home with the session (see [docs/linux.md](linux.md)).
* Wine is not a security boundary inside the container.

## Compared with upstream and Horizon

| Design | Backing | Native Linux to Proton | Peer authentication | Torn-frame handling |
| --- | --- | --- | --- | --- |
| Upstream UKPassthrough [UKP] | Win32 named mapping, pagefile-backed on Windows [MS-FILEMAP] | Only when both games share one Wine prefix (issue 49) | None, the mapping name is per prefix | Per-slot seqlock, copy, then recheck |
| Horizon agent control [HORIZON] | Unix socket, or localhost TCP with a token | Not a mod API | Token where TCP is used | Not applicable |
| This design | Ordinary file on tmpfs plus loopback TCP control | Yes, verified in the running Wine process | 128-bit token from a 0600 file | Three-slot exchange mailbox |

Upstream is not insecure in its own model. It relies on the Wine object namespace being private to the prefix. It does not cross the native boundary, and it has no peer authentication because the namespace was the boundary. Our mapping is a normal file that other local processes could open if the permissions were loose, and our control port is visible to every local process, so both need explicit controls.

## Controls and evidence

The runnable checks are in [probes/ultrakill-plugin/frame/security_checks.py](../probes/ultrakill-plugin/frame/security_checks.py). They ran on 2026-12-15:

```text
tmpfs backing              PASS  f_type=0x1021994 tmpfs
private permissions        PASS  dir=0700 file=0600
symlink refused            PASS  O_NOFOLLOW refused a symlink with ELOOP
path replacement detected  PASS  st_ino 13097 -> 13098, a handshake would reject the swap
mlock and MADV_DONTDUMP    PASS  MADV_DONTDUMP=dd, mlock=lo, rlimit=8388608
SIGBUS on truncation       PASS  write past EOF died with SIGBUS
strict header validation   PASS  accepted 1024x576, rejected huge width, huge height, short pixels, bad footer, bad version
token handshake            PASS  bound 127.0.0.1, wrong token DENY, right token OK
```

| Control | Why | Class | Status |
| --- | --- | --- | --- |
| Private directory 0700 and file 0600 | Other local users must not open the mapping | CWE-732 | Proven by mode check |
| `O_NOFOLLOW` on open | A planted symlink must not redirect the mapping | CWE-59 | Proven, ELOOP |
| `fstat` owner, mode, regular file, size | The path must not resolve to something else | CWE-367 | Required in the implementation |
| Exchange `st_dev`, `st_ino`, size over the authenticated channel | Two mount namespaces can show one path as different files | CWE-367 | Identity change proven, handshake is design |
| Validate magic, version, width, height, format, exact length, and the 4 MiB budget | The peer's metadata drives reads and uploads | CWE-190, CWE-125, CWE-787 | Proven on five malformed headers in the pre-v1 probe layout, version 1 parser pending |
| Fixed mapping size, never truncate while mapped | A write past EOF raises SIGBUS [MMAP] | Resource lifetime | Proven |
| Three-slot exchange mailbox with address-free atomics | No torn frame and no pointer in shared memory | CWE-362 | State machine run by two-process fake peers, atomics unproven |
| Token authentication, `127.0.0.1` bind, length caps, timeouts | Loopback TCP is open to every local process | CWE-306, CWE-400 | Handshake model proven, implementation pending |
| `MADV_DONTDUMP` and `mlock` when allowed | Keep the mapping out of core dumps and swap [MADVISE], [MLOCK] | CWE-770 | Proven, both flags visible in smaps |
| Verify the backing is tmpfs, refuse a disk path | Frames must not cause SSD writeback | CWE-668 | Proven `TMPFS_MAGIC`, enforcement pending |
| Lock file, stale cleanup, unlink on exit | A leftover mapping must not be reused or trusted | CWE-377 | Design |
| Log no token, frame content, clipboard or chat text | Logs outlive the session | CWE-532 | Design |
| Fail closed on any mismatch | A wrong guess must stop the link, not degrade it | CWE-636 | Design |

`open(2)` documents `O_NOFOLLOW` and `O_CLOEXEC` [OPEN]. `mmap(2)` documents SIGBUS for a mapped region beyond the end of the file [MMAP]. The weakness classes are the MITRE entries [CWE].

## What is not proven yet

* The mod and plugin implementation does not exist. Every row marked design is a requirement, not a result.
* No fuzzing of the shared-memory parser. The Rust consumer should get a `cargo-fuzz` target and the C# producer a corpus of malformed frames.
* The frame probe and `security_checks.py` use a pre-version-1 header layout (`UKMCFRM1`, 108 bytes, footer, bottom-up row origin 0). The version 1 layout in [docs/protocol.md](protocol.md) is not parsed or fuzzed by code yet.
* The three-slot exchange mailbox and its atomics have no two-process stress probe. The fake peers in `tools/fake_peers/` exercise the mailbox state machine across two processes, but they serialize the mailbox word with an advisory lock instead of the atomic compare-and-swap, so the lock-free path stays unproven. The evidence covers the shared file mapping and the pre-version-1 header, not the atomics.
* No penetration test of the control channel beyond the token model.
* The Windows path is untested. There the mapping is a named pagefile-backed section [MS-FILEMAP] and the token story differs.
* The multi-plane frame and the 4 MiB Horizon budget are not exercised.
* `mlock` succeeds for a 2 MiB mapping with an 8 MiB limit. Larger frames or extra planes will exceed it, so the design must warn or require a raised limit instead of silently swapping.
* `MADV_DONTDUMP` covers the mapping, not heap copies of a frame inside the plugin.

## Verdict

For what can be proven now, the design is better than upstream on the Linux boundary, peer authentication and path identity. Its torn-frame handling is designed to be better but is not yet proven, and it is equal in the same-user trust model. It is not a finished implementation, and any stronger claim than the probe results would be unproven.
