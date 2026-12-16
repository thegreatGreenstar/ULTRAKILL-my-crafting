// SPDX-License-Identifier: MIT
// The rendezvous file that tells the plugin where the control port is.

namespace UKMC.Protocol
{
    /// <summary>Contents of `rendezvous.json` in the private runtime directory.</summary>
    public sealed class Rendezvous
    {
        /// <summary>The only rendezvous file format version.</summary>
        public const byte RendezvousVersion = 1;

        /// <summary>The rendezvous file marker.</summary>
        public const string RendezvousMagic = "UKMC";

        /// <summary>Rendezvous file marker.</summary>
        public string Magic { get; set; }

        /// <summary>Rendezvous file format version.</summary>
        public byte Version { get; set; }

        /// <summary>Lowest protocol version the mod supports.</summary>
        public ushort ProtocolMin { get; set; }

        /// <summary>Highest protocol version the mod supports.</summary>
        public ushort ProtocolMax { get; set; }

        /// <summary>Session identifier, 32 lowercase hex characters.</summary>
        public string Session { get; set; }

        /// <summary>Bound loopback control port.</summary>
        public ushort Port { get; set; }

        /// <summary>128-bit control token, 32 lowercase hex characters.</summary>
        public string Token { get; set; }

        /// <summary>Mod process id for logs and diagnostics.</summary>
        public uint Pid { get; set; }

        /// <summary>Decode and validate a rendezvous file.</summary>
        public static Rendezvous Decode(byte[] bytes)
        {
            JsonValue value = JsonParser.Parse(bytes);
            var obj = value as JsonObject;
            if (obj == null)
            {
                throw ProtocolException.BadMessage("rendezvous: expected a JSON object");
            }
            var rendezvous = new Rendezvous();
            rendezvous.Magic = JsonRead.StringField(obj, "rendezvous.magic", "magic", true);
            rendezvous.Version = JsonRead.U8Field(obj, "rendezvous.version", "version");
            rendezvous.ProtocolMin = JsonRead.U16Field(obj, "rendezvous.protocol_min", "protocol_min");
            rendezvous.ProtocolMax = JsonRead.U16Field(obj, "rendezvous.protocol_max", "protocol_max");
            rendezvous.Session = JsonRead.StringField(obj, "rendezvous.session", "session", true);
            rendezvous.Port = JsonRead.U16Field(obj, "rendezvous.port", "port");
            rendezvous.Token = JsonRead.StringField(obj, "rendezvous.token", "token", true);
            rendezvous.Pid = JsonRead.U32Field(obj, "rendezvous.pid", "pid");
            rendezvous.Validate();
            return rendezvous;
        }

        /// <summary>Validate and encode a rendezvous file.</summary>
        public byte[] Encode()
        {
            Validate();
            return JsonWriter.ToUtf8(ToJson());
        }

        public JsonObject ToJson()
        {
            var obj = new JsonObject();
            obj.Add("magic", new JsonString(Magic));
            obj.Add("version", JsonNumber.From((long)Version));
            obj.Add("protocol_min", JsonNumber.From((long)ProtocolMin));
            obj.Add("protocol_max", JsonNumber.From((long)ProtocolMax));
            obj.Add("session", new JsonString(Session));
            obj.Add("port", JsonNumber.From((long)Port));
            obj.Add("token", new JsonString(Token));
            obj.Add("pid", JsonNumber.From((long)Pid));
            return obj;
        }

        public void Validate()
        {
            if (Magic != RendezvousMagic)
            {
                throw ProtocolException.BadMessage(
                    "rendezvous.magic: expected \"" + RendezvousMagic
                    + "\", got \"" + Magic + "\"");
            }
            if (Version != RendezvousVersion)
            {
                throw ProtocolException.BadMessage(
                    "rendezvous.version: expected " + RendezvousVersion
                    + ", got " + Version);
            }
            try
            {
                VersionRange.New(ProtocolMin, ProtocolMax);
            }
            catch (ProtocolException error)
            {
                throw ProtocolException.BadMessage("rendezvous: " + error.Detail);
            }
            if (!Hex.IsHex32(Session))
            {
                throw ProtocolException.BadMessage(
                    "rendezvous.session: expected 32 lowercase hexadecimal characters");
            }
            if (Port == 0)
            {
                throw ProtocolException.BadMessage("rendezvous.port: must be nonzero");
            }
            if (!Hex.IsHex32(Token))
            {
                throw ProtocolException.BadMessage(
                    "rendezvous.token: expected 32 lowercase hexadecimal characters");
            }
            if (Pid == 0)
            {
                throw ProtocolException.BadMessage("rendezvous.pid: must be nonzero");
            }
        }
    }
}
