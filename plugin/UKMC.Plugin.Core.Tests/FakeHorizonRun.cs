// SPDX-License-Identifier: MIT
// A plugin-side link harness for the fake Horizon peer.
//
// It performs the version 1 handshake against tools/fake_peers/fake_horizon.py
// and sends frames through the real FrameSender, once over the shared mailbox
// and once as TCP kind 3 records. The fake Horizon peer validates the pixels,
// so this proves the sender against the Horizon-side consumer without a game.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using UKMC.Plugin;
using UKMC.Protocol;

internal static class FakeHorizonRun
{
    public static int Run(string runtimeDirectory, string transportName, int frames)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            throw new PlatformNotSupportedException(
                "the fake Horizon harness needs Linux for the mapping identity");
        }

        Transport transport = transportName == "tcp" ? Transport.Tcp : Transport.Shm;
        string rendezvousPath = Path.Combine(runtimeDirectory, "rendezvous.json");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!File.Exists(rendezvousPath))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("no rendezvous file at " + rendezvousPath);
            }

            Thread.Sleep(50);
        }

        Rendezvous rendezvous = Rendezvous.Decode(File.ReadAllBytes(rendezvousPath));
        using (var client = new TcpClient())
        {
            client.Connect("127.0.0.1", rendezvous.Port);
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            using (var peer = new Harness(stream, runtimeDirectory, rendezvous, transport, frames))
            {
                peer.Handshake();
                peer.Session();
            }
        }

        return 0;
    }

    private sealed class Harness : IDisposable
    {
        private readonly NetworkStream stream;
        private readonly Socket socket;
        private readonly string runtimeDirectory;
        private readonly Rendezvous rendezvous;
        private readonly Transport transport;
        private readonly int frames;
        private RecordContext context = RecordContext.Control();
        private FrameSender sender;
        private FrameLimits limits;
        private uint worldId;
        private ulong sequence;
        private bool closed;

        public Harness(
            NetworkStream stream,
            string runtimeDirectory,
            Rendezvous rendezvous,
            Transport transport,
            int frames)
        {
            this.stream = stream;
            this.socket = stream.Socket;
            this.runtimeDirectory = runtimeDirectory;
            this.rendezvous = rendezvous;
            this.transport = transport;
            this.frames = frames;
        }

        public void Handshake()
        {
            this.Send(new Hello
            {
                Token = this.rendezvous.Token,
                Side = "ultrakill",
                ProtocolMin = 1,
                ProtocolMax = 1,
                Transport = this.transport,
                Plugin = "UKMC frame link harness",
                Game = "ULTRAKILL",
                Pid = (uint)Environment.ProcessId,
            });

            Message answer = this.ReadMessage();
            if (!(answer is Welcome welcome))
            {
                throw new Exception("expected welcome, got " + Describe(answer));
            }

            if (welcome.Session != this.rendezvous.Session)
            {
                throw new Exception("welcome session does not match the rendezvous");
            }

            if (welcome.Transport != this.transport)
            {
                throw new Exception("welcome transport does not match the request");
            }

            this.limits = new FrameLimits
            {
                WidthMax = welcome.Frame.WidthMax,
                HeightMax = welcome.Frame.HeightMax,
                MaxPlanes = welcome.Frame.MaxPlanes,
                SlotStride = welcome.Frame.SlotStride,
            };
            this.context = RecordContext.Session(this.transport, this.limits.SlotStride);

            if (this.transport == Transport.Shm)
            {
                string framePath = Path.Combine(this.runtimeDirectory, welcome.Frame.File);
                ulong size = welcome.Frame.Size
                    ?? throw new Exception("welcome has no frame size for shm");
                var segment = FrameSegment.Open(
                    framePath,
                    new SegmentExpectations
                    {
                        Session = this.rendezvous.Session,
                        SlotStride = this.limits.SlotStride,
                        SegmentSize = size,
                    },
                    this.limits);
                Stat stat = StatFile(framePath);
                this.sender = new FrameSender(segment, this.limits);
                this.Send(new Ready
                {
                    Session = this.rendezvous.Session,
                    Transport = this.transport,
                    Mapping = new Mapping
                    {
                        Dev = stat.Device.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Ino = stat.Inode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Size = size,
                    },
                });
            }
            else
            {
                this.sender = new FrameSender(new TcpFrameQueue(this.limits), this.limits);
                this.Send(new Ready
                {
                    Session = this.rendezvous.Session,
                    Transport = this.transport,
                });
            }

            Message ack = this.ReadMessage();
            if (!(ack is ReadyAck readyAck) || readyAck.Session != this.rendezvous.Session)
            {
                throw new Exception("expected ready_ack, got " + Describe(ack));
            }
        }

        public void Session()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (this.worldId == 0 && !this.closed && DateTime.UtcNow < deadline)
            {
                this.Drain(100);
            }

            if (this.worldId == 0)
            {
                throw new Exception("fake Horizon never opened a world");
            }

            for (int index = 0; index < this.frames; index++)
            {
                this.Drain(50);
                this.sequence++;
                this.Send(new State
                {
                    Seq = this.sequence,
                    WorldId = this.worldId,
                    Mode = WorldMode.V1,
                    Pos = new double[] { 0.5, 64.0, 0.5 },
                    Rot = new float[] { 0.0f, 0.0f, 0.0f },
                    Fov = 90.0f,
                    Feet = new double[] { 0.5, 64.0, 0.5 },
                    Velocity = new double[] { 0.0, 0.0, 0.0 },
                    OnGround = true,
                });
                this.Send(new Hud
                {
                    Seq = this.sequence,
                    Visible = true,
                    Health = 100.0f,
                    MaxHealth = 100.0f,
                    Style = new HudStyle { Rank = "D", Meter = 0.5f, Score = 0 },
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
                    Notice = new HudNotice { Text = string.Empty, TtlMs = 0 },
                });
                this.SendFrame((ulong)(index + 1));
            }

            this.Drain(50);
            this.Send(new Bye { Reason = "frame link proof" });
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!this.closed && DateTime.UtcNow < deadline)
            {
                this.Drain(100);
            }

            if (!this.closed)
            {
                throw new Exception("fake Horizon did not answer bye");
            }
        }

        public void Dispose()
        {
            if (this.sender != null)
            {
                this.sender.Dispose();
            }
        }

        private void SendFrame(ulong frameId)
        {
            byte[] pixels = FramePattern(this.limits.WidthMax, this.limits.HeightMax, frameId);
            this.sender.Submit(new List<FramePlane>
            {
                new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, pixels),
            });
            if (this.transport == Transport.Tcp)
            {
                if (!this.sender.TryWriteTcp(this.stream))
                {
                    throw new Exception("tcp frame was not written");
                }
            }
        }

        /// <summary>The fake peer's deterministic colour plane.</summary>
        private static byte[] FramePattern(uint width, uint height, ulong frameId)
        {
            var pixels = new byte[width * height * 4];
            int index = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    pixels[index] = (byte)((x * 7 + (int)frameId * 13) & 0xFF);
                    pixels[index + 1] = (byte)((y * 11 + (int)frameId * 3) & 0xFF);
                    pixels[index + 2] = (byte)(((x + y) * 5 + (int)frameId) & 0xFF);
                    pixels[index + 3] = 255;
                    index += 4;
                }
            }

            return pixels;
        }

        private void Send(Message message)
        {
            byte[] record = Record.Encode(RecordKind.Json, message.Encode(), this.context);
            this.stream.Write(record, 0, record.Length);
            this.stream.Flush();
        }

        private Message ReadMessage()
        {
            Record record = this.ReadRecord();
            if (record.Kind != RecordKind.Json)
            {
                throw new Exception("expected a JSON record, got " + record.Kind.Name());
            }

            Message message = Message.Decode(record.Payload);
            if (message.TypeName == "error")
            {
                throw new Exception("fake Horizon error: " + Describe(message));
            }

            return message;
        }

        private Record ReadRecord()
        {
            byte[] header = ReadExactly(this.stream, RecordConstants.RecordHeaderSize);
            RecordHeader decoded = RecordHeader.Decode(header);
            byte[] payload = ReadExactly(this.stream, (int)decoded.Length);
            var record = new byte[header.Length + payload.Length];
            Buffer.BlockCopy(header, 0, record, 0, header.Length);
            Buffer.BlockCopy(payload, 0, record, header.Length, payload.Length);
            return Record.Decode(record, this.context);
        }

        /// <summary>Handle every pending Horizon record, waiting at most <paramref name="milliseconds"/> for one.</summary>
        private void Drain(int milliseconds)
        {
            while (this.socket.Poll(milliseconds * 1000, SelectMode.SelectRead))
            {
                Message message = this.ReadMessage();
                switch (message.TypeName)
                {
                    case "switch":
                    {
                        var request = (Switch)message;
                        this.Send(new SwitchAck
                        {
                            Seq = request.Seq,
                            V1 = request.V1,
                            Ok = true,
                            Error = null,
                        });
                        break;
                    }

                    case "ping":
                    {
                        var ping = (Ping)message;
                        this.Send(new Pong { Id = ping.Id, Ts = ping.Ts });
                        break;
                    }

                    case "world":
                        this.worldId = ((World)message).Id;
                        break;
                    case "bye":
                        this.closed = true;
                        return;
                    case "error":
                        throw new Exception("fake Horizon error: " + Describe(message));
                }

                milliseconds = 0;
            }
        }

        private static string Describe(Message message)
        {
            return message.TypeName + " " + JsonWriter.ToText(message.ToJson());
        }

        private static byte[] ReadExactly(Stream stream, int count)
        {
            var bytes = new byte[count];
            int read = 0;
            while (read < count)
            {
                int step = stream.Read(bytes, read, count - read);
                if (step <= 0)
                {
                    throw new EndOfStreamException("connection closed after " + read + " of " + count + " bytes");
                }

                read += step;
            }

            return bytes;
        }
    }

    private struct Stat
    {
        public ulong Device;
        public ulong Inode;
        public long Size;
    }

    /// <summary>Linux x86-64 `struct stat` fields this harness needs.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct StatBuffer
    {
        [FieldOffset(0)]
        public ulong Device;

        [FieldOffset(8)]
        public ulong Inode;

        [FieldOffset(48)]
        public long Size;
    }

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int NativeStat(string path, IntPtr buffer);

    private static Stat StatFile(string path)
    {
        IntPtr buffer = Marshal.AllocHGlobal(144);
        try
        {
            if (NativeStat(path, buffer) != 0)
            {
                throw new IOException(
                    "stat " + path + " failed with errno " + Marshal.GetLastWin32Error());
            }

            StatBuffer value = Marshal.PtrToStructure<StatBuffer>(buffer);
            return new Stat
            {
                Device = value.Device,
                Inode = value.Inode,
                Size = value.Size,
            };
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
