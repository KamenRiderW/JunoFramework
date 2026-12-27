using System.Collections.Generic;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 加载界面登记项：界面 id 和加载预制体用的资源 key。
    /// 内置的框架公共界面用保留 id <see cref="LoadingInterfaceRegistry.FrameworkPublic"/>，没有预制体 key。
    /// </summary>
    public readonly struct LoadingInterfaceDescriptor
    {
        public LoadingInterfaceDescriptor(string id, string prefabKey)
        {
            Id = id;
            PrefabKey = prefabKey ?? string.Empty;
        }

        /// <summary>界面 id。</summary>
        public string Id { get; }

        /// <summary>加载界面预制体在 Addressables 里的 key。</summary>
        public string PrefabKey { get; }

        /// <summary>是不是内置的框架公共加载界面。</summary>
        public bool IsFrameworkPublic => string.Equals(Id, LoadingInterfaceRegistry.FrameworkPublic, System.StringComparison.Ordinal);
    }

    /// <summary>加载界面的场景映射项：进入哪个场景时使用哪个界面 id。</summary>
    public readonly struct LoadingInterfaceSceneMapping
    {
        public LoadingInterfaceSceneMapping(string sceneKey, string interfaceId)
        {
            SceneKey = sceneKey;
            InterfaceId = interfaceId;
        }

        /// <summary>场景的 Addressables key。</summary>
        public string SceneKey { get; }

        /// <summary>映射到的加载界面 id。</summary>
        public string InterfaceId { get; }
    }

    /// <summary>加载界面登记表的一致性快照：已登记的自定义界面和场景映射（不含内置的框架公共界面）。</summary>
    public sealed class LoadingInterfaceSnapshot
    {
        public LoadingInterfaceSnapshot(IReadOnlyList<LoadingInterfaceDescriptor> interfaces, IReadOnlyList<LoadingInterfaceSceneMapping> mappings)
        {
            Interfaces = interfaces ?? System.Array.Empty<LoadingInterfaceDescriptor>();
            Mappings = mappings ?? System.Array.Empty<LoadingInterfaceSceneMapping>();
        }

        /// <summary>已登记的界面（按 id 排序）。</summary>
        public IReadOnlyList<LoadingInterfaceDescriptor> Interfaces { get; }

        /// <summary>场景映射（按场景 key 排序）。</summary>
        public IReadOnlyList<LoadingInterfaceSceneMapping> Mappings { get; }

        /// <summary>没有自定义界面也没有场景映射。</summary>
        public bool IsEmpty => Interfaces.Count == 0 && Mappings.Count == 0;
    }
}
