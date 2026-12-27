using System;
using JunoFramework.Game.UI;
using UnityEngine;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试 Ui 组用的界面：记下打开、再次打开、关闭和返回键的次数和先后，也能故意让打开时出错。
    /// UiSmokeTest 用的界面（Test/TestUiWindow：一份；Test/TestUiPopup：可以开多份，起都进窗口栈）：
    /// 记下打开、再次打开、关闭、返回键的次数和参数，关闭那一刻 Lifetime 是不是已经取消。
    /// 暂停键和光标需求的测试开关：打开前用静态属性（LayerOverride/Default* / ThrowOnPauseKey）配置新实例，
    /// 打开后用 Configure 按实例覆盖；未配置时 HandlesBack/HandlesPauseKey/NeedsCursor 回落到 UiPanel 基类默认，OnPauseKey 抛异常关。
    /// </summary>
    public sealed class TestUiPanel : UiPanel
    {
        [SerializeField] UiLayer _layer = UiLayer.Window;
        [SerializeField] bool _allowMultiple;

        bool? _handlesBackOverride;
        bool? _handlesPauseKeyOverride;
        bool? _needsCursorOverride;
        bool? _throwOnPauseKeyOverride;

        /// <summary>打开前的层覆盖（测试操作层/提示层的不进栈界面）；null = 用预制体上的序列化层。</summary>
        public static UiLayer? LayerOverride { get; set; }

        /// <summary>新实例默认的 HandlesBack；null = 用 UiPanel 基类默认值（不是写死 true）。</summary>
        public static bool? DefaultHandlesBack { get; set; }

        /// <summary>新实例默认的 HandlesPauseKey；null = 用 UiPanel 基类默认值。</summary>
        public static bool? DefaultHandlesPauseKey { get; set; }

        /// <summary>新实例默认的 NeedsCursor；null = 用 UiPanel 基类默认值。</summary>
        public static bool? DefaultNeedsCursor { get; set; }

        /// <summary>OnPauseKey 里抛异常（测试 SafeCall 接住并打专属日志）。</summary>
        public static bool ThrowOnPauseKey { get; set; }

        /// <summary>OnPauseKey 里执行的测试动作（测回调里关掉自己时不再往下找）。</summary>
        public static Action OnPauseKeyHook { get; set; }

        public override UiLayer Layer => LayerOverride ?? _layer;
        public override bool HandlesBack => _handlesBackOverride ?? DefaultHandlesBack ?? base.HandlesBack;
        public override bool HandlesPauseKey => _handlesPauseKeyOverride ?? DefaultHandlesPauseKey ?? base.HandlesPauseKey;
        public override bool NeedsCursor => _needsCursorOverride ?? DefaultNeedsCursor ?? base.NeedsCursor;
        public override bool AllowMultiple
        {
            get
            {
                if (ThrowOnAllowMultiple) throw new InvalidOperationException("TestUiPanel: AllowMultiple throws on purpose");
                return _allowMultiple;
            }
        }

        public int OpenCount { get; private set; }
        public int ReopenCount { get; private set; }
        public int BackCount { get; private set; }
        public int PauseKeyCount { get; private set; }
        public object LastArgs { get; private set; }

        /// <summary>打开后按实例改暂停键/光标/返回键开关；null 的项不改。</summary>
        public void Configure(bool? handlesBack = null, bool? handlesPauseKey = null, bool? needsCursor = null,
            bool? throwOnPauseKey = null)
        {
            if (handlesBack.HasValue) _handlesBackOverride = handlesBack.Value;
            if (handlesPauseKey.HasValue) _handlesPauseKeyOverride = handlesPauseKey.Value;
            if (needsCursor.HasValue) _needsCursorOverride = needsCursor.Value;
            if (throwOnPauseKey.HasValue) _throwOnPauseKeyOverride = throwOnPauseKey.Value;
        }

        /// <summary>OnClose 被调的时候 Lifetime 已经取消了。</summary>
        public bool LifetimeEndedBeforeOnClose { get; private set; }

        /// <summary>OnOpen 里抛异常（测"OnOpen 抛异常按打不开处理"）。</summary>
        public static bool ThrowOnOpen { get; set; }

        /// <summary>OnOpen 里自己关掉（测"OnOpen 里关掉的算 ClosedItself"）。</summary>
        public static bool CloseOnOpen { get; set; }

        /// <summary>OnReopen 里自己关掉（测"回到已经开着的界面时自己关掉算 ClosedItself"）。</summary>
        public static bool CloseOnReopen { get; set; }

        /// <summary>OnClose 里执行的测试动作（测"切场景关界面时同步再打开一次"这类重入）。</summary>
        public static Action OnCloseHook { get; set; }

        /// <summary>读 AllowMultiple 时抛异常（测"入口代码抛异常记 Failed 后原样抛"）。</summary>
        public static bool ThrowOnAllowMultiple { get; set; }

        /// <summary>所有 TestUiPanel 被关闭的总次数（关闭后实例就销毁了，所以记在静态里）。</summary>
        public static int CloseCount { get; set; }

        /// <summary>被关闭的 TestUiPanel 的 key，按关闭的先后（测"从上往下关"）。</summary>
        public static readonly System.Collections.Generic.List<string> ClosedOrder = new System.Collections.Generic.List<string>();

        protected override void OnOpen(object args)
        {
            OpenCount++;
            LastArgs = args;
            if (ThrowOnOpen) throw new System.InvalidOperationException("TestUiPanel: OnOpen throws on purpose");
            if (CloseOnOpen) Close();
        }

        protected override void OnReopen(object args)
        {
            ReopenCount++;
            LastArgs = args;
            if (CloseOnReopen) Close();
        }

        protected override void OnBack()
        {
            BackCount++;
            base.OnBack();
        }

        protected override void OnPauseKey()
        {
            PauseKeyCount++;
            OnPauseKeyHook?.Invoke();
            if (_throwOnPauseKeyOverride ?? ThrowOnPauseKey)
                throw new InvalidOperationException("TestUiPanel: OnPauseKey throws on purpose");
        }

        protected override void OnClose()
        {
            CloseCount++;
            ClosedOrder.Add(LastArgs as string ?? Key);
            LifetimeEndedBeforeOnClose = Lifetime.IsCancellationRequested;
            OnCloseHook?.Invoke();
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            CloseCount = 0;
            ThrowOnOpen = false;
            CloseOnOpen = false;
            CloseOnReopen = false;
            OnCloseHook = null;
            ThrowOnAllowMultiple = false;
            LayerOverride = null;
            DefaultHandlesBack = null;
            DefaultHandlesPauseKey = null;
            DefaultNeedsCursor = null;
            ThrowOnPauseKey = false;
            OnPauseKeyHook = null;
            ClosedOrder.Clear();
        }
    }
}
