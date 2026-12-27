using System;
using System.Threading;

namespace JunoFramework.Protocol
{
    /// <summary>
    /// 协议的总表：所有协议文件、协议版本和消息编号对照表都从这里取。
    /// 协议版本 Version、文件列表 All 由菜单 JunoFramework/服务器/转换协议 生成（ProtocolFiles.Generated.cs）。
    /// 客户端、服务器都用 Registry 收发。
    /// </summary>
    public static partial class ProtocolFiles
    {
        // ExecutionAndPublication：第一个访问的线程建表，其他线程等它建完再拿同一个实例。
        // 不用 `_registry ?? (_registry = ...)`：那没有锁也不是 volatile，几个线程同时第一次读会各建一个注册表。
        static readonly Lazy<MessageRegistry> _registry = new Lazy<MessageRegistry>(
            () => new MessageRegistry(All), LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>按 All 建的对照表（第一次用时建，之后共用；只读，任何线程都能用）。</summary>
        public static MessageRegistry Registry => _registry.Value;
    }
}
