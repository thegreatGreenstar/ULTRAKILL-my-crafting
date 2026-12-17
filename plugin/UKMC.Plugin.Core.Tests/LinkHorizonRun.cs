// SPDX-License-Identifier: MIT
// Drive the production LinkClient against the fake Horizon peer.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UKMC.Plugin;
using UKMC.Protocol;

/// <summary>
/// The interop harness for issue #18: a real <see cref="LinkClient"/> against
/// <c>tools/fake_peers/fake_horizon.py</c>, with a recording input feeder and a
/// fixed game snapshot. The Python peer validates the handshake, the ready
/// mapping identity, state and HUD sequences, switch acknowledgements, pongs
/// and every frame, so a PASS here is the protocol's own verdict.
/// </summary>
internal static class LinkHorizonRun
{
    public static int Run(string runtimeDirectory, string transportName, int frames)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            throw new PlatformNotSupportedException(
                "the fake Horizon harness needs Linux for the mapping identity");
        }

        if (frames < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frames));
        }

        Transport transport = transportName == "tcp" ? Transport.Tcp : Transport.Shm;
        var options = new PluginOptions
        {
            RendezvousDirectory = runtimeDirectory,
            Transport = transport == Transport.Tcp
                ? FrameTransportPreference.Tcp
                : FrameTransportPreference.SharedMemory,
            HandshakeTimeoutMs = 5000,
            ReconnectDelayMs = 1000,
            Focus = FocusSource.Mod,
            LogProtocolRecords = true,
        };
        var feeder = new RecordingFeeder();
        var snapshot = new FixedSnapshot();
        var listener = new RecordingListener();
        var log = new RecordingLog();

        try
        {
            using (var client = new LinkClient(
                options, feeder, snapshot, listener, "ULTRAKILL link harness", log))
            {
                client.Start();
                WaitUntil(() => client.Connected, 60, "handshake");
                if (!client.Connected)
                {
                    Fail("the handshake did not complete", log);
                }

                int submitted = 0;
                DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                while (!listener.SawFocusLost && DateTime.UtcNow < deadline)
                {
                    client.Tick();
                    if (listener.WorldId != 0 && submitted < frames)
                    {
                        SubmitFrame(client, listener, submitted);
                        submitted++;
                    }

                    Thread.Sleep(20);
                }

                if (!listener.SawFocusLost)
                {
                    Fail("the peer never reported the final focus loss", log);
                }

                while (submitted < frames)
                {
                    client.Tick();
                    SubmitFrame(client, listener, submitted);
                    submitted++;
                    Thread.Sleep(20);
                }

                // Let the TCP frame records and the last state leave the queue
                // before the bye ends the session.
                for (int index = 0; index < 5; index++)
                {
                    client.Tick();
                    Thread.Sleep(20);
                }

                ulong states = client.StatesSent;
                ulong huds = client.HudsSent;
                client.Stop();

                Check(listener.Welcome != null, "no welcome was recorded");
                Check(listener.WorldId != 0, "the second world never opened");
                Check(
                    listener.SwitchModes.Count == 2,
                    "expected two switch requests, got " + listener.SwitchModes.Count);
                Check(listener.SwitchModes[0], "the first switch was not to V1");
                Check(!listener.SwitchModes[1], "the second switch was not to Steve");
                Check(feeder.Applies >= 1, "no input snapshot reached the feeder");
                Check(feeder.SawForward, "the forward action never reached the feeder");
                Check(feeder.Releases >= 2, "focus loss did not release input");
                Check(states >= 1, "no state message was sent");
                Check(huds >= 1, "no hud message was sent");
                Check(submitted == frames, "submitted " + submitted + " frames");
                Console.WriteLine(
                    "link harness PASS transport=" + transportName
                    + " frames=" + submitted
                    + " states=" + states
                    + " huds=" + huds
                    + " applies=" + feeder.Applies
                    + " releases=" + feeder.Releases);
            }
        }
        catch (Exception error)
        {
            Console.WriteLine("link harness FAIL " + error.Message);
            log.Dump();
            return 1;
        }

        return 0;
    }

    private static void SubmitFrame(LinkClient client, RecordingListener listener, int index)
    {
        Welcome welcome = listener.Welcome;
        uint width = welcome.Frame.WidthMax;
        uint height = welcome.Frame.HeightMax;
        ulong frameId = (ulong)index + 1;

        // The fake peer validates every frame against this exact pattern,
        // tools/fake_peers/wire.py frame_pattern.
        var pixels = new byte[width * height * 4];
        int offset = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                pixels[offset] = (byte)((x * 7 + (int)frameId * 13) & 0xFF);
                pixels[offset + 1] = (byte)((y * 11 + (int)frameId * 3) & 0xFF);
                pixels[offset + 2] = (byte)(((x + y) * 5 + (int)frameId) & 0xFF);
                pixels[offset + 3] = 255;
                offset += 4;
            }
        }

        client.SubmitFrame(new[]
        {
            new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, pixels),
        });
    }

    private static void WaitUntil(Func<bool> condition, int seconds, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }
    }

    private static void Fail(string message, RecordingLog log)
    {
        Console.WriteLine("link harness FAIL " + message);
        log.Dump();
        Environment.Exit(1);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class RecordingFeeder : IInputFeeder
    {
        public int Applies { get; private set; }

        public int Releases { get; private set; }

        public bool SawForward { get; private set; }

        public bool? PointerVisible { get; private set; }

        public void Apply(Input input)
        {
            this.Applies++;
            if (input.Actions != null && input.Actions.Contains(UKMC.Protocol.Action.Forward))
            {
                this.SawForward = true;
            }
        }

        public void ReleaseAll()
        {
            this.Releases++;
        }

        public void SetPointerVisible(bool visible)
        {
            this.PointerVisible = visible;
        }
    }

    private sealed class FixedSnapshot : IGameSnapshotSource
    {
        public State ReadState(uint worldId, ulong seq)
        {
            return new State
            {
                Seq = seq,
                WorldId = worldId,
                Mode = WorldMode.V1,
                Pos = new double[] { 0.5, 64.0, 0.5 },
                Rot = new float[] { 0f, 0f, 0f },
                Fov = 90f,
                Feet = new double[] { 0.5, 64.0, 0.5 },
                Velocity = new double[] { 0, 0, 0 },
                OnGround = true,
            };
        }

        public Hud ReadHud(ulong seq)
        {
            return new Hud
            {
                Seq = seq,
                Visible = true,
                Health = 100f,
                MaxHealth = 100f,
                Style = new HudStyle { Rank = "C", Meter = 0.5f, Score = 100 },
                Weapon = new HudWeapon
                {
                    Slot = 1,
                    Name = "Revolver",
                    Variation = 0,
                    Alt = false,
                    Ammo = 6,
                    MaxAmmo = 6,
                },
                Arm = "Feedbacker",
                Parry = new HudParry { Warning = false, WindowMs = 0 },
                Notice = new HudNotice { Text = "", TtlMs = 0 },
            };
        }
    }

    private sealed class RecordingListener : LinkListener
    {
        public Welcome Welcome { get; private set; }

        public uint WorldId { get; private set; }

        public List<bool> SwitchModes { get; } = new List<bool>();

        public bool SawFocusLost { get; private set; }

        public override void OnLinkReady(Welcome welcome)
        {
            this.Welcome = welcome;
        }

        public override void OnWorld(World world)
        {
            this.WorldId = world.Id;
        }

        public override void OnWorldClose(WorldClose close)
        {
            if (close.Id == this.WorldId)
            {
                this.WorldId = 0;
            }
        }

        public override void OnFocus(Focus focus)
        {
            if (!focus.Focused || !focus.Playing)
            {
                this.SawFocusLost = true;
            }
        }

        public override SwitchAck ApplySwitch(UKMC.Protocol.Switch request)
        {
            this.SwitchModes.Add(request.V1);
            return new SwitchAck
            {
                Seq = request.Seq,
                V1 = request.V1,
                Ok = true,
            };
        }
    }

    private sealed class RecordingLog : ILinkLog
    {
        private readonly List<string> lines = new List<string>();

        public void Info(string message)
        {
            this.lines.Add("info " + message);
        }

        public void Warning(string message)
        {
            this.lines.Add("warn " + message);
        }

        public void Debug(string message)
        {
            this.lines.Add("debug " + message);
        }

        public void Dump()
        {
            foreach (string line in this.lines)
            {
                Console.WriteLine("  " + line);
            }
        }
    }
}
