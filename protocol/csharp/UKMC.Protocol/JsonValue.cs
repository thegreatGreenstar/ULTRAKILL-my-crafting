// SPDX-License-Identifier: MIT
// The strict JSON value tree used for protocol payloads.
//
// A JsonObject keeps its fields in order and rejects duplicate keys on parse
// and on add. A JsonNumber keeps the raw text and the parsed value so an
// encoder can round-trip integers exactly.

using System;
using System.Collections.Generic;

namespace UKMC.Protocol
{
    /// <summary>Kind of a JSON value.</summary>
    public enum JsonKind
    {
        Null,
        Bool,
        Number,
        String,
        Array,
        Object,
    }

    /// <summary>One JSON value.</summary>
    public abstract class JsonValue
    {
        public abstract JsonKind Kind { get; }
    }

    /// <summary>The JSON <c>null</c> value.</summary>
    public sealed class JsonNull : JsonValue
    {
        public static readonly JsonNull Instance = new JsonNull();

        private JsonNull()
        {
        }

        public override JsonKind Kind
        {
            get { return JsonKind.Null; }
        }
    }

    /// <summary>A JSON boolean.</summary>
    public sealed class JsonBool : JsonValue
    {
        public bool Value { get; private set; }

        public JsonBool(bool value)
        {
            Value = value;
        }

        public override JsonKind Kind
        {
            get { return JsonKind.Bool; }
        }
    }

    /// <summary>A JSON number: the raw text plus the parsed value.</summary>
    public sealed class JsonNumber : JsonValue
    {
        /// <summary>The number exactly as it appears in the text.</summary>
        public string Raw { get; private set; }

        /// <summary>The value as a double. Always finite.</summary>
        public double DoubleValue { get; private set; }

        /// <summary>
        /// True when the raw text is an integer literal that fits in a
        /// signed or unsigned 64-bit integer.
        /// </summary>
        public bool IsInteger { get; private set; }

        /// <summary>The exact integer value when <see cref="IsInteger"/> is true.</summary>
        public decimal IntegerValue { get; private set; }

        private JsonNumber(string raw)
        {
            Raw = raw;
            DoubleValue = ParseDouble(raw);
            long signed;
            ulong unsigned;
            if (IsIntegerSyntax(raw))
            {
                if (long.TryParse(
                        raw,
                        System.Globalization.NumberStyles.AllowLeadingSign,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out signed))
                {
                    IsInteger = true;
                    IntegerValue = signed;
                }
                else if (ulong.TryParse(
                        raw,
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out unsigned))
                {
                    IsInteger = true;
                    IntegerValue = unsigned;
                }
            }
        }

        /// <summary>Build a number from its raw text, as found by the parser.</summary>
        public static JsonNumber FromRaw(string raw)
        {
            return new JsonNumber(raw);
        }

        public static JsonNumber From(long value)
        {
            return new JsonNumber(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        public static JsonNumber From(ulong value)
        {
            return new JsonNumber(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        public static JsonNumber From(double value)
        {
            return new JsonNumber(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }

        public static JsonNumber From(float value)
        {
            return new JsonNumber(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>True when the raw text has no fraction or exponent part.</summary>
        public static bool IsIntegerSyntax(string raw)
        {
            return raw.IndexOf('.') < 0 && raw.IndexOf('e') < 0 && raw.IndexOf('E') < 0;
        }

        private static double ParseDouble(string raw)
        {
            double value;
            try
            {
                value = double.Parse(
                    raw,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                value = raw.StartsWith("-", StringComparison.Ordinal)
                    ? double.NegativeInfinity
                    : double.PositiveInfinity;
            }
            if (double.IsInfinity(value) || double.IsNaN(value))
            {
                throw ProtocolException.BadMessage("JSON number is not finite");
            }
            return value;
        }

        public override JsonKind Kind
        {
            get { return JsonKind.Number; }
        }
    }

    /// <summary>A JSON string.</summary>
    public sealed class JsonString : JsonValue
    {
        public string Value { get; private set; }

        public JsonString(string value)
        {
            Value = value;
        }

        public override JsonKind Kind
        {
            get { return JsonKind.String; }
        }
    }

    /// <summary>A JSON array.</summary>
    public sealed class JsonArray : JsonValue
    {
        private readonly List<JsonValue> _items = new List<JsonValue>();

        public IList<JsonValue> Items
        {
            get { return _items; }
        }

        public int Count
        {
            get { return _items.Count; }
        }

        public JsonValue this[int index]
        {
            get { return _items[index]; }
        }

        public void Add(JsonValue value)
        {
            _items.Add(value);
        }

        public override JsonKind Kind
        {
            get { return JsonKind.Array; }
        }
    }

    /// <summary>A JSON object with ordered fields. Duplicate keys are rejected.</summary>
    public sealed class JsonObject : JsonValue
    {
        private readonly List<string> _keys = new List<string>();
        private readonly Dictionary<string, JsonValue> _fields = new Dictionary<string, JsonValue>();

        public int Count
        {
            get { return _keys.Count; }
        }

        public IList<string> Keys
        {
            get { return _keys; }
        }

        /// <summary>Add a field. A duplicate key is a protocol error.</summary>
        public void Add(string key, JsonValue value)
        {
            if (_fields.ContainsKey(key))
            {
                throw ProtocolException.BadMessage("duplicate object key \"" + key + "\"");
            }
            _keys.Add(key);
            _fields[key] = value;
        }

        public bool TryGet(string key, out JsonValue value)
        {
            return _fields.TryGetValue(key, out value);
        }

        public bool ContainsKey(string key)
        {
            return _fields.ContainsKey(key);
        }

        /// <summary>The field value, or <c>null</c> when the key is absent.</summary>
        public JsonValue Get(string key)
        {
            JsonValue value;
            return _fields.TryGetValue(key, out value) ? value : null;
        }

        public override JsonKind Kind
        {
            get { return JsonKind.Object; }
        }
    }
}
