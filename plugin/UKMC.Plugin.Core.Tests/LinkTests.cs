// SPDX-License-Identifier: MIT
// Link unit tests: rendezvous discovery, record framing and file identity.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using UKMC.Plugin;
using UKMC.Protocol;

internal static class LinkTests
{
    private const string Session = "0123456789abcdef0123456789abcdef";
    private const string Token = "fedcba9876543210fedcba9876543210";

    public static void Register(Action<string, System.Action> run)
    {
        run("rendezvous names match ukmc-<digits>", RendezvousNames);
        run("rendezvous file round-trips", RendezvousRoundTrip);
        run("rendezvous refuses a symlink", RendezvousRefusesSymlink);
        run("record stream round-trips a message", RecordRoundTripsMessage);
        run("record stream carries a section", RecordCarriesSection);
        run("record stream rejects an oversize payload", RecordRejectsOversize);
        run("file identity reads a private file", FileIdentityReadsPrivateFile);
        run("link reconnects after a dropped session", ReconnectsAfterDrop);
        run("link refuses a version mismatch", RefusesVersionMismatch);
    }

    private static void RendezvousNames()
    {
        True(RendezvousFile.IsRuntimeDirectoryName("ukmc-0"), "ukmc-0");
        True(RendezvousFile.IsRuntimeDirectoryName("ukmc-1000"), "ukmc-1000");
        False(RendezvousFile.IsRuntimeDirectoryName("ukmc-"), "empty uid");
        False(RendezvousFile.IsRuntimeDirectoryName("ukmc-1x"), "non-digit uid");
        False(RendezvousFile.IsRuntimeDirectoryName("ukmc-1000-old"), "suffix");
        False(RendezvousFile.IsRuntimeDirectoryName("other-1000"), "wrong prefix");
        False(RendezvousFile.IsRuntimeDirectoryName(null), "null");
    }

    private static void RendezvousRoundTrip()
    {
        using (var directory = new TempDirectory())
        {
            var expected = new Rendezvous
            {
                Magic = Rendezvous.RendezvousMagic,
                Version = Rendezvous.RendezvousVersion,
                ProtocolMin = 1,
                ProtocolMax = 1,
                Session = Session,
                Port = 4321,
                Token = Token,
                Pid = 99,
            };
            File.WriteAllBytes(
                Path.Combine(directory.Path, RendezvousFile.FileName), expected.Encode());

            Rendezvous actual = RendezvousFile.Read(directory.Path);
            Equal(Session, actual.Session, "session");
            Equal((ushort)4321, actual.Port, "port");
            Equal(Token, actual.Token, "token");
            Equal(99u, actual.Pid, "pid");
            Equal(directory.Path, RendezvousFile.FindRuntimeDirectory(directory.Path), "configured directory");
        }
    }

    private static void RendezvousRefusesSymlink()
    {
        using (var directory = new TempDirectory())
        using (var other = new TempDirectory())
        {
            string target = Path.Combine(other.Path, "rendezvous.json");
            File.WriteAllText(target, "{}");
            string link = Path.Combine(directory.Path, RendezvousFile.FileName);
            File.CreateSymbolicLink(link, target);
            Throws<IOException>(() => RendezvousFile.Read(directory.Path), "symlinked rendezvous");
        }
    }

    private static void RecordRoundTripsMessage()
    {
        var buffer = new MemoryStream();
        var records = new ControlRecords(buffer);
        records.Write(new Ping { Id = 7, Ts = 42 });
        buffer.Position = 0;

        Ping ping = records.ReadMessage(RecordContext.Control()) as Ping;
        True(ping != null, "decoded a ping");
        Equal(7u, ping.Id, "ping id");
        Equal(42ul, ping.Ts, "ping ts");
    }

    private static void RecordCarriesSection()
    {
        var buffer = new MemoryStream();
        var records = new ControlRecords(buffer);
        var payload = new byte[20];
        payload[3] = 9;
        records.WriteSection(payload);
        buffer.Position = 0;

        Record record = records.Read(RecordContext.Control());
        Equal(RecordKind.Section, record.Kind, "kind");
        Equal(20, record.Payload.Length, "length");
        Equal((byte)9, record.Payload[3], "payload");
    }

