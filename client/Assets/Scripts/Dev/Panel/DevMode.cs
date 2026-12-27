using System;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者模式的开关：开着时出错会在界面上弹详情和处理按钮，关着时和正式包一样只打日志。
    /// 开着时，失败点除了打日志，还会通过 DevOverlay 在界面上显示详情和处理按钮（看错误、重试、跳过）；关着时只打日志。
    /// 只在 Editor 和开发包里有（JunoFramework.Dev 程序集），正式包里没有开发者模式。业务代码不直接读它，读 DevHooks.Enabled（DevInstaller 转过去）。
    /// 状态不持久化，每次启动回到默认值（PlayerPrefs 只用于玩家存档）。
    /// </summary>
    public static class DevMode
    {
        /// <summary>默认值规则：Editor 和开发包里默认开。想改默认值就改这里。</summary>
        public static bool DefaultEnabled => Debug.isDebugBuild;

        static bool _enabled;

        /// <summary>代码里可随时设置，值变化时触发 Changed。界面上的开关和隐藏操作最终也走这里。</summary>
        public static bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                Debug.Log($"[Dev] Developer mode {(value ? "ON" : "OFF")}");
                RaiseChanged(value);
            }
        }

        /// <summary>开关变化时触发，参数是新值。一个订阅者抛异常不影响其他订阅者。</summary>
        public static event Action<bool> Changed;

        static void RaiseChanged(bool value)
        {
            var handlers = Changed;
            if (handlers == null) return;
            foreach (Action<bool> handler in handlers.GetInvocationList())
            {
                try { handler(value); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        // 每次进入 Play 前回到默认值（也兼容关闭 Domain Reload 时静态数据跨 Play 保留）。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Changed = null;
            _enabled = DefaultEnabled;
        }
    }
}
