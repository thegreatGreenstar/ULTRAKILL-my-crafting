// SPDX-License-Identifier: MIT
// Strict JSON parsing for protocol payloads.
//
// The protocol rejects a byte-order mark, invalid UTF-8, duplicate object
// keys, objects or arrays nested more than four levels deep, non-finite
// numbers and trailing data after the first value.

using System;
using System.Text;

namespace UKMC.Protocol
{
    /// <summary>Strict JSON parser over UTF-8 bytes.</summary>
    public static class JsonParser
    {
        /// <summary>Deepest allowed JSON nesting, counting the outermost container as level 1.</summary>
        public const int MaxJsonDepth = ProtocolConstants.MaxJsonDepth;

        private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>Parse one JSON value with the protocol's strict rules.</summary>
        public static JsonValue Parse(byte[] utf8)
        {
            if (utf8 == null)
            {
                throw ProtocolException.BadMessage("JSON payload is missing");
            }
            if (utf8.Length >= Utf8Bom.Length
                && utf8[0] == Utf8Bom[0]
                && utf8[1] == Utf8Bom[1]
                && utf8[2] == Utf8Bom[2])
            {
                throw ProtocolException.BadMessage("JSON payload starts with a byte-order mark");
            }
            string text;
            try
            {
                text = StrictUtf8.GetString(utf8);
            }
            catch (DecoderFallbackException error)
            {
                throw ProtocolException.BadMessage("invalid JSON: " + error.Message);
            }
            var parser = new Parser(text);
            return parser.ParseDocument();
        }

        private sealed class Parser
        {
            private readonly string _text;
            private int _index;

            public Parser(string text)
            {
                _text = text;
                _index = 0;
            }

            public JsonValue ParseDocument()
            {
                JsonValue value = ParseValue(0);
                SkipWhitespace();
                if (_index != _text.Length)
                {
                    throw ProtocolException.BadMessage("invalid JSON: trailing characters");
                }
                return value;
            }

            private JsonValue ParseValue(int depth)
            {
                SkipWhitespace();
                if (_index >= _text.Length)
                {
                    throw ProtocolException.BadMessage("invalid JSON: unexpected end of input");
                }
                char c = _text[_index];
                switch (c)
                {
                    case '{':
                        return ParseObject(depth);
                    case '[':
                        return ParseArray(depth);
                    case '"':
                        return new JsonString(ParseString());
                    case 't':
                        ExpectLiteral("true");
                        return new JsonBool(true);
                    case 'f':
                        ExpectLiteral("false");
                        return new JsonBool(false);
                    case 'n':
                        ExpectLiteral("null");
                        return JsonNull.Instance;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9'))
                        {
                            return JsonNumber.FromRaw(ParseNumber());
                        }
                        throw ProtocolException.BadMessage(
                            "invalid JSON: unexpected character '" + c + "'");
                }
            }

            private JsonValue ParseObject(int depth)
            {
                EnterContainer(depth);
                _index++; // '{'
                var result = new JsonObject();
                SkipWhitespace();
                if (Peek() == '}')
                {
                    _index++;
                    return result;
                }
                while (true)
                {
                    SkipWhitespace();
                    if (Peek() != '"')
                    {
                        throw ProtocolException.BadMessage("invalid JSON: expected an object key");
                    }
                    string key = ParseString();
                    SkipWhitespace();
                    if (Peek() != ':')
                    {
                        throw ProtocolException.BadMessage("invalid JSON: expected ':'");
                    }
                    _index++;
                    JsonValue value = ParseValue(depth + 1);
                    result.Add(key, value);
                    SkipWhitespace();
                    char c = Peek();
                    if (c == ',')
                    {
                        _index++;
                        continue;
                    }
                    if (c == '}')
                    {
                        _index++;
                        return result;
                    }
                    throw ProtocolException.BadMessage("invalid JSON: expected ',' or '}'");
                }
            }

            private JsonValue ParseArray(int depth)
            {
                EnterContainer(depth);
                _index++; // '['
                var result = new JsonArray();
                SkipWhitespace();
                if (Peek() == ']')
                {
                    _index++;
                    return result;
                }
                while (true)
                {
                    JsonValue item = ParseValue(depth + 1);
                    result.Add(item);
                    SkipWhitespace();
                    char c = Peek();
                    if (c == ',')
                    {
                        _index++;
                        continue;
                    }
                    if (c == ']')
                    {
                        _index++;
                        return result;
                    }
                    throw ProtocolException.BadMessage("invalid JSON: expected ',' or ']'");
                }
            }

            private void EnterContainer(int depth)
            {
                if (depth + 1 > MaxJsonDepth)
                {
                    throw ProtocolException.BadMessage(
                        "JSON is nested more than " + MaxJsonDepth + " levels");
                }
            }

