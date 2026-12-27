using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace JunoFramework.Core.Assets.Signing
{
    /// <summary>严格 JSON 的节点类型；签名索引/指针只用到对象、数组、字符串和整数，布尔/null 解析后由字段校验拒绝。</summary>
    internal enum StrictJsonKind
    {
        Object,
        Array,
        String,
        Number,
        Boolean,
        Null,
    }

    /// <summary>严格 JSON 的一个值。对象保留成员顺序（重复键在解析时就拒绝），数字只接受十进制整数。</summary>
    internal sealed class StrictJsonValue
    {
        public StrictJsonKind Kind;
        public string StringValue;
        public long NumberValue;
        public bool BooleanValue;
        public List<KeyValuePair<string, StrictJsonValue>> Members;
        public List<StrictJsonValue> Items;
    }

    /// <summary>
    /// 契约解析用的严格 JSON 读取：UTF-8 直读字节（不先整份转字符串）、拒绝 BOM/尾随内容/重复键/浮点数和
    /// 未转义控制字符，限制嵌套深度和节点数。签名索引/指针必须先验签，再交给这里解析。
    /// </summary>
    internal static class StrictJson
    {
        public static StrictJsonValue Parse(byte[] utf8, string what)
        {
            if (utf8 == null) throw new ContentContractException(what + " 字节为空");
            if (utf8.Length == 0) throw new ContentContractException(what + " 是 0 字节");
            if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
                throw new ContentContractException(what + " 不允许 UTF-8 BOM");
            var parser = new Parser(utf8, what);
            return parser.ParseDocument();
        }

        sealed class Parser
        {
            readonly byte[] _bytes;
            readonly string _what;
            int _position;
            int _depth;
            int _nodes;

            public Parser(byte[] bytes, string what)
            {
                _bytes = bytes;
                _what = what;
            }

            public StrictJsonValue ParseDocument()
            {
                SkipWhitespace();
                StrictJsonValue value = ParseValue();
                SkipWhitespace();
                if (_position != _bytes.Length)
                    throw Error("JSON 结束后还有多余内容");
                return value;
            }

            StrictJsonValue ParseValue()
            {
                if (_depth >= ContentSigningContract.MaxJsonDepth)
                    throw Error($"JSON 嵌套超过 {ContentSigningContract.MaxJsonDepth} 层");
                if (++_nodes > ContentSigningContract.MaxJsonNodes)
                    throw Error($"JSON 节点超过 {ContentSigningContract.MaxJsonNodes} 个");
                if (_position >= _bytes.Length) throw Error("JSON 意外结束");

                byte b = _bytes[_position];
                if (b == (byte)'{') return ParseObject();
                if (b == (byte)'[') return ParseArray();
                if (b == (byte)'"') return ParseStringValue();
                if (b == (byte)'t') return ParseLiteral("true", new StrictJsonValue { Kind = StrictJsonKind.Boolean, BooleanValue = true });
                if (b == (byte)'f') return ParseLiteral("false", new StrictJsonValue { Kind = StrictJsonKind.Boolean, BooleanValue = false });
                if (b == (byte)'n') return ParseLiteral("null", new StrictJsonValue { Kind = StrictJsonKind.Null });
                if (b == (byte)'-' || (b >= (byte)'0' && b <= (byte)'9')) return ParseNumberValue();
                throw Error($"不认识的 JSON 值（0x{b:X2}）");
            }

            StrictJsonValue ParseObject()
            {
                _position++; // {
                _depth++;
                var members = new List<KeyValuePair<string, StrictJsonValue>>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                SkipWhitespace();
                if (TryConsume((byte)'}'))
                {
                    _depth--;
                    return new StrictJsonValue { Kind = StrictJsonKind.Object, Members = members };
                }

                while (true)
                {
                    SkipWhitespace();
                    if (_position >= _bytes.Length || _bytes[_position] != (byte)'"')
                        throw Error("对象的键必须是字符串");
                    string key = ParseString();
                    if (!seen.Add(key))
                        throw Error($"对象里有重复的键 '{key}'");
                    SkipWhitespace();
                    Expect((byte)':');
                    SkipWhitespace();
                    StrictJsonValue value = ParseValue();
                    members.Add(new KeyValuePair<string, StrictJsonValue>(key, value));
                    SkipWhitespace();
                    if (TryConsume((byte)',')) continue;
                    if (TryConsume((byte)'}'))
                    {
                        _depth--;
                        return new StrictJsonValue { Kind = StrictJsonKind.Object, Members = members };
                    }
                    throw Error("对象里缺少 ',' 或 '}'");
                }
            }

            StrictJsonValue ParseArray()
            {
                _position++; // [
                _depth++;
                var items = new List<StrictJsonValue>();
                SkipWhitespace();
                if (TryConsume((byte)']'))
                {
                    _depth--;
                    return new StrictJsonValue { Kind = StrictJsonKind.Array, Items = items };
                }

                while (true)
                {
                    SkipWhitespace();
                    items.Add(ParseValue());
                    SkipWhitespace();
                    if (TryConsume((byte)',')) continue;
                    if (TryConsume((byte)']'))
                    {
                        _depth--;
                        return new StrictJsonValue { Kind = StrictJsonKind.Array, Items = items };
                    }
                    throw Error("数组里缺少 ',' 或 ']'");
                }
            }

            StrictJsonValue ParseStringValue()
            {
                string value = ParseString();
                return new StrictJsonValue { Kind = StrictJsonKind.String, StringValue = value };
            }

            string ParseString()
            {
                Expect((byte)'"');
                var builder = new StringBuilder();
                while (true)
                {
                    if (_position >= _bytes.Length) throw Error("字符串没有结束");
                    byte b = _bytes[_position];
                    if (b == (byte)'"')
                    {
                        _position++;
                        return builder.ToString();
                    }
                    if (b < 0x20) throw Error("字符串里有未转义的控制字符");
                    if (b == (byte)'\\')
                    {
                        _position++;
                        ParseEscape(builder);
                        continue;
                    }
                    if (b < 0x80)
                    {
                        builder.Append((char)b);
                        _position++;
                        continue;
                    }
                    AppendUtf8(builder);
                }
            }

            void ParseEscape(StringBuilder builder)
            {
                if (_position >= _bytes.Length) throw Error("字符串转义没有结束");
                byte e = _bytes[_position++];
                switch (e)
                {
                    case (byte)'"': builder.Append('"'); return;
                    case (byte)'\\': builder.Append('\\'); return;
                    case (byte)'/': builder.Append('/'); return;
                    case (byte)'b': builder.Append('\b'); return;
                    case (byte)'f': builder.Append('\f'); return;
                    case (byte)'n': builder.Append('\n'); return;
                    case (byte)'r': builder.Append('\r'); return;
                    case (byte)'t': builder.Append('\t'); return;
                    case (byte)'u': break;
                    default: throw Error($"不认识的转义 '\\{(char)e}'");
                }

                int code = ReadHex4();
                if (code >= 0xD800 && code <= 0xDBFF)
                {
                    if (_position + 1 >= _bytes.Length || _bytes[_position] != (byte)'\\' || _bytes[_position + 1] != (byte)'u')
                        throw Error("高位代理后面必须跟 \\u 低位代理");
                    _position += 2;
                    int low = ReadHex4();
                    if (low < 0xDC00 || low > 0xDFFF)
                        throw Error("高位代理后面的 \\u 不是低位代理");
                    builder.Append((char)code);
                    builder.Append((char)low);
                    return;
                }
                if (code >= 0xDC00 && code <= 0xDFFF)
                    throw Error("低位代理前面没有高位代理");
                builder.Append((char)code);
            }

            int ReadHex4()
            {
                if (_position + 4 > _bytes.Length) throw Error("\\u 转义不足 4 位");
                int value = 0;
                for (int i = 0; i < 4; i++)
                {
                    byte b = _bytes[_position++];
                    int digit;
                    if (b >= (byte)'0' && b <= (byte)'9') digit = b - '0';
                    else if (b >= (byte)'a' && b <= (byte)'f') digit = b - 'a' + 10;
                    else if (b >= (byte)'A' && b <= (byte)'F') digit = b - 'A' + 10;
                    else throw Error("\\u 转义里有非十六进制字符");
                    value = (value << 4) | digit;
                }
                return value;
            }

            void AppendUtf8(StringBuilder builder)
            {
                int start = _position;
                byte b0 = _bytes[_position];
                int extra;
                if ((b0 & 0xE0) == 0xC0) extra = 1;
                else if ((b0 & 0xF0) == 0xE0) extra = 2;
                else if ((b0 & 0xF8) == 0xF0) extra = 3;
                else throw Error("字符串里有非法 UTF-8 字节");
                if (_position + extra >= _bytes.Length) throw Error("字符串的 UTF-8 序列被截断");

                int code = b0 & (0x3F >> extra);
                for (int i = 1; i <= extra; i++)
                {
                    byte b = _bytes[_position + i];
                    if ((b & 0xC0) != 0x80) throw Error("字符串里有非法 UTF-8 续字节");
                    code = (code << 6) | (b & 0x3F);
                }
                _position += extra + 1;

                if (extra == 1 && code < 0x80) throw Error("字符串里有超长 UTF-8 编码");
                if (extra == 2 && (code < 0x800 || (code >= 0xD800 && code <= 0xDFFF)))
                    throw Error("字符串里有超长 UTF-8 编码或代理码点");
                if (extra == 3 && (code < 0x10000 || code > 0x10FFFF))
                    throw Error("字符串里的 UTF-8 码点超出范围");

                if (code <= 0xFFFF)
                {
                    builder.Append((char)code);
                }
                else
                {
                    code -= 0x10000;
                    builder.Append((char)(0xD800 + (code >> 10)));
                    builder.Append((char)(0xDC00 + (code & 0x3FF)));
                }
                if (_position <= start) throw Error("字符串 UTF-8 解析没有前进");
            }

            StrictJsonValue ParseLiteral(string literal, StrictJsonValue value)
            {
                for (int i = 0; i < literal.Length; i++)
                {
                    if (_position >= _bytes.Length || _bytes[_position] != (byte)literal[i])
                        throw Error($"不认识的 JSON 字面量（期望 {literal}）");
                    _position++;
                }
                return value;
            }

            StrictJsonValue ParseNumberValue()
            {
                int start = _position;
                if (_bytes[_position] == (byte)'-') _position++;
                if (_position >= _bytes.Length) throw Error("数字没有结束");
                if (_bytes[_position] == (byte)'0')
                {
                    _position++;
                    if (_position < _bytes.Length && _bytes[_position] >= (byte)'0' && _bytes[_position] <= (byte)'9')
                        throw Error("数字不能有多余的前导 0");
                }
                else if (_bytes[_position] >= (byte)'1' && _bytes[_position] <= (byte)'9')
                {
                    while (_position < _bytes.Length && _bytes[_position] >= (byte)'0' && _bytes[_position] <= (byte)'9')
                        _position++;
                }
                else
                {
                    throw Error("数字格式不对");
                }

                if (_position < _bytes.Length &&
                    (_bytes[_position] == (byte)'.' || _bytes[_position] == (byte)'e' || _bytes[_position] == (byte)'E'))
                    throw Error("只接受十进制整数，不接受小数或指数");

                string raw = Encoding.ASCII.GetString(_bytes, start, _position - start);
                if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number))
                    throw Error($"整数超出范围：{raw}");
                return new StrictJsonValue { Kind = StrictJsonKind.Number, NumberValue = number };
            }

            void SkipWhitespace()
            {
                while (_position < _bytes.Length)
                {
                    byte b = _bytes[_position];
                    if (b == (byte)' ' || b == (byte)'\t' || b == (byte)'\n' || b == (byte)'\r') _position++;
                    else break;
                }
            }

            bool TryConsume(byte expected)
            {
                if (_position < _bytes.Length && _bytes[_position] == expected)
                {
                    _position++;
                    return true;
                }
                return false;
            }

            void Expect(byte expected)
            {
                if (_position >= _bytes.Length || _bytes[_position] != expected)
                    throw Error($"缺少 '{(char)expected}'");
                _position++;
            }

            ContentContractException Error(string message) =>
                new ContentContractException($"{_what} JSON 非法（偏移 {_position}）：{message}");
        }
    }

    /// <summary>契约解析时抛出的“不可信输入”错误；公共 TryParse 会把它转成 error 文本，不向调用方抛。</summary>
    internal sealed class ContentContractException : Exception
    {
        public ContentContractException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// 一个严格 JSON 对象上的字段读取器：每个字段只能读一次，Finish 时拒绝没被读过的字段（未知字段）。
    /// 类型不对、缺必填字段都抛 <see cref="ContentContractException"/>。
    /// </summary>
    internal sealed class ContractObject
    {
        readonly Dictionary<string, StrictJsonValue> _fields;
        readonly HashSet<string> _used = new HashSet<string>(StringComparer.Ordinal);
        readonly string _what;

        public ContractObject(StrictJsonValue value, string what)
        {
            _what = what;
            if (value == null || value.Kind != StrictJsonKind.Object)
                throw new ContentContractException(what + " 必须是 JSON 对象");
            _fields = new Dictionary<string, StrictJsonValue>(StringComparer.Ordinal);
            foreach (var member in value.Members) _fields[member.Key] = member.Value;
        }

        public string RequireString(string name) => AsString(Take(name, true), name);

        public string OptionalString(string name)
        {
            StrictJsonValue value = Take(name, false);
            return value == null ? null : AsString(value, name);
        }

        public long RequireLong(string name)
        {
            StrictJsonValue value = Take(name, true);
            if (value.Kind != StrictJsonKind.Number)
                throw new ContentContractException($"{_what}.{name} 必须是整数");
            return value.NumberValue;
        }

        public StrictJsonValue RequireObject(string name) => AsKind(Take(name, true), name, StrictJsonKind.Object);

        public StrictJsonValue RequireArray(string name) => AsKind(Take(name, true), name, StrictJsonKind.Array);

        public StrictJsonValue OptionalValue(string name) => Take(name, false);

        public void Finish()
        {
            foreach (string key in _fields.Keys)
                if (!_used.Contains(key))
                    throw new ContentContractException($"{_what} 有未知字段 '{key}'");
        }

        StrictJsonValue Take(string name, bool required)
        {
            if (!_fields.TryGetValue(name, out StrictJsonValue value))
            {
                if (required) throw new ContentContractException($"{_what} 缺少字段 '{name}'");
                return null;
            }
            if (!_used.Add(name)) throw new ContentContractException($"{_what}.{name} 被读取了两次");
            return value;
        }

        string AsString(StrictJsonValue value, string name)
        {
            if (value.Kind != StrictJsonKind.String)
                throw new ContentContractException($"{_what}.{name} 必须是字符串");
            return value.StringValue;
        }

        static StrictJsonValue AsKind(StrictJsonValue value, string name, StrictJsonKind kind)
        {
            if (value.Kind != kind)
                throw new ContentContractException($"{name} 类型不对（期望 {kind}，实际 {value.Kind}）");
            return value;
        }
    }
}
