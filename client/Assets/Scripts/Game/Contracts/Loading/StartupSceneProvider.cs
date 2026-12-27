using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 启动首场景覆盖：游戏层可登记首场景 key，Bootstrap 在加载首场景前优先使用它。
    /// 不登记时 Current 为 null，Bootstrap 按原有配置的首场景启动，行为不变。
    /// </summary>
    public static class StartupSceneProvider
    {
        /// <summary>要覆盖的首场景 key；没有登记时为 null。</summary>
        public static string Current { get; private set; }

        /// <summary>登记首场景 key；空或空白值拒绝并记错误日志，保留之前的值。</summary>
        public static bool SetFirstScene(string sceneKey)
        {
            if (string.IsNullOrWhiteSpace(sceneKey))
            {
                GameLog.Error("[Loading] StartupSceneProvider.SetFirstScene: scene key must not be empty.");
                return false;
            }
            Current = sceneKey;
            return true;
        }

        /// <summary>清掉登记的首场景。</summary>
        public static void Reset() => Current = null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => Reset();
    }
}
