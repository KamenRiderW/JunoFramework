using System;
using Google.Protobuf;
using JunoFramework.Protocol.Player;

namespace JunoFramework.Protocol
{
    /// <summary>
    /// 玩家数据里各业务模块的那一份怎么放进去、按编号取出来，客户端和服务器共用。
    /// PlayerData.modules 是"模块数据消息的编号（msg_id）→ 它序列化后的内容"。
    /// 服务器组装时 Put（PlayerModule.DataOf），客户端按编号取出来、解析好分发给登记的模块（PlayerDataFeed），两边的测试用 Find。
    /// 客户端、服务器共用这一份代码（服务器仓库从客户端仓库同步）。任何线程都能用。
    /// 只有非泛型的方法：这个程序集随包，里面的泛型方法如果只被热更代码调，正式包的补充元数据里没有这个程序集，解释执行时才出错。
    /// </summary>
    public static class PlayerDataParts
    {
        /// <summary>放进一份模块的数据。消息要写 msg_id（编号是分发的依据），同一种放两次抛异常。</summary>
        public static void Put(PlayerData data, IMessage part, MessageRegistry registry = null)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (part == null) throw new ArgumentNullException(nameof(part));
            uint id = IdOf(part.GetType(), registry);
            if (data.Modules.ContainsKey(id))
                throw new InvalidOperationException($"The player data already has a part with msg_id {id} ({part.Descriptor.FullName}).");
            data.Modules.Add(id, part.ToByteString());
        }

        /// <summary>模块数据消息的编号：消息没写 msg_id 时抛 ArgumentException（客户端、服务器登记时就查）。</summary>
        public static uint IdOf(Type messageType, MessageRegistry registry = null)
        {
            if (messageType == null) throw new ArgumentNullException(nameof(messageType));
            if (!(registry ?? ProtocolFiles.Registry).TryGetId(messageType, out uint id))
                throw new ArgumentException($"{messageType.FullName} has no msg_id: a module's part of the player data is dispatched by its msg_id, so the message needs one.",
                    nameof(messageType));
            return id;
        }

        /// <summary>带下来的各份的编号（新数组；没有时是空数组）。</summary>
        public static uint[] Ids(PlayerData data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            var ids = new uint[data.Modules.Count];
            int i = 0;
            foreach (var pair in data.Modules) ids[i++] = pair.Key;
            return ids;
        }

        /// <summary>取一份的内容；这次没带返回 false。</summary>
        public static bool TryGetBody(PlayerData data, uint id, out ByteString body)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return data.Modules.TryGetValue(id, out body);
        }

        /// <summary>按编号把一份的内容解析成消息。编号不认识抛 InvalidOperationException，内容坏了抛 InvalidProtocolBufferException。</summary>
        public static IMessage Parse(uint id, ByteString body, MessageRegistry registry = null)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            if (!(registry ?? ProtocolFiles.Registry).TryGetDescriptor(id, out var descriptor))
                throw new InvalidOperationException($"msg_id {id} is not a known message.");
            return descriptor.Parser.ParseFrom(body);
        }

        /// <summary>编号对应的消息名（日志用；不认识时是 "unknown"）。</summary>
        public static string NameOf(uint id, MessageRegistry registry = null) =>
            (registry ?? ProtocolFiles.Registry).TryGetDescriptor(id, out var descriptor) ? descriptor.Name : "unknown";

        /// <summary>取一份并解析（服务器、测试用）：这次没带返回 null。</summary>
        public static IMessage Find(PlayerData data, Type messageType, MessageRegistry registry = null)
        {
            uint id = IdOf(messageType, registry);
            return TryGetBody(data, id, out var body) ? Parse(id, body, registry) : null;
        }
    }
}
