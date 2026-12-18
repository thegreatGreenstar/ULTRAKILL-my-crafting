// SPDX-License-Identifier: MIT
// The plugin half of the version 1 link: discovery, handshake, heartbeat,
// message loop and the state/HUD sender.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// Connects the plugin to the Horizon mod over loopback TCP.
    ///
    /// One background thread owns discovery and the control connection. It
    /// reads the rendezvous file, performs the version handshake, opens the
    /// frame transport, then serves messages until the peer closes, an error
    /// arrives or the heartbeat goes silent. A dropped link is retried with the
    /// configured delay and a fresh rendezvous read.
    ///
    /// The Unity main thread calls <see cref="Tick"/> once per frame to send
    /// `state` and `hud` and to flush queued TCP frame records. Every write,
    /// from either thread, passes one write gate.
    /// </summary>
    public sealed class LinkClient : IDisposable
    {
        /// <summary>Lowest protocol version this client speaks.</summary>
        public const ushort ProtocolMin = 1;

        /// <summary>Highest protocol version this client speaks.</summary>
        public const ushort ProtocolMax = 2;

        /// <summary>Minimum gap between `state` messages (0 = every frame).</summary>
        public const int StateIntervalMs = 0;

        /// <summary>Minimum gap between `hud` messages.</summary>
        public const int HudIntervalMs = 250;

        /// <summary>Minimum gap between `effects` messages.</summary>
        public const int EffectsIntervalMs = 100;

        private readonly PluginOptions options;
        private readonly IInputFeeder feeder;
        private readonly IGameSnapshotSource snapshot;
        private readonly LinkListener listener;
        private readonly ILinkLog log;
        private readonly string gameVersion;
        private readonly FocusPolicy focus;
        private readonly object writeGate = new object();
        private readonly object frameGate = new object();
        private readonly Stopwatch clock = Stopwatch.StartNew();

        private Thread thread;
        private volatile bool running;
        private volatile bool connected;
        private volatile bool closed;
        private volatile bool v1Mode;
        private int appliedInputs;

        /// <summary>Input snapshots handed to the feeder this session.</summary>
        public int AppliedInputs
        {
            get { return this.appliedInputs; }
        }
        private volatile int worldId;
        private TcpClient client;
        private NetworkStream stream;
        private ControlRecords records;
        private FrameSession frames;
        private Timer heartbeat;
        private uint pingId;
        private uint lastPingId;
        private long lastSeenMs;
        private long lastInputSeq;
        private long statesSent;
        private long hudsSent;
        private long effectsSent;
        private ulong stateSeq;
        private ulong hudSeq;
        private ulong effectsSeq;
        private long nextStateMs;
        private long nextHudMs;
        private long nextEffectsMs;
        private long nextReadErrorMs;
        private int timeoutMs = PluginOptions.DefaultHandshakeTimeoutMs;
        private int heartbeatMs = 1000;
        private int delayMs;
        private volatile string closeReason = "";
        private volatile int negotiatedProtocol;
        private bool useTcpFallback;
        private bool disposed;

        /// <summary>Create a link over one game integration.</summary>
        public LinkClient(
            PluginOptions options,
            IInputFeeder feeder,
            IGameSnapshotSource snapshot,
            LinkListener listener,
            string gameVersion,
            ILinkLog log)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (feeder == null)
            {
                throw new ArgumentNullException(nameof(feeder));
            }

            if (snapshot == null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }

            if (listener == null)
            {
                throw new ArgumentNullException(nameof(listener));
            }

            options.Validate();
            this.options = options;
            this.feeder = feeder;
            this.snapshot = snapshot;
            this.listener = listener;
            this.gameVersion = string.IsNullOrEmpty(gameVersion) ? "ULTRAKILL" : gameVersion;
            this.log = log ?? NullLinkLog.Instance;
            this.focus = new FocusPolicy(options.Focus);
            this.delayMs = options.ReconnectDelayMs;
        }

        /// <summary>The focus policy fed by the mod's `focus` messages.</summary>
        public FocusPolicy Focus
        {
            get { return this.focus; }
        }

        /// <summary>True between `ready_ack` and the end of that session.</summary>
        public bool Connected
        {
            get { return this.connected; }
        }

        /// <summary>The open world id, 0 when no world is open.</summary>
        public uint WorldId
        {
            get { return (uint)this.worldId; }
        }

        /// <summary>The last mode the input path applied. Starts false (Steve).</summary>
        public bool V1Mode
        {
            get { return this.v1Mode; }
        }

        /// <summary>`state` messages sent since the process started.</summary>
        public ulong StatesSent
        {
            get { return (ulong)Interlocked.Read(ref this.statesSent); }
        }

        /// <summary>`hud` messages sent since the process started.</summary>
        public ulong HudsSent
        {
            get { return (ulong)Interlocked.Read(ref this.hudsSent); }
        }

        /// <summary>Why the last session ended, for logs and tests.</summary>
        public string LastCloseReason
        {
            get { return this.closeReason; }
        }

        /// <summary>Start the link thread.</summary>
        public void Start()
        {
            if (this.disposed)
            {
                throw new ObjectDisposedException(nameof(LinkClient));
            }

            if (this.running)
            {
                return;
            }

            this.running = true;
            this.thread = new Thread(this.Run)
            {
                IsBackground = true,
                Name = "UKMC link",
            };
            this.thread.Start();
        }

        /// <summary>Send a bye when connected, close the socket and join the thread.</summary>
        public void Stop()
        {
            if (!this.running)
            {
                return;
            }

            this.running = false;
            if (this.connected)
            {
                try
                {
                    this.Send(new Bye { Reason = "plugin stopping" });
                }
                catch (Exception error)
                {
                    this.log.Debug("bye failed: " + error.Message);
                }
            }

            this.Abort("stopped");
            Thread thread = this.thread;
            if (thread != null)
            {
                thread.Join(2000);
            }

            this.thread = null;
        }

        /// <summary>
        /// Send this tick's state and HUD and flush a queued TCP frame.
        ///
        /// The game calls this on its main thread, so the snapshot source and
        /// the feeder may touch Unity. The sequence numbers belong to this
        /// thread; only the network writes cross to the link thread.
        /// </summary>
        public void Tick()
        {
            if (!this.connected)
            {
                return;
            }

            long now = this.clock.ElapsedMilliseconds;
            uint world = this.WorldId;
            if (world != 0)
            {
                this.SendState(world, now);
                this.SendHud(now);
                this.SendEffects(now);
            }

            this.FlushTcpFrame();
        }

        /// <summary>
        /// Build and send one frame on the negotiated transport.
        ///
        /// The capture path calls this on the main thread. On the shared
        /// mapping the frame is published at once. On TCP it is queued and the
        /// next <see cref="Tick"/> writes it, so at most one frame is pending.
        /// </summary>
        public byte[] SubmitFrame(IList<FramePlane> planes)
        {
            lock (this.frameGate)
            {
                if (this.frames == null)
                {
                    throw new InvalidOperationException("the link has no frame transport yet");
                }

                return this.frames.Sender.Submit(planes);
            }
        }

        /// <summary>
        /// The negotiated frame limits, or null before the handshake.
        /// The capture path sizes its texture from these.
        /// </summary>
        public FrameLimits FrameLimits
        {
            get
            {
                lock (this.frameGate)
                {
                    return this.frames != null ? this.frames.Limits : null;
                }
            }
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.Stop();
            this.disposed = true;
        }

        private void SendState(uint world, long now)
        {
            if (!this.v1Mode || now < this.nextStateMs)
            {
                return;
            }

            this.nextStateMs = now + StateIntervalMs;
            State state;
            try
            {
                state = this.snapshot.ReadState(world, this.stateSeq + 1);
            }
            catch (Exception error)
            {
                this.LogReadFailure("state read failed: " + error.Message, now);
                return;
            }

            if (state == null || state.WorldId != world)
            {
                return;
            }

            state.Mode = this.v1Mode ? WorldMode.V1 : WorldMode.Steve;
            this.stateSeq++;
            state.Seq = this.stateSeq;
            this.Send(state);
            Interlocked.Increment(ref this.statesSent);
        }

        /// <summary>Tell the mod this game's pause state changed.</summary>
        public void SendPause(bool paused)
        {
            this.Send(new Pause
            {
                Paused = paused,
            });
        }

        private void SendHud(long now)
        {
            if (now < this.nextHudMs)
            {
                return;
            }

            this.nextHudMs = now + HudIntervalMs;
            Hud hud;
            try
            {
                hud = this.snapshot.ReadHud(this.hudSeq + 1);
            }
            catch (Exception error)
            {
                this.LogReadFailure("hud read failed: " + error.Message, now);
                return;
            }

            if (hud == null)
            {
                return;
            }

            hud.Visible = hud.Visible && this.v1Mode;
            this.hudSeq++;
            hud.Seq = this.hudSeq;
            this.Send(hud);
            Interlocked.Increment(ref this.hudsSent);
        }

        private void SendEffects(long now)
        {
            if (now < this.nextEffectsMs)
            {
                return;
            }

            this.nextEffectsMs = now + EffectsIntervalMs;
            if (!this.v1Mode)
            {
                return;
            }

            // Effects are a version 2 message: a version 1 peer links fine
            // and simply never receives them.
            if (this.negotiatedProtocol < 2)
            {
                return;
            }

            Effects effects;
            try
            {
                effects = this.listener.ReadEffects(this.effectsSeq + 1);
            }
            catch (Exception error)
            {
                this.LogReadFailure("effects read failed: " + error.Message, now);
                return;
            }

            if (effects == null)
            {
                return;
            }

            this.effectsSeq++;
            effects.Seq = this.effectsSeq;
            try
            {
                lock (this.writeGate)
                {
                    if (this.records != null)
                    {
                        this.records.WriteRaw(Record.Encode(
                            RecordKind.Effects,
                            EffectsRecord.Encode(effects),
                            RecordContext.Control()));
                    }
                }
            }
            catch (Exception error)
            {
                this.LogReadFailure("effects send failed: " + error.Message, now);
                return;
            }

            Interlocked.Increment(ref this.effectsSent);
        }

        private void LogReadFailure(string text, long now)
        {
            if (now < this.nextReadErrorMs)
            {
                return;
            }

            this.nextReadErrorMs = now + 1000;
            this.log.Warning(text);
        }

        private void FlushTcpFrame()
        {
            lock (this.frameGate)
            {
                FrameSession session = this.frames;
                if (session == null || session.Mapping != null)
                {
                    return;
                }

                lock (this.writeGate)
                {
                    if (this.records == null)
                    {
                        return;
                    }

                    try
                    {
                        session.TryWriteTcp(this.records.Stream);
                    }
                    catch (Exception error)
                    {
                        this.Abort("frame write failed: " + error.Message);
                    }
                }
            }
        }

        private void Run()
        {
            while (this.running)
            {
                try
                {
                    this.ServeOnce();
                }
                catch (ProtocolException error)
                {
                    this.log.Warning(
                        "link ended: " + error.Code.ToWireName() + ": " + error.Detail);
                }
                catch (Exception error)
                {
                    if (this.running)
                    {
                        this.log.Warning("link ended: " + error.Message);
                    }
                }
                finally
                {
                    this.Teardown();
                }

                if (!this.running)
                {
                    break;
                }

                if (this.delayMs > this.options.ReconnectDelayMs)
                {
                    this.delayMs = Math.Min(5000, this.delayMs + 1000);
                }

                Thread.Sleep(this.delayMs);
            }
        }

        private void ServeOnce()
        {
            string directory = RendezvousFile.FindRuntimeDirectory(this.options.RendezvousDirectory);
            Rendezvous rendezvous = RendezvousFile.Read(directory);
            this.log.Info(
                "rendezvous " + directory + " port=" + rendezvous.Port
                + " session=" + rendezvous.Session);

            Transport requested = this.RequestedTransport();
            var tcp = new TcpClient();
            this.client = tcp;
            tcp.Connect(IPAddress.Loopback, rendezvous.Port);
            tcp.NoDelay = true;
            NetworkStream network = tcp.GetStream();
            network.ReadTimeout = this.options.HandshakeTimeoutMs;
            this.stream = network;
            this.records = new ControlRecords(network);
            Interlocked.Exchange(ref this.lastSeenMs, this.clock.ElapsedMilliseconds);

            this.Send(new Hello
            {
                Token = rendezvous.Token,
                Side = "ultrakill",
                ProtocolMin = ProtocolMin,
                ProtocolMax = ProtocolMax,
                Transport = requested,
                Plugin = PluginIdentity.Name + " " + PluginIdentity.Version,
                Game = this.gameVersion,
                Pid = (uint)Process.GetCurrentProcess().Id,
            });

            RecordContext control = RecordContext.Control();
            Welcome welcome = this.ReadHandshake<Welcome>(control, "welcome");
            if (welcome.Session != rendezvous.Session)
            {
                this.SendError(ErrorCode.HandshakeFailed, "the session changed since the rendezvous file");
                throw new ProtocolException(
                    ErrorCode.HandshakeFailed, "welcome session differs from the rendezvous file");
            }

            if (welcome.Protocol < ProtocolMin
                || welcome.Protocol > ProtocolMax
                || welcome.Protocol < rendezvous.ProtocolMin
                || welcome.Protocol > rendezvous.ProtocolMax)
            {
                this.SendError(
                    ErrorCode.UnsupportedVersion,
                    "no common protocol version",
                    ProtocolMin,
                    ProtocolMax);
                throw new ProtocolException(
                    ErrorCode.UnsupportedVersion,
                    "welcome protocol " + welcome.Protocol + " is outside the shared range");
            }

            this.negotiatedProtocol = welcome.Protocol;

            if (welcome.Transport != requested)
            {
                this.SendError(
                    ErrorCode.HandshakeFailed,
                    "the mod answered transport " + welcome.Transport.ToWireName()
                    + " for a " + requested.ToWireName() + " request");
                throw new ProtocolException(
                    ErrorCode.HandshakeFailed,
                    "welcome transport " + welcome.Transport.ToWireName()
                    + " differs from the requested " + requested.ToWireName());
            }

            this.heartbeatMs = welcome.HeartbeatMs;
            this.timeoutMs = welcome.TimeoutMs;
            network.ReadTimeout = welcome.TimeoutMs;
            this.log.Info(
                "welcome protocol=" + welcome.Protocol
                + " transport=" + welcome.Transport.ToWireName()
                + " frame=" + welcome.Frame.WidthMax + "x" + welcome.Frame.HeightMax
                + " planes=" + welcome.Frame.MaxPlanes
                + " stride=" + welcome.Frame.SlotStride
                + " heartbeat_ms=" + welcome.HeartbeatMs
                + " timeout_ms=" + welcome.TimeoutMs);

            FrameSession session;
            try
            {
                session = FrameSession.Open(welcome, directory);
            }
            catch (ProtocolException error)
            {
                this.SendError(error.Code, error.Detail);
                this.ConsiderTcpFallback(welcome, error.Code);
                throw;
            }

            lock (this.frameGate)
            {
                this.frames = session;
            }

            this.Send(new Ready
            {
                Session = welcome.Session,
                Transport = welcome.Transport,
                Mapping = session.Mapping,
            });

            RecordContext negotiated = RecordContext.Session(
                welcome.Transport, welcome.Frame.SlotStride);
            ReadyAck ack;
            try
            {
                ack = this.ReadHandshake<ReadyAck>(negotiated, "ready_ack");
            }
            catch (ProtocolException error)
            {
                this.ConsiderTcpFallback(welcome, error.Code);
                throw;
            }

            if (ack.Session != welcome.Session)
            {
                this.SendError(ErrorCode.HandshakeFailed, "ready_ack session differs");
                throw new ProtocolException(
                    ErrorCode.HandshakeFailed, "ready_ack session differs from welcome");
            }

            this.worldId = 0;
            this.stateSeq = 0;
            this.hudSeq = 0;
            this.effectsSeq = 0;
            this.lastInputSeq = 0;
            this.nextStateMs = 0;
            this.nextHudMs = 0;
            this.nextEffectsMs = 0;
            this.v1Mode = false;
            this.closed = false;
            this.delayMs = this.options.ReconnectDelayMs;
            this.connected = true;
            this.log.Info("handshake complete session=" + welcome.Session);
            this.listener.OnLinkReady(welcome);
            this.heartbeat = new Timer(this.Heartbeat, null, this.heartbeatMs, this.heartbeatMs);
            this.ReadLoop(negotiated);
        }

        private void ReadLoop(RecordContext context)
        {
            while (this.running && !this.closed)
            {
                Record record = this.records.Read(context);
                Interlocked.Exchange(ref this.lastSeenMs, this.clock.ElapsedMilliseconds);
                if (record.Kind == RecordKind.Section)
                {
                    this.listener.OnSection(record.Payload);
                    continue;
                }

                if (record.Kind != RecordKind.Json)
                {
                    throw new ProtocolException(
                        ErrorCode.ProtocolError,
                        "the mod sent a " + record.Kind + " record");
                }

                Message message = Message.Decode(record.Payload);
                if (this.options.LogProtocolRecords)
                {
                    this.log.Debug("recv " + message.TypeName);
                }

                this.Handle(message);
            }
        }

        private void Handle(Message message)
        {
            var ping = message as Ping;
            if (ping != null)
            {
                this.Send(new Pong { Id = ping.Id, Ts = ping.Ts });
                return;
            }

            var pong = message as Pong;
            if (pong != null)
            {
                if (pong.Id == this.lastPingId)
                {
                    this.lastPingId = 0;
                }

                return;
            }

            var input = message as Input;
            if (input != null)
            {
                if ((long)input.Seq <= this.lastInputSeq)
                {
                    return;
                }

                this.lastInputSeq = (long)input.Seq;
                if (this.focus.AcceptsInput && this.v1Mode)
                {
                    this.feeder.Apply(input);
                    this.appliedInputs++;
                }

                return;
            }

            var reset = message as InputReset;
            if (reset != null)
            {
                this.feeder.ReleaseAll();
                this.log.Info("input reset: " + reset.Reason.ToWireName());
                return;
            }

            var focusMessage = message as Focus;
            if (focusMessage != null)
            {
                this.focus.Apply(focusMessage.Focused, focusMessage.Playing);
                this.feeder.SetPointerVisible(this.focus.PointerVisible);
                if (!this.focus.AcceptsInput)
                {
                    this.feeder.ReleaseAll();
                }

                this.log.Info("focus " + this.focus.Describe());
                this.listener.OnFocus(focusMessage);
                return;
            }

            var pointer = message as Pointer;
            if (pointer != null)
            {
                this.feeder.SetPointerVisible(pointer.Visible && this.focus.PointerVisible);
                return;
            }

            var pause = message as Pause;
            if (pause != null)
            {
                this.listener.OnPause(pause);
                return;
            }

            var world = message as World;
            if (world != null)
            {
                this.worldId = (int)world.Id;
                this.log.Info("world id=" + world.Id + " dimension=" + world.Dimension);
                this.listener.OnWorld(world);
                return;
            }

            var worldClose = message as WorldClose;
            if (worldClose != null)
            {
                if (worldClose.Id == this.WorldId)
                {
                    this.worldId = 0;
                }

                this.listener.OnWorldClose(worldClose);
                return;
            }

            var player = message as Player;
            if (player != null)
            {
                this.listener.OnPlayer(player);
                return;
            }

            var unload = message as SectionUnload;
            if (unload != null)
            {
                this.listener.OnSectionUnload(unload);
                return;
            }

            var block = message as BlockDef;
            if (block != null)
            {
                this.listener.OnBlockDef(block);
                return;
            }

            var request = message as UKMC.Protocol.Switch;
            if (request != null)
            {
                SwitchAck ack = this.listener.ApplySwitch(request) ?? new SwitchAck
                {
                    Seq = request.Seq,
                    V1 = false,
                    Ok = false,
                    Error = "no switch handler answered",
                };
                ack.Seq = request.Seq;
                if (!ack.Ok)
                {
                    ack.V1 = false;
                }

                this.v1Mode = ack.V1;
                if (!ack.V1)
                {
                    this.feeder.ReleaseAll();
                }

                this.Send(ack);
                this.log.Info(
                    "switch seq=" + request.Seq + " requested=" + (request.V1 ? "v1" : "steve")
                    + " applied=" + (ack.V1 ? "v1" : "steve") + " ok=" + ack.Ok);
                return;
            }

            var bye = message as Bye;
            if (bye != null)
            {
                this.log.Info("peer said bye: " + bye.Reason);
                this.closeReason = "peer bye: " + bye.Reason;
                this.closed = true;
                return;
            }

            var error = message as Error;
            if (error != null)
            {
                this.log.Warning(
                    "peer error " + error.Code.ToWireName() + ": " + error.Message);
                this.closeReason = "peer error " + error.Code.ToWireName();
                this.closed = true;
                return;
            }

            throw new ProtocolException(
                ErrorCode.ProtocolError,
                "unexpected message " + message.TypeName + " after the handshake");
        }

        private T ReadHandshake<T>(RecordContext context, string what) where T : Message
        {
            Message message = this.records.ReadMessage(context);
            Interlocked.Exchange(ref this.lastSeenMs, this.clock.ElapsedMilliseconds);
            var error = message as Error;
            if (error != null)
            {
                throw new ProtocolException(
                    error.Code, "the mod rejected the handshake: " + error.Message);
            }

            T typed = message as T;
            if (typed == null)
            {
                throw new ProtocolException(
                    ErrorCode.HandshakeFailed,
                    "expected " + what + ", got " + message.TypeName);
            }

            typed.CheckFrom(MessageSide.Mod);
            return typed;
        }

        private void Heartbeat(object state)
        {
            try
            {
                if (!this.running || !this.connected)
                {
                    return;
                }

                this.pingId++;
                this.lastPingId = this.pingId;
                this.Send(new Ping
                {
                    Id = this.pingId,
                    Ts = (ulong)this.clock.ElapsedMilliseconds,
                });

                long silence = this.clock.ElapsedMilliseconds - Interlocked.Read(ref this.lastSeenMs);
                if (silence > this.timeoutMs)
                {
                    this.log.Warning("link silent for " + this.timeoutMs + " ms, closing");
                    this.Abort("heartbeat timeout after " + silence + " ms");
                }
            }
            catch (Exception error)
            {
                this.Abort("heartbeat failed: " + error.Message);
            }
        }

        private Transport RequestedTransport()
        {
            if (this.useTcpFallback)
            {
                return Transport.Tcp;
            }

            return this.options.Transport == FrameTransportPreference.Tcp
                ? Transport.Tcp
                : Transport.Shm;
        }

        private void ConsiderTcpFallback(Welcome welcome, ErrorCode code)
        {
            if (this.options.Transport != FrameTransportPreference.Auto
                || welcome.Transport != Transport.Shm
                || this.useTcpFallback)
            {
                return;
            }

            this.useTcpFallback = true;
            this.log.Warning(
                "shared mapping failed with " + code.ToWireName()
                + ", retrying over the tcp fallback");
        }

        private void Send(Message message)
        {
            lock (this.writeGate)
            {
                if (this.records == null)
                {
                    return;
                }

                try
                {
                    if (this.options.LogProtocolRecords)
                    {
                        this.log.Debug("send " + message.TypeName);
                    }

                    this.records.Write(message);
                }
                catch (Exception error)
                {
                    this.Abort("send failed: " + error.Message);
                }
            }
        }

        private void SendError(ErrorCode code, string detail, ushort? min = null, ushort? max = null)
        {
            try
            {
                this.Send(new Error
                {
                    Code = code,
                    Message = detail,
                    Min = min,
                    Max = max,
                });
            }
            catch (Exception error)
            {
                this.log.Debug("error record failed: " + error.Message);
            }
        }

        private void Abort(string reason)
        {
            this.closeReason = reason;
            this.closed = true;
            TcpClient connection = this.client;
            try
            {
                connection?.Close();
            }
            catch (Exception)
            {
                // closing is best effort
            }
        }

        private void Teardown()
        {
            bool hadSession = this.connected;
            this.connected = false;
            Timer timer = this.heartbeat;
            this.heartbeat = null;
            timer?.Dispose();
            lock (this.writeGate)
            {
                this.records = null;
            }

            lock (this.frameGate)
            {
                if (this.frames != null)
                {
                    this.frames.Dispose();
                    this.frames = null;
                }
            }

            this.stream = null;
            this.client = null;
            this.worldId = 0;
            this.v1Mode = false;
            this.feeder.ReleaseAll();
            this.feeder.SetPointerVisible(false);
            if (hadSession)
            {
                string reason = this.closeReason;
                this.closeReason = "";
                this.listener.OnLinkClosed(reason);
            }
        }
    }
}
