using System;
using Google.Protobuf;

namespace JunoFramework.Protocol
{
    /// <summary>
    /// 客户端和游戏服务器之间的一条消息怎么打包、拆包：消息编号、请求编号加消息内容。
    /// 线上的一条消息：消息编号（varint）+ 请求编号（varint）+ 消息内容（protobuf）。一条 WebSocket 二进制消息就是一条，不另加长度。
    /// 请求编号：客户端的请求从 1 递增，服务器的回复带着同一个编号，服务器主动推送的是 0。客户端、服务器共用这一份代码。
    /// 开头两个 varint 自己读写，消息内容用 protobuf 的 Span 接口：不建 CodedInputStream / CodedOutputStream，
    /// 每条消息只分配消息本身的字节数组（打包）或消息对象（拆包）。线上的格式和以前一样。
    /// </summary>
    public static class Envelope
    {
        // 和 protobuf 自己的报错同样的说法（InvalidProtocolBufferException 的工厂方法不公开）。
        const string TruncatedText = "While parsing a protocol message, the input ended unexpectedly in the middle of a field.  " +
                                     "This could mean either that the input has been truncated or that an embedded message misreported its own length.";
        const string MalformedVarintText = "CodedInputStream encountered a malformed varint.";

        /// <summary>打包。消息没有编号（registry 里没有）时抛 ArgumentException。</summary>
        public static byte[] Encode(MessageRegistry registry, uint requestId, IMessage body)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            if (body == null) throw new ArgumentNullException(nameof(body));
            if (!registry.TryGetId(body.GetType(), out uint messageId))
                throw new ArgumentException($"{body.Descriptor.FullName} has no msg_id; only messages with an id can be sent.", nameof(body));
            int header = CodedOutputStream.ComputeUInt32Size(messageId) + CodedOutputStream.ComputeUInt32Size(requestId);
            int bodySize = body.CalculateSize();
            var bytes = new byte[header + bodySize];
            int offset = WriteVarint32(bytes, 0, messageId);
            offset = WriteVarint32(bytes, offset, requestId);
            body.WriteTo(new Span<byte>(bytes, offset, bodySize)); // 写不满、写超都抛异常（protobuf 自己查）
            return bytes;
        }

        /// <summary>拆包。数据坏了、编号不认识时返回 false，error 说明原因（给开发者看）；不抛异常。</summary>
        public static bool TryDecode(MessageRegistry registry, byte[] data, out uint messageId, out uint requestId, out IMessage body, out string error)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            messageId = 0;
            requestId = 0;
            body = null;
            error = null;
            if (data == null || data.Length == 0)
            {
                error = "empty message";
                return false;
            }
            int offset = 0;
            if (!TryReadVarint32(data, ref offset, out messageId, out string problem) || !TryReadVarint32(data, ref offset, out requestId, out problem))
            {
                requestId = 0;
                error = $"bad data for message id {messageId}: {problem}";
                return false;
            }
            if (!registry.TryGetDescriptor(messageId, out var descriptor))
            {
                error = $"unknown message id {messageId}";
                return false;
            }
            try
            {
                body = descriptor.Parser.ParseFrom(new ReadOnlySpan<byte>(data, offset, data.Length - offset));
                return true;
            }
            catch (InvalidProtocolBufferException e)
            {
                error = $"bad data for message id {messageId}: {e.Message}";
                body = null;
                return false;
            }
        }

        /// <summary>和 CodedOutputStream.WriteUInt32 一样的写法（每字节 7 位，低位在前）。返回写完以后的位置。</summary>
        static int WriteVarint32(byte[] buffer, int offset, uint value)
        {
            while (value >= 0x80)
            {
                buffer[offset++] = (byte)(value | 0x80);
                value >>= 7;
            }
            buffer[offset++] = (byte)value;
            return offset;
        }

        /// <summary>
        /// 和 CodedInputStream.ReadUInt32 一样的读法：前 5 个字节组成值；第 5 个字节还有后续时，再最多读 5 个字节丢掉
        /// （负的 int32 按 64 位写的兼容），10 个字节还没完算格式错；数据不够算截断。
        /// </summary>
        static bool TryReadVarint32(byte[] data, ref int offset, out uint value, out string error)
        {
            value = 0;
            uint result = 0;
            for (int i = 0; i < 10; i++)
            {
                if (offset >= data.Length)
                {
                    error = TruncatedText;
                    return false;
                }
                byte b = data[offset++];
                if (i < 5) result |= (uint)(b & 0x7F) << (7 * i);
                if (b < 0x80)
                {
                    value = result;
                    error = null;
                    return true;
                }
            }
            error = MalformedVarintText;
            return false;
        }
    }
}