    private static void RecordRejectsOversize()
    {
        byte[] header = new RecordHeader
        {
            Kind = RecordKind.Json,
            Length = RecordConstants.MaxJsonPayload + 1,
        }.Encode();
        var buffer = new MemoryStream(header);
        var records = new ControlRecords(buffer);
        try
        {
            records.Read(RecordContext.Control());
            throw new Exception("oversize record was accepted");
        }
        catch (ProtocolException error)
        {
            Equal(ErrorCode.MessageTooLarge, error.Code, "error code");
        }
    }

    private static void FileIdentityReadsPrivateFile()
    {
        if (!FileIdentity.IsUnix)
        {
            return;
        }

        using (var directory = new TempDirectory())
        {
            string path = Path.Combine(directory.Path, "frame.bin");
            File.WriteAllBytes(path, new byte[64]);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            FileIdentity identity = FileIdentity.FromUnixPath(path);
            True(identity.RegularFile, "regular file");
            True(identity.HasUnixMetadata, "unix metadata");
            Equal(64ul, identity.Size, "size");
            True(identity.Dev.Length > 0, "dev");
            True(identity.Ino.Length > 0, "ino");
            identity.RequirePrivateFile();

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            Throws<ProtocolException>(
                () => FileIdentity.FromUnixPath(path).RequirePrivateFile(),
                "group-readable mapping is refused");
        }
    }

    private static void ReconnectsAfterDrop()
    {
        using (var directory = new TempDirectory())
        using (var mod = new FakeMod(directory.Path))
        {
            var feeder = new CountingFeeder();
            var options = new PluginOptions
            {
                RendezvousDirectory = directory.Path,
                Transport = FrameTransportPreference.Tcp,
                HandshakeTimeoutMs = 5000,
                ReconnectDelayMs = PluginOptions.MinTimeoutMs,
            };
            using (var client = new LinkClient(
                options, feeder, new EmptySnapshot(), new LinkListener(), "ULTRAKILL test", NullLinkLog.Instance))
            {
                client.Start();
                WaitFor(() => mod.Handshakes >= 2, 15, "the client reconnected");
                WaitFor(() => feeder.SawForward, 10, "input after the reconnect");
                client.Stop();
            }

            mod.ThrowIfFailed();
            Equal(2, mod.Handshakes, "handshakes");
            True(feeder.Applies >= 1, "the feeder applied the input snapshot");
        }
    }

    private static void RefusesVersionMismatch()
    {
        using (var directory = new TempDirectory())
        using (var mod = new RejectingMod(directory.Path))
        {
            var options = new PluginOptions
            {
                RendezvousDirectory = directory.Path,
                Transport = FrameTransportPreference.Tcp,
                HandshakeTimeoutMs = 5000,
                ReconnectDelayMs = PluginOptions.MinTimeoutMs,
            };
            using (var client = new LinkClient(
                options,
                new CountingFeeder(),
                new EmptySnapshot(),
                new LinkListener(),
                "ULTRAKILL test",
                NullLinkLog.Instance))
            {
                client.Start();
                WaitFor(() => mod.Rejected, 10, "the version error");
                True(!client.Connected, "a rejected handshake never connects");
                client.Stop();
            }

            mod.ThrowIfFailed();
            Equal(ErrorCode.UnsupportedVersion, mod.Code, "error code");
            Equal((ushort)1, mod.Min, "min");
            Equal((ushort)2, mod.Max, "max");
        }
    }

    private static void WaitFor(Func<bool> condition, int seconds, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
        }

