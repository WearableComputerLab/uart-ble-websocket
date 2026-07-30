using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace UartBle.Bridge.Internal
{
    /// <summary>Thrown when a control frame is not JSON we can read.</summary>
    internal sealed class JsonParseException : Exception
    {
        public JsonParseException(string message) : base(message) { }
    }

    internal enum JsonType
    {
        Null,
        Bool,
        Number,
        String,
        Array,
        Object,
    }

    /// <summary>
    /// A parsed JSON value. Deliberately tiny: the bridge control protocol is a
    /// handful of flat objects, so pulling in a full serializer would cost more
    /// than it saves. Missing members read as <see cref="Null"/> rather than
    /// throwing, which keeps the message handlers free of null checks.
    /// </summary>
    internal sealed class JsonValue
    {
        public static readonly JsonValue Null = new JsonValue();

        readonly JsonType _type;
        readonly bool _bool;
        readonly double _number;
        readonly string _string;
        readonly List<JsonValue> _array;
        readonly Dictionary<string, JsonValue> _object;

        JsonValue() { _type = JsonType.Null; }
        JsonValue(bool value) { _type = JsonType.Bool; _bool = value; }
        JsonValue(double value) { _type = JsonType.Number; _number = value; }
        JsonValue(string value) { _type = JsonType.String; _string = value; }
        JsonValue(List<JsonValue> value) { _type = JsonType.Array; _array = value; }
        JsonValue(Dictionary<string, JsonValue> value) { _type = JsonType.Object; _object = value; }

        public JsonType Type => _type;
        public bool IsNull => _type == JsonType.Null;
        public bool IsObject => _type == JsonType.Object;
        public bool IsString => _type == JsonType.String;
        public bool IsNumber => _type == JsonType.Number;
        public bool IsArray => _type == JsonType.Array;

        /// <summary>Member lookup. Never null: absent members are <see cref="Null"/>.</summary>
        public JsonValue this[string key]
        {
            get
            {
                if (_object != null && _object.TryGetValue(key, out var value)) return value;
                return Null;
            }
        }

        /// <summary>Element lookup. Never null: out-of-range indices are <see cref="Null"/>.</summary>
        public JsonValue this[int index]
        {
            get
            {
                if (_array != null && index >= 0 && index < _array.Count) return _array[index];
                return Null;
            }
        }

        public int Count => _array?.Count ?? _object?.Count ?? 0;

        public bool Has(string key) => _object != null && _object.ContainsKey(key);

        public string AsString(string fallback = null) => _type == JsonType.String ? _string : fallback;

        public bool AsBool(bool fallback = false) => _type == JsonType.Bool ? _bool : fallback;

        public double AsDouble(double fallback = 0d) => _type == JsonType.Number ? _number : fallback;

        public int AsInt(int fallback = 0) => _type == JsonType.Number ? (int)_number : fallback;

        public int? AsIntOrNull() => _type == JsonType.Number ? (int?)(int)_number : null;

        /// <summary>
        /// A stable key for correlation ids, which the protocol allows to be either
        /// a string or a number. We only ever send strings, but a reply is matched
        /// on the normalised form so a numeric echo still lands.
        /// </summary>
        public string AsIdKey()
        {
            switch (_type)
            {
                case JsonType.String: return _string;
                case JsonType.Number: return _number.ToString("R", CultureInfo.InvariantCulture);
                default: return null;
            }
        }

        public IEnumerable<JsonValue> Items()
        {
            if (_array == null) yield break;
            for (int i = 0; i < _array.Count; i++) yield return _array[i];
        }

        // ---- parsing ------------------------------------------------------

        const int MaxDepth = 24;

        public static JsonValue Parse(string text)
        {
            if (text == null) throw new JsonParseException("input was null");
            int index = 0;
            var value = ParseValue(text, ref index, 0);
            SkipWhitespace(text, ref index);
            if (index != text.Length) throw new JsonParseException($"trailing characters at offset {index}");
            return value;
        }

        static JsonValue ParseValue(string s, ref int i, int depth)
        {
            if (depth > MaxDepth) throw new JsonParseException("nesting too deep");
            SkipWhitespace(s, ref i);
            if (i >= s.Length) throw new JsonParseException("unexpected end of input");

            char c = s[i];
            switch (c)
            {
                case '{': return ParseObject(s, ref i, depth);
                case '[': return ParseArray(s, ref i, depth);
                case '"': return new JsonValue(ParseString(s, ref i));
                case 't': Expect(s, ref i, "true"); return new JsonValue(true);
                case 'f': Expect(s, ref i, "false"); return new JsonValue(false);
                case 'n': Expect(s, ref i, "null"); return Null;
                default: return new JsonValue(ParseNumber(s, ref i));
            }
        }

        static JsonValue ParseObject(string s, ref int i, int depth)
        {
            i++; // '{'
            var map = new Dictionary<string, JsonValue>(StringComparer.Ordinal);
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return new JsonValue(map); }

            while (true)
            {
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new JsonParseException($"expected a member name at offset {i}");
                string key = ParseString(s, ref i);
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new JsonParseException($"expected ':' at offset {i}");
                i++;
                map[key] = ParseValue(s, ref i, depth + 1);
                SkipWhitespace(s, ref i);
                if (i >= s.Length) throw new JsonParseException("unterminated object");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return new JsonValue(map); }
                throw new JsonParseException($"expected ',' or '}}' at offset {i}");
            }
        }

        static JsonValue ParseArray(string s, ref int i, int depth)
        {
            i++; // '['
            var list = new List<JsonValue>();
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return new JsonValue(list); }

            while (true)
            {
                list.Add(ParseValue(s, ref i, depth + 1));
                SkipWhitespace(s, ref i);
                if (i >= s.Length) throw new JsonParseException("unterminated array");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return new JsonValue(list); }
                throw new JsonParseException($"expected ',' or ']' at offset {i}");
            }
        }

        static string ParseString(string s, ref int i)
        {
            i++; // opening quote
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw new JsonParseException("unterminated string");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }

                if (i >= s.Length) throw new JsonParseException("unterminated escape");
                char esc = s[i++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new JsonParseException("truncated \\u escape");
                        if (!ushort.TryParse(s.Substring(i, 4), NumberStyles.HexNumber,
                                CultureInfo.InvariantCulture, out ushort code))
                        {
                            throw new JsonParseException($"bad \\u escape at offset {i}");
                        }
                        i += 4;
                        sb.Append((char)code); // surrogate pairs survive as two units
                        break;
                    default:
                        throw new JsonParseException($"unknown escape '\\{esc}' at offset {i - 1}");
                }
            }
        }

        static double ParseNumber(string s, ref int i)
        {
            int start = i;
            if (i < s.Length && (s[i] == '-' || s[i] == '+')) i++;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.' || s[i] == 'e' || s[i] == 'E'
                                    || ((s[i] == '-' || s[i] == '+') && (s[i - 1] == 'e' || s[i - 1] == 'E'))))
            {
                i++;
            }
            if (i == start) throw new JsonParseException($"unexpected character '{s[start]}' at offset {start}");

            string span = s.Substring(start, i - start);
            if (!double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                throw new JsonParseException($"bad number '{span}' at offset {start}");
            }
            return value;
        }

        static void Expect(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length || string.CompareOrdinal(s, i, literal, 0, literal.Length) != 0)
            {
                throw new JsonParseException($"expected '{literal}' at offset {i}");
            }
            i += literal.Length;
        }

        static void SkipWhitespace(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') i++;
                else break;
            }
        }
    }

    /// <summary>Minimal JSON writer for the five command shapes we send.</summary>
    internal sealed class JsonWriter
    {
        readonly StringBuilder _sb = new StringBuilder(96);
        bool _first = true;

        public JsonWriter() { _sb.Append('{'); }

        public JsonWriter Field(string name, string value)
        {
            if (value == null) return this;
            Separator();
            AppendString(name);
            _sb.Append(':');
            AppendString(value);
            return this;
        }

        public JsonWriter Field(string name, float? value)
        {
            if (!value.HasValue) return this;
            Separator();
            AppendString(name);
            _sb.Append(':');
            // "R" on the float, not on a widened double: 0.1f must not serialise
            // as 0.10000000149011612.
            _sb.Append(value.Value.ToString("R", CultureInfo.InvariantCulture));
            return this;
        }

        public string Close()
        {
            _sb.Append('}');
            return _sb.ToString();
        }

        void Separator()
        {
            if (_first) _first = false;
            else _sb.Append(',');
        }

        void AppendString(string value)
        {
            _sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': _sb.Append("\\\""); break;
                    case '\\': _sb.Append("\\\\"); break;
                    case '\b': _sb.Append("\\b"); break;
                    case '\f': _sb.Append("\\f"); break;
                    case '\n': _sb.Append("\\n"); break;
                    case '\r': _sb.Append("\\r"); break;
                    case '\t': _sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) _sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else _sb.Append(c);
                        break;
                }
            }
            _sb.Append('"');
        }
    }
}
