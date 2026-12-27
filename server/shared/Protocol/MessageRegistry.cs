using System;
using System.Collections.Generic;
using Google.Protobuf.Reflection;

namespace JunoFramework.Protocol
{
    /// <summary>
    /// 消息编号和消息类型的对照表，收发时按编号认出是哪种消息。
    /// 按 .proto 里每条消息写的 (junoframework.msg_id) 建。没写编号的消息（只当字段用的）不进表。
    /// 玩家数据里各模块的那份也按它的编号解析、分发（PlayerDataParts）。
    /// 客户端、服务器共用这一份代码（服务器仓库从客户端仓库同步）。建好以后只读，任何线程都能查。
    /// 编号是 0、两条消息用了同一个编号、带编号的消息没有对应的 C# 类型时抛 InvalidOperationException（协议写错了、生成的代码没编进来，转换协议时就该查出来）。
    /// </summary>
    public sealed class MessageRegistry
    {
        readonly Dictionary<uint, MessageDescriptor> _byId = new Dictionary<uint, MessageDescriptor>();
        readonly Dictionary<Type, uint> _byType = new Dictionary<Type, uint>();

        public MessageRegistry(IEnumerable<FileDescriptor> files)
        {
            if (files == null) throw new ArgumentNullException(nameof(files));
            foreach (var file in files)
                foreach (var message in file.MessageTypes) Add(message);
        }

        public int Count => _byId.Count;

        /// <summary>这种消息的编号；没有编号（不在线上单独传）时返回 false。</summary>
        public bool TryGetId(Type messageType, out uint id) => _byType.TryGetValue(messageType, out id);

        /// <summary>这个编号对应的消息；不认识的编号返回 false。</summary>
        public bool TryGetDescriptor(uint id, out MessageDescriptor descriptor) => _byId.TryGetValue(id, out descriptor);

        void Add(MessageDescriptor message)
        {
            foreach (var nested in message.NestedTypes) Add(nested);
            var options = message.GetOptions();
            if (options == null || !options.HasExtension(OptionsExtensions.MsgId)) return;
            uint id = options.GetExtension(OptionsExtensions.MsgId);
            if (id == 0) throw new InvalidOperationException($"Message {message.FullName} has msg_id 0; message ids start at 1.");
            if (_byId.TryGetValue(id, out var existing))
                throw new InvalidOperationException($"Message id {id} is used by both {existing.FullName} and {message.FullName}.");
            if (message.ClrType == null)
                throw new InvalidOperationException($"Message {message.FullName} (id {id}) has no C# type: the descriptor was not loaded from the generated code.");
            _byId.Add(id, message);
            _byType.Add(message.ClrType, id);
        }
    }
}
