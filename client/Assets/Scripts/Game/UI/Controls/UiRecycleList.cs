using System;
using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.UI;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 滚动复用列表：几千项的背包、排行榜也只建看得到的几十个格子，滚动时把滑出去的格子挪到另一头重用。
    /// 背包、排行榜、邮件这类滚动区域用它；挪过去的格子换成新的序号重新显示。
    /// - 挂在 Unity 自带的 ScrollRect 旁边（不继承它）：ScrollRect 管拖动、惯性、回弹、滚动条、鼠标滚轮，这里管内容区的大小、格子的摆放和复用。
    /// - 结构：ScrollRect + UiRecycleList / Viewport（UiRecycleListClip，RectMask2D 的子类：静止时不每帧重新裁剪；普通的 RectMask2D 也能用，只是不省）/ Content（不能有布局组件）/ 格子模板（隐藏）。
    ///   Content 上有嵌套画布（Canvas + GraphicRaycaster）：滚动时只重新合批列表这一块，安卓测试机上列表外面元素多的窗口每帧省 1.4–1.7 毫秒、
    ///  元素少的加不加差不多。创建菜单默认加；没有也能用（Inspector 里提示），出包前检查不管。
    ///   右键菜单 GameObject/JunoFramework/滚动复用列表 一键建出这套结构；配置不对时出包前检查会拦（界面适配规矩），运行时打 [UI] 错误、什么也不显示。
    /// - 方向竖向、横向，排布列表（一列 / 一行，格子在另一个方向上铺满视口）、网格（格子大小固定，每行几个按视口算或写死，整体居中）。
    ///   视口大小变了（转屏、改窗口大小、安全区变化）重新算、重新摆，原来最前面的那一项还在最前面。
    /// - 用法：Setup&lt;T&gt;(bind, created, recycled) 一次（T 是格子模板上业务自己的组件），SetCount(n)，数据变了 Refresh / RefreshItem，
    ///   跳到某一项 ScrollTo。控件只记个数，数据在业务自己的列表里，绑定时按序号取。见 docs/modules/ui-system.md"滚动复用列表"。
    /// - 可选：首尾相接 Loop（项够多时才真的循环，IsLooping）、自动滚动 AutoScroll（循环生效时一直匀速地滚）、翻页吸附 Snap。
    ///   循环时不要配滚动条：这是设计时要避开的事，控件运行时不替业务显示、隐藏滚动条（Inspector 勾上时会去掉；代码打开的由代码去掉，没去掉打 [UI] 警告）。
    ///   循环的做法：Content 只有几屏长，格子按"虚拟行"摆，Content 离中间超过一屏、又不在拖动时，按整行挪回中间（画面不变，坐标一直很小）。
    /// </summary>
    [RequireComponent(typeof(ScrollRect))]
    [DisallowMultipleComponent]
    public sealed class UiRecycleList : MonoBehaviour, IInitializePotentialDragHandler, IBeginDragHandler, IEndDragHandler, IScrollHandler
    {
        public enum ScrollDirection
        {
            Vertical,
            Horizontal,
        }

        public enum Arrangement
        {
            /// <summary>一列（横向是一行），格子在另一个方向上铺满视口，沿滚动方向的大小取模板的。</summary>
            List,
            /// <summary>格子大小取模板的，每行（横向是每列）几个按视口大小算或写死，整体居中。</summary>
            Grid,
        }

        public enum Align
        {
            /// <summary>这一项在视口的开头（竖向是顶上，横向是左边），留出和起点留白一样的距离。</summary>
            Start,
            Center,
            /// <summary>这一项在视口的末尾，留出和末尾留白一样的距离。</summary>
            End,
        }

        /// <summary>翻页吸附。</summary>
        public enum SnapMode
        {
            Off,
            /// <summary>惯性照常滑，慢下来以后平滑地对齐到最近的一行（横向是一列）。</summary>
            Nearest,
            /// <summary>松手时决定：拨够远或甩得够快就翻到下一行，否则弹回；不管甩多快都只走一行。</summary>
            OnePage,
        }

        [Tooltip("滚动方向。ScrollRect 只能开和它一致的那个轴（出包前检查）；在 Inspector 里改方向时会一起改好。")]
        [SerializeField] ScrollDirection _direction = ScrollDirection.Vertical;

        [Tooltip("列表：一列（横向是一行），格子在另一个方向上铺满视口。网格：格子大小固定，每行（横向是每列）几个按视口大小算或写死，整体居中。")]
        [SerializeField] Arrangement _arrangement = Arrangement.List;

        [Tooltip("格子模板：Content 下唯一的子物体，隐藏着。它的大小就是格子的大小（列表在另一个方向上铺满视口）。")]
        [SerializeField] RectTransform _template;

        [Tooltip("网格每行（横向是每列）几个格子；0 = 按视口大小自动算。列表不用。")]
        [SerializeField] int _fixedLanes;

        [Tooltip("四边留白（界面单位）。首尾相接时滚动方向上的两头不用（没有头尾）。")]
        [SerializeField] RectOffset _padding = new RectOffset();

        [Tooltip("格子之间的间距（x 是左右之间、y 是上下之间，界面单位）。")]
        [SerializeField] Vector2 _spacing;

        [Tooltip("看得到的之外，前后各多建几行（横向是几列）格子，滚动时边上不露空。")]
        [SerializeField] int _extraLines = 1;

        [Tooltip("首尾相接：最后一项后面接第 0 项，两个方向都能一直滚（网格每一圈从新的一行开始）。项太少（一圈的行数不够屏幕上要建的行数）时不循环，照普通列表显示。" +
                 "循环时不要配滚动条：在 Inspector 里勾上时会把 ScrollRect 的滚动条去掉；代码里打开的，由代码自己去掉（没去掉会打 [UI] 警告，出包前检查也会提醒）。")]
        [SerializeField] bool _loop;

        [Tooltip("自动滚动：首尾相接真的在生效时一直匀速地滚。手指或鼠标按在列表上、拖动、滚滚轮、代码平滑滚动时停，停稳后等一会儿再慢慢加速。")]
        [SerializeField] bool _autoScroll;

        [Tooltip("自动滚动的速度：每秒几行（横向是几列）。")]
        [SerializeField] float _autoScrollSpeed = 0.25f;

        [Tooltip("勾上是往前滚（露出前面的项：竖向往下、横向往右）；不勾是往后（竖向往上、横向往左）。")]
        [SerializeField] bool _autoScrollBackward;

        [Tooltip("停稳以后等多少秒再开始自动滚动（真实时间）。")]
        [SerializeField] float _autoScrollResumeDelay = 1f;

        [Tooltip("自动滚动开始时从 0 加速到原速度用多少秒。")]
        [SerializeField] float _autoScrollRampTime = 0.3f;

        [Tooltip("翻页吸附：松手以后停在整格上。吸附到最近的一项：惯性照常滑，慢下来以后对齐；一次只翻一项：拨够远或甩得够快就翻到下一项，否则弹回。" +
                 "自动滚动在跑时不吸附。")]
        [SerializeField] SnapMode _snap = SnapMode.Off;

        [Tooltip("吸附时这一项停在视口的哪里。默认开头：最前面那一行完整露出来（视口不是行高的整数倍时，居中会让最上面一行被切掉一截）。" +
                 "想要中间一张对正、两边露出半张时选居中。")]
        [SerializeField] Align _snapAlign = Align.Start;

        [Tooltip("吸附滑过去用多少秒（真实时间）。")]
        [SerializeField] float _snapDuration = 0.25f;

        [Tooltip("吸附到最近的一项：惯性速度降到每秒多少界面单位以下时开始对齐。")]
        [SerializeField] float _snapSpeed = 200f;

        [Tooltip("一次只翻一项：拨动超过一格（含间距）的这个比例就翻。")]
        [SerializeField, Range(0.05f, 0.95f)] float _pageDragRatio = 0.2f;

        [Tooltip("一次只翻一项：松手时速度超过每秒多少界面单位就翻（拨得不够远也翻）。")]
        [SerializeField] float _pageFlickSpeed = 500f;

        [Tooltip("鼠标滚轮停下多少秒后吸附到最近的一项。")]
        [SerializeField] float _wheelSnapDelay = 0.15f;

        /// <summary>小于它的重叠不算"看得到"（界面单位）：只是贴着视口边缘的格子不算。</summary>
        const float EdgeEpsilon = 0.01f;

        /// <summary>惯性速度低于它（界面单位 / 秒）算停稳了（自动滚动等它停稳再计时）。</summary>
        const float StoppedSpeed = 10f;

        /// <summary>格子的回收、摆放、绑定（含业务的回调）记在这个性能标记上（Profiler 和测量工具 RecycleListBenchmark 用）。</summary>
        public const string ProfilerMarkerName = "UiRecycleList.Update";

        static readonly ProfilerMarker UpdateMarker = new ProfilerMarker(ProfilerMarkerName);

        sealed class Cell
        {
            public RectTransform Rect;
            public Component Item;
            public int Index = -1;
            /// <summary>摆在第几行（首尾相接时是虚拟行，可以是负数或超过一圈）。</summary>
            public int Line;
            /// <summary>这一行里的第几个。</summary>
            public int Lane;
        }

        abstract class Binder
        {
            public abstract Type ItemType { get; }
            public abstract void Bind(Component item, int index);
            public abstract void Created(Component item);
            public abstract void Recycled(Component item, int index);
        }

        sealed class Binder<T> : Binder where T : Component
        {
            readonly Action<T, int> _bind;
            readonly Action<T> _created;
            readonly Action<T, int> _recycled;

            public Binder(Action<T, int> bind, Action<T> created, Action<T, int> recycled)
            {
                _bind = bind;
                _created = created;
                _recycled = recycled;
            }

            public override Type ItemType => typeof(T);
            public override void Bind(Component item, int index) => _bind((T)item, index);
            public override void Created(Component item) => _created?.Invoke((T)item);
            public override void Recycled(Component item, int index) => _recycled?.Invoke((T)item, index);
        }

        ScrollRect _scroll;
        RectTransform _viewport;
        RectTransform _content;
        UiRecycleListClip _clip;
        UnityAction<Vector2> _onScrolled;
        bool _initialized;
        bool _broken;
        Binder _binder;
        int _count;
        Geometry _geometry;
        Vector2 _viewportSize = new Vector2(-1f, -1f);
        bool _updating;
        bool _pendingUpdate;
        bool _pendingReposition;
        bool _pendingRebind;

        readonly List<Cell> _shown = new List<Cell>();
        readonly Dictionary<int, Cell> _byIndex = new Dictionary<int, Cell>();
        readonly Stack<Cell> _spare = new Stack<Cell>();

        // 最近一次 ScrollTo：玩家自己滚动之前一直记着，视口大小变了按它重新对齐（刚打开的界面当帧就跳，画布尺寸下一帧才定下来）。
        // 玩家自己滚动 = 拖动、滚轮，或者位置变得和列表最后一次设的不一样（滚动条、惯性）。
        bool _hasRequest;
        float _expectedOffset;
        int _requestIndex;
        Align _requestAlign;
        int _requestLine; // 首尾相接时选中的那一圈里的虚拟行
        bool _tweening;
        double _tweenFrom;
        float _tweenTime;
        float _tweenDuration;

        // 首尾相接：Content 上位置 0 对应第 _baseLine 个虚拟行；Content 的位置保持在 _loopMargin 附近（超出一屏、又不在拖动时按整行挪回来）。
        bool _looping;
        bool _appliedLoop;
        int _baseLine;
        float _loopMargin;
        ScrollRect.MovementType _savedMovement;
        int _scrollbarCheckFrame = -1;

        // 玩家的操作。_press：按在这个列表上的那个指针（松手时输入模块把它的 pointerDrag 清掉）。
        PointerEventData _press;
        bool _dragging;
        double _dragStartVirtual;
        bool _snapPending;
        bool _wheelPending;
        float _lastWheelTime;

        // 自动滚动：停稳以后过了多久、加速到了几成。
        float _autoIdle;
        float _autoRamp;

        public ScrollDirection Direction => _direction;
        public Arrangement Layout => _arrangement;
        public RectTransform Template => _template;
        public int FixedLanes => _fixedLanes;
        public RectOffset Padding => _padding;
        public Vector2 Spacing => _spacing;
        public int ExtraLines => _extraLines;

        /// <summary>数据的个数（SetCount 设的）。</summary>
        public int Count => _count;

        /// <summary>每行（横向是每列）几个格子：列表是 1，网格按视口算或写死。还没排过时是 0。</summary>
        public int Lanes => _geometry.Lanes;

        /// <summary>建过的格子实例数（显示着的 + 留着备用的）。</summary>
        public int CreatedCount { get; private set; }

        /// <summary>现在显示着的格子数（含看得到的之外前后多建的那几行）。</summary>
        public int ShownCount => _shown.Count;

        /// <summary>配置不对、列表什么也不显示（已经打过 [UI] 错误）。</summary>
        public bool IsBroken => _broken;

        /// <summary>第一个看得到的序号（和视口有重叠的）；没有时 -1。首尾相接跨过接缝时可能比 LastVisible 大。</summary>
        public int FirstVisible
        {
            get
            {
                if (!_initialized || _broken) return -1;
                if (!_looping) return _geometry.VisibleRange(LocalOffset).First;
                VisibleLines(out int first, out int last);
                return first <= last ? ItemAt(first, 0) : -1;
            }
        }

        /// <summary>最后一个看得到的序号；没有时 -1。</summary>
        public int LastVisible
        {
            get
            {
                if (!_initialized || _broken) return -1;
                if (!_looping) return _geometry.VisibleRange(LocalOffset).Last;
                VisibleLines(out int first, out int last);
                if (first > last) return -1;
                for (int lane = _geometry.Lanes - 1; lane >= 0; lane--)
                {
                    int index = ItemAt(last, lane);
                    if (index >= 0) return index;
                }
                return -1;
            }
        }

        /// <summary>
        /// 现在滚到哪了：沿滚动方向从起点量的距离（界面单位，0 是最前面；回弹时可能超出范围）。
        /// 首尾相接时是在一圈里的位置（0 到 MaxOffset 之间）。
        /// </summary>
        public float Offset
        {
            get
            {
                if (!_looping) return LocalOffset;
                double cycle = CycleLength;
                double v = CurrentVirtual % cycle;
                return (float)(v < 0 ? v + cycle : v);
            }
        }

        /// <summary>最远能滚到哪（内容比视口短时是 0）。首尾相接时是一圈的长度。</summary>
        public float MaxOffset => _looping ? (float)CycleLength : _geometry.MaxOffset;

        /// <summary>正在平滑滚动（ScrollTo 带时长，或者翻页吸附在对齐）。</summary>
        public bool IsScrollingTo => _tweening;

        public ScrollRect ScrollRect => _scroll != null ? _scroll : GetComponent<ScrollRect>();

        /// <summary>
        /// 首尾相接：随时能开、能关，切换时最前面的那一项留在原位。项太少时开着也不循环（IsLooping 是 false）。
        /// 代码里打开时，要自己把 ScrollRect 的滚动条去掉（字段留空、物体隐藏）：控件不碰滚动条，下一帧查到还配着滚动条会打 [UI] 警告。
        /// </summary>
        public bool Loop
        {
            get => _loop;
            set
            {
                if (_loop == value) return;
                _loop = value;
                ApplyLoopSetting();
            }
        }

        /// <summary>真的在循环：开了首尾相接，并且项够多（一圈的行数不少于屏幕上要建的行数）。</summary>
        public bool IsLooping => _looping;

        /// <summary>开了首尾相接，ScrollRect 上却还配着滚动条（出包前检查提醒、运行时打 [UI] 警告用）。</summary>
        public bool LoopsWithScrollbar
        {
            get
            {
                if (!_loop) return false;
                var scroll = ScrollRect;
                return scroll != null && (scroll.verticalScrollbar != null || scroll.horizontalScrollbar != null);
            }
        }

        /// <summary>自动滚动：只有首尾相接真的在生效时才动。改了以后先等"停稳后等待"那么久再开始。</summary>
        public bool AutoScroll
        {
            get => _autoScroll;
            set
            {
                if (_autoScroll == value) return;
                _autoScroll = value;
                ResetAutoScroll();
            }
        }

        /// <summary>自动滚动生效（开着、并且在循环）；不一定正在动（可能在等）。</summary>
        public bool IsAutoScrollActive => _autoScroll && _looping;

        /// <summary>这一帧自动滚动动了（测试用）。</summary>
        public bool IsAutoScrollMoving { get; private set; }

        /// <summary>自动滚动的速度：每秒几行（横向是几列）。</summary>
        public float AutoScrollSpeed
        {
            get => _autoScrollSpeed;
            set => _autoScrollSpeed = Mathf.Max(0f, value);
        }

        /// <summary>往前滚（露出前面的项）；默认往后。</summary>
        public bool AutoScrollBackward
        {
            get => _autoScrollBackward;
            set => _autoScrollBackward = value;
        }

        /// <summary>停稳以后等多少秒再开始自动滚动。</summary>
        public float AutoScrollResumeDelay
        {
            get => _autoScrollResumeDelay;
            set => _autoScrollResumeDelay = Mathf.Max(0f, value);
        }

        /// <summary>自动滚动从 0 加速到原速度用多少秒。</summary>
        public float AutoScrollRampTime
        {
            get => _autoScrollRampTime;
            set => _autoScrollRampTime = Mathf.Max(0f, value);
        }

        /// <summary>翻页吸附。自动滚动在跑时不吸附。</summary>
        public SnapMode Snap
        {
            get => _snap;
            set
            {
                _snap = value;
                _snapPending = false;
                _wheelPending = false;
            }
        }

        /// <summary>吸附时这一项停在视口的哪里（默认开头）。</summary>
        public Align SnapAlign
        {
            get => _snapAlign;
            set => _snapAlign = value;
        }

        /// <summary>手指或鼠标正按在这个列表上（含拖动中）。</summary>
        public bool IsPressed => _press != null && _press.pointerDrag == gameObject;

        // ---- 接口 ----

        /// <summary>
        /// 设置格子怎么显示（一般在界面打开时调一次，回到最前面；再调会销毁现有的格子、按新的回调重建）。T 是格子模板上业务自己的组件。
        /// 个数可以在它之前或之后 SetCount；ScrollTo 要在它之后。
        /// - bind(格子, 序号)：格子要显示第几项时调。滚动时频繁调用，里面不要分配内存；同一个格子刷新时会连着再调。
        /// - created(格子)：可选，格子刚建出来时调一次（比如挂点击：点击时用格子自己记下的序号）。
        /// - recycled(格子, 序号)：可选，格子不再显示这一项时调（滑出视野、个数变少；比如取消还在异步加载的图标）。
        /// 模板上没有 T 时打 [UI] 错误、列表不显示，返回 false。
        /// </summary>
        public bool Setup<T>(Action<T, int> bind, Action<T> created = null, Action<T, int> recycled = null) where T : Component
        {
            if (bind == null) throw new ArgumentNullException(nameof(bind));
            EnsureInitialized();
            DestroyCells();
            _binder = null;
            _hasRequest = false;
            _tweening = false;
            if (_broken) return false;
            if (_template.GetComponent<T>() == null)
            {
                // 这次 Setup 不生效（列表不显示），再用对的类型 Setup 就好了。
                LogProblem($"the item template '{_template.name}' has no {typeof(T).Name} component");
                return false;
            }
            _binder = new Binder<T>(bind, created, recycled);
            Relayout(false);
            return true;
        }

        /// <summary>数据个数变了：位置不动（超出末尾时收到末尾），看得到的格子都重新绑定。之前 ScrollTo 的要求作废（序号对应的数据可能变了；正在平滑滚动的照常滚完）。</summary>
        public void SetCount(int count)
        {
            EnsureInitialized();
            _count = Mathf.Max(0, count);
            if (_broken) return;
            if (!_tweening) _hasRequest = false;
            Relayout(true, rebindAll: true);
        }

        /// <summary>内容变了、个数没变：看得到的格子都重新绑定。</summary>
        public void Refresh()
        {
            EnsureInitialized();
            if (_broken) return;
            UpdateCells(false, true);
        }

        /// <summary>只重新绑定这一项（没在显示时什么也不做）。</summary>
        public void RefreshItem(int index)
        {
            if (_binder == null || !_byIndex.TryGetValue(index, out var cell)) return;
            _binder.Bind(cell.Item, index);
            if (_clip != null) _clip.MarkDirty(); // 格子里的东西可能变了大小、位置
        }

        /// <summary>
        /// 跳到第 index 项（超出范围时取最近的一项）。duration 为 0 立即跳；大于 0 时用这么多秒平滑滚过去（不受 timeScale 影响），
        /// 玩家一拖动、滚滚轮、拖滚动条就停。之后视口大小变了（刚打开的界面、转屏）会按这次的要求重新对齐，直到玩家自己滚动。
        /// 首尾相接时走最近的那一圈。
        /// </summary>
        public void ScrollTo(int index, Align align = Align.Start, float duration = 0f)
        {
            EnsureInitialized();
            if (_broken) return;
            BeginScroll(index, align, duration, _looping ? NearestLineOfItem(index, align) : 0);
        }

        /// <summary>这一项正显示着时取出它的格子（T 要是 Setup 时的类型或它的基类）。</summary>
        public bool TryGetItem<T>(int index, out T item) where T : Component
        {
            item = null;
            if (!_byIndex.TryGetValue(index, out var cell)) return false;
            item = cell.Item as T;
            return item != null;
        }

        /// <summary>按现在的配置和这个视口大小、个数排出来的样子（Inspector、编辑器的离线排布用；不管首尾相接）。</summary>
        public Geometry PlanFor(Vector2 viewportSize, int count) =>
            Geometry.Plan(_direction, _arrangement, viewportSize, _template != null ? _template.rect.size : Vector2.zero, _padding, _spacing, _fixedLanes, count);

        /// <summary>按这个排布，至少几项才会真的循环（一圈的行数不少于屏幕上要建的行数）。Inspector 用。</summary>
        public int MinLoopCount(in Geometry geometry) => geometry.Lanes * LinesNeededForLoop(geometry);

        /// <summary>把格子摆到第 index 项的位置（锚点、轴心在左上角）。编辑器的离线排布也用。</summary>
        public static void Place(RectTransform cell, in Geometry geometry, int index) =>
            PlaceAt(cell, geometry, geometry.ItemMain(index), geometry.ItemCross(index));

        static void PlaceAt(RectTransform cell, in Geometry geometry, float main, float cross)
        {
            cell.anchorMin = cell.anchorMax = cell.pivot = new Vector2(0f, 1f);
            if (geometry.Direction == ScrollDirection.Vertical)
            {
                cell.sizeDelta = new Vector2(geometry.CellCross, geometry.CellMain);
                cell.anchoredPosition = new Vector2(cross, -main);
            }
            else
            {
                cell.sizeDelta = new Vector2(geometry.CellMain, geometry.CellCross);
                cell.anchoredPosition = new Vector2(main, -cross);
            }
        }

        /// <summary>把 Content 的锚点、轴心设成列表要的样子（贴在起点；竖向宽度跟着视口，横向高度跟着视口）。编辑器建列表、改方向时也用。</summary>
        public static void PrepareContent(RectTransform content, ScrollDirection direction)
        {
            if (direction == ScrollDirection.Vertical)
            {
                content.anchorMin = new Vector2(0f, 1f);
                content.anchorMax = new Vector2(1f, 1f);
                content.pivot = new Vector2(0f, 1f);
                content.sizeDelta = new Vector2(0f, content.sizeDelta.y);
            }
            else
            {
                content.anchorMin = new Vector2(0f, 0f);
                content.anchorMax = new Vector2(0f, 1f);
                content.pivot = new Vector2(0f, 1f);
                content.sizeDelta = new Vector2(content.sizeDelta.x, 0f);
            }
            content.anchoredPosition = Vector2.zero;
        }

        /// <summary>把 Content 沿滚动方向的长度设成排出来的总长度（另一个方向跟着视口）。编辑器的离线排布也用。</summary>
        public static void SizeContent(RectTransform content, in Geometry geometry) => SizeContentMain(content, geometry.Direction, geometry.Length);

        static void SizeContentMain(RectTransform content, ScrollDirection direction, float length)
        {
            var size = content.sizeDelta;
            if (direction == ScrollDirection.Vertical) size.y = length;
            else size.x = length;
            content.sizeDelta = size;
        }

        /// <summary>
        /// 配置有什么问题（null = 没问题）：ScrollRect 的 Viewport、Content 设对，视口有裁剪，Content 上没有布局组件，
        /// Content 上要是加了嵌套画布，要带 GraphicRaycaster（否则格子点不到），模板是 Content 下唯一的子物体，ScrollRect 只开了和方向一致的那个轴，模板有大小。
        /// 出包前检查和运行时都用；strict：编辑器检查时还要求模板是隐藏的（运行时自己会隐藏它）。首尾相接时配着滚动条不算问题（只提醒，见 LoopsWithScrollbar）。
        /// </summary>
        public string FindProblem(bool strict)
        {
            var scroll = ScrollRect;
            if (scroll.viewport == null) return "ScrollRect 没设 Viewport";
            if (scroll.content == null) return "ScrollRect 没设 Content";
            if (scroll.content.parent != scroll.viewport) return "Content 要是 Viewport 的直接子节点";
            if (scroll.viewport.GetComponent<RectMask2D>() == null && scroll.viewport.GetComponent<Mask>() == null) return "Viewport 上没有 RectMask2D（格子会画到列表外面）";
            if (scroll.content.GetComponent<ILayoutController>() != null) return "Content 上有布局组件（LayoutGroup、ContentSizeFitter 等），会和列表的摆放打架";
            if (scroll.content.TryGetComponent<Canvas>(out _) && !scroll.content.TryGetComponent<GraphicRaycaster>(out _)) return "Content 上的嵌套画布没有 GraphicRaycaster（格子点不到）";
            bool vertical = _direction == ScrollDirection.Vertical;
            if (scroll.vertical != vertical || scroll.horizontal == vertical)
                return vertical ? "竖向列表的 ScrollRect 要只开 Vertical" : "横向列表的 ScrollRect 要只开 Horizontal";
            if (_template == null) return "没设格子模板";
            if (_template.parent != scroll.content) return "格子模板要是 Content 的直接子节点";
            if (scroll.content.childCount != 1) return "Content 下只能有格子模板（格子由列表自己建）";
            if (strict && _template.gameObject.activeSelf) return "格子模板要隐藏（运行时由列表复制出格子）";
            var size = _template.rect.size;
            float main = vertical ? size.y : size.x, cross = vertical ? size.x : size.y;
            if (main <= 0f) return vertical ? "格子模板的高度要大于 0" : "格子模板的宽度要大于 0";
            if (_arrangement == Arrangement.Grid && cross <= 0f) return vertical ? "网格的格子模板宽度要大于 0" : "网格的格子模板高度要大于 0";
            if (_fixedLanes < 0 || _extraLines < 0) return "每行几个、多建几行不能是负数";
            return null;
        }

        // ---- 生命周期 ----

        void Awake() => EnsureInitialized();

        void OnEnable()
        {
            EnsureInitialized();
            if (_broken) return;
            _scroll.onValueChanged.AddListener(_onScrolled);
            ResetAutoScroll();
            if (_loop) _scrollbarCheckFrame = Time.frameCount;
            Relayout(true, viewportChanged: _viewport.rect.size != _viewportSize);
        }

        void OnDisable()
        {
            if (_scroll != null && _onScrolled != null) _scroll.onValueChanged.RemoveListener(_onScrolled);
            _tweening = false;
            _press = null;
            _dragging = false;
            _snapPending = false;
            _wheelPending = false;
        }

        void LateUpdate()
        {
            if (!_initialized || _broken) return;
            if (_loop != _appliedLoop) ApplyLoopSetting(); // Inspector 里改的
            if (_viewport.rect.size != _viewportSize) Relayout(true, viewportChanged: true);
            IsAutoScrollMoving = false;
            if (_tweening) StepTween();
            else
            {
                StepAutoScroll();
                StepSnap();
            }
            if (_looping && !_dragging && RebaseIfFar(_geometry.ViewportMain)) UpdateCells(true, false);
            if (_pendingUpdate) UpdateCells(false, false);
            CheckLoopScrollbar();
        }

        /// <summary>按下（还没开始拖）：首尾相接时先把 Content 挪回正中，这次拖动无论往哪边拖都碰不到头（拖动中不挪）。</summary>
        public void OnInitializePotentialDrag(PointerEventData eventData)
        {
            _press = eventData;
            ResetAutoScroll();
            if (_looping && !_dragging && RebaseIfFar(0f)) UpdateCells(true, false);
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return; // 和 ScrollRect 一样只认左键
            _press = eventData;
            _dragging = true;
            StopFollowingRequest();
            _snapPending = false;
            _wheelPending = false;
            _dragStartVirtual = CurrentVirtual;
            ResetAutoScroll();
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            if (!_dragging || eventData.button != PointerEventData.InputButton.Left) return;
            _dragging = false;
            ResetAutoScroll();
            if (!SnapAllowed) return;
            if (_snap == SnapMode.OnePage) SnapOnePage();
            else _snapPending = true;
        }

        public void OnScroll(PointerEventData eventData)
        {
            StopFollowingRequest();
            ResetAutoScroll();
            _lastWheelTime = Time.unscaledTime;
            _wheelPending = SnapAllowed;
        }

        void StopFollowingRequest()
        {
            _hasRequest = false;
            _tweening = false;
        }

        void EnsureInitialized()
        {
            if (_initialized) return;
            _initialized = true;
            _scroll = GetComponent<ScrollRect>();
            _appliedLoop = _loop;
            if (_template != null && _template.gameObject.activeSelf) _template.gameObject.SetActive(false);
            string problem = FindProblem(false);
            if (problem != null)
            {
                _broken = true;
                LogProblem(problem);
                return;
            }
            _viewport = _scroll.viewport;
            _content = _scroll.content;
            _clip = _viewport.GetComponent<UiRecycleListClip>();
            if (_clip != null) _clip.Content = _content;
            PrepareContent(_content, _direction);
            _onScrolled = _ => OnScrolled();
        }

        void OnScrolled()
        {
            // 位置被列表以外的东西改了（玩家拖动、滚动条、惯性）：不再跟着 ScrollTo 的要求。
            if ((_hasRequest || _tweening) && Mathf.Abs(LocalOffset - _expectedOffset) > 0.5f) StopFollowingRequest();
            bool rebased = _looping && !_dragging && RebaseIfFar(_geometry.ViewportMain);
            UpdateCells(rebased, false);
        }

        void LogProblem(string problem) =>
            GameLog.Error($"[UI] UiRecycleList '{name}' is not set up correctly and shows nothing: {problem}", this);

        // ---- 位置 ----

        /// <summary>Content 现在的位置（沿滚动方向，界面单位）。首尾相接时它只在几屏的范围里，真正的位置见 CurrentVirtual。</summary>
        float LocalOffset => _content == null ? 0f : _direction == ScrollDirection.Vertical ? _content.anchoredPosition.y : -_content.anchoredPosition.x;

        float Pitch => _geometry.CellMain + _geometry.SpacingMain;

        /// <summary>一圈的长度（首尾相接时）。</summary>
        double CycleLength => _geometry.Lines * (double)Pitch;

        /// <summary>真正滚到哪了：首尾相接时是"虚拟行 0 的起点"量起的距离（可以是负数、超过一圈），否则就是 LocalOffset。</summary>
        double CurrentVirtual => _looping ? _baseLine * (double)Pitch + LocalOffset : LocalOffset;

        /// <summary>ScrollRect 的惯性速度，换成"位置每秒变多少"（和 Offset 同向）。</summary>
        float MainVelocity => _scroll == null ? 0f : _direction == ScrollDirection.Vertical ? _scroll.velocity.y : -_scroll.velocity.x;

        void SetOffset(float offset)
        {
            _expectedOffset = offset;
            SetLocalOffsetRaw(offset);
        }

        void SetLocalOffsetRaw(float offset)
        {
            var position = _content.anchoredPosition;
            if (_direction == ScrollDirection.Vertical) position.y = offset;
            else position.x = -offset;
            _content.anchoredPosition = position;
        }

        // ---- 排布和复用 ----

        /// <summary>
        /// 重新算排布。keepPosition：保持原来最前面的那一项还在最前面（否则回到开头）；viewportChanged：是视口大小变了（有 ScrollTo 的要求时按要求重新对齐）。
        /// 首尾相接开关、项够不够多的变化也在这里处理。
        /// </summary>
        void Relayout(bool keepPosition, bool rebindAll = false, bool viewportChanged = false)
        {
            bool followRequest = viewportChanged && _hasRequest && !_tweening;
            int anchor = -1;
            int anchorLine = 0;
            float delta = 0f;
            if (keepPosition && !followRequest && _geometry.Count > 0)
            {
                if (_looping)
                {
                    VisibleLines(out int first, out int last);
                    if (first <= last)
                    {
                        anchor = ItemAt(first, 0);
                        anchorLine = first;
                        delta = LocalOffset - (first - _baseLine) * Pitch;
                    }
                }
                else
                {
                    anchor = _geometry.VisibleRange(LocalOffset).First;
                    if (anchor >= 0)
                    {
                        delta = LocalOffset - _geometry.ItemMain(anchor);
                        anchorLine = anchor / Mathf.Max(1, _geometry.Lanes);
                    }
                }
            }
            _viewportSize = _viewport.rect.size;
            _geometry = PlanFor(_viewportSize, _count);

            bool wasLooping = _looping;
            _looping = _loop && _count > 0 && Pitch > 0f && _geometry.Lines >= LinesNeededForLoop(_geometry);
            if (_looping != wasLooping)
            {
                // 进出循环：ScrollRect 的回弹（循环时没有头尾，不限制范围），平滑滚动作废（前后的位置不是一回事）。
                if (_looping)
                {
                    _savedMovement = _scroll.movementType;
                    _scroll.movementType = ScrollRect.MovementType.Unrestricted;
                }
                else _scroll.movementType = _savedMovement;
                _tweening = false;
                _snapPending = false;
            }

            if (_looping)
            {
                RelayoutLooping(keepPosition, followRequest, anchor, anchorLine, delta, rebindAll);
                return;
            }

            SizeContent(_content, _geometry);
            float current = LocalOffset;
            float target = current;
            if (!keepPosition || _count == 0) target = 0f;
            else if (followRequest) target = _geometry.OffsetFor(_requestIndex, _requestAlign);
            else if (anchor >= 0) target = _geometry.ItemMain(Mathf.Min(anchor, _count - 1)) + delta;
            else if (wasLooping) target = 0f;
            if (target > _geometry.MaxOffset)
            {
                // 内容变短、原来的位置超出末尾：收到末尾，停住惯性。
                target = _geometry.MaxOffset;
                _scroll.StopMovement();
            }
            if (target < 0f && (!Mathf.Approximately(target, current) || wasLooping)) target = 0f; // 在开头回弹中（负的）保持原样，交给 ScrollRect
            if (!Mathf.Approximately(target, current)) SetOffset(target);
            UpdateCells(true, rebindAll);
        }

        void RelayoutLooping(bool keepPosition, bool followRequest, int anchor, int anchorLine, float delta, bool rebindAll)
        {
            float pitch = Pitch;
            _loopMargin = _geometry.ViewportMain + (_extraLines + 2) * pitch;
            SizeContentMain(_content, _direction, _loopMargin * 2f + _geometry.ViewportMain);
            double target;
            if (!keepPosition) target = 0d;
            else if (followRequest)
            {
                _requestLine = NearestLineOfItem(_requestIndex, _requestAlign);
                target = AlignedVirtual(_requestLine, _requestAlign);
            }
            else if (anchor >= 0)
            {
                // 原来最前面的那一项还在最前面：在离原来的位置最近的那一圈里找它（个数变了时一圈的行数也变了）。
                int itemLine = Mathf.Min(anchor, _count - 1) / _geometry.Lanes;
                target = NearestCopy(itemLine, anchorLine) * (double)pitch + delta;
            }
            else target = 0d;
            JumpToVirtual(target);
            UpdateCells(true, rebindAll);
        }

        /// <summary>一圈至少要有几行才循环：屏幕上最多同时要建的行数（看得到的 + 前后多建的），否则同一项会同时有两个格子。</summary>
        int LinesNeededForLoop(in Geometry geometry)
        {
            float pitch = geometry.CellMain + geometry.SpacingMain;
            return pitch > 0f ? Mathf.FloorToInt(geometry.ViewportMain / pitch) + 2 + 2 * _extraLines : int.MaxValue;
        }

        /// <summary>首尾相接时第 line 个虚拟行第 lane 个格子显示哪一项（每圈从新的一行开始，一圈最后一行不满的地方没有项，返回 -1）。</summary>
        int ItemAt(int line, int lane)
        {
            int lines = _geometry.Lines;
            if (lines <= 0) return -1;
            int inCycle = line % lines;
            if (inCycle < 0) inCycle += lines;
            int index = inCycle * _geometry.Lanes + lane;
            return index < _count ? index : -1;
        }

        /// <summary>和 around 最近的、显示第 itemLine 行（一圈里的行）的那个虚拟行。</summary>
        int NearestCopy(int itemLine, int around)
        {
            int lines = _geometry.Lines;
            return itemLine + lines * Mathf.RoundToInt((around - itemLine) / (float)lines);
        }

        /// <summary>首尾相接时要让第 index 项（超出范围取最近的）按 align 对齐，离现在最近的那一圈里的虚拟行。</summary>
        int NearestLineOfItem(int index, Align align)
        {
            if (_count == 0) return 0;
            int itemLine = Mathf.Clamp(index, 0, _count - 1) / _geometry.Lanes;
            int around = Mathf.RoundToInt((float)((CurrentVirtual - AlignShift(align)) / Pitch));
            return NearestCopy(itemLine, around);
        }

        /// <summary>首尾相接时一行的起点到"这一行按 align 对齐时的位置"差多少（没有头尾，不算留白）。</summary>
        float AlignShift(Align align) =>
            align == Align.Start ? 0f
            : align == Align.End ? _geometry.CellMain - _geometry.ViewportMain
            : _geometry.CellMain * 0.5f - _geometry.ViewportMain * 0.5f;

        /// <summary>首尾相接时第 line 个虚拟行按 align 对齐要滚到的位置（虚拟的）。</summary>
        double AlignedVirtual(int line, Align align) => line * (double)Pitch + AlignShift(align);

        /// <summary>滚到虚拟位置 v：不在拖动时顺带把 Content 挪回正中附近（按整行）。返回是不是挪了（挪了要重新摆格子）。</summary>
        bool JumpToVirtual(double v)
        {
            float pitch = Pitch;
            double local = v - _baseLine * (double)pitch;
            if (_dragging || Math.Abs(local - _loopMargin) <= _geometry.ViewportMain)
            {
                SetOffset((float)local);
                return false;
            }
            int newBase = (int)Math.Floor((v - _loopMargin) / pitch);
            bool changed = newBase != _baseLine;
            _baseLine = newBase;
            SetOffset((float)(v - newBase * (double)pitch));
            return changed;
        }

        /// <summary>首尾相接：Content 离正中超过 band 时按整行挪回来（画面不变：格子跟着反向挪）。返回是不是挪了（挪了要重新摆格子）。</summary>
        bool RebaseIfFar(float band)
        {
            float pitch = Pitch;
            float local = LocalOffset;
            if (Mathf.Abs(local - _loopMargin) <= band || pitch <= 0f) return false;
            int lines = Mathf.RoundToInt((local - _loopMargin) / pitch);
            if (lines == 0) return false;
            _baseLine += lines;
            float shift = lines * pitch;
            _expectedOffset -= shift;
            SetLocalOffsetRaw(local - shift);
            return true;
        }

        /// <summary>首尾相接时看得到的虚拟行（只是贴着边缘的不算）。</summary>
        void VisibleLines(out int first, out int last)
        {
            float pitch = Pitch, local = LocalOffset;
            first = _baseLine + Mathf.FloorToInt((local + EdgeEpsilon - _geometry.CellMain) / pitch) + 1;
            last = _baseLine + Mathf.CeilToInt((local + _geometry.ViewportMain - EdgeEpsilon) / pitch) - 1;
        }

        /// <summary>首尾相接时要显示格子的虚拟行：看得到的，加上前后各 _extraLines 行。</summary>
        void ShownLines(out int first, out int last)
        {
            float pitch = Pitch, local = LocalOffset;
            first = _baseLine + Mathf.FloorToInt(local / pitch) - _extraLines;
            last = _baseLine + Mathf.FloorToInt((local + _geometry.ViewportMain) / pitch) + _extraLines;
        }

        void PlaceLooping(Cell cell) =>
            PlaceAt(cell.Rect, _geometry, (cell.Line - _baseLine) * Pitch, _geometry.ItemCross(cell.Index));

        // ---- 平滑滚动、自动滚动、吸附 ----

        void BeginScroll(int index, Align align, float duration, int line)
        {
            _hasRequest = true;
            _requestIndex = index;
            _requestAlign = align;
            _requestLine = line;
            _snapPending = false;
            _wheelPending = false;
            _scroll.StopMovement();
            ResetAutoScroll();
            if (duration > 0f)
            {
                _tweening = true;
                _tweenFrom = CurrentVirtual;
                _tweenTime = 0f;
                _tweenDuration = duration;
                return;
            }
            _tweening = false;
            if (_looping) UpdateCells(JumpToVirtual(TargetVirtual()), false);
            else
            {
                SetOffset(_geometry.OffsetFor(index, align));
                UpdateCells(false, false);
            }
        }

        double TargetVirtual() => _looping ? AlignedVirtual(_requestLine, _requestAlign) : _geometry.OffsetFor(_requestIndex, _requestAlign);

        void StepTween()
        {
            _tweenTime += Time.unscaledDeltaTime;
            float t = Mathf.Clamp01(_tweenTime / _tweenDuration);
            float eased = 1f - (1f - t) * (1f - t) * (1f - t); // 先快后慢
            double value = _tweenFrom + (TargetVirtual() - _tweenFrom) * eased;
            bool rebased = false;
            if (_looping) rebased = JumpToVirtual(value);
            else SetOffset((float)value);
            _scroll.StopMovement();
            if (t >= 1f) _tweening = false;
            UpdateCells(rebased, false);
        }

        void ResetAutoScroll()
        {
            _autoIdle = 0f;
            _autoRamp = 0f;
        }

        /// <summary>自动滚动：循环生效时一直匀速地滚；按着、拖着、惯性没停、平滑滚动时停，停稳后等一会儿再加速。</summary>
        void StepAutoScroll()
        {
            if (!_autoScroll || !_looping || _binder == null) return;
            if (IsPressed || _dragging || Mathf.Abs(MainVelocity) > StoppedSpeed)
            {
                ResetAutoScroll();
                return;
            }
            float dt = Time.unscaledDeltaTime;
            _autoIdle += dt;
            if (_autoIdle < _autoScrollResumeDelay) return;
            _autoRamp = _autoScrollRampTime > 0f ? Mathf.Min(1f, _autoRamp + dt / _autoScrollRampTime) : 1f;
            float step = _autoScrollSpeed * Pitch * _autoRamp * dt * (_autoScrollBackward ? -1f : 1f);
            if (step == 0f) return;
            _hasRequest = false; // 自己动了：之前 ScrollTo 的要求不再算数
            SetOffset(LocalOffset + step);
            IsAutoScrollMoving = true;
            UpdateCells(false, false);
        }

        /// <summary>现在能不能吸附：开了吸附，并且自动滚动没在跑。</summary>
        bool SnapAllowed => _snap != SnapMode.Off && !IsAutoScrollActive;

        /// <summary>吸附到最近的一项：松手后惯性慢下来（或滚轮停了一会儿）时对齐。</summary>
        void StepSnap()
        {
            if (!SnapAllowed)
            {
                _snapPending = false;
                _wheelPending = false;
                return;
            }
            if (_dragging || IsPressed || _binder == null || _count == 0) return;
            if (_wheelPending && Time.unscaledTime - _lastWheelTime >= _wheelSnapDelay)
            {
                _wheelPending = false;
                _snapPending = true;
            }
            if (!_snapPending || Mathf.Abs(MainVelocity) >= _snapSpeed) return;
            if (!_looping && (LocalOffset < -0.5f || LocalOffset > _geometry.MaxOffset + 0.5f)) return; // 两头回弹中，等它弹回来
            _snapPending = false;
            SnapToLine(NearestSnapLine(CurrentVirtual));
        }

        /// <summary>一次只翻一项：按这次拖动的距离和松手时的速度，翻到下一行或者弹回按下时的那一行。</summary>
        void SnapOnePage()
        {
            if (_binder == null || _count == 0) return;
            double moved = CurrentVirtual - _dragStartVirtual;
            float velocity = MainVelocity;
            int direction = Mathf.Abs(velocity) >= _pageFlickSpeed ? Math.Sign(velocity)
                : Math.Abs(moved) >= _pageDragRatio * Pitch ? Math.Sign(moved) : 0;
            SnapToLine(NearestSnapLine(_dragStartVirtual) + direction);
        }

        /// <summary>按 _snapAlign 对齐时离虚拟位置 v 最近的那一行（不循环时限制在第一行到最后一行之间，按收在两头之后的位置比）。</summary>
        int NearestSnapLine(double v)
        {
            float pitch = Pitch;
            if (_looping) return (int)Math.Round((v - AlignShift(_snapAlign)) / pitch);
            int lanes = Mathf.Max(1, _geometry.Lanes);
            // 不收在两头时，第 line 行对齐的位置是 line * pitch + shift；两头收住以后几行可能是同一个位置，所以在估计值前后各看一行。
            float shift = _snapAlign == Align.Start ? 0f
                : _snapAlign == Align.End ? _geometry.PaddingMainStart + _geometry.CellMain + _geometry.PaddingMainEnd - _geometry.ViewportMain
                : _geometry.PaddingMainStart + _geometry.CellMain * 0.5f - _geometry.ViewportMain * 0.5f;
            int guess = Mathf.Clamp((int)Math.Round((v - shift) / pitch), 0, Mathf.Max(0, _geometry.Lines - 1));
            int best = guess;
            double bestDistance = double.MaxValue;
            for (int line = Mathf.Max(0, guess - 1); line <= Mathf.Min(_geometry.Lines - 1, guess + 1); line++)
            {
                double distance = Math.Abs(_geometry.OffsetFor(line * lanes, _snapAlign) - v);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = line;
                }
            }
            return best;
        }

        void SnapToLine(int line)
        {
            _scroll.StopMovement();
            if (_looping)
            {
                if (Math.Abs(AlignedVirtual(line, _snapAlign) - CurrentVirtual) < 0.5d) return;
                BeginScroll(ItemAt(line, 0), _snapAlign, _snapDuration, line);
                return;
            }
            line = Mathf.Clamp(line, 0, Mathf.Max(0, _geometry.Lines - 1));
            int index = line * Mathf.Max(1, _geometry.Lanes);
            if (Mathf.Abs(_geometry.OffsetFor(index, _snapAlign) - LocalOffset) < 0.5f) return;
            BeginScroll(index, _snapAlign, _snapDuration, 0);
        }

        /// <summary>首尾相接打开以后（下一帧）、列表显示出来时查一次：ScrollRect 上还配着滚动条就打 [UI] 警告（控件不替业务去掉）。</summary>
        void CheckLoopScrollbar()
        {
            if (_scrollbarCheckFrame < 0 || Time.frameCount <= _scrollbarCheckFrame) return;
            _scrollbarCheckFrame = -1;
            if (LoopsWithScrollbar)
                GameLog.Warn($"[UI] UiRecycleList '{name}' loops but its ScrollRect still has a scrollbar: clear ScrollRect.verticalScrollbar / horizontalScrollbar " +
                             "and hide the scrollbar after turning the loop on (the list never shows or hides scrollbars itself).", this);
        }

        void ApplyLoopSetting()
        {
            _appliedLoop = _loop;
            if (_loop) _scrollbarCheckFrame = Time.frameCount;
            ResetAutoScroll();
            _snapPending = false;
            if (_initialized && !_broken && _content != null) Relayout(true);
        }

        // ---- 格子 ----

        /// <summary>按现在的位置显示该显示的格子：滑出范围的回收，新进范围的取备用的（没有就新建）绑定。reposition：显示着的也重新摆；rebindAll：显示着的也重新绑定。</summary>
        void UpdateCells(bool reposition, bool rebindAll)
        {
            if (_updating)
            {
                // 回调里又改了列表（比如在 bind 里 SetCount）：记下要做什么，这一帧晚些时候（LateUpdate）再更新。
                _pendingUpdate = true;
                _pendingReposition |= reposition;
                _pendingRebind |= rebindAll;
                return;
            }
            reposition |= _pendingReposition;
            rebindAll |= _pendingRebind;
            _pendingUpdate = _pendingReposition = _pendingRebind = false;
            if (_binder == null) return;
            _updating = true;
            using var marker = UpdateMarker.Auto();
            try
            {
                if (_looping) UpdateLoopingCells(reposition, rebindAll);
                else UpdateNormalCells(reposition, rebindAll);
                // 用不完的（个数变少、视口变小）隐藏起来留着备用；滚动时滑出去的格子马上又用上了，不会走到这里。
                foreach (var cell in _spare)
                    if (cell.Rect.gameObject.activeSelf) cell.Rect.gameObject.SetActive(false);
            }
            finally
            {
                _updating = false;
                if (_clip != null) _clip.MarkDirty(); // 格子挪了、换了绑定：视口的裁剪下一次做完整的
            }
        }

        void UpdateNormalCells(bool reposition, bool rebindAll)
        {
            var range = _geometry.ShownRange(LocalOffset, _extraLines);
            for (int i = _shown.Count - 1; i >= 0; i--)
            {
                var cell = _shown[i];
                if (cell.Index >= range.First && cell.Index <= range.Last)
                {
                    if (reposition) PlaceNormal(cell);
                    if (rebindAll && cell.Index < _count) _binder.Bind(cell.Item, cell.Index); // 回调里改小了个数时，超出的留给推迟的那次更新
                    continue;
                }
                Recycle(i);
            }
            for (int index = range.First; index <= range.Last && index >= 0 && index < _count; index++)
            {
                if (_byIndex.ContainsKey(index)) continue;
                var cell = TakeCell(index);
                PlaceNormal(cell);
                _binder.Bind(cell.Item, index);
            }
        }

        void UpdateLoopingCells(bool reposition, bool rebindAll)
        {
            ShownLines(out int firstLine, out int lastLine);
            int lanes = _geometry.Lanes;
            for (int i = _shown.Count - 1; i >= 0; i--)
            {
                var cell = _shown[i];
                if (cell.Line >= firstLine && cell.Line <= lastLine && cell.Lane < lanes && ItemAt(cell.Line, cell.Lane) == cell.Index)
                {
                    if (reposition) PlaceLooping(cell);
                    if (rebindAll && cell.Index < _count) _binder.Bind(cell.Item, cell.Index);
                    continue;
                }
                Recycle(i);
            }
            for (int line = firstLine; line <= lastLine; line++)
                for (int lane = 0; lane < lanes; lane++)
                {
                    int index = ItemAt(line, lane);
                    if (index < 0 || _byIndex.ContainsKey(index)) continue;
                    var cell = TakeCell(index);
                    cell.Line = line;
                    cell.Lane = lane;
                    PlaceLooping(cell);
                    _binder.Bind(cell.Item, index);
                }
        }

        void PlaceNormal(Cell cell)
        {
            int lanes = Mathf.Max(1, _geometry.Lanes);
            cell.Line = cell.Index / lanes;
            cell.Lane = cell.Index % lanes;
            Place(cell.Rect, _geometry, cell.Index);
        }

        void Recycle(int shownIndex)
        {
            var cell = _shown[shownIndex];
            int index = cell.Index;
            _byIndex.Remove(index);
            _shown[shownIndex] = _shown[_shown.Count - 1];
            _shown.RemoveAt(_shown.Count - 1);
            cell.Index = -1;
            _spare.Push(cell);
            _binder.Recycled(cell.Item, index);
        }

        Cell TakeCell(int index)
        {
            var cell = _spare.Count > 0 ? _spare.Pop() : CreateCell();
            if (!cell.Rect.gameObject.activeSelf) cell.Rect.gameObject.SetActive(true);
            cell.Index = index;
            _byIndex.Add(index, cell);
            _shown.Add(cell);
            return cell;
        }

        Cell CreateCell()
        {
            var rect = Instantiate(_template, _content, false);
            rect.name = _template.name + " " + CreatedCount;
            rect.gameObject.SetActive(true);
            CreatedCount++;
            var cell = new Cell { Rect = rect, Item = rect.GetComponent(_binder.ItemType) };
            _binder.Created(cell.Item);
            return cell;
        }

        void DestroyCells()
        {
            foreach (var cell in _shown)
            {
                _binder?.Recycled(cell.Item, cell.Index);
                if (cell.Rect != null) Destroy(cell.Rect.gameObject);
            }
            foreach (var cell in _spare)
                if (cell.Rect != null) Destroy(cell.Rect.gameObject);
            _shown.Clear();
            _byIndex.Clear();
            _spare.Clear();
            CreatedCount = 0;
        }

        // ---- 排布的计算 ----

        /// <summary>序号范围（含两头）；没有时 First = Last = -1。</summary>
        public readonly struct IndexRange
        {
            public IndexRange(int first, int last)
            {
                First = first;
                Last = last;
            }

            public int First { get; }
            public int Last { get; }
            public static IndexRange None => new IndexRange(-1, -1);
        }

        /// <summary>
        /// 排布的计算（纯函数，测试、Inspector、编辑器的离线排布也用；不管首尾相接）。坐标用"沿滚动方向（main）"和"另一个方向（cross）"，
        /// 都从起点量（竖向：从顶边往下、从左边往右；横向：从左边往右、从顶边往下），单位是界面单位。
        /// </summary>
        public readonly struct Geometry
        {
            public ScrollDirection Direction { get; }
            public int Count { get; }

            /// <summary>每行（横向是每列）几个格子。</summary>
            public int Lanes { get; }

            /// <summary>一共几行（横向是几列）。</summary>
            public int Lines { get; }

            public float CellMain { get; }
            public float CellCross { get; }
            public float SpacingMain { get; }
            public float SpacingCross { get; }
            public float PaddingMainStart { get; }
            public float PaddingMainEnd { get; }

            /// <summary>第一个格子在另一个方向上的位置（网格整体居中后的）。</summary>
            public float CrossStart { get; }

            public float ViewportMain { get; }

            /// <summary>内容区沿滚动方向的总长度（含两头留白）。</summary>
            public float Length { get; }

            public float MaxOffset => Mathf.Max(0f, Length - ViewportMain);

            /// <summary>一行（横向是一列）占的长度：格子加间距。</summary>
            public float Pitch => CellMain + SpacingMain;

            Geometry(ScrollDirection direction, int count, int lanes, float cellMain, float cellCross, float spacingMain, float spacingCross,
                     float paddingMainStart, float paddingMainEnd, float crossStart, float viewportMain)
            {
                Direction = direction;
                Count = count;
                Lanes = lanes;
                Lines = count > 0 ? (count + lanes - 1) / lanes : 0;
                CellMain = cellMain;
                CellCross = cellCross;
                SpacingMain = spacingMain;
                SpacingCross = spacingCross;
                PaddingMainStart = paddingMainStart;
                PaddingMainEnd = paddingMainEnd;
                CrossStart = crossStart;
                ViewportMain = viewportMain;
                Length = paddingMainStart + paddingMainEnd + (Lines > 0 ? Lines * cellMain + (Lines - 1) * spacingMain : 0f);
            }

            /// <summary>按视口大小、格子模板的大小、留白、间距（都是界面单位）排。fixedLanes：网格每行几个，0 = 按视口自动算。</summary>
            public static Geometry Plan(ScrollDirection direction, Arrangement arrangement, Vector2 viewport, Vector2 cellSize, RectOffset padding, Vector2 spacing, int fixedLanes, int count)
            {
                bool vertical = direction == ScrollDirection.Vertical;
                float viewMain = Mathf.Max(0f, vertical ? viewport.y : viewport.x);
                float viewCross = Mathf.Max(0f, vertical ? viewport.x : viewport.y);
                float cellMain = Mathf.Max(0f, vertical ? cellSize.y : cellSize.x);
                float cellCross = Mathf.Max(0f, vertical ? cellSize.x : cellSize.y);
                float spacingMain = vertical ? spacing.y : spacing.x;
                float spacingCross = vertical ? spacing.x : spacing.y;
                float padMainStart = padding == null ? 0f : vertical ? padding.top : padding.left;
                float padMainEnd = padding == null ? 0f : vertical ? padding.bottom : padding.right;
                float padCrossStart = padding == null ? 0f : vertical ? padding.left : padding.top;
                float padCrossEnd = padding == null ? 0f : vertical ? padding.right : padding.bottom;
                float available = Mathf.Max(0f, viewCross - padCrossStart - padCrossEnd);

                int lanes;
                float crossStart;
                if (arrangement == Arrangement.List)
                {
                    lanes = 1;
                    cellCross = available;
                    crossStart = padCrossStart;
                }
                else
                {
                    lanes = fixedLanes > 0 ? fixedLanes
                        : cellCross + spacingCross > 0f ? Mathf.Max(1, Mathf.FloorToInt((available + spacingCross) / (cellCross + spacingCross) + 0.001f)) : 1;
                    float used = lanes * cellCross + (lanes - 1) * spacingCross;
                    crossStart = padCrossStart + Mathf.Max(0f, (available - used) * 0.5f);
                }
                return new Geometry(direction, Mathf.Max(0, count), lanes, cellMain, cellCross, spacingMain, spacingCross, padMainStart, padMainEnd, crossStart, viewMain);
            }

            /// <summary>第 index 项沿滚动方向的起点。</summary>
            public float ItemMain(int index) => PaddingMainStart + (Lanes > 0 ? index / Lanes : 0) * Pitch;

            /// <summary>第 index 项在另一个方向上的起点。</summary>
            public float ItemCross(int index) => CrossStart + (Lanes > 0 ? index % Lanes : 0) * (CellCross + SpacingCross);

            /// <summary>滚到 offset 时和视口有重叠的序号（只是贴着边缘的不算）。</summary>
            public IndexRange VisibleRange(float offset)
            {
                if (Count == 0 || Pitch <= 0f) return IndexRange.None;
                int first = Mathf.FloorToInt((offset + EdgeEpsilon - PaddingMainStart - CellMain) / Pitch) + 1;
                int last = Mathf.CeilToInt((offset + ViewportMain - EdgeEpsilon - PaddingMainStart) / Pitch) - 1;
                first = Mathf.Max(first, 0);
                last = Mathf.Min(last, Lines - 1);
                if (first > last) return IndexRange.None;
                return new IndexRange(first * Lanes, Mathf.Min(Count - 1, last * Lanes + Lanes - 1));
            }

            /// <summary>滚到 offset 时要显示格子的序号：看得到的，加上前后各 extraLines 行。</summary>
            public IndexRange ShownRange(float offset, int extraLines)
            {
                if (Count == 0 || Pitch <= 0f) return IndexRange.None;
                int first = Mathf.FloorToInt((offset - PaddingMainStart) / Pitch) - extraLines;
                int last = Mathf.FloorToInt((offset + ViewportMain - PaddingMainStart) / Pitch) + extraLines;
                first = Mathf.Clamp(first, 0, Lines - 1);
                last = Mathf.Clamp(last, 0, Lines - 1);
                if (first > last) return IndexRange.None;
                return new IndexRange(first * Lanes, Mathf.Min(Count - 1, last * Lanes + Lanes - 1));
            }

            /// <summary>要让第 index 项（超出范围时取最近的）按 align 对齐，该滚到哪（已限制在 0 到 MaxOffset 之间）。</summary>
            public float OffsetFor(int index, Align align)
            {
                if (Count == 0) return 0f;
                float start = ItemMain(Mathf.Clamp(index, 0, Count - 1));
                float offset = align == Align.Start ? start - PaddingMainStart
                    : align == Align.End ? start + CellMain + PaddingMainEnd - ViewportMain
                    : start + CellMain * 0.5f - ViewportMain * 0.5f;
                return Mathf.Clamp(offset, 0f, MaxOffset);
            }
        }
    }
}
