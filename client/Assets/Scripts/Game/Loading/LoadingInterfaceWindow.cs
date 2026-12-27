using JunoFramework.Game.Contracts;
using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>加载界面窗口和宿主之间的回调：提示按钮点击与窗口被外部销毁/失活。</summary>
    public interface ILoadingInterfaceCallbacks
    {
        /// <summary>提示区按钮被点击（0 是第一个，1 是第二个）。</summary>
        void PromptClicked(int index);

        /// <summary>正在显示的窗口被外部销毁或失活。</summary>
        void WindowLost(LoadingInterfaceWindow window);
    }

    /// <summary>
    /// 可互换加载界面的窗口基类：每套界面的窗口根节点挂一个实现，由宿主和界面窗口槽管理。
    /// 实现只需按状态快照写界面：缓存上次的值，只对变化字段写文字/颜色/进度/显隐，相同值不要碰界面。
    /// 子类重写 OnDisable/OnDestroy 时要调 base，外部销毁/失活才能通知到宿主。
    /// </summary>
    public abstract class LoadingInterfaceWindow : MonoBehaviour
    {
        ILoadingInterfaceCallbacks _callbacks;

        /// <summary>当前绑定的宿主回调；没绑定时为 null。</summary>
        protected ILoadingInterfaceCallbacks Callbacks => _callbacks;

        /// <summary>绑定宿主回调（点击和外部销毁通知都经它）。</summary>
        public virtual void Bind(ILoadingInterfaceCallbacks callbacks) => _callbacks = callbacks;

        /// <summary>应用一份完整状态快照；实现必须缓存上次值，只对变化字段写界面。</summary>
        public abstract void ApplyState(in LoadingInterfaceState state);

        /// <summary>窗口成为正在显示的加载界面时调用（可选重写）。</summary>
        public virtual void OnWindowShown()
        {
        }

        /// <summary>窗口退出显示时调用（可选重写）。</summary>
        public virtual void OnWindowHidden()
        {
        }

        /// <summary>把提示区按钮点击交回宿主（子类的按钮监听调它）。</summary>
        protected void NotifyPromptClicked(int index)
        {
            ILoadingInterfaceCallbacks callbacks = _callbacks;
            if (callbacks != null) callbacks.PromptClicked(index);
        }

        protected virtual void OnDisable() => NotifyWindowLost();

        protected virtual void OnDestroy() => NotifyWindowLost();

        void NotifyWindowLost()
        {
            UiManager ui = UiManager.Instance;
            if (ui != null) ui.NotifyLoadingWindowLost(this);
        }
    }
}
