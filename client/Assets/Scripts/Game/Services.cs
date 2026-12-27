using System;
using JunoFramework.Core.Assets;
using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 随包的全局服务的持有点：资源管理、全程作用域、换场景、界面系统，Bootstrap 建好放进来，用的人从这里取。
    /// 框架部分，只负责"持有 + 就绪检查"。由 Bootstrap 创建并发布。
    /// 框架的业务服务（登录、和游戏服务器的连接……）在热更代码的 GameServices 里（起），由热更入口发布；
    /// 游戏自己的服务（成长等）在游戏层的 GameplayServices 里。
    /// 约定：只有组装层（Bootstrap、场景入口、UI 管理器）读取这里；叶子类通过参数拿 IAssetManager / AssetScope，
    /// 这样它们可以用自建的 manager 单独运行和测试。
    /// 全局事件系统不在这里：用 JunoFramework.Core.Events.EventBus.Global（Bootstrap 之前也能用）。
    /// </summary>
    public static class Services
    {
        static IAssetManager _assets;
        static AssetScope _persistentScope;
        static SceneLoader _scenes;
        static UiManager _ui;

        public static bool IsReady => _assets != null;

        /// <summary>未就绪时读取会抛异常：说明没有从 Boot 场景启动，或 Boot 还没完成。</summary>
        public static IAssetManager Assets => Get(_assets);

        /// <summary>常驻作用域，应用生命周期内不释放：Boot label 的资源，以及需要跨场景保留的资源。</summary>
        public static AssetScope PersistentScope => Get(_persistentScope);

        /// <summary>场景切换（显示 Loading、预加载、进入场景）。</summary>
        public static SceneLoader Scenes => Get(_scenes);

        /// <summary>UI 界面系统（打开界面、确认弹窗、飘字，UI 相机）。它在 Services 就绪之前就已经创建（UiManager.Instance），界面要等就绪后才能打开。</summary>
        public static UiManager Ui => Get(_ui);

        internal static void Publish(IAssetManager assets, AssetScope persistentScope, SceneLoader scenes, UiManager ui)
        {
            if (assets == null) throw new ArgumentNullException(nameof(assets));
            if (persistentScope == null) throw new ArgumentNullException(nameof(persistentScope));
            if (scenes == null) throw new ArgumentNullException(nameof(scenes));
            if (ui == null) throw new ArgumentNullException(nameof(ui));
            if (_assets != null) throw new InvalidOperationException("Services 已经发布过，不能重复发布。");
            _assets = assets;
            _persistentScope = persistentScope;
            _scenes = scenes;
            _ui = ui;
        }

        static T Get<T>(T value) where T : class
        {
            if (_assets == null || value == null)
                throw new InvalidOperationException("Services 尚未就绪。请从 Boot 场景启动，并等 Bootstrap 完成初始化。");
            return value;
        }

        // 关闭 Domain Reload 时静态数据会跨 Play 保留，这里在每次进入 Play 前清掉。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _assets = null;
            _persistentScope = null;
            _scenes = null;
            _ui = null;
        }
    }
}