            private string ParseString()
            {
                _index++; // opening quote
                var builder = new StringBuilder();
                while (true)
                {
                    if (_index >= _text.Length)
                    {
                        throw ProtocolException.BadMessage("invalid JSON: unterminated string");
                    }
                    char c = _text[_index++];
                    if (c == '"')
                    {
                        return builder.ToString();
                    }
                    if (c == '\\')
                    {
                        builder.Append(ParseEscape());
                    }

                    else if (c < 0x20)
                    {
                        throw ProtocolException.BadMessage("invalid JSON: control character in string");
                    }
                    else
                    {
                        builder.Append(c);
                    }
                }
            }

            private string ParseEscape()
            {
                if (_index >= _text.Length)
                {
                    throw ProtocolException.BadMessage("invalid JSON: unterminated escape");
                }
                char c = _text[_index++];
                switch (c)
                {
                    case '"': return "\"";
                    case '\\': return "\\";
                    case '/': return "/";
                    case 'b': return "\b";
                    case 'f': return "\f";
                    case 'n': return "\n";
                    case 'r': return "\r";
                    case 't': return "\t";
                    case 'u':
                        int code = ParseHex4();
                        if (code >= 0xD800 && code <= 0xDBFF)
                        {
                            if (_index + 1 < _text.Length
                                && _text[_index] == '\\'
                                && _text[_index + 1] == 'u')
                            {
                                _index += 2;
                                int low = ParseHex4();
                                if (low < 0xDC00 || low > 0xDFFF)
                                {
                                    throw ProtocolException.BadMessage(
                                        "invalid JSON: invalid low surrogate in escape");
                                }
                                return new string(new[] { (char)code, (char)low });
                            }
                            throw ProtocolException.BadMessage(
                                "invalid JSON: lone leading surrogate in escape");
                        }
                        if (code >= 0xDC00 && code <= 0xDFFF)
                        {
                            throw ProtocolException.BadMessage(
                                "invalid JSON: lone trailing surrogate in escape");
                        }
                        return ((char)code).ToString();
                    default:
                        throw ProtocolException.BadMessage(
                            "invalid JSON: unknown escape '\\" + c + "'");
                }
            }

            private int ParseHex4()
            {
                if (_index + 4 > _text.Length)
                {
                    throw ProtocolException.BadMessage("invalid JSON: truncated unicode escape");
                }
                int code = 0;
                for (int i = 0; i < 4; i++)
                {
                    char c = _text[_index++];
                    int digit;
                    if (c >= '0' && c <= '9')
                    {
                        digit = c - '0';
                    }
                    else if (c >= 'a' && c <= 'f')
                    {
                        digit = c - 'a' + 10;
                    }
                    else if (c >= 'A' && c <= 'F')
                    {
                        digit = c - 'A' + 10;
                    }
                    else
                    {
                        throw ProtocolException.BadMessage(
                            "invalid JSON: non-hexadecimal digit in unicode escape");
                    }
                    code = code * 16 + digit;
                }
                return code;
            }

            private string ParseNumber()
            {
                int start = _index;
                if (Peek() == '-')
                {
                    _index++;
                }
                // Integer part: 0, or a digit 1-9 followed by digits.
                if (Peek() == '0')
                {
                    _index++;
                }
                else if (Peek() >= '1' && Peek() <= '9')
                {
                    while (Peek() >= '0' && Peek() <= '9')
                    {
                        _index++;
                    }
                }
                else
                {
                    throw ProtocolException.BadMessage("invalid JSON: invalid number");
                }
                if (Peek() == '.')
                {
                    _index++;
                    if (!(Peek() >= '0' && Peek() <= '9'))
                    {
                        throw ProtocolException.BadMessage("invalid JSON: invalid number");
                    }
                    while (Peek() >= '0' && Peek() <= '9')
                    {
                        _index++;
                    }
                }
                if (Peek() == 'e' || Peek() == 'E')
                {
                    _index++;
                    if (Peek() == '+' || Peek() == '-')
                    {
                        _index++;
                    }
                    if (!(Peek() >= '0' && Peek() <= '9'))
                    {
                        throw ProtocolException.BadMessage("invalid JSON: invalid number");
                    }
                    while (Peek() >= '0' && Peek() <= '9')
                    {
                        _index++;
                    }
                }
                return _text.Substring(start, _index - start);
            }

            private void ExpectLiteral(string literal)
            {
                if (_index + literal.Length > _text.Length
                    || string.CompareOrdinal(_text, _index, literal, 0, literal.Length) != 0)
                {
                    throw ProtocolException.BadMessage("invalid JSON: invalid literal");
                }
                _index += literal.Length;
            }

            private char Peek()
            {
                return _index < _text.Length ? _text[_index] : '\0';
            }

            private void SkipWhitespace()
            {
                while (_index < _text.Length)
                {
                    char c = _text[_index];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r')
                    {
                        _index++;
                    }
                    else
                    {
                        break;
                    }
                }
            }
        }
    }
}
