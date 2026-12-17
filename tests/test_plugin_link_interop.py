# SPDX-License-Identifier: MIT
"""Run the production plugin LinkClient against the real fake Horizon peer.

``tools/fake_peers/fake_horizon.py`` creates the session directory, the
rendezvous file and the frame mapping, performs the version handshake, then
drives the whole v1 message set: focus, world, switch, input, ping, block
definitions, sections, player and pointer, and later a second world, a switch
back to Steve, an input reset and a final focus loss. The C# harness in
``plugin/UKMC.Plugin.Core.Tests`` runs the plugin's own ``LinkClient`` with a
recording input feeder, so the peer's own validation of state and HUD
sequences, switch acknowledgements, pongs, frames and the ready mapping
identity is the verdict. Both frame transports are covered.
"""
from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FAKE_PEERS = ROOT / "tools" / "fake_peers"
sys.path.insert(0, str(FAKE_PEERS))

FRAMES = 5


@unittest.skipUnless(sys.platform.startswith("linux"), "the fake peers and libc stat are POSIX")
@unittest.skipUnless(shutil.which("dotnet"), "the C# harness needs the .NET SDK")
class LinkInterop(unittest.TestCase):
    def run_transport(self, transport: str) -> None:
        with tempfile.TemporaryDirectory(prefix="ukmc-link-") as work:
            horizon = subprocess.Popen(
                [
                    sys.executable,
                    str(FAKE_PEERS / "fake_horizon.py"),
                    "--runtime-dir",
                    work,
                    "--frames",
                    str(FRAMES),
                    "--width",
                    "64",
                    "--height",
                    "36",
                    "--max-planes",
                    "1",
                    "--accept-timeout",
                    "120",
                    "--script",
                    "full",
                ],
                cwd=ROOT,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
            )
            try:
                deadline = time.monotonic() + 60
                while not (Path(work) / "rendezvous.json").exists():
                    if horizon.poll() is not None:
                        break
                    if time.monotonic() > deadline:
                        self.fail("fake Horizon never wrote its rendezvous file")
                    time.sleep(0.05)

                harness = subprocess.run(
                    [
                        "dotnet",
                        "run",
                        "--project",
                        str(ROOT / "plugin" / "UKMC.Plugin.Core.Tests"),
                        "--",
                        "--link-horizon",
                        work,
                        "--transport",
                        transport,
                        "--frames",
                        str(FRAMES),
                    ],
                    cwd=ROOT,
                    capture_output=True,
                    text=True,
                    timeout=300,
                    check=False,
                )
                stdout, stderr = horizon.communicate(timeout=120)
            finally:
                if horizon.poll() is None:
                    horizon.kill()
                    horizon.communicate()

            self.assertEqual(
                0,
                harness.returncode,
                f"harness failed\nstdout:\n{harness.stdout}\nstderr:\n{harness.stderr}",
            )
            self.assertIn("link harness PASS", harness.stdout, harness.stdout)
            self.assertEqual(
                0,
                horizon.returncode,
                f"fake Horizon failed\nstdout:\n{stdout}\nstderr:\n{stderr}",
            )
            summary = json.loads(stdout.strip().splitlines()[-1])
            self.assertEqual("PASS", summary["status"], summary)
            self.assertEqual(transport, summary["transport"], summary)
            self.assertEqual(FRAMES, summary["last_frame_id"], summary)

    def test_shared_mapping(self) -> None:
        self.run_transport("shm")

    def test_tcp_records(self) -> None:
        self.run_transport("tcp")


if __name__ == "__main__":
    unittest.main()
