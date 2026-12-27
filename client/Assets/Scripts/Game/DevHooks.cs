using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 业务代码调开发者功能的唯一口子：出错时问开发者怎么办、开发者模式开没开；正式包里它是空的。
    /// 它是业务代码和开发者功能之间唯一的接口。业务代码只通过它"报告"——失败时问开发者要不要重试 / 跳过、
    /// 开发者模式开着没有、开发者界面是不是正挡着屏幕——不认识开发者界面。开发者功能（JunoFramework.Dev 程序集，只在 Editor 和开发包里编译）
    /// 启动时用 Install 挂上实现；正式包里没有开发者功能，这里就是空壳：AskAsync 立刻返回"普通模式下的选择"，Enabled、IsCoveringScreen 都是 false。
    /// 仅限主线程。
    /// </summary>
    public static class DevHooks
    {
        public delegate UniTask<int> AskHandler(string title, string details, IReadOnlyList<string> buttons, int fallbackIndex, CancellationToken ct);

        /// <summary>开发者对话框常用的按钮组（只给开发者看，英文），各处共用这一份。</summary>
        public static readonly IReadOnlyList<string> CloseButtons = new[] { "Close" };

        public static readonly IReadOnlyList<string> RetryContinueButtons = new[] { "Retry", "Continue" };

        static AskHandler _ask;
        static Func<bool> _enabled;
        static Func<bool> _isCoveringScreen;
        static Action _ensureUi;

        /// <summary>开发者模式开着没有（开着时失败点弹详情和处理按钮）。正式包里总是 false。</summary>
        public static bool Enabled => _enabled != null && _enabled();

        /// <summary>开发者模式开关变化，参数是新值。一个订阅者抛异常不影响其他订阅者。</summary>
        public static event Action<bool> EnabledChanged;

        /// <summary>开发者面板或对话框正挡着画面（返回键这时不归游戏处理）。正式包里总是 false。</summary>
        public static bool IsCoveringScreen => _isCoveringScreen != null && _isCoveringScreen();

        /// <summary>
        /// 开发者模式下问开发者（显示标题、详情和按钮），返回被点的按钮序号。开发者模式关着、正式包里立刻返回 fallbackIndex，
        /// 所以 fallbackIndex 应该是"普通模式下的处理方式"。ct 取消时抛 OperationCanceledException。
        /// </summary>
        public static UniTask<int> AskAsync(string title, string details, IReadOnlyList<string> buttons, int fallbackIndex, CancellationToken ct = default)
        {
            if (buttons == null || buttons.Count == 0) throw new ArgumentException("At least one button is required.", nameof(buttons));
            if (fallbackIndex < 0 || fallbackIndex >= buttons.Count) throw new ArgumentOutOfRangeException(nameof(fallbackIndex));
            if (ct.IsCancellationRequested) return UniTask.FromCanceled<int>(ct);
            return _ask != null ? _ask(title, details, buttons, fallbackIndex, ct) : UniTask.FromResult(fallbackIndex);
        }

        /// <summary>Bootstrap 启动时最先调：开发包里创建开发者界面（初始化失败时也要能用），正式包里什么都不做。</summary>
        public static void EnsureUi() => _ensureUi?.Invoke();

        /// <summary>开发者功能启动时挂上实现（正式包里没人调）。</summary>
        public static void Install(AskHandler ask, Func<bool> enabled, Func<bool> isCoveringScreen, Action ensureUi)
        {
            _ask = ask;
            _enabled = enabled;
            _isCoveringScreen = isCoveringScreen;
            _ensureUi = ensureUi;
        }

        /// <summary>开发者功能在开发者模式开关变化时调。</summary>
        public static void RaiseEnabledChanged(bool enabled)
        {
            var handlers = EnabledChanged;
            if (handlers == null) return;
            foreach (Action<bool> handler in handlers.GetInvocationList())
            {
                try { handler(enabled); }
                catch (Exception e) { GameLog.Exception(e); }
            }
        }

        // 每次进入 Play 前清空（也兼容关闭 Domain Reload 时静态数据跨 Play 保留）；开发者功能在 BeforeSceneLoad 时重新挂上。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _ask = null;
            _enabled = null;
            _isCoveringScreen = null;
            _ensureUi = null;
            EnabledChanged = null;
        }
    }
}
