// SPDX-License-Identifier: MIT
// The typed JSON control messages of protocol version 1.
//
// Each class mirrors one table in `docs/protocol.md`. Unknown object fields
// are ignored so an extension does not break an older reader. Missing fields,
// wrong types, out-of-range values and unknown enum values are `bad_message`.

using System;
using System.Collections.Generic;

namespace UKMC.Protocol
{
    /// <summary>Frame mapping or TCP frame parameters in `welcome`.</summary>
    public sealed class FrameDescriptor
    {
        public byte SlotCount { get; set; }

        public ushort SlotHeaderSize { get; set; }

        public uint SlotStride { get; set; }

        public ushort WidthMax { get; set; }

        public ushort HeightMax { get; set; }

        public byte MaxPlanes { get; set; }

        /// <summary>Filename inside the session directory, for `shm` only.</summary>
        public string File { get; set; }

        /// <summary>Exact mapping file size, for `shm` only.</summary>
        public ulong? Size { get; set; }

        /// <summary>Linux `st_dev` of the frame file, for `shm` only.</summary>
        public string Dev { get; set; }

        /// <summary>Linux `st_ino` of the frame file, for `shm` only.</summary>
        public string Ino { get; set; }

        public static FrameDescriptor FromJson(JsonObject obj)
        {
            var frame = new FrameDescriptor();
            frame.SlotCount = JsonRead.U8Field(obj, "welcome.frame.slot_count", "slot_count");
            frame.SlotHeaderSize = JsonRead.U16Field(obj, "welcome.frame.slot_header_size", "slot_header_size");
            frame.SlotStride = JsonRead.U32Field(obj, "welcome.frame.slot_stride", "slot_stride");
            frame.WidthMax = JsonRead.U16Field(obj, "welcome.frame.width_max", "width_max");
            frame.HeightMax = JsonRead.U16Field(obj, "welcome.frame.height_max", "height_max");
            frame.MaxPlanes = JsonRead.U8Field(obj, "welcome.frame.max_planes", "max_planes");
            frame.File = JsonRead.StringField(obj, "welcome.frame.file", "file", false);
            if (obj.ContainsKey("size"))
            {
                frame.Size = JsonRead.U64Field(obj, "welcome.frame.size", "size");
            }
            frame.Dev = JsonRead.StringField(obj, "welcome.frame.dev", "dev", false);
            frame.Ino = JsonRead.StringField(obj, "welcome.frame.ino", "ino", false);
            return frame;
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("slot_count", JsonNumber.From((long)SlotCount));
            obj.Add("slot_header_size", JsonNumber.From((long)SlotHeaderSize));
            obj.Add("slot_stride", JsonNumber.From((long)SlotStride));
            obj.Add("width_max", JsonNumber.From((long)WidthMax));
            obj.Add("height_max", JsonNumber.From((long)HeightMax));
            obj.Add("max_planes", JsonNumber.From((long)MaxPlanes));
            if (File != null)
            {
                obj.Add("file", new JsonString(File));
            }
            if (Size.HasValue)
            {
                obj.Add("size", JsonNumber.From(Size.Value));
            }
            if (Dev != null)
            {
                obj.Add("dev", new JsonString(Dev));
            }
            if (Ino != null)
            {
                obj.Add("ino", new JsonString(Ino));
            }
            return obj;
        }

