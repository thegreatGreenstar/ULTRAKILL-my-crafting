// SPDX-License-Identifier: MIT
// Compact UTF-8 JSON output for protocol payloads.
//
// Numbers keep their raw text when they came from a parser and otherwise use
// invariant formatting. Strings escape only what JSON requires.

using System;
using System.Text;

namespace UKMC.Protocol
{
    /// <summary>Serializes a <see cref="JsonValue"/> as compact UTF-8 JSON.</summary>
    public static class JsonWriter
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false, true);

        /// <summary>Serialize one value as compact UTF-8 JSON without a byte-order mark.</summary>
        public static byte[] ToUtf8(JsonValue value)
        {
            if (value == null)
            {
                throw ProtocolException.BadMessage("cannot encode JSON: value is missing");
            }
            var builder = new StringBuilder();
            Write(builder, value);
            try
            {
                return Utf8NoBom.GetBytes(builder.ToString());
            }
            catch (EncoderFallbackException error)
            {
                throw ProtocolException.BadMessage("cannot encode JSON: " + error.Message);
            }
        }

        /// <summary>Serialize one value as compact JSON text.</summary>
        public static string ToText(JsonValue value)
        {
            var builder = new StringBuilder();
            Write(builder, value);
            return builder.ToString();
        }

        private static void Write(StringBuilder builder, JsonValue value)
        {
            switch (value.Kind)
            {
                case JsonKind.Null:
                    builder.Append("null");
                    break;
                case JsonKind.Bool:
                    builder.Append(((JsonBool)value).Value ? "true" : "false");
                    break;
                case JsonKind.Number:
                    builder.Append(((JsonNumber)value).Raw);
                    break;
                case JsonKind.String:
                    WriteString(builder, ((JsonString)value).Value);
                    break;
                case JsonKind.Array:
                    var array = (JsonArray)value;
                    builder.Append('[');
                    for (int index = 0; index < array.Count; index++)
                    {
                        if (index > 0)
                        {
                            builder.Append(',');
                        }
                        Write(builder, array[index]);
                    }
                    builder.Append(']');
                    break;
                case JsonKind.Object:
                    var obj = (JsonObject)value;
                    builder.Append('{');
                    for (int index = 0; index < obj.Count; index++)
                    {
                        if (index > 0)
                        {
                            builder.Append(',');
                        }
                        WriteString(builder, obj.Keys[index]);
                        builder.Append(':');
                        builder.Append(ToText(obj.Get(obj.Keys[index])));
                    }
                    builder.Append('}');
                    break;
                default:
                    throw ProtocolException.BadMessage("cannot encode JSON: unknown value kind");
            }
        }

        private static void WriteString(StringBuilder builder, string text)
        {
            builder.Append('"');
            foreach (char c in text)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            builder.Append("\\u");
                            builder.Append(((int)c).ToString("x4"));
                        }
                        else
                        {
                            builder.Append(c);
                        }
                        break;
                }
            }
            builder.Append('"');
        }
    }
}
