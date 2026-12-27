using System;
using System.Threading;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 界面声明的层：进栈的界面、提示层、操作层。进栈的界面放进哪个栈（窗口栈 / 系统栈）由打开它的接口决定
    /// （OpenAsync / ConfirmAsync 是窗口栈，OpenSystemAsync / SystemConfirmAsync 是系统栈），不是界面自己声明。
    /// 数值是序列化的（测试界面的字段），不要改：1 是原来的 Popup（弹窗就是带遮罩的窗口，跟着栈走），不再用。
    /// </summary>
    public enum UiLayer
    {
        /// <summary>进栈的界面（窗口、弹窗、确认框，默认）：按打开的先后叠放，关一个先关它上面的。</summary>
        Window = 0,

        /// <summary>提示层（飘字等）：不进栈、不拦截点击；在 Loading 之上，切场景时不关。用 ShowToast 打开。</summary>
        Notice = 2,

        /// <summary>
        /// 操作层：触屏控件这类玩法操作的界面，不进栈；在场景自己的界面下面（场景界面上的按钮先收到点击）、窗口下面（窗口打开时盖住它）。
        /// 用 OpenControlsAsync 打开。
        /// </summary>
        Controls = 3,
    }

    /// <summary>
    /// 界面的基类：界面系统打开的界面都继承它，挂在界面预制体的根节点上，打开、关闭都由界面系统管。
    /// 根节点是铺满屏幕的 RectTransform，需要避开刘海的内容放进 SafeAreaFitter 里。
    /// 由 UiManager 按 key 打开（每个界面用自己的作用域加载）、关闭（销毁实例、释放作用域）；界面自己要关时调 Close()，不要自己 Destroy。
    /// **生命周期**：OnOpen / OnClose 是一对（一个实例只打开一次，关了就销毁）；绑定、订阅、逻辑类、异步等待都用 Lifetime，
    /// 它在关闭的那一刻（OnClose 之前）取消，不要用 destroyCancellationToken（帧末才取消；代码规矩第 13 条）。界面里的子组件用 LifetimeOf(this)。
    /// </summary>
    public abstract class UiPanel : MonoBehaviour
    {
        CancellationTokenSource _lifetime;

        /// <summary>界面声明的层。默认进栈。</summary>
        public virtual UiLayer Layer => UiLayer.Window;

        /// <summary>同一个 key 能不能同时开几份：false（默认）时再打开就回到已有的那个；true 时每次打开都放一个新的到栈顶（确认框）。</summary>
        public virtual bool AllowMultiple => false;

        /// <summary>返回键（安卓返回键、Esc）会不会落到它。飘字这类不挡操作的界面返回 false。</summary>
        public virtual bool HandlesBack => true;

        /// <summary>
        /// 暂停键（玩法动作 Pause）要不要交给它处理：重写为 true 的窗口在栈顶处理暂停键时收到 OnPauseKey（也是暂停键路由的候选）；
        /// 默认 false。默认时处理返回键的窗口仍吞掉暂停键（和以前一样）。
        /// </summary>
        public virtual bool HandlesPauseKey => false;

        /// <summary>开着时要求显示鼠标光标（PC 自动锁光标时保持解锁）。默认 false。</summary>
        public virtual bool NeedsCursor => false;

        /// <summary>
        /// 开着时挡不挡住玩法输入（GameInput.Block）。默认进栈的界面挡住（两个栈都算），提示层、操作层不挡；
        /// 开着也能接着玩的窗口（比如小地图）重写成 false。
        /// </summary>
        public virtual bool BlocksGameplayInput => Layer == UiLayer.Window;

        /// <summary>打开它用的 key。</summary>
        public string Key { get; internal set; }

        /// <summary>已经关闭（正在销毁）。</summary>
        public bool IsClosed { get; internal set; }

        /// <summary>
        /// 这一次打开的生命周期：关闭的那一刻（同一帧、OnClose 之前）取消，被外部销毁时也取消。界面和它的逻辑类的绑定、订阅、异步等待都用它。
        /// 第一次用到时建（Awake 里也能用）；关了以后拿到的是已取消的。
        /// </summary>
        public CancellationToken Lifetime
        {
            get
            {
                if (_lifetime == null)
                {
                    _lifetime = new CancellationTokenSource();
                    if (IsClosed) _lifetime.Cancel();
                }
                return _lifetime.Token;
            }
        }

        /// <summary>界面在栈里的排序（界面本身的画布）；不进栈的界面是它那一层的排序。</summary>
        public int SortingOrder { get; internal set; }

        /// <summary>在系统栈里（框架的系统提示，OpenSystemAsync / SystemConfirmAsync 打开的）。</summary>
        public bool InSystemStack => Stack != null && Stack.IsSystem;

        internal UiStack Stack { get; set; }

        /// <summary>打开的顺序号（调用的先后，栈按它排）。</summary>
        internal long Seq { get; set; }

        internal AssetScope Scope { get; set; }

        /// <summary>开着时挡住玩法输入的申请（BlocksGameplayInput 为 true 时 UiManager 打开它时申请、关闭时撤销）。</summary>
        internal IDisposable InputBlock { get; set; }

        /// <summary>
        /// 组件所在界面的 Lifetime：界面预制体里的子组件用它绑定、订阅（界面关的那一刻就结束）；不在 UI 系统打开的界面里（场景自己的界面）时是它自己的
        /// destroyCancellationToken。
        /// </summary>
        public static CancellationToken LifetimeOf(MonoBehaviour component)
        {
            if (component == null) throw new ArgumentNullException(nameof(component));
            var panel = component.GetComponentInParent<UiPanel>(true);
            return panel != null ? panel.Lifetime : component.destroyCancellationToken;
        }

        /// <summary>第一次打开后调用；args 是 OpenAsync 传的参数（可能为 null）。一个实例只调一次。</summary>
        protected internal virtual void OnOpen(object args)
        {
        }

        /// <summary>
        /// 已经开着时又被打开（关掉它上面的、它回到栈顶之后调用）。默认什么都不做（原来再调一次 OnOpen，绑定会叠一层）：
        /// 要按新参数刷新的界面自己重写。
        /// </summary>
        protected internal virtual void OnReopen(object args)
        {
        }

        /// <summary>关闭时调用：Lifetime 已经取消，还没销毁、资源还在。</summary>
        protected internal virtual void OnClose()
        {
        }

        /// <summary>返回键落在它身上时调用。默认关闭；确认弹窗重写为"取消"。</summary>
        protected internal virtual void OnBack() => Close();

        /// <summary>
        /// 暂停键落在它身上时调用（HandlesPauseKey 为 true 时）。默认什么都不做；抛出的异常由 UiManager 接住并记日志。
        /// </summary>
        protected internal virtual void OnPauseKey()
        {
        }

        /// <summary>关闭自己（在栈里的话先关掉它上面的）。</summary>
        public void Close()
        {
            if (IsClosed) return;
            if (UiManager.Instance != null) UiManager.Instance.Close(this);
            else
            {
                IsClosed = true;
                EndLifetime();
                Destroy(gameObject);
            }
        }

        /// <summary>被外部销毁（没经过 Close）时，让 UiManager 忘掉它、释放作用域。重写时要调 base.OnDestroy()。</summary>
        protected virtual void OnDestroy()
        {
            if (!IsClosed && UiManager.Instance != null) UiManager.Instance.Forget(this);
            IsClosed = true;
            EndLifetime();
            _lifetime?.Dispose();
            _lifetime = null;
        }

        /// <summary>取消 Lifetime（关闭的第一步）。回调抛异常只打日志：所有回调都会跑完（CancellationTokenSource 跑完再把异常合起来抛）。</summary>
        internal void EndLifetime()
        {
            if (_lifetime == null)
            {
                _lifetime = new CancellationTokenSource();
                _lifetime.Cancel();
                return;
            }
            if (_lifetime.IsCancellationRequested) return;
            try
            {
                _lifetime.Cancel();
            }
            catch (Exception e)
            {
                GameLog.Error($"[UI] A callback on {GetType().Name}.Lifetime threw ({Key}): {e}", this);
            }
        }

        /// <summary>打开参数的类型（UiPanel&lt;TArgs&gt; 是 TArgs；不带类型的界面是 null，什么都收）。编辑器的检查也读它（配置里的界面 key，资源 key 校验第 11 条）。</summary>
        public virtual Type ArgsType => null;

        /// <summary>这个参数能不能交给它（UiManager 打开、再次打开之前查；不能时按打不开处理）。</summary>
        internal virtual bool AcceptsArgs(object args) => true;
    }

    /// <summary>
    /// 带类型参数的界面：重写 OnOpen(TArgs) / OnReopen(TArgs)，用 UiManager.OpenAsync&lt;TPanel, TArgs&gt; 打开，
    /// 调用处的参数类型写错编译时就报。按 object 打开（主场景按配置打开面板的那条路）时参数要是 TArgs 或 null（null 给 default(TArgs)），
    /// 别的类型按"打不开"处理（[UI] 错误日志、返回 null；已经开着时不调 OnReopen）。
    /// </summary>
    public abstract class UiPanel<TArgs> : UiPanel
    {
        /// <summary>第一次打开后调用。一个实例只调一次。</summary>
        protected virtual void OnOpen(TArgs args)
        {
        }

        /// <summary>已经开着时又被打开（回到栈顶之后调用）。默认什么都不做：要按新参数刷新的界面自己重写。</summary>
        protected virtual void OnReopen(TArgs args)
        {
        }

        protected internal sealed override void OnOpen(object args) => OnOpen(Cast(args));

        protected internal sealed override void OnReopen(object args) => OnReopen(Cast(args));

        public sealed override Type ArgsType => typeof(TArgs);

        internal sealed override bool AcceptsArgs(object args) => args == null || args is TArgs;

        static TArgs Cast(object args) => args is TArgs typed ? typed : default;
    }
}
