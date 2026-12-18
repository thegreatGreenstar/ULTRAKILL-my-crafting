// SPDX-License-Identifier: MIT
// The JSON control messages of protocol version 1.
//
// Each class mirrors one table in `docs/protocol.md`. Decoding runs the strict
// JSON checks first, then the typed shape, then Validate() for the ranges,
// lengths and closed sets that the document states. Encoding validates before
// it writes, so an invalid value never reaches the wire.

using System;
using System.Collections.Generic;
using System.Globalization;

namespace UKMC.Protocol
{
    /// <summary>Which half sent a message. Some records are valid from either side.</summary>
    public enum MessageSide
    {
        Mod,
        Plugin,
    }

    /// <summary>One JSON control message.</summary>
    public abstract class Message
    {
        /// <summary>Every JSON message type name in versions 1 and 2.</summary>
        public static readonly string[] MessageTypes =
        {
            "hello",
            "welcome",
            "ready",
            "ready_ack",
            "ping",
            "pong",
            "error",
            "bye",
            "input",
            "input_reset",
            "pointer",
            "focus",
            "pause",
            "state",
            "hud",
            "effects",
            "world",
            "world_close",
            "player",
            "section_unload",
            "block_def",
            "switch",
            "switch_ack",
        };

        /// <summary>The `t` value of this message.</summary>
        public abstract string TypeName { get; }

        /// <summary>Build the JSON object sent on the wire, `t` first.</summary>
        public abstract JsonObject ToJson();

        /// <summary>Check every range, length and closed set in this message.</summary>
        public abstract void Validate();

        /// <summary>
        /// Which half sends this message, when it has a fixed sender.
        /// `null` when either side may send it.
        /// </summary>
        public virtual MessageSide? Sender
        {
            get { return null; }
        }

        /// <summary>Check that this message is allowed to arrive from `side`.</summary>
        public void CheckFrom(MessageSide side)
        {
            MessageSide? expected = Sender;
            if (expected.HasValue && expected.Value != side)
            {
                throw new ProtocolException(
                    ErrorCode.HandshakeFailed,
                    TypeName + " is not valid from " + side);
            }
        }

        /// <summary>Validate and encode one JSON control payload.</summary>
        public byte[] Encode()
        {
            Validate();
            return JsonWriter.ToUtf8(ToJson());
        }

        /// <summary>Decode and validate one JSON control payload.</summary>
        public static Message Decode(byte[] utf8)
        {
            if (utf8.Length > RecordConstants.MaxJsonPayload)
            {
                throw ProtocolException.MessageTooLarge(
                    "JSON payload is " + utf8.Length + " bytes, cap is "
                    + RecordConstants.MaxJsonPayload);
            }
            JsonValue value = JsonParser.Parse(utf8);
            var obj = value as JsonObject;
            if (obj == null)
            {
                throw ProtocolException.BadMessage("control message is not a JSON object");
            }
            JsonValue tagValue;
            if (!obj.TryGet("t", out tagValue))
            {
                throw ProtocolException.BadMessage("control message has no t field");
            }
            var tag = tagValue as JsonString;
            if (tag == null)
            {
                throw ProtocolException.BadMessage("control message t field is not a string");
            }
            string name = tag.Value;
            if (Array.IndexOf(MessageTypes, name) < 0)
            {
                throw ProtocolException.UnknownMessage(
                    "unknown message type \"" + name + "\"");
            }
            Message message = FromJson(name, obj);
            message.Validate();
            return message;
        }