        if (!condition())
        {
            throw new Exception("timed out waiting for " + what);
        }
    }

    /// <summary>A one-connection-at-a-time mod that drops the first session.</summary>
    private sealed class FakeMod : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Thread thread;
        private int handshakes;
        private Exception failure;

        public FakeMod(string directory)
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            int port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            File.WriteAllBytes(
                Path.Combine(directory, RendezvousFile.FileName),
                new Rendezvous
                {
                    Magic = Rendezvous.RendezvousMagic,
                    Version = Rendezvous.RendezvousVersion,
                    ProtocolMin = 1,
                    ProtocolMax = 1,
                    Session = Session,
                    Port = (ushort)port,
                    Token = Token,
                    Pid = 1234,
                }.Encode());
            this.thread = new Thread(this.Serve)
            {
                IsBackground = true,
                Name = "fake mod",
            };
            this.thread.Start();
        }

        public int Handshakes
        {
            get { return Volatile.Read(ref this.handshakes); }
        }

        public void ThrowIfFailed()
        {
            if (this.failure != null)
            {
                throw new Exception("fake mod failed: " + this.failure);
            }
        }

        public void Dispose()
        {
            this.listener.Stop();
            this.thread.Join(2000);
        }

        private void Serve()
        {
            try
            {
                for (int index = 0; index < 2; index++)
                {
                    using (var client = this.listener.AcceptTcpClient())
                    {
                        client.NoDelay = true;
                        NetworkStream stream = client.GetStream();
                        stream.ReadTimeout = 5000;
                        var records = new ControlRecords(stream);
                        Hello hello = records.ReadMessage(RecordContext.Control()) as Hello;
                        if (hello == null)
                        {
                            throw new Exception("expected hello");
                        }

                        if (hello.Token != Token)
                        {
                            throw new Exception("the client did not use the rendezvous token");
                        }

                        uint stride = FrameGeometry.ExpectedSlotStride(64, 36, 1);
                        records.Write(new Welcome
                        {
                            Side = "horizon",
                            Protocol = 1,
                            Session = Session,
                            Transport = Transport.Tcp,
                            Frame = new FrameDescriptor
                            {
                                SlotCount = 3,
                                SlotHeaderSize = 128,
                                SlotStride = stride,
                                WidthMax = 64,
                                HeightMax = 36,
                                MaxPlanes = 1,
                            },
                            HeartbeatMs = 100,
                            TimeoutMs = 500,
                            ModVersion = "fake mod 0.1",
                        });
                        if (!(records.ReadMessage(RecordContext.Control()) is Ready))
                        {
                            throw new Exception("expected ready");
                        }

                        records.Write(new ReadyAck { Session = Session });
                        Interlocked.Increment(ref this.handshakes);
                        if (index == 0)
                        {
                            // Drop the first session without a bye.
                            Thread.Sleep(200);
                            continue;
                        }

                        records.Write(new Focus { Focused = true, Playing = true });
                        records.Write(new World
                        {
                            Id = 1,
                            Dimension = "minecraft:overworld",
                            MinY = -64,
                            MaxY = 320,
                            At = new double[] { 0.5, 64.0, 0.5 },
                        });
                        records.Write(new UKMC.Protocol.Switch
                        {
                            Seq = 1,
                            V1 = true,
                            Reason = SwitchReason.LinkReady,
                        });
                        records.Write(new Input
                        {
                            Seq = 1,
                            Move = new float[] { 0f, 1f },
                            Look = new float[] { 0f, 0f },
                            Wheel = 0,
                            Actions = new List<UKMC.Protocol.Action> { UKMC.Protocol.Action.Forward },
                        });

                        RecordContext context = RecordContext.Session(Transport.Tcp, stride);
                        while (true)
                        {
                            Message message = records.ReadMessage(context);
                            var ping = message as Ping;
                            if (ping != null)
                            {
                                records.Write(new Pong { Id = ping.Id, Ts = ping.Ts });
                                continue;
                            }

                            if (message is Bye)
                            {
                                break;
                            }
                        }

                        records.Write(new Bye { Reason = "done" });
                    }
                }
            }
            catch (Exception error)
            {
                this.failure = error;
            }
        }
    }

    /// <summary>Answers hello with protocol 2 and expects the client's refusal.</summary>
    private sealed class RejectingMod : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Thread thread;
        private volatile bool rejected;
        private Exception failure;

        public RejectingMod(string directory)
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            int port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            File.WriteAllBytes(
                Path.Combine(directory, RendezvousFile.FileName),
                new Rendezvous
                {
                    Magic = Rendezvous.RendezvousMagic,
                    Version = Rendezvous.RendezvousVersion,
                    ProtocolMin = 1,
                    ProtocolMax = 2,
                    Session = Session,
                    Port = (ushort)port,
                    Token = Token,
                    Pid = 4321,
                }.Encode());
            this.thread = new Thread(this.Serve)
            {
                IsBackground = true,
                Name = "rejecting mod",
            };
            this.thread.Start();
        }

        public bool Rejected
        {
            get { return this.rejected; }
        }

        public ErrorCode Code { get; private set; }

        public ushort Min { get; private set; }

        public ushort Max { get; private set; }

        public void ThrowIfFailed()
        {
            if (this.failure != null)
            {
                throw new Exception("rejecting mod failed: " + this.failure);
            }
        }

        public void Dispose()
        {
            this.listener.Stop();
            this.thread.Join(2000);
        }

        private void Serve()
        {
            try
            {
                using (var client = this.listener.AcceptTcpClient())
                {
                    client.NoDelay = true;
                    NetworkStream stream = client.GetStream();
                    stream.ReadTimeout = 5000;
                    var records = new ControlRecords(stream);
                    if (!(records.ReadMessage(RecordContext.Control()) is Hello))
                    {
                        throw new Exception("expected hello");
                    }

                    records.Write(new Welcome
                    {
                        Side = "horizon",
                        Protocol = 3,
                        Session = Session,
                        Transport = Transport.Tcp,
                        Frame = new FrameDescriptor
                        {
                            SlotCount = 3,
                            SlotHeaderSize = 128,
                            SlotStride = FrameGeometry.ExpectedSlotStride(64, 36, 1),
                            WidthMax = 64,
                            HeightMax = 36,
                            MaxPlanes = 1,
                        },
                        HeartbeatMs = 100,
                        TimeoutMs = 500,
                        ModVersion = "rejecting mod 0.1",
                    });

                    Error error = records.ReadMessage(RecordContext.Control()) as Error;
                    if (error == null)
                    {
                        throw new Exception("expected the client's error record");
                    }

                    this.Code = error.Code;
                    this.Min = error.Min ?? 0;
                    this.Max = error.Max ?? 0;
                    this.rejected = true;
                }
            }
            catch (Exception error)
            {
                this.failure = error;
            }
        }
    }

    private sealed class CountingFeeder : IInputFeeder
    {
        public int Applies { get; private set; }

        public bool SawForward { get; private set; }

        public void Apply(Input input)
        {
            this.Applies++;
            this.SawForward = this.SawForward
                || (input.Actions != null && input.Actions.Contains(UKMC.Protocol.Action.Forward));
        }

        public void ReleaseAll()
        {
        }

        public void SetPointerVisible(bool visible)
        {
        }
    }

    private sealed class EmptySnapshot : IGameSnapshotSource
    {
        public UKMC.Protocol.State ReadState(uint worldId, ulong seq)
        {
            return null;
        }

        public Hud ReadHud(ulong seq)
        {
            return null;
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            this.Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "ukmc-link-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(this.Path, true);
            }
            catch (IOException)
            {
                // best effort cleanup
            }
        }
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }

    private static void True(bool value, string what)
    {
        if (!value)
        {
            throw new Exception(what);
        }
    }

    private static void False(bool value, string what)
    {
        if (value)
        {
            throw new Exception(what);
        }
    }

    private static void Throws<T>(System.Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception error)
        {
            throw new Exception(what + ": expected " + typeof(T).Name + ", got " + error.GetType().Name);
        }

        throw new Exception(what + ": expected " + typeof(T).Name + ", nothing was thrown");
    }
}
