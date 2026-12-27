using System;
using System.Collections.Generic;
using System.Threading;
using JunoFramework.Core.Diagnostics;

namespace JunoFramework.Core.Events
{
    /// <summary>
    /// 可观察的数据的只读样子：读当前值；Bind 时马上用当前值调一次，之后每次变了再调。
    /// 拥有它的一方持有 ObservableValue&lt;T&gt;、只有它能改，对外只给这个接口。界面显示的"当前状态"（当前玩家、成长数值、忙不忙）用它；
    /// "发生了什么"（升级了、请求被拒了）照旧用 EventBus 的事件。仅限主线程。
    /// </summary>
    public interface IReadOnlyObservableValue<T>
    {
        T Value { get; }

        /// <summary>
        /// 绑定：马上用当前值调一次 handler，之后值每次变了再调。lifetime 取消时自动解绑（UI 系统打开的界面传 UiPanel.Lifetime，别的组件传 destroyCancellationToken，和 EventBus 的订阅一样）；
        /// lifetime 已经取消时不绑、也不调。也可以提前 Dispose 返回的凭证。
        /// </summary>
        IDisposable Bind(Action<T> handler, CancellationToken lifetime);
    }

    /// <summary>
    /// 可观察的数据：共享"现在是什么"，绑上时马上拿到当前值，之后值每变一次通知一次。
    /// 只读的一面是 IReadOnlyObservableValue。细节见 docs/decisions/events-and-services.md。规则：
    /// - 值没变不通知。"没变"按 comparer 判断，默认 EqualityComparer&lt;T&gt;.Default：类型自己定义了相等（IEquatable&lt;T&gt;、重写了 Equals，
    ///   比如 string 按内容）就按它比，否则引用类型按引用比。想"每次给新对象都通知"而类型重写了 Equals 的，传一个按引用比的比较器。
    /// - 绑定按加入的顺序调；一个回调抛异常只打 [Events] 错误日志，不影响别的回调。回调所在的对象（UnityEngine.Object）已经销毁、又没解绑的，
    ///   通知时移除并打 [Events] 警告（和 EventBus 一样）。
    /// - 通知中可以绑定、解绑（新绑定的已经马上调过一次，这一轮不再调；解绑立刻生效）。通知中又改了值：这一轮剩下的回调参数还是本轮开头的值
    ///   （这时读 Value 已经是新值，刷新界面统一读 Value 就不受影响），调完再用最新的值调一轮（同一个回调可能先收到旧值、再收到新值），
    ///   连着超过 MaxRounds 轮就停下并报错（回调互相改值、停不下来）。
    /// - Set 不分配内存（每帧改也可以）的前提：T 是基本类型（int、bool……）、引用类型、或实现了 IEquatable&lt;T&gt; 的结构体（量过的是 int）；
    ///   别的结构体用默认比较器时每次比较都会装箱，这种结构体实现 IEquatable&lt;T&gt; 或传比较器（枚举没量过）。Bind 分配一个凭证。
    /// - 仅限主线程：Set、Bind 在别的线程上调会抛异常；解绑（Dispose 凭证）和 lifetime 的取消也只能在主线程（拿计时器取消的令牌当 lifetime，
    ///   取消会在别的线程上改绑定列表）。
    /// </summary>
    public sealed class ObservableValue<T> : IReadOnlyObservableValue<T>
    {
        /// <summary>通知中又改值时最多连着调几轮。</summary>
        public const int MaxRounds = 32;

        readonly IEqualityComparer<T> _comparer;
        readonly List<Binding> _bindings = new List<Binding>();
        T _value;
        int _notifying;
        bool _dirty;
        bool _needsCompact;

        /// <param name="initial">初始值（不通知）。</param>
        /// <param name="name">日志里的名字（如 "Growth.Busy"）。</param>
        /// <param name="comparer">判断"值没变"用的比较器；null 用 EqualityComparer&lt;T&gt;.Default。</param>
        public ObservableValue(T initial = default, string name = null, IEqualityComparer<T> comparer = null)
        {
            _value = initial;
            Name = string.IsNullOrEmpty(name) ? typeof(T).Name : name;
            _comparer = comparer ?? EqualityComparer<T>.Default;
        }