        private static Message FromJson(string name, JsonObject obj)
        {
            switch (name)
            {
                case "hello": return Hello.FromJson(obj);
                case "welcome": return Welcome.FromJson(obj);
                case "ready": return Ready.FromJson(obj);
                case "ready_ack": return ReadyAck.FromJson(obj);
                case "ping": return Ping.FromJson(obj);
                case "pong": return Pong.FromJson(obj);
                case "error": return Error.FromJson(obj);
                case "bye": return Bye.FromJson(obj);
                case "input": return Input.FromJson(obj);
                case "input_reset": return InputReset.FromJson(obj);
                case "pointer": return Pointer.FromJson(obj);
                case "focus": return Focus.FromJson(obj);
                case "pause": return Pause.FromJson(obj);
                case "state": return State.FromJson(obj);
                case "hud": return Hud.FromJson(obj);
                case "effects": return Effects.FromJson(obj);
                case "world": return World.FromJson(obj);
                case "world_close": return WorldClose.FromJson(obj);
                case "player": return Player.FromJson(obj);
                case "section_unload": return SectionUnload.FromJson(obj);
                case "block_def": return BlockDef.FromJson(obj);
                case "switch": return Switch.FromJson(obj);
                case "switch_ack": return SwitchAck.FromJson(obj);
                default:
                    throw ProtocolException.UnknownMessage(
                        "unknown message type \"" + name + "\"");
            }
        }
    }

    /// <summary>Typed field reads that report `bad_message` with the field path.</summary>
    internal static class JsonRead
    {
        internal static JsonObject ObjectField(JsonObject obj, string path, string name, bool required)
        {
            JsonValue value;
            if (!obj.TryGet(name, out value))
            {
                if (required)
                {
                    throw ProtocolException.BadMessage(path + ": missing");
                }
                return null;
            }
            var nested = value as JsonObject;
            if (nested == null)
            {
                throw ProtocolException.BadMessage(path + ": expected an object");
            }
            return nested;
        }

        internal static string StringField(JsonObject obj, string path, string name, bool required)
        {
            JsonValue value;
            if (!obj.TryGet(name, out value))
            {
                if (required)
                {
                    throw ProtocolException.BadMessage(path + ": missing");
                }
                return null;
            }
            var text = value as JsonString;
            if (text == null)
            {
                throw ProtocolException.BadMessage(path + ": expected a string");
            }
            return text.Value;
        }

        internal static bool BoolField(JsonObject obj, string path, string name)
        {
            JsonValue value = Required(obj, path, name);
            var flag = value as JsonBool;
            if (flag == null)
            {
                throw ProtocolException.BadMessage(path + ": expected a boolean");
            }
            return flag.Value;
        }

        internal static JsonValue Required(JsonObject obj, string path, string name)
        {
            JsonValue value;
            if (!obj.TryGet(name, out value))
            {
                throw ProtocolException.BadMessage(path + ": missing");
            }
            return value;
        }

        internal static JsonNumber NumberField(JsonObject obj, string path, string name)
        {
            JsonValue value = Required(obj, path, name);
            var number = value as JsonNumber;
            if (number == null)
            {
                throw ProtocolException.BadMessage(path + ": expected a number");
            }
            return number;
        }

