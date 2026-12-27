using System;
using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 多套加载界面的静态登记表和场景映射表，主线程使用。
    /// 内置的框架公共界面 id 固定且不可覆盖；重复登记同值不报错，异值保留先登记的并记一次错误。
    /// 映射不要求界面已登记，解析时遇到未知界面 id 会记错误并回退到框架公共界面。
    /// </summary>
    public static class LoadingInterfaceRegistry
    {
        /// <summary>内置的框架公共加载界面 id，预置且不可覆盖、不可注销。</summary>
        public const string FrameworkPublic = "FrameworkPublic";

        static readonly Dictionary<string, LoadingInterfaceDescriptor> Interfaces =
            new Dictionary<string, LoadingInterfaceDescriptor>(StringComparer.Ordinal);

        static readonly Dictionary<string, string> SceneMappings =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>登记表/映射表内容每变一次就加一，宿主用它核对缓存是否仍对应当前登记。</summary>
        public static int Version { get; private set; }

        /// <summary>登记或映射被新增、删除、重置后触发（同值重复 no-op 不触发）；监听器抛异常不影响其他监听器。</summary>
        public static event Action Changed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Interfaces.Clear();
            SceneMappings.Clear();
            Changed = null;
            Version++;
        }

        static void NotifyChanged()
        {
            Version++;
            Action handlers = Changed;
            if (handlers == null) return;
            foreach (Action handler in handlers.GetInvocationList())
            {
                try
                {
                    handler();
                }
                catch (Exception e)
                {
                    GameLog.Error($"[Loading] Loading interface registry change handler failed: {e}");
                }
            }
        }

        /// <summary>
        /// 登记一套加载界面。返回 true 表示登记生效（包括同值重复）；false 表示被拒绝、异值冲突或占用保留 id。
        /// </summary>
        public static bool Register(string id, string prefabKey)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                GameLog.Error("[Loading] Loading interface id must not be empty.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(prefabKey))
            {
                GameLog.Error($"[Loading] Loading interface '{id}' must have a prefab key.");
                return false;
            }
            if (string.Equals(id, FrameworkPublic, StringComparison.Ordinal))
            {
                GameLog.Error($"[Loading] Loading interface '{FrameworkPublic}' is reserved and cannot be registered or overwritten.");
                return false;
            }
            if (Interfaces.TryGetValue(id, out LoadingInterfaceDescriptor existing))
            {
                if (string.Equals(existing.PrefabKey, prefabKey, StringComparison.Ordinal)) return true; // 同值重复：no-op
                GameLog.Error($"[Loading] Loading interface '{id}' is already registered with prefab key '{existing.PrefabKey}'; " +
                              $"ignoring the different registration with prefab key '{prefabKey}' (keeping the first one).");
                return false;
            }
            Interfaces.Add(id, new LoadingInterfaceDescriptor(id, prefabKey));
            NotifyChanged();
            return true;
        }

        /// <summary>
        /// 配置场景映射。返回 true 表示映射生效（包括同值重复）；false 表示被拒绝或异值冲突（保留先映射的）。
        /// 不要求界面 id 已登记；解析时发现未知 id 会记错误并回退到框架公共界面。
        /// </summary>
        public static bool MapScene(string sceneKey, string interfaceId)
        {
            if (string.IsNullOrWhiteSpace(sceneKey))
            {
                GameLog.Error("[Loading] Scene key for a loading interface mapping must not be empty.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(interfaceId))
            {
                GameLog.Error($"[Loading] Loading interface id for scene '{sceneKey}' must not be empty.");
                return false;
            }
            if (SceneMappings.TryGetValue(sceneKey, out string existing))
            {
                if (string.Equals(existing, interfaceId, StringComparison.Ordinal)) return true; // 同值重复：no-op
                GameLog.Error($"[Loading] Scene '{sceneKey}' is already mapped to loading interface '{existing}'; " +
                              $"ignoring the different mapping to '{interfaceId}' (keeping the first one).");
                return false;
            }
            SceneMappings.Add(sceneKey, interfaceId);
            NotifyChanged();
            return true;
        }

        /// <summary>
        /// 注销一套加载界面，并连带删掉映射到它的场景。返回 true 表示有登记或映射被删掉。
        /// 框架公共界面 id 不可注销。
        /// </summary>
        public static bool Unregister(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                GameLog.Error("[Loading] Loading interface id to unregister must not be empty.");
                return false;
            }
            if (string.Equals(id, FrameworkPublic, StringComparison.Ordinal))
            {
                GameLog.Error($"[Loading] Loading interface '{FrameworkPublic}' is reserved and cannot be unregistered.");
                return false;
            }
            bool removed = Interfaces.Remove(id);
            List<string> staleScenes = null;
            foreach (KeyValuePair<string, string> pair in SceneMappings)
            {
                if (!string.Equals(pair.Value, id, StringComparison.Ordinal)) continue;
                (staleScenes ?? (staleScenes = new List<string>())).Add(pair.Key);
            }
            if (staleScenes != null)
            {
                foreach (string sceneKey in staleScenes) SceneMappings.Remove(sceneKey);
                removed = true;
            }
            if (removed) NotifyChanged();
            return removed;
        }

        /// <summary>删掉一个场景的映射；返回 true 表示原来有映射。</summary>
        public static bool RemoveMapping(string sceneKey)
        {
            if (string.IsNullOrWhiteSpace(sceneKey))
            {
                GameLog.Error("[Loading] Scene key for removing a loading interface mapping must not be empty.");
                return false;
            }
            if (!SceneMappings.Remove(sceneKey)) return false;
            NotifyChanged();
            return true;
        }

        /// <summary>按 id 查界面（包括内置的框架公共界面）；没登记时返回 false。</summary>
        public static bool TryGet(string id, out LoadingInterfaceDescriptor descriptor)
        {
            if (string.Equals(id, FrameworkPublic, StringComparison.Ordinal))
            {
                descriptor = new LoadingInterfaceDescriptor(FrameworkPublic, string.Empty);
                return true;
            }
            if (!string.IsNullOrEmpty(id) && Interfaces.TryGetValue(id, out descriptor)) return true;
            descriptor = default;
            return false;
        }

        /// <summary>
        /// 按场景 key 解析要用的加载界面。没映射返回 false；映射到内置框架公共界面返回 true 和对应登记项；
        /// 映射到的界面 id 没有登记时记一条错误日志并返回 false（调用方回退到框架公共界面）。
        /// </summary>
        public static bool TryResolve(string sceneKey, out LoadingInterfaceDescriptor binding)
        {
            binding = default;
            if (string.IsNullOrWhiteSpace(sceneKey)) return false;
            if (!SceneMappings.TryGetValue(sceneKey, out string id)) return false;
            if (TryGet(id, out binding)) return true;
            GameLog.Error($"[Loading] Scene '{sceneKey}' is mapped to unknown loading interface '{id}'; falling back to '{FrameworkPublic}'.");
            return false;
        }

        /// <summary>当前登记的一致性快照（自定义界面按 id 排序、映射按场景 key 排序；不含内置的框架公共界面）。</summary>
        public static LoadingInterfaceSnapshot Snapshot()
        {
            var interfaces = new List<LoadingInterfaceDescriptor>(Interfaces.Values);
            interfaces.Sort((left, right) => string.CompareOrdinal(left.Id, right.Id));
            var mappings = new List<LoadingInterfaceSceneMapping>(SceneMappings.Count);
            foreach (KeyValuePair<string, string> pair in SceneMappings)
                mappings.Add(new LoadingInterfaceSceneMapping(pair.Key, pair.Value));
            mappings.Sort((left, right) => string.CompareOrdinal(left.SceneKey, right.SceneKey));
            return new LoadingInterfaceSnapshot(interfaces, mappings);
        }

        /// <summary>清空所有自定义界面和场景映射；内置的框架公共界面始终可用。</summary>
        public static void Reset()
        {
            Interfaces.Clear();
            SceneMappings.Clear();
            NotifyChanged();
        }
    }
}
