using System.Collections.Generic;
using UnityEngine;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 调试用的登记处：各个资源管理器登记在这里，"已加载资源"窗口从这里读它们加载了什么。
    /// 登记的是 IAssetManager 实例，Editor 调试窗口读它们的 Snapshot()。
    /// 业务代码不应依赖它。仅限主线程。
    /// </summary>
    public static class AssetDebugRegistry
    {
        public readonly struct Registration
        {
            public readonly string Name;
            public readonly IAssetManager Manager;

            public Registration(string name, IAssetManager manager)
            {
                Name = name;
                Manager = manager;
            }
        }

        static readonly List<Registration> _registrations = new List<Registration>();

        public static IReadOnlyList<Registration> Registrations => _registrations;

        public static void Register(IAssetManager manager, string name)
        {
            if (manager == null) return;
            Unregister(manager);
            _registrations.Add(new Registration(name, manager));
        }

        public static void Unregister(IAssetManager manager)
        {
            _registrations.RemoveAll(r => ReferenceEquals(r.Manager, manager));
        }

        public static void Clear() => _registrations.Clear();

        // 关闭 Domain Reload 时静态数据会跨 Play 保留，这里在每次进入 Play 前清掉，避免残留上一轮的实例。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => _registrations.Clear();
    }
}