        internal static ulong U64Field(JsonObject obj, string path, string name)
        {
            JsonNumber number = NumberField(obj, path, name);
            ulong value;
            if (!JsonNumber.IsIntegerSyntax(number.Raw)
                || !ulong.TryParse(number.Raw, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            {
                throw ProtocolException.BadMessage(path + ": expected a uint64");
            }
            return value;
        }

        internal static uint U32Field(JsonObject obj, string path, string name)
        {
            ulong value = U64Field(obj, path, name);
            if (value > uint.MaxValue)
            {
                throw ProtocolException.BadMessage(path + ": expected a uint32");
            }
            return (uint)value;
        }

        internal static ushort U16Field(JsonObject obj, string path, string name)
        {
            ulong value = U64Field(obj, path, name);
            if (value > ushort.MaxValue)
            {
                throw ProtocolException.BadMessage(path + ": expected a uint16");
            }
            return (ushort)value;
        }

        internal static byte U8Field(JsonObject obj, string path, string name)
        {
            ulong value = U64Field(obj, path, name);
            if (value > byte.MaxValue)
            {
                throw ProtocolException.BadMessage(path + ": expected a uint8");
            }
            return (byte)value;
        }

        internal static long I64Field(JsonObject obj, string path, string name)
        {
            JsonNumber number = NumberField(obj, path, name);
            long value;
            if (!JsonNumber.IsIntegerSyntax(number.Raw)
                || !long.TryParse(number.Raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
            {
                throw ProtocolException.BadMessage(path + ": expected an int64");
            }
            return value;
        }

        internal static int I32Field(JsonObject obj, string path, string name)
        {
            long value = I64Field(obj, path, name);
            if (value < int.MinValue || value > int.MaxValue)
            {
                throw ProtocolException.BadMessage(path + ": expected an int32");
            }
            return (int)value;
        }

        internal static float F32Field(JsonObject obj, string path, string name)
        {
            JsonNumber number = NumberField(obj, path, name);
            return (float)number.DoubleValue;
        }

        internal static float? OptionalF32Field(JsonObject obj, string path, string name)
        {
            JsonValue value;
            if (!obj.TryGet(name, out value))
            {
                return null;
            }
            var number = value as JsonNumber;
            if (number == null)
            {
                throw ProtocolException.BadMessage(path + ": expected a number");
            }
            return (float)number.DoubleValue;
        }

        internal static float[] F32Array(JsonObject obj, string path, string name, int length)
        {
            JsonValue value = Required(obj, path, name);
            var array = value as JsonArray;
            if (array == null)
            {
                throw ProtocolException.BadMessage(path + ": expected an array");
            }
            if (array.Count != length)
            {
                throw ProtocolException.BadMessage(
                    path + ": expected an array of length " + length);
            }
            var result = new float[length];
            for (int index = 0; index < length; index++)
            {
                var number = array[index] as JsonNumber;
                if (number == null)
                {
                    throw ProtocolException.BadMessage(
                        path + "[" + index + "]: expected a number");
                }
                result[index] = (float)number.DoubleValue;
            }
            return result;
        }

        internal static double[] F64Array(JsonObject obj, string path, string name, int length)
        {
            JsonValue value = Required(obj, path, name);
            var array = value as JsonArray;
            if (array == null)
            {
                throw ProtocolException.BadMessage(path + ": expected an array");
            }
            if (array.Count != length)
            {
                throw ProtocolException.BadMessage(
                    path + ": expected an array of length " + length);
            }
            var result = new double[length];
            for (int index = 0; index < length; index++)
            {
                var number = array[index] as JsonNumber;
                if (number == null)
                {
                    throw ProtocolException.BadMessage(
                        path + "[" + index + "]: expected a number");
                }
                result[index] = number.DoubleValue;
            }
            return result;
        }

        internal static List<T> EnumArray<T>(
            JsonObject obj, string path, string name, Func<string, T?> parse)
            where T : struct
        {
            JsonValue value = Required(obj, path, name);
            var array = value as JsonArray;
            if (array == null)
            {
                throw ProtocolException.BadMessage(path + ": expected an array");
            }
            var result = new List<T>();
            for (int index = 0; index < array.Count; index++)
            {
                var text = array[index] as JsonString;
                if (text == null)
                {
                    throw ProtocolException.BadMessage(
                        path + "[" + index + "]: expected a string");
                }
                T? parsed = parse(text.Value);
                if (!parsed.HasValue)
                {
                    throw ProtocolException.BadMessage(
                        path + "[" + index + "]: unknown value \"" + text.Value + "\"");
                }
                result.Add(parsed.Value);
            }
            return result;
        }

        internal static T EnumField<T>(JsonObject obj, string path, string name, Func<string, T?> parse)
            where T : struct
        {
            string text = StringField(obj, path, name, true);
            T? parsed = parse(text);
            if (!parsed.HasValue)
            {
                throw ProtocolException.BadMessage(
                    path + ": unknown value \"" + text + "\"");
            }
            return parsed.Value;
        }
    }
}