        public string Name { get; }

        public T Value
        {
            get => _value;
            set => Set(value);
        }

        /// <summary>现在有几个绑定（已解绑的不算）。</summary>
        public int BindingCount
        {
            get
            {
                int n = 0;
                foreach (var b in _bindings)
                    if (!b.IsDisposed) n++;
                return n;
            }
        }

        /// <summary>改值；变了就通知所有绑定，返回 true。没变返回 false、不通知。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：界面状态（当前玩家、成长、忙不忙、签到）都靠它通知，值每变一次就走一遍所有绑定；网络同步、每帧改值的玩法会高频调用，类注释承诺 Set 不分配。
        /// 调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；ObservableSmokeTest.NoAllocations 量过 2000 次改值 × 4 个绑定为 0 B。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（绑定回调自己的分配另算；泛型比较器的潜在装箱不在规则内）。
        /// 复查条件：改比较器/通知逻辑，或给 T 换成未实现 IEquatable&lt;T&gt; 的结构体时，先量（默认比较器会装箱）。
        /// </remarks>
        [AllocCritical]
        public bool Set(T value)
        {
            EventBus.ThrowIfNotMainThread("ObservableValue.Set");
            if (_comparer.Equals(_value, value)) return false;
            _value = value;
            if (_notifying > 0)
            {
                _dirty = true; // 正在通知（回调里改的）：这一轮调完再调一轮
                return true;
            }
            Notify();
            return true;
        }

        public IDisposable Bind(Action<T> handler, CancellationToken lifetime)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            EventBus.ThrowIfNotMainThread("ObservableValue.Bind");
            if (lifetime.IsCancellationRequested) return EmptyHandlerToken.Instance;
            var binding = new Binding(this, handler);
            _bindings.Add(binding);
            if (lifetime.CanBeCanceled) binding.Bind(lifetime);
            Invoke(binding, _value);
            return binding;
        }

        public override string ToString() => $"{Name} = {_value}";

        void Notify()
        {
            _notifying++;
            try
            {
                int rounds = 0;
                do
                {
                    _dirty = false;
                    if (++rounds > MaxRounds)
                    {
                        GameLog.Error($"[Events] {Name}: the value kept changing while notifying ({MaxRounds} rounds); stopped. " +
                                      "Do bindings keep setting it?");
                        break;
                    }
                    T value = _value;
                    int count = _bindings.Count; // 通知中新加的绑定已经马上调过，这一轮不调
                    for (int i = 0; i < count; i++)
                    {
                        var binding = _bindings[i];
                        if (!binding.IsDisposed) Invoke(binding, value);
                    }
                } while (_dirty);
            }
            finally
            {
                _notifying--;
                if (_notifying == 0 && _needsCompact)
                {
                    _needsCompact = false;
                    _bindings.RemoveAll(IsDisposedPredicate);
                }
            }
        }

        void Invoke(Binding binding, T value)
        {
            if (binding.IsTargetDestroyed)
            {
                GameLog.Warn($"[Events] Removed a binding of {Name} whose object was destroyed without unbinding ({binding.HandlerName}). " +
                             "Pass a lifetime to Bind or dispose the binding.");
                binding.Dispose();
                return;
            }
            try
            {
                binding.Handler(value);
            }
            catch (Exception e)
            {
                GameLog.Error($"[Events] A binding of {Name} threw ({binding.HandlerName}): {e}");
            }
        }

        void Remove(Binding binding)
        {
            if (_notifying > 0) _needsCompact = true;
            else _bindings.Remove(binding);
        }

        static readonly Predicate<Binding> IsDisposedPredicate = b => b.IsDisposed;

        /// <summary>一个绑定（凭证的公共部分在 HandlerToken）。</summary>
        sealed class Binding : HandlerToken<Action<T>>
        {
            readonly ObservableValue<T> _owner;

            public Binding(ObservableValue<T> owner, Action<T> handler) : base(handler) => _owner = owner;

            protected override void OnDisposed() => _owner.Remove(this);
        }
    }
}
