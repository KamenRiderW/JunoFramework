using System;
using System.Threading;

namespace JunoFramework.Core.Events
{
    /// <summary>
    /// 订阅和绑定共用的凭证：到期或 Dispose 时注销，处理函数的对象已经销毁时也能认出来。
    /// EventBus 的订阅和 ObservableValue 的绑定共用它：拿着处理函数，可以绑一个 lifetime
    /// （取消时自动注销），Dispose 一次生效、重复没有影响；处理函数所在的对象（UnityEngine.Object）已经销毁时能认出来，给"忘了注销"兜底。
    /// 注销以后怎么从列表里拿掉由子类决定（OnDisposed）。仅限主线程：Dispose 和 lifetime 的取消都要在主线程。
    /// </summary>
    abstract class HandlerToken<THandler> : IDisposable where THandler : Delegate
    {
        CancellationTokenRegistration _registration;

        protected HandlerToken(THandler handler) => Handler = handler;

        public THandler Handler { get; }

        public bool IsDisposed { get; private set; }

        /// <summary>处理函数所在的对象是已经销毁的 UnityEngine.Object（方法组或只用到 this 的 lambda、忘了注销）。</summary>
        public bool IsTargetDestroyed => Handler.Target is UnityEngine.Object target && target == null;

        public string HandlerName
        {
            get
            {
                var method = Handler.Method;
                return $"{method.DeclaringType?.Name}.{method.Name}";
            }
        }

        /// <summary>lifetime 取消时自动 Dispose（取消回调不捕获变量，不额外分配委托）。</summary>
        public void Bind(CancellationToken lifetime)
        {
            _registration = lifetime.Register(state => ((HandlerToken<THandler>)state).Dispose(false), this);
        }

        public void Dispose() => Dispose(true);

        void Dispose(bool disposeRegistration)
        {
            if (IsDisposed) return;
            IsDisposed = true;
            // 在取消回调里不 Dispose 自己的注册。
            if (disposeRegistration) _registration.Dispose();
            OnDisposed();
        }

        /// <summary>注销了（第一次 Dispose 时调一次）：从所在的列表里拿掉（正在通知、分发时只做标记）。</summary>
        protected abstract void OnDisposed();
    }

    /// <summary>lifetime 已经取消时 Subscribe / Bind 返回的凭证：什么也不做。</summary>
    sealed class EmptyHandlerToken : IDisposable
    {
        public static readonly EmptyHandlerToken Instance = new EmptyHandlerToken();

        public void Dispose()
        {
        }
    }
}