        /// <summary>Validate the descriptor for the chosen transport and session.</summary>
        public void Validate(Transport transport, string session)
        {
            if (SlotCount != 3)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame.slot_count: expected 3, got " + SlotCount);
            }
            if (SlotHeaderSize != 128)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame.slot_header_size: expected 128, got " + SlotHeaderSize);
            }
            if (SlotStride < FrameConstants.MinSlotStride
                || SlotStride > FrameConstants.MaxSlotStride)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame.slot_stride: " + SlotStride
                    + " outside " + FrameConstants.MinSlotStride
                    + "..=" + FrameConstants.MaxSlotStride);
            }
            if (SlotStride % 64 != 0)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame.slot_stride: not a multiple of 64");
            }
            if (WidthMax < 1 || WidthMax > 1024)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame.width_max: outside 1..=1024");
            }
            if (HeightMax < 1 || HeightMax > 1024)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame.height_max: outside 1..=1024");
            }
            if (MaxPlanes < 1 || MaxPlanes > 3)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame.max_planes: outside 1..=3");
            }
            ulong color = (ulong)WidthMax * HeightMax * 4;
            ulong planes = color;
            if (MaxPlanes >= 2)
            {
                planes += (ulong)Check.Align4(WidthMax) * HeightMax;
            }
            if (MaxPlanes >= 3)
            {
                planes += color;
            }
            if (planes > FrameConstants.MaxPlaneBytes)
            {
                throw ProtocolException.BadMessage(
                    "welcome.frame: plane budget " + planes
                    + " exceeds " + FrameConstants.MaxPlaneBytes);
            }
            switch (transport)
            {
                case Transport.Shm:
                    if (File == null)
                    {
                        throw ProtocolException.BadMessage(
                            "welcome.frame.file: missing for shm");
                    }
                    Check.String("welcome.frame.file", File, 1, 64);
                    string expected = "frame-" + session + ".bin";
                    if (File != expected)
                    {
                        throw ProtocolException.BadMessage(
                            "welcome.frame.file: expected \"" + expected
                            + "\", got \"" + File + "\"");
                    }
                    if (!Size.HasValue)
                    {
                        throw ProtocolException.BadMessage(
                            "welcome.frame.size: missing for shm");
                    }
                    ulong expectedSize = FrameConstants.Slot0Offset + 3UL * SlotStride;
                    if (Size.Value != expectedSize)
                    {
                        throw ProtocolException.BadMessage(
                            "welcome.frame.size: expected " + expectedSize
                            + ", got " + Size.Value);
                    }
                    if (Dev == null)
                    {
                        throw ProtocolException.BadMessage(
                            "welcome.frame.dev: missing for shm");
                    }
                    if (Ino == null)
                    {
                        throw ProtocolException.BadMessage(
                            "welcome.frame.ino: missing for shm");
                    }
                    Check.DecimalU64("welcome.frame.dev", Dev);
                    Check.DecimalU64("welcome.frame.ino", Ino);
                    break;
                case Transport.Tcp:
                    foreach (var pair in new[]
                    {
                        new KeyValuePair<string, bool>("file", File != null),
                        new KeyValuePair<string, bool>("size", Size.HasValue),
                        new KeyValuePair<string, bool>("dev", Dev != null),
                        new KeyValuePair<string, bool>("ino", Ino != null),
                    })
                    {
                        if (pair.Value)
                        {
                            throw ProtocolException.BadMessage(
                                "welcome.frame." + pair.Key + ": must be absent for tcp");
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>Plugin to mod, first record.</summary>
    public sealed class Hello : Message
    {
        public string Token { get; set; }

        public string Side { get; set; }

        public ushort ProtocolMin { get; set; }

        public ushort ProtocolMax { get; set; }

        public Transport Transport { get; set; }

        public string Plugin { get; set; }

        public string Game { get; set; }

        public uint Pid { get; set; }

        public override string TypeName
        {
            get { return "hello"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Plugin; }
        }

        public static Hello FromJson(JsonObject obj)
        {
            var message = new Hello();
            message.Token = JsonRead.StringField(obj, "hello.token", "token", true);
            message.Side = JsonRead.StringField(obj, "hello.side", "side", true);
            message.ProtocolMin = JsonRead.U16Field(obj, "hello.protocol_min", "protocol_min");
            message.ProtocolMax = JsonRead.U16Field(obj, "hello.protocol_max", "protocol_max");
            message.Transport = JsonRead.EnumField<Transport>(
                obj, "hello.transport", "transport", TransportWire.ParseWire);
            message.Plugin = JsonRead.StringField(obj, "hello.plugin", "plugin", true);
            message.Game = JsonRead.StringField(obj, "hello.game", "game", true);
            message.Pid = JsonRead.U32Field(obj, "hello.pid", "pid");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("token", new JsonString(Token));
            obj.Add("side", new JsonString(Side));
            obj.Add("protocol_min", JsonNumber.From((long)ProtocolMin));
            obj.Add("protocol_max", JsonNumber.From((long)ProtocolMax));
            obj.Add("transport", new JsonString(Transport.ToWireName()));
            obj.Add("plugin", new JsonString(Plugin));
            obj.Add("game", new JsonString(Game));
            obj.Add("pid", JsonNumber.From((long)Pid));
            return obj;
        }

        public override void Validate()
        {
            Check.Hex32("hello.token", Token);
            if (Side != "ultrakill")
            {
                throw ProtocolException.BadMessage(
                    "hello.side: expected \"ultrakill\", got \"" + Side + "\"");
            }
            try
            {
                VersionRange.New(ProtocolMin, ProtocolMax);
            }
            catch (ProtocolException error)
            {
                throw ProtocolException.BadMessage("hello: " + error.Detail);
            }
            Check.String("hello.plugin", Plugin, 1, 64);
            Check.String("hello.game", Game, 1, 64);
            if (Pid == 0)
            {
                throw ProtocolException.BadMessage("hello.pid: must be nonzero");
            }
        }
    }

    /// <summary>Mod to plugin, reply to `hello`.</summary>
    public sealed class Welcome : Message
    {
        public string Side { get; set; }

        public ushort Protocol { get; set; }

        public string Session { get; set; }

        public Transport Transport { get; set; }

        public FrameDescriptor Frame { get; set; }

        public ushort HeartbeatMs { get; set; }

        public ushort TimeoutMs { get; set; }

        /// <summary>Mod version for logs, wire name `mod`.</summary>
        public string ModVersion { get; set; }

        public override string TypeName
        {
            get { return "welcome"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static Welcome FromJson(JsonObject obj)
        {
            var message = new Welcome();
            message.Side = JsonRead.StringField(obj, "welcome.side", "side", true);
            message.Protocol = JsonRead.U16Field(obj, "welcome.protocol", "protocol");
            message.Session = JsonRead.StringField(obj, "welcome.session", "session", true);
            message.Transport = JsonRead.EnumField<Transport>(
                obj, "welcome.transport", "transport", TransportWire.ParseWire);
            JsonObject frame = JsonRead.ObjectField(obj, "welcome.frame", "frame", true);
            message.Frame = FrameDescriptor.FromJson(frame);
            message.HeartbeatMs = JsonRead.U16Field(obj, "welcome.heartbeat_ms", "heartbeat_ms");
            message.TimeoutMs = JsonRead.U16Field(obj, "welcome.timeout_ms", "timeout_ms");
            message.ModVersion = JsonRead.StringField(obj, "welcome.mod", "mod", true);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("side", new JsonString(Side));
            obj.Add("protocol", JsonNumber.From((long)Protocol));
            obj.Add("session", new JsonString(Session));
            obj.Add("transport", new JsonString(Transport.ToWireName()));
            obj.Add("frame", Frame.ToJson());
            obj.Add("heartbeat_ms", JsonNumber.From((long)HeartbeatMs));
            obj.Add("timeout_ms", JsonNumber.From((long)TimeoutMs));
            obj.Add("mod", new JsonString(ModVersion));
            return obj;
        }

        public override void Validate()
        {
            if (Side != "horizon")
            {
                throw ProtocolException.BadMessage(
                    "welcome.side: expected \"horizon\", got \"" + Side + "\"");
            }
            if (Protocol == 0)
            {
                throw ProtocolException.BadMessage("welcome.protocol: must be nonzero");
            }
            Check.Hex32("welcome.session", Session);
            Frame.Validate(Transport, Session);
            if (HeartbeatMs < 100 || HeartbeatMs > 5000)
            {
                throw ProtocolException.BadMessage(
                    "welcome.heartbeat_ms: outside 100..=5000");
            }
            if (TimeoutMs < 2 * HeartbeatMs || TimeoutMs > 30000)
            {
                throw ProtocolException.BadMessage(
                    "welcome.timeout_ms: outside 2 * heartbeat_ms..=30000");
            }
            Check.String("welcome.mod", ModVersion, 1, 64);
        }
    }

    /// <summary>Observed identity of the mapped frame file.</summary>
    public sealed class Mapping
    {
        public string Dev { get; set; }

        public string Ino { get; set; }

        public ulong Size { get; set; }

        public static Mapping FromJson(JsonObject obj)
        {
            var mapping = new Mapping();
            mapping.Dev = JsonRead.StringField(obj, "ready.mapping.dev", "dev", true);
            mapping.Ino = JsonRead.StringField(obj, "ready.mapping.ino", "ino", true);
            mapping.Size = JsonRead.U64Field(obj, "ready.mapping.size", "size");
            return mapping;
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("dev", new JsonString(Dev));
            obj.Add("ino", new JsonString(Ino));
            obj.Add("size", JsonNumber.From(Size));
            return obj;
        }

        public void Validate()
        {
            Check.DecimalU64("ready.mapping.dev", Dev);
            Check.DecimalU64("ready.mapping.ino", Ino);
        }
    }

    /// <summary>Plugin to mod, after it has opened and validated the mapping.</summary>
    public sealed class Ready : Message
    {
        public string Session { get; set; }

        public Transport Transport { get; set; }

        /// <summary>Observed identity of the mapped file, required for `shm`.</summary>
        public Mapping Mapping { get; set; }

        public override string TypeName
        {
            get { return "ready"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Plugin; }
        }

        public static Ready FromJson(JsonObject obj)
        {
            var message = new Ready();
            message.Session = JsonRead.StringField(obj, "ready.session", "session", true);
            message.Transport = JsonRead.EnumField<Transport>(
                obj, "ready.transport", "transport", TransportWire.ParseWire);
            JsonObject mapping = JsonRead.ObjectField(obj, "ready.mapping", "mapping", false);
            message.Mapping = mapping == null ? null : Mapping.FromJson(mapping);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("session", new JsonString(Session));
            obj.Add("transport", new JsonString(Transport.ToWireName()));
            if (Mapping != null)
            {
                obj.Add("mapping", Mapping.ToJson());
            }
            return obj;
        }

        public override void Validate()
        {
            Check.Hex32("ready.session", Session);
            if (Transport == Transport.Shm && Mapping == null)
            {
                throw ProtocolException.BadMessage("ready.mapping: required for shm");
            }
            if (Transport == Transport.Tcp && Mapping != null)
            {
                throw ProtocolException.BadMessage("ready.mapping: must be absent for tcp");
            }
            if (Mapping != null)
            {
                Mapping.Validate();
            }
        }

        /// <summary>Compare the plugin's observed mapping with what the mod sent and saw.</summary>
        public void CheckMapping(FrameDescriptor frame, string ownDev, string ownIno)
        {
            if (Transport == Transport.Tcp)
            {
                return;
            }
            if (Mapping == null)
            {
                throw new ProtocolException(
                    ErrorCode.MappingMismatch, "ready.mapping is missing for shm");
            }
            try
            {
                Mapping.Validate();
            }
            catch (ProtocolException error)
            {
                throw new ProtocolException(
                    ErrorCode.MappingMismatch, "ready.mapping: " + error.Detail);
            }
            if (!frame.Size.HasValue)
            {
                throw new ProtocolException(
                    ErrorCode.MappingMismatch, "welcome.frame.size is missing for shm");
            }
            if (Mapping.Size != frame.Size.Value)
            {
                throw new ProtocolException(
                    ErrorCode.MappingMismatch,
                    "ready.mapping.size " + Mapping.Size
                    + " does not match welcome " + frame.Size.Value);
            }
            string frameDev = frame.Dev ?? "";
            if (Mapping.Dev != ownDev || Mapping.Dev != frameDev)
            {
                throw new ProtocolException(
                    ErrorCode.MappingMismatch, "ready.mapping.dev does not match");
            }
            string frameIno = frame.Ino ?? "";
            if (Mapping.Ino != ownIno || Mapping.Ino != frameIno)
            {
                throw new ProtocolException(
                    ErrorCode.MappingMismatch, "ready.mapping.ino does not match");
            }
        }
    }

    /// <summary>Mod to plugin, last handshake record.</summary>
    public sealed class ReadyAck : Message
    {
        public string Session { get; set; }

        public override string TypeName
        {
            get { return "ready_ack"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static ReadyAck FromJson(JsonObject obj)
        {
            var message = new ReadyAck();
            message.Session = JsonRead.StringField(obj, "ready_ack.session", "session", true);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("session", new JsonString(Session));
            return obj;
        }

        public override void Validate()
        {
            Check.Hex32("ready_ack.session", Session);
        }
    }

    /// <summary>Heartbeat request.</summary>
    public sealed class Ping : Message
    {
        public uint Id { get; set; }

        public ulong Ts { get; set; }

        public override string TypeName
        {
            get { return "ping"; }
        }

        public static Ping FromJson(JsonObject obj)
        {
            var message = new Ping();
            message.Id = JsonRead.U32Field(obj, "ping.id", "id");
            message.Ts = JsonRead.U64Field(obj, "ping.ts", "ts");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("id", JsonNumber.From((long)Id));
            obj.Add("ts", JsonNumber.From(Ts));
            return obj;
        }

        public override void Validate()
        {
            Check.U53("ping.ts", Ts);
        }
    }

    /// <summary>Heartbeat reply, echoing the ping.</summary>
    public sealed class Pong : Message
    {
        public uint Id { get; set; }

        public ulong Ts { get; set; }

        public override string TypeName
        {
            get { return "pong"; }
        }

        public static Pong FromJson(JsonObject obj)
        {
            var message = new Pong();
            message.Id = JsonRead.U32Field(obj, "pong.id", "id");
            message.Ts = JsonRead.U64Field(obj, "pong.ts", "ts");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("id", JsonNumber.From((long)Id));
            obj.Add("ts", JsonNumber.From(Ts));
            return obj;
        }

        public override void Validate()
        {
            Check.U53("pong.ts", Ts);
        }
    }

    /// <summary>Fatal or handshake-local error.</summary>
    public sealed class Error : Message
    {
        public ErrorCode Code { get; set; }

        /// <summary>Lowest supported version, required for `unsupported_version`.</summary>
        public ushort? Min { get; set; }

        /// <summary>Highest supported version, required for `unsupported_version`.</summary>
        public ushort? Max { get; set; }

        public string Message { get; set; }

        public override string TypeName
        {
            get { return "error"; }
        }

        public static Error FromJson(JsonObject obj)
        {
            var message = new Error();
            string code = JsonRead.StringField(obj, "error.code", "code", true);
            ErrorCode? parsed = ErrorCodeWire.ParseWire(code);
            if (!parsed.HasValue)
            {
                throw ProtocolException.BadMessage(
                    "error.code: unknown value \"" + code + "\"");
            }
            message.Code = parsed.Value;
            if (obj.ContainsKey("min"))
            {
                message.Min = JsonRead.U16Field(obj, "error.min", "min");
            }
            if (obj.ContainsKey("max"))
            {
                message.Max = JsonRead.U16Field(obj, "error.max", "max");
            }
            message.Message = JsonRead.StringField(obj, "error.message", "message", true);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("code", new JsonString(Code.ToWireName()));
            if (Min.HasValue)
            {
                obj.Add("min", JsonNumber.From((long)Min.Value));
            }
            if (Max.HasValue)
            {
                obj.Add("max", JsonNumber.From((long)Max.Value));
            }
            obj.Add("message", new JsonString(Message));
            return obj;
        }

        public override void Validate()
        {
            Check.String("error.message", Message, 0, 256);
            if (Code == ErrorCode.UnsupportedVersion)
            {
                if (!Min.HasValue || !Max.HasValue)
                {
                    throw ProtocolException.BadMessage(
                        "error.min and error.max: required when code is unsupported_version");
                }
                if (Min.Value == 0)
                {
                    throw ProtocolException.BadMessage("error.min: must be nonzero");
                }
                if (Max.Value < Min.Value)
                {
                    throw ProtocolException.BadMessage(
                        "error.max: must be at least error.min");
                }
            }
            else if (Min.HasValue || Max.HasValue)
            {
                throw ProtocolException.BadMessage(
                    "error.min and error.max: only allowed when code is unsupported_version");
            }
        }
    }

    /// <summary>Orderly close.</summary>
    public sealed class Bye : Message
    {
        public string Reason { get; set; }

        public override string TypeName
        {
            get { return "bye"; }
        }

        public static Bye FromJson(JsonObject obj)
        {
            var message = new Bye();
            message.Reason = JsonRead.StringField(obj, "bye.reason", "reason", true);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("reason", new JsonString(Reason));
            return obj;
        }

        public override void Validate()
        {
            Check.String("bye.reason", Reason, 0, 64);
        }
    }

    /// <summary>Mod to plugin input snapshot.</summary>
    public sealed class Input : Message
    {
        public ulong Seq { get; set; }

        /// <summary>`[strafe, forward]`, wire name `move`.</summary>
        public float[] Move { get; set; }

        /// <summary>`[yaw_delta_deg, pitch_delta_deg]` since the previous `input`.</summary>
        public float[] Look { get; set; }

        /// <summary>Signed wheel notches since the previous `input`.</summary>
        public int Wheel { get; set; }

        /// <summary>Currently held logical actions.</summary>
        public List<Action> Actions { get; set; }

        public override string TypeName
        {
            get { return "input"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static Input FromJson(JsonObject obj)
        {
            var message = new Input();
            message.Seq = JsonRead.U64Field(obj, "input.seq", "seq");
            message.Move = JsonRead.F32Array(obj, "input.move", "move", 2);
            message.Look = JsonRead.F32Array(obj, "input.look", "look", 2);
            message.Wheel = JsonRead.I32Field(obj, "input.wheel", "wheel");
            message.Actions = JsonRead.EnumArray<Action>(
                obj, "input.actions", "actions", ActionWire.ParseWire);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            var move = new JsonArray();
            move.Add(JsonNumber.From(Move[0]));
            move.Add(JsonNumber.From(Move[1]));
            obj.Add("move", move);
            var look = new JsonArray();
            look.Add(JsonNumber.From(Look[0]));
            look.Add(JsonNumber.From(Look[1]));
            obj.Add("look", look);
            obj.Add("wheel", JsonNumber.From((long)Wheel));
            var actions = new JsonArray();
            foreach (Action action in Actions)
            {
                actions.Add(new JsonString(action.ToWireName()));
            }
            obj.Add("actions", actions);
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("input.seq", Seq);
            Check.F32s("input.move", Move, -1f, 1f);
            Check.F32s("input.look", Look, -3600f, 3600f);
            if (Actions.Count > 32)
            {
                throw ProtocolException.MessageTooLarge(
                    "input.actions: " + Actions.Count + " entries, maximum 32");
            }
            Check.Unique("input.actions", Actions);
        }
    }

    /// <summary>Mod to plugin, release all virtual input.</summary>
    public sealed class InputReset : Message
    {
        public ulong Seq { get; set; }

        public ResetReason Reason { get; set; }

        public override string TypeName
        {
            get { return "input_reset"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static InputReset FromJson(JsonObject obj)
        {
            var message = new InputReset();
            message.Seq = JsonRead.U64Field(obj, "input_reset.seq", "seq");
            message.Reason = JsonRead.EnumField<ResetReason>(
                obj, "input_reset.reason", "reason", ResetReasonWire.ParseWire);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            obj.Add("reason", new JsonString(Reason.ToWireName()));
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("input_reset.seq", Seq);
        }
    }

    /// <summary>Mod to plugin cursor state.</summary>
    public sealed class Pointer : Message
    {
        public ulong Seq { get; set; }

        public float X { get; set; }

        public float Y { get; set; }

        public bool Visible { get; set; }

        public bool Left { get; set; }

        public bool Middle { get; set; }

        public bool Right { get; set; }

        public override string TypeName
        {
            get { return "pointer"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static Pointer FromJson(JsonObject obj)
        {
            var message = new Pointer();
            message.Seq = JsonRead.U64Field(obj, "pointer.seq", "seq");
            message.X = JsonRead.F32Field(obj, "pointer.x", "x");
            message.Y = JsonRead.F32Field(obj, "pointer.y", "y");
            message.Visible = JsonRead.BoolField(obj, "pointer.visible", "visible");
            message.Left = JsonRead.BoolField(obj, "pointer.left", "left");
            message.Middle = JsonRead.BoolField(obj, "pointer.middle", "middle");
            message.Right = JsonRead.BoolField(obj, "pointer.right", "right");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            obj.Add("x", JsonNumber.From(X));
            obj.Add("y", JsonNumber.From(Y));
            obj.Add("visible", new JsonBool(Visible));
            obj.Add("left", new JsonBool(Left));
            obj.Add("middle", new JsonBool(Middle));
            obj.Add("right", new JsonBool(Right));
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("pointer.seq", Seq);
            Check.F32("pointer.x", X, 0f, 1f);
            Check.F32("pointer.y", Y, 0f, 1f);
        }
    }

    /// <summary>Mod to plugin window and play focus.</summary>
    public sealed class Focus : Message
    {
        public bool Focused { get; set; }

        public bool Playing { get; set; }

        public override string TypeName
        {
            get { return "focus"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static Focus FromJson(JsonObject obj)
        {
            var message = new Focus();
            message.Focused = JsonRead.BoolField(obj, "focus.focused", "focused");
            message.Playing = JsonRead.BoolField(obj, "focus.playing", "playing");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("focused", new JsonBool(Focused));
            obj.Add("playing", new JsonBool(Playing));
            return obj;
        }

        public override void Validate()
        {
        }
    }

    /// <summary>Either side: that side's pause state, so pausing one game pauses the other and unpausing either resumes both.</summary>
    public sealed class Pause : Message
    {
        public bool Paused { get; set; }

        public override string TypeName
        {
            get { return "pause"; }
        }

        public override MessageSide? Sender
        {
            get { return null; }
        }

        public static Pause FromJson(JsonObject obj)
        {
            var message = new Pause();
            message.Paused = JsonRead.BoolField(obj, "pause.paused", "paused");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("paused", new JsonBool(Paused));
            return obj;
        }

        public override void Validate()
        {
        }
    }

    /// <summary>Plugin to mod V1 camera and pose.</summary>
    public sealed class State : Message
    {
        public ulong Seq { get; set; }

        public uint WorldId { get; set; }

        public WorldMode Mode { get; set; }

        /// <summary>V1 camera position `[x, y, z]` in world blocks.</summary>
        public double[] Pos { get; set; }

        /// <summary>Camera orientation `[yaw, pitch, roll]` in degrees.</summary>
        public float[] Rot { get; set; }

        public float Fov { get; set; }

        /// <summary>V1 feet position `[x, y, z]` in world blocks.</summary>
        public double[] Feet { get; set; }

        /// <summary>V1 velocity `[x, y, z]` in blocks per second.</summary>
        public double[] Velocity { get; set; }

        public bool OnGround { get; set; }

        public override string TypeName
        {
            get { return "state"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Plugin; }
        }

        public static State FromJson(JsonObject obj)
        {
            var message = new State();
            message.Seq = JsonRead.U64Field(obj, "state.seq", "seq");
            message.WorldId = JsonRead.U32Field(obj, "state.world_id", "world_id");
            message.Mode = JsonRead.EnumField<WorldMode>(
                obj, "state.mode", "mode", WorldModeWire.ParseWire);
            message.Pos = JsonRead.F64Array(obj, "state.pos", "pos", 3);
            message.Rot = JsonRead.F32Array(obj, "state.rot", "rot", 3);
            message.Fov = JsonRead.F32Field(obj, "state.fov", "fov");
            message.Feet = JsonRead.F64Array(obj, "state.feet", "feet", 3);
            message.Velocity = JsonRead.F64Array(obj, "state.velocity", "velocity", 3);
            message.OnGround = JsonRead.BoolField(obj, "state.on_ground", "on_ground");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            obj.Add("world_id", JsonNumber.From((long)WorldId));
            obj.Add("mode", new JsonString(Mode.ToWireName()));
            obj.Add("pos", DoubleArray(Pos));
            obj.Add("rot", FloatArray(Rot));
            obj.Add("fov", JsonNumber.From(Fov));
            obj.Add("feet", DoubleArray(Feet));
            obj.Add("velocity", DoubleArray(Velocity));
            obj.Add("on_ground", new JsonBool(OnGround));
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("state.seq", Seq);
            Check.NonZero("state.world_id", WorldId);
            Check.F64s("state.pos", Pos, -30000000.0, 30000000.0);
            Check.F32("state.rot[0]", Rot[0], -180f, 180f);
            Check.F32("state.rot[1]", Rot[1], -90f, 90f);
            Check.F32("state.rot[2]", Rot[2], -180f, 180f);
            Check.F32("state.fov", Fov, 1f, 179f);
            Check.F64s("state.feet", Feet, -30000000.0, 30000000.0);
            Check.F64s("state.velocity", Velocity, -10000.0, 10000.0);
        }

        internal static JsonArray FloatArray(float[] values)
        {
            var array = new JsonArray();
            foreach (float value in values)
            {
                array.Add(JsonNumber.From(value));
            }
            return array;
        }

        internal static JsonArray DoubleArray(double[] values)
        {
            var array = new JsonArray();
            foreach (double value in values)
            {
                array.Add(JsonNumber.From(value));
            }
            return array;
        }
    }

    /// <summary>Style meter part of a HUD snapshot.</summary>
    public sealed class HudStyle
    {
        /// <summary>Style rank label, empty when none.</summary>
        public string Rank { get; set; }

        /// <summary>Current rank meter fill.</summary>
        public float Meter { get; set; }

        /// <summary>Current style score.</summary>
        public uint Score { get; set; }

        public static HudStyle FromJson(JsonObject obj)
        {
            var style = new HudStyle();
            style.Rank = JsonRead.StringField(obj, "hud.style.rank", "rank", true);
            style.Meter = JsonRead.F32Field(obj, "hud.style.meter", "meter");
            style.Score = JsonRead.U32Field(obj, "hud.style.score", "score");
            return style;
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("rank", new JsonString(Rank));
            obj.Add("meter", JsonNumber.From(Meter));
            obj.Add("score", JsonNumber.From((long)Score));
            return obj;
        }

        public void Validate()
        {
            Check.String("hud.style.rank", Rank, 0, 4);
            Check.F32("hud.style.meter", Meter, 0f, 1f);
        }
    }

    /// <summary>Active weapon part of a HUD snapshot.</summary>
    public sealed class HudWeapon
    {
        public byte Slot { get; set; }

        /// <summary>Weapon display name for logs and fallback.</summary>
        public string Name { get; set; }

        public byte Variation { get; set; }

        public bool Alt { get; set; }

        /// <summary>Current ammo, -1 when not applicable.</summary>
        public int Ammo { get; set; }

        /// <summary>Maximum ammo, -1 when not applicable.</summary>
        public int MaxAmmo { get; set; }

        public static HudWeapon FromJson(JsonObject obj)
        {
            var weapon = new HudWeapon();
            weapon.Slot = JsonRead.U8Field(obj, "hud.weapon.slot", "slot");
            weapon.Name = JsonRead.StringField(obj, "hud.weapon.name", "name", true);
            weapon.Variation = JsonRead.U8Field(obj, "hud.weapon.variation", "variation");
            weapon.Alt = JsonRead.BoolField(obj, "hud.weapon.alt", "alt");
            weapon.Ammo = JsonRead.I32Field(obj, "hud.weapon.ammo", "ammo");
            weapon.MaxAmmo = JsonRead.I32Field(obj, "hud.weapon.max_ammo", "max_ammo");
            return weapon;
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("slot", JsonNumber.From((long)Slot));
            obj.Add("name", new JsonString(Name));
            obj.Add("variation", JsonNumber.From((long)Variation));
            obj.Add("alt", new JsonBool(Alt));
            obj.Add("ammo", JsonNumber.From((long)Ammo));
            obj.Add("max_ammo", JsonNumber.From((long)MaxAmmo));
            return obj;
        }

        public void Validate()
        {
            if (Slot < 1 || Slot > 5)
            {
                throw ProtocolException.BadMessage("hud.weapon.slot: outside 1..=5");
            }
            Check.String("hud.weapon.name", Name, 0, 32);
            if (Ammo < -1)
            {
                throw ProtocolException.BadMessage("hud.weapon.ammo: below -1");
            }
            if (MaxAmmo < -1)
            {
                throw ProtocolException.BadMessage("hud.weapon.max_ammo: below -1");
            }
        }
    }

    /// <summary>Parry warning part of a HUD snapshot.</summary>
    public sealed class HudParry
    {
        public bool Warning { get; set; }

        /// <summary>Remaining parry window in milliseconds.</summary>
        public uint WindowMs { get; set; }

        public static HudParry FromJson(JsonObject obj)
        {
            var parry = new HudParry();
            parry.Warning = JsonRead.BoolField(obj, "hud.parry.warning", "warning");
            parry.WindowMs = JsonRead.U32Field(obj, "hud.parry.window_ms", "window_ms");
            return parry;
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("warning", new JsonBool(Warning));
            obj.Add("window_ms", JsonNumber.From((long)WindowMs));
            return obj;
        }
    }

    /// <summary>Short notice part of a HUD snapshot.</summary>
    public sealed class HudNotice
    {
        /// <summary>Display text, empty for no notice.</summary>
        public string Text { get; set; }

        /// <summary>Remaining display time in milliseconds.</summary>
        public uint TtlMs { get; set; }

        public static HudNotice FromJson(JsonObject obj)
        {
            var notice = new HudNotice();
            notice.Text = JsonRead.StringField(obj, "hud.notice.text", "text", true);
            notice.TtlMs = JsonRead.U32Field(obj, "hud.notice.ttl_ms", "ttl_ms");
            return notice;
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("text", new JsonString(Text));
            obj.Add("ttl_ms", JsonNumber.From((long)TtlMs));
            return obj;
        }

        public void Validate()
        {
            Check.String("hud.notice.text", Text, 0, 128);
        }
    }

    /// <summary>Plugin to mod V1 HUD snapshot.</summary>
    public sealed class Hud : Message
    {
        public ulong Seq { get; set; }

        public bool Visible { get; set; }

        public float Health { get; set; }

        public float MaxHealth { get; set; }

        /// <summary>Stamina fraction, absent when the plugin cannot report it.</summary>
        public float? Stamina { get; set; }

        /// <summary>Health points locked by hard damage, absent when unknown.</summary>
        public float? HardDamage { get; set; }

        public HudStyle Style { get; set; }

        public HudWeapon Weapon { get; set; }

        /// <summary>Active arm name for the overlay.</summary>
        public string Arm { get; set; }

        public HudParry Parry { get; set; }

        public HudNotice Notice { get; set; }

        public override string TypeName
        {
            get { return "hud"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Plugin; }
        }

        public static Hud FromJson(JsonObject obj)
        {
            var message = new Hud();
            message.Seq = JsonRead.U64Field(obj, "hud.seq", "seq");
            message.Visible = JsonRead.BoolField(obj, "hud.visible", "visible");
            message.Health = JsonRead.F32Field(obj, "hud.health", "health");
            message.MaxHealth = JsonRead.F32Field(obj, "hud.max_health", "max_health");
            message.Stamina = JsonRead.OptionalF32Field(obj, "hud.stamina", "stamina");
            message.HardDamage = JsonRead.OptionalF32Field(obj, "hud.hard_damage", "hard_damage");
            message.Style = HudStyle.FromJson(
                JsonRead.ObjectField(obj, "hud.style", "style", true));
            message.Weapon = HudWeapon.FromJson(
                JsonRead.ObjectField(obj, "hud.weapon", "weapon", true));
            message.Arm = JsonRead.StringField(obj, "hud.arm", "arm", true);
            message.Parry = HudParry.FromJson(
                JsonRead.ObjectField(obj, "hud.parry", "parry", true));
            message.Notice = HudNotice.FromJson(
                JsonRead.ObjectField(obj, "hud.notice", "notice", true));
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            obj.Add("visible", new JsonBool(Visible));
            obj.Add("health", JsonNumber.From(Health));
            obj.Add("max_health", JsonNumber.From(MaxHealth));
            if (Stamina.HasValue)
            {
                obj.Add("stamina", JsonNumber.From(Stamina.Value));
            }
            if (HardDamage.HasValue)
            {
                obj.Add("hard_damage", JsonNumber.From(HardDamage.Value));
            }
            obj.Add("style", Style.ToJson());
            obj.Add("weapon", Weapon.ToJson());
            obj.Add("arm", new JsonString(Arm));
            obj.Add("parry", Parry.ToJson());
            obj.Add("notice", Notice.ToJson());
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("hud.seq", Seq);
            Check.F32("hud.health", Health, 0f, 1000000f);
            Check.F32("hud.max_health", MaxHealth, 0.001f, 1000000f);
            if (Stamina.HasValue)
            {
                Check.F32("hud.stamina", Stamina.Value, 0f, 1f);
            }
            if (HardDamage.HasValue)
            {
                Check.F32("hud.hard_damage", HardDamage.Value, 0f, 1000000f);
            }
            Style.Validate();
            Weapon.Validate();
            Check.String("hud.arm", Arm, 0, 16);
            Notice.Validate();
        }
    }

    /// <summary>Kinds of ULTRAKILL world object mirrored into Minecraft.</summary>
    public enum EffectKind
    {
        Nail,
        Rocket,
        Grenade,
        Coin,
        Harpoon,
        BlackHole,
        Gasoline,
        Blood,
        Explosion,
        MuzzleFlash,
        Beam,

        /// <summary>
        /// Minotaur poison cloud. Prep work, not verified in game: a future
        /// rule gives V1 no poison status, spawning a cloud for a poison
        /// source instead, while lingering poison damages outright in its
        /// radius like lava.
        /// </summary>
        PoisonCloud,
    }

    /// <summary>One mirrored ULTRAKILL object, in Minecraft world blocks.</summary>
    public sealed class Effect
    {
        /// <summary>Matches the wire's per-message cap.</summary>
        public const int MaxItems = 1024;

        /// <summary>
        /// Longest remaining lifetime carried for one effect: Minecraft's
        /// default item despawn, 6000 ticks at 20 TPS.
        /// </summary>
        public const uint MaxTtlMs = 300000;

        /// <summary>Stable for the object's lifetime, so the mod can follow it.</summary>
        public uint Id { get; set; }

        public EffectKind Kind { get; set; }

        public double X { get; set; }

        public double Y { get; set; }

        public double Z { get; set; }

        /// <summary>Rotation quaternion `[x, y, z, w]`.</summary>
        public float Rx { get; set; }

        public float Ry { get; set; }

        public float Rz { get; set; }

        public float Rw { get; set; }

        public float Vx { get; set; }

        public float Vy { get; set; }

        public float Vz { get; set; }

        public float Scale { get; set; }

        /// <summary>Remaining lifetime, 0 when the object persists until destroyed.</summary>
        public uint TtlMs { get; set; }

        /// <summary>The object has come to rest, such as a nail in a wall.</summary>
        public bool Stuck { get; set; }

        public static EffectKind? ParseKind(string text)
        {
            switch (text)
            {
                case "nail": return EffectKind.Nail;
                case "rocket": return EffectKind.Rocket;
                case "grenade": return EffectKind.Grenade;
                case "coin": return EffectKind.Coin;
                case "harpoon": return EffectKind.Harpoon;
                case "black_hole": return EffectKind.BlackHole;
                case "gasoline": return EffectKind.Gasoline;
                case "blood": return EffectKind.Blood;
                case "explosion": return EffectKind.Explosion;
                case "muzzle_flash": return EffectKind.MuzzleFlash;
                case "beam": return EffectKind.Beam;
                case "poison_cloud": return EffectKind.PoisonCloud;
                default: return null;
            }
        }

        public static string KindName(EffectKind kind)
        {
            switch (kind)
            {
                case EffectKind.Nail: return "nail";
                case EffectKind.Rocket: return "rocket";
                case EffectKind.Grenade: return "grenade";
                case EffectKind.Coin: return "coin";
                case EffectKind.Harpoon: return "harpoon";
                case EffectKind.BlackHole: return "black_hole";
                case EffectKind.Gasoline: return "gasoline";
                case EffectKind.Blood: return "blood";
                case EffectKind.Explosion: return "explosion";
                case EffectKind.MuzzleFlash: return "muzzle_flash";
                case EffectKind.Beam: return "beam";
                case EffectKind.PoisonCloud: return "poison_cloud";
                default: throw new ArgumentOutOfRangeException("kind");
            }
        }

        public static Effect FromJson(JsonObject obj, int index)
        {
            string path = "effects.items[" + index + "]";
            var effect = new Effect();
            effect.Id = JsonRead.U32Field(obj, path + ".id", "id");
            effect.Kind = JsonRead.EnumField(obj, path + ".kind", "kind", ParseKind);
            effect.X = JsonRead.NumberField(obj, path + ".x", "x").DoubleValue;
            effect.Y = JsonRead.NumberField(obj, path + ".y", "y").DoubleValue;
            effect.Z = JsonRead.NumberField(obj, path + ".z", "z").DoubleValue;
            effect.Rx = JsonRead.F32Field(obj, path + ".rx", "rx");
            effect.Ry = JsonRead.F32Field(obj, path + ".ry", "ry");
            effect.Rz = JsonRead.F32Field(obj, path + ".rz", "rz");
            effect.Rw = JsonRead.F32Field(obj, path + ".rw", "rw");
            effect.Vx = JsonRead.F32Field(obj, path + ".vx", "vx");
            effect.Vy = JsonRead.F32Field(obj, path + ".vy", "vy");
            effect.Vz = JsonRead.F32Field(obj, path + ".vz", "vz");
            effect.Scale = JsonRead.F32Field(obj, path + ".scale", "scale");
            effect.TtlMs = JsonRead.U32Field(obj, path + ".ttl_ms", "ttl_ms");
            effect.Stuck = JsonRead.BoolField(obj, path + ".stuck", "stuck");
            return effect;
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("id", JsonNumber.From((long)Id));
            obj.Add("kind", new JsonString(KindName(Kind)));
            obj.Add("x", JsonNumber.From(X));
            obj.Add("y", JsonNumber.From(Y));
            obj.Add("z", JsonNumber.From(Z));
            obj.Add("rx", JsonNumber.From(Rx));
            obj.Add("ry", JsonNumber.From(Ry));
            obj.Add("rz", JsonNumber.From(Rz));
            obj.Add("rw", JsonNumber.From(Rw));
            obj.Add("vx", JsonNumber.From(Vx));
            obj.Add("vy", JsonNumber.From(Vy));
            obj.Add("vz", JsonNumber.From(Vz));
            obj.Add("scale", JsonNumber.From(Scale));
            obj.Add("ttl_ms", JsonNumber.From((long)TtlMs));
            obj.Add("stuck", new JsonBool(Stuck));
            return obj;
        }

        public void Validate(int index)
        {
            string path = "effects.items[" + index + "]";
            Check.NonZero(path + ".id", Id);
            Check.F64(path + ".x", X, -30000000.0, 30000000.0);
            Check.F64(path + ".y", Y, -30000000.0, 30000000.0);
            Check.F64(path + ".z", Z, -30000000.0, 30000000.0);
            Check.F32(path + ".rx", Rx, -1f, 1f);
            Check.F32(path + ".ry", Ry, -1f, 1f);
            Check.F32(path + ".rz", Rz, -1f, 1f);
            Check.F32(path + ".rw", Rw, -1f, 1f);
            Check.F32(path + ".vx", Vx, -10000f, 10000f);
            Check.F32(path + ".vy", Vy, -10000f, 10000f);
            Check.F32(path + ".vz", Vz, -10000f, 10000f);
            Check.F32(path + ".scale", Scale, 0.001f, 100f);
            if (TtlMs > MaxTtlMs)
            {
                throw ProtocolException.BadMessage(
                    path + ".ttl_ms: " + TtlMs + " above " + MaxTtlMs);
            }
        }
    }

    /// <summary>Plugin to mod, the ULTRAKILL world objects to mirror this instant.</summary>
    public sealed class Effects : Message
    {
        public ulong Seq { get; set; }

        public uint WorldId { get; set; }

        public List<Effect> Items { get; set; }

        public override string TypeName
        {
            get { return "effects"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Plugin; }
        }

        public static Effects FromJson(JsonObject obj)
        {
            var message = new Effects();
            message.Seq = JsonRead.U64Field(obj, "effects.seq", "seq");
            message.WorldId = JsonRead.U32Field(obj, "effects.world_id", "world_id");
            JsonValue value = JsonRead.Required(obj, "effects.items", "items");
            var array = value as JsonArray;
            if (array == null)
            {
                throw ProtocolException.BadMessage("effects.items: expected an array");
            }
            var items = new List<Effect>();
            for (int index = 0; index < array.Count; index++)
            {
                var entry = array[index] as JsonObject;
                if (entry == null)
                {
                    throw ProtocolException.BadMessage(
                        "effects.items[" + index + "]: expected an object");
                }
                items.Add(Effect.FromJson(entry, index));
            }
            message.Items = items;
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            obj.Add("world_id", JsonNumber.From((long)WorldId));
            var items = new JsonArray();
            foreach (Effect effect in Items)
            {
                items.Add(effect.ToJson());
            }
            obj.Add("items", items);
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("effects.seq", Seq);
            Check.NonZero("effects.world_id", WorldId);
            if (Items.Count > Effect.MaxItems)
            {
                throw ProtocolException.MessageTooLarge(
                    "effects.items: " + Items.Count + " entries, maximum " + Effect.MaxItems);
            }
            var ids = new HashSet<uint>();
            for (int index = 0; index < Items.Count; index++)
            {
                Effect effect = Items[index];
                effect.Validate(index);
                if (!ids.Add(effect.Id))
                {
                    throw ProtocolException.BadMessage(
                        "effects.items: id " + effect.Id + " appears twice");
                }
            }
        }
    }

    /// <summary>Mod to plugin, open or replace the world.</summary>
    public sealed class World : Message
    {
        public uint Id { get; set; }

        /// <summary>Namespaced dimension id, for example `minecraft:overworld`.</summary>
        public string Dimension { get; set; }

        /// <summary>Lowest world block Y.</summary>
        public int MinY { get; set; }

        /// <summary>Highest world block Y.</summary>
        public int MaxY { get; set; }

        /// <summary>Initial center position `[x, y, z]` in world blocks.</summary>
        public double[] At { get; set; }

        public override string TypeName
        {
            get { return "world"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static World FromJson(JsonObject obj)
        {
            var message = new World();
            message.Id = JsonRead.U32Field(obj, "world.id", "id");
            message.Dimension = JsonRead.StringField(obj, "world.dimension", "dimension", true);
            message.MinY = JsonRead.I32Field(obj, "world.min_y", "min_y");
            message.MaxY = JsonRead.I32Field(obj, "world.max_y", "max_y");
            message.At = JsonRead.F64Array(obj, "world.at", "at", 3);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("id", JsonNumber.From((long)Id));
            obj.Add("dimension", new JsonString(Dimension));
            obj.Add("min_y", JsonNumber.From((long)MinY));
            obj.Add("max_y", JsonNumber.From((long)MaxY));
            obj.Add("at", State.DoubleArray(At));
            return obj;
        }

        public override void Validate()
        {
            Check.NonZero("world.id", Id);
            Check.String("world.dimension", Dimension, 1, 64);
            if (MinY < -4096 || MinY > 4096)
            {
                throw ProtocolException.BadMessage("world.min_y: outside -4096..=4096");
            }
            if (MaxY < MinY || MaxY > 4096)
            {
                throw ProtocolException.BadMessage("world.max_y: outside min_y..=4096");
            }
            Check.F64s("world.at", At, -30000000.0, 30000000.0);
        }
    }

    /// <summary>Mod to plugin, close the world.</summary>
    public sealed class WorldClose : Message
    {
        public uint Id { get; set; }

        public override string TypeName
        {
            get { return "world_close"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static WorldClose FromJson(JsonObject obj)
        {
            var message = new WorldClose();
            message.Id = JsonRead.U32Field(obj, "world_close.id", "id");
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("id", JsonNumber.From((long)Id));
            return obj;
        }

        public override void Validate()
        {
            Check.NonZero("world_close.id", Id);
        }
    }

    /// <summary>Mod to plugin, player position, look and sky exposure.</summary>
    public sealed class Player : Message
    {
        public uint WorldId { get; set; }

        /// <summary>Player position `[x, y, z]` in world blocks.</summary>
        public double[] Pos { get; set; }

        /// <summary>Player orientation `[yaw, pitch]` in degrees.</summary>
        public float[] Rot { get; set; }

        /// <summary>Normalized sky light at the player.</summary>
        public float SkyLight { get; set; }

        /// <summary>Normalized block light at the player, absent when unreadable.</summary>
        public float? BlockLight { get; set; }

        /// <summary>Optional measured Horizon render rate in frames per second.</summary>
        public ushort? RenderFps { get; set; }

        public override string TypeName
        {
            get { return "player"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static Player FromJson(JsonObject obj)
        {
            var message = new Player();
            message.WorldId = JsonRead.U32Field(obj, "player.world_id", "world_id");
            message.Pos = JsonRead.F64Array(obj, "player.pos", "pos", 3);
            message.Rot = JsonRead.F32Array(obj, "player.rot", "rot", 2);
            message.SkyLight = JsonRead.F32Field(obj, "player.sky_light", "sky_light");
            message.BlockLight = JsonRead.OptionalF32Field(obj, "player.block_light", "block_light");
            if (obj.ContainsKey("render_fps"))
            {
                message.RenderFps = JsonRead.U16Field(obj, "player.render_fps", "render_fps");
            }
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("world_id", JsonNumber.From((long)WorldId));
            obj.Add("pos", State.DoubleArray(Pos));
            obj.Add("rot", State.FloatArray(Rot));
            obj.Add("sky_light", JsonNumber.From(SkyLight));
            if (BlockLight.HasValue)
            {
                obj.Add("block_light", JsonNumber.From(BlockLight.Value));
            }
            if (RenderFps.HasValue)
            {
                obj.Add("render_fps", JsonNumber.From((long)RenderFps.Value));
            }
            return obj;
        }

        public override void Validate()
        {
            Check.NonZero("player.world_id", WorldId);
            Check.F64s("player.pos", Pos, -30000000.0, 30000000.0);
            Check.F32("player.rot[0]", Rot[0], -180f, 180f);
            Check.F32("player.rot[1]", Rot[1], -90f, 90f);
            Check.F32("player.sky_light", SkyLight, 0f, 1f);
            if (BlockLight.HasValue)
            {
                Check.F32("player.block_light", BlockLight.Value, 0f, 1f);
            }
            if (RenderFps.HasValue && (RenderFps.Value < 1 || RenderFps.Value > 1000))
            {
                throw ProtocolException.BadMessage(
                    "player.render_fps: " + RenderFps.Value + " outside 1..=1000");
            }
        }
    }

    /// <summary>Mod to plugin, drop cached sections.</summary>
    public sealed class SectionUnload : Message
    {
        public uint WorldId { get; set; }

        /// <summary>Section coordinates `[sx, sy, sz]`, 0 to 256 unique entries.</summary>
        public List<int[]> Sections { get; set; }

        public override string TypeName
        {
            get { return "section_unload"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static SectionUnload FromJson(JsonObject obj)
        {
            var message = new SectionUnload();
            message.WorldId = JsonRead.U32Field(obj, "section_unload.world_id", "world_id");
            JsonValue value = JsonRead.Required(obj, "section_unload.sections", "sections");
            var array = value as JsonArray;
            if (array == null)
            {
                throw ProtocolException.BadMessage("section_unload.sections: expected an array");
            }
            var sections = new List<int[]>();
            for (int index = 0; index < array.Count; index++)
            {
                var entry = array[index] as JsonArray;
                if (entry == null || entry.Count != 3)
                {
                    throw ProtocolException.BadMessage(
                        "section_unload.sections[" + index + "]: expected 3 integers");
                }
                var triple = new int[3];
                for (int axis = 0; axis < 3; axis++)
                {
                    var number = entry[axis] as JsonNumber;
                    if (number == null || !JsonNumber.IsIntegerSyntax(number.Raw))
                    {
                        throw ProtocolException.BadMessage(
                            "section_unload.sections[" + index + "]: expected 3 integers");
                    }
                    double coordinate = number.DoubleValue;
                    if (coordinate < int.MinValue || coordinate > int.MaxValue)
                    {
                        throw ProtocolException.BadMessage(
                            "section_unload.sections[" + index + "]: expected an int32");
                    }
                    triple[axis] = (int)coordinate;
                }
                sections.Add(triple);
            }
            message.Sections = sections;
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("world_id", JsonNumber.From((long)WorldId));
            var sections = new JsonArray();
            foreach (int[] triple in Sections)
            {
                var entry = new JsonArray();
                entry.Add(JsonNumber.From((long)triple[0]));
                entry.Add(JsonNumber.From((long)triple[1]));
                entry.Add(JsonNumber.From((long)triple[2]));
                sections.Add(entry);
            }
            obj.Add("sections", sections);
            return obj;
        }

        public override void Validate()
        {
            Check.NonZero("section_unload.world_id", WorldId);
            if (Sections.Count > 256)
            {
                throw ProtocolException.MessageTooLarge(
                    "section_unload.sections: " + Sections.Count
                    + " entries, maximum 256");
            }
            var seen = new HashSet<string>();
            foreach (int[] triple in Sections)
            {
                string key = triple[0] + "," + triple[1] + "," + triple[2];
                if (!seen.Add(key))
                {
                    throw ProtocolException.BadMessage(
                        "section_unload.sections: duplicate ["
                        + triple[0] + ", " + triple[1] + ", " + triple[2] + "]");
                }
            }
        }
    }

    /// <summary>Mod to plugin, describe a block id.</summary>
    public sealed class BlockDef : Message
    {
        public uint Id { get; set; }

        /// <summary>Namespaced block name.</summary>
        public string Name { get; set; }

        public bool Solid { get; set; }

        public BlockShape Shape { get; set; }

        /// <summary>
        /// Collision boxes as `[min_x, min_y, min_z, max_x, max_y, max_z]`
        /// in unit block coordinates, required when the shape is `custom`.
        /// </summary>
        public List<float[]> Boxes { get; set; }

        public override string TypeName
        {
            get { return "block_def"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static BlockDef FromJson(JsonObject obj)
        {
            var message = new BlockDef();
            message.Id = JsonRead.U32Field(obj, "block_def.id", "id");
            message.Name = JsonRead.StringField(obj, "block_def.name", "name", true);
            message.Solid = JsonRead.BoolField(obj, "block_def.solid", "solid");
            message.Shape = JsonRead.EnumField<BlockShape>(
                obj, "block_def.shape", "shape", BlockShapeWire.ParseWire);
            JsonValue boxesValue;
            if (obj.TryGet("boxes", out boxesValue))
            {
                var array = boxesValue as JsonArray;
                if (array == null)
                {
                    throw ProtocolException.BadMessage("block_def.boxes: expected an array");
                }
                var boxes = new List<float[]>();
                for (int index = 0; index < array.Count; index++)
                {
                    var entry = array[index] as JsonArray;
                    if (entry == null || entry.Count != 6)
                    {
                        throw ProtocolException.BadMessage(
                            "block_def.boxes[" + index + "]: expected 6 numbers");
                    }
                    var box = new float[6];
                    for (int axis = 0; axis < 6; axis++)
                    {
                        var number = entry[axis] as JsonNumber;
                        if (number == null)
                        {
                            throw ProtocolException.BadMessage(
                                "block_def.boxes[" + index + "][" + axis
                                + "]: expected a number");
                        }
                        box[axis] = (float)number.DoubleValue;
                    }
                    boxes.Add(box);
                }
                message.Boxes = boxes;
            }
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("id", JsonNumber.From((long)Id));
            obj.Add("name", new JsonString(Name));
            obj.Add("solid", new JsonBool(Solid));
            obj.Add("shape", new JsonString(Shape.ToWireName()));
            if (Boxes != null)
            {
                var boxes = new JsonArray();
                foreach (float[] entry in Boxes)
                {
                    boxes.Add(State.FloatArray(entry));
                }
                obj.Add("boxes", boxes);
            }
            return obj;
        }

        public override void Validate()
        {
            Check.NonZero("block_def.id", Id);
            Check.String("block_def.name", Name, 1, 128);
            if (Boxes != null)
            {
                if (Boxes.Count > ProtocolConstants.MaxCollisionBoxes)
                {
                    throw ProtocolException.MessageTooLarge(
                        "block_def.boxes: " + Boxes.Count + " entries, maximum "
                        + ProtocolConstants.MaxCollisionBoxes);
                }
                for (int index = 0; index < Boxes.Count; index++)
                {
                    float[] entry = Boxes[index];
                    for (int axis = 0; axis < 6; axis++)
                    {
                        Check.F32(
                            "block_def.boxes[" + index + "][" + axis + "]",
                            entry[axis], 0f, 1f);
                    }
                    for (int axis = 0; axis < 3; axis++)
                    {
                        if (entry[axis] > entry[axis + 3])
                        {
                            throw ProtocolException.BadMessage(
                                "block_def.boxes[" + index
                                + "]: min above max on axis " + axis);
                        }
                    }
                }
            }
            if (Shape == BlockShape.Custom && Boxes == null)
            {
                throw ProtocolException.BadMessage(
                    "block_def.boxes: required when shape is custom");
            }
        }
    }

    /// <summary>Mod to plugin, request a V1/Steve mode.</summary>
    public sealed class Switch : Message
    {
        public ulong Seq { get; set; }

        /// <summary>True for V1 mode, false for Steve mode.</summary>
        public bool V1 { get; set; }

        public SwitchReason Reason { get; set; }

        public override string TypeName
        {
            get { return "switch"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Mod; }
        }

        public static Switch FromJson(JsonObject obj)
        {
            var message = new Switch();
            message.Seq = JsonRead.U64Field(obj, "switch.seq", "seq");
            message.V1 = JsonRead.BoolField(obj, "switch.v1", "v1");
            message.Reason = JsonRead.EnumField<SwitchReason>(
                obj, "switch.reason", "reason", SwitchReasonWire.ParseWire);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            obj.Add("v1", new JsonBool(V1));
            obj.Add("reason", new JsonString(Reason.ToWireName()));
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("switch.seq", Seq);
        }
    }

    /// <summary>Plugin to mod, acknowledge a mode request.</summary>
    public sealed class SwitchAck : Message
    {
        public ulong Seq { get; set; }

        /// <summary>Mode the plugin actually applied.</summary>
        public bool V1 { get; set; }

        /// <summary>Whether the request succeeded.</summary>
        public bool Ok { get; set; }

        /// <summary>Error detail when <see cref="Ok"/> is false, omitted when true.</summary>
        public string Error { get; set; }

        public override string TypeName
        {
            get { return "switch_ack"; }
        }

        public override MessageSide? Sender
        {
            get { return MessageSide.Plugin; }
        }

        public static SwitchAck FromJson(JsonObject obj)
        {
            var message = new SwitchAck();
            message.Seq = JsonRead.U64Field(obj, "switch_ack.seq", "seq");
            message.V1 = JsonRead.BoolField(obj, "switch_ack.v1", "v1");
            message.Ok = JsonRead.BoolField(obj, "switch_ack.ok", "ok");
            message.Error = JsonRead.StringField(obj, "switch_ack.error", "error", false);
            return message;
        }

        public override JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("t", new JsonString(TypeName));
            obj.Add("seq", JsonNumber.From(Seq));
            obj.Add("v1", new JsonBool(V1));
            obj.Add("ok", new JsonBool(Ok));
            if (Error != null)
            {
                obj.Add("error", new JsonString(Error));
            }
            return obj;
        }

        public override void Validate()
        {
            Check.Seq("switch_ack.seq", Seq);
            if (Ok && Error != null)
            {
                throw ProtocolException.BadMessage(
                    "switch_ack.error: must be omitted when ok is true");
            }
            if (!Ok && Error == null)
            {
                throw ProtocolException.BadMessage(
                    "switch_ack.error: required when ok is false");
            }
            if (Error != null)
            {
                Check.String("switch_ack.error", Error, 0, 128);
            }
        }
    }
}
