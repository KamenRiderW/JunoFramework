using System.Collections.Generic;
using System.Reflection;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 滚动复用列表视口上的裁剪：代替 RectMask2D，列表静止、什么都没变时不每帧重新裁剪，省时间。
    /// RectMask2D 的子类，字段一样，代替 Viewport 上的 RectMask2D。
    /// RectMask2D 在裁剪框没变、也没增删目标时，每帧照样把每个子图形再判一遍在不在框里、再设一遍柔边（UGUI 1.0 的 PerformClipping，
    /// 源码注释 Case 1170399），图形多的列表静止时也每帧按图形个数花时间。这里只在下面任何一条成立时调原来的完整裁剪，都不成立就跳过：
    /// 不在 Play（编辑状态、Prefab Mode）；刚启用、父物体或画布层级变了；裁剪框和上次做完整裁剪时不一样（每帧按原来的算法重新找外层的 RectMask2D、重新算，
    /// 外层的框变了、外层的启用停用都算进去）；
    /// 内容（Content）的变换和上次不精确相等；padding、softness 变了；列表的版本号变了（UiRecycleList 改了格子的位置、绑定时加一）；
    /// 裁剪目标的个数变了，或者有目标的矩形裁剪是关着的（新加进来的图形、同一个图形停用再启用——RemoveClippable 当场关掉它的裁剪——都靠这条抓住，
    /// 不然会画到视口外面）；以及安全网：静止时每 SafetyIntervalFrames 帧照样做一次（各个列表错开帧）。
    /// 抓不住的只剩"格子里的东西自己动、从框外动进框里"（比如按轴心做的动画）：矩形裁剪照常生效、不会画到外面，只是露出来的部分最多晚 SafetyIntervalFrames 帧出现。
    /// 裁剪目标的集合是 RectMask2D 私有的，启用时用反射拿一次引用；拿不到（UGUI 升级改了名字）时开发包打一条 [UI] 警告、每帧都做完整的（和 RectMask2D 一样，只是不省）。
    /// 只给 UiRecycleList 用（靠列表的版本号和 Content）；别的滚动区域照旧用 RectMask2D。
    /// </summary>
    public sealed class UiRecycleListClip : RectMask2D
    {
        /// <summary>静止时每隔几帧照样做一次完整的裁剪（兜住格子里自己动的东西）。</summary>
        public const int SafetyIntervalFrames = 10;

        static readonly FieldInfo MaskableTargetsField = typeof(RectMask2D).GetField("m_MaskableTargets", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo ClipTargetsField = typeof(RectMask2D).GetField("m_ClipTargets", BindingFlags.Instance | BindingFlags.NonPublic);
        static bool _warned;

        readonly List<RectMask2D> _clippers = new List<RectMask2D>();
        HashSet<MaskableGraphic> _maskables;
        HashSet<IClippable> _clippables;
        RectTransform _content;
        bool _fullPassNeeded = true;
        int _version, _doneVersion = -1, _framesSinceFull;
        int _doneMaskables, _doneClippables;
        Rect _doneClip;
        bool _doneValid;
        Matrix4x4 _doneContent;
        Vector4 _donePadding;
        Vector2Int _doneSoftness;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>开发包、测试用：每帧都做完整的裁剪（和 RectMask2D 一样），交替测用。</summary>
        public static bool DevAlwaysFullPass;

        /// <summary>开发包、测试用：做了几次完整的裁剪。</summary>
        public int DevFullPasses { get; private set; }
#endif

        /// <summary>拿到了 RectMask2D 私有的裁剪目标集合，能跳过（拿不到时每帧都做完整的）。</summary>
        public bool IsOptimized => _maskables != null && _clippables != null;

        /// <summary>列表的内容（Content）：它的变换变了说明格子都挪了。UiRecycleList 初始化时设。</summary>
        public RectTransform Content
        {
            get => _content;
            set
            {
                _content = value;
                _fullPassNeeded = true;
            }
        }

        /// <summary>列表改了格子的位置、绑定、显示哪些时调（UiRecycleList.UpdateCells、RefreshItem）：下一次做完整的裁剪。</summary>
        public void MarkDirty() => _version++;

        protected override void OnEnable()
        {
            base.OnEnable();
            _fullPassNeeded = true;
            _framesSinceFull = (GetInstanceID() & 0x7fffffff) % SafetyIntervalFrames; // 各个列表错开帧
            _maskables = MaskableTargetsField?.GetValue(this) as HashSet<MaskableGraphic>;
            _clippables = ClipTargetsField?.GetValue(this) as HashSet<IClippable>;
            if (!IsOptimized && !_warned)
            {
                _warned = true;
                GameLog.Warn($"[UI] UiRecycleListClip cannot read RectMask2D's clip targets (UGUI changed?): '{name}' clips every frame like RectMask2D.", this);
            }
        }

        protected override void OnTransformParentChanged()
        {
            base.OnTransformParentChanged();
            _fullPassNeeded = true;
        }

        protected override void OnCanvasHierarchyChanged()
        {
            base.OnCanvasHierarchyChanged();
            _fullPassNeeded = true;
        }

        public override void PerformClipping()
        {
            if (!NeedsFullPass(out Rect clip, out bool valid)) return;
            base.PerformClipping();
            _doneClip = clip;
            _doneValid = valid;
            _doneVersion = _version;
            _donePadding = padding;
            _doneSoftness = softness;
            _doneContent = _content != null ? _content.localToWorldMatrix : Matrix4x4.identity;
            _doneMaskables = _maskables?.Count ?? 0;
            _doneClippables = _clippables?.Count ?? 0;
            _framesSinceFull = 0;
            _fullPassNeeded = false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            DevFullPasses++;
#endif
        }

        /// <summary>要不要做完整的裁剪；顺带算出现在的裁剪框（做完整的以后记下来比）。</summary>
        bool NeedsFullPass(out Rect clip, out bool valid)
        {
            MaskUtilities.GetRectMasksForClip(this, _clippers); // 每帧重新找（外层的 RectMask2D 启用、停用时没有通知）；用池里的列表，不分配
            clip = Clipping.FindCullAndClipWorldRect(_clippers, out valid);
            if (!Application.isPlaying || _fullPassNeeded || !IsOptimized) return true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (DevAlwaysFullPass) return true;
#endif
            if (++_framesSinceFull >= SafetyIntervalFrames) return true;
            if (_version != _doneVersion || clip != _doneClip || valid != _doneValid) return true;
            if (!padding.Equals(_donePadding) || softness != _doneSoftness) return true;
            if (_content != null && !_content.localToWorldMatrix.Equals(_doneContent)) return true; // Equals 是精确比较（== 带容差）
            if (_maskables.Count != _doneMaskables || _clippables.Count != _doneClippables) return true;
            if (_doneValid)
                foreach (var graphic in _maskables)
                    if (graphic != null && !graphic.canvasRenderer.hasRectClipping) return true;
            return false;
        }
    }
}
