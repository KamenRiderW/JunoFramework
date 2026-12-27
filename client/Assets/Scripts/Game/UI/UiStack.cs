using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 一个界面栈：窗口栈、系统栈各是一个，按打开的先后从下往上排，给每个界面分一段排序号。
    /// 只放开着的界面，按打开的顺序号（调用的先后）从下往上排；显示顺序就是栈的顺序。
    /// 每个界面一个画布（覆盖排序）：第 i 个占 BaseSorting + Band × i 起的 Band 个号——第 0 个号留给垫在它下面的东西（弹窗的模糊背景），
    /// 界面本身在第 1 个号，第 2–9 个号留给界面里要插在中间的粒子、嵌套画布。排序号用完时打 [UI] 错误、停在最后一格。
    /// 关闭（从上往下关）由 UiManager 做，这里只管顺序和排序。仅限主线程。
    /// </summary>
    internal sealed class UiStack
    {
        /// <summary>每个界面占的排序号个数。</summary>
        public const int Band = 10;

        readonly List<UiPanel> _panels = new List<UiPanel>();
        readonly int _baseSorting;
        readonly int _maxSorting;
        bool _overflowReported;

        public UiStack(string name, RectTransform root, int baseSorting, int maxSorting, bool isSystem)
        {
            Name = name;
            Root = root;
            _baseSorting = baseSorting;
            _maxSorting = maxSorting;
            IsSystem = isSystem;
        }

        public string Name { get; }

        /// <summary>栈的画布（界面的父节点）。</summary>
        public RectTransform Root { get; }

        /// <summary>系统栈（框架的系统提示）。</summary>
        public bool IsSystem { get; }

        public int Count => _panels.Count;

        public UiPanel this[int index] => _panels[index];

        /// <summary>最上面的界面，空时为 null。</summary>
        public UiPanel Top => _panels.Count > 0 ? _panels[_panels.Count - 1] : null;

        /// <summary>能放几个界面（排序号够用的个数）。</summary>
        public int Capacity => (_maxSorting - _baseSorting) / Band;

        /// <summary>下一个进栈的界面那一段的第 0 个号（垫在它下面的东西用）。</summary>
        public int NextUnderlaySorting => BandStart(_panels.Count);

        public bool Contains(UiPanel panel) => _panels.Contains(panel);

        /// <summary>按顺序号放进去（排在顺序号比它小的上面），给它的画布设排序；上面的跟着挪一格。返回放的位置。</summary>
        public int Insert(UiPanel panel)
        {
            int index = _panels.Count;
            while (index > 0 && _panels[index - 1].Seq > panel.Seq) index--;
            _panels.Insert(index, panel);
            panel.Stack = this;
            panel.transform.SetSiblingIndex(index);
            if (_panels.Count > Capacity && !_overflowReported)
            {
                _overflowReported = true;
                GameLog.Error($"[UI] The {Name} has {_panels.Count} panels, more than its sorting range holds ({Capacity}); the top ones share the last sorting order.");
            }
            Reorder(index);
            return index;
        }

        /// <summary>拿出来（关闭、被外部销毁时），上面的跟着往下挪。</summary>
        public void Remove(UiPanel panel)
        {
            int index = _panels.IndexOf(panel);
            if (index < 0) return;
            _panels.RemoveAt(index);
            Reorder(index);
        }

        /// <summary>这个 key 最上面的那个开着的界面，没有时为 null。</summary>
        public UiPanel Find(string key)
        {
            for (int i = _panels.Count - 1; i >= 0; i--)
                if (!_panels[i].IsClosed && _panels[i].Key == key) return _panels[i];
            return null;
        }

        /// <summary>返回键会落到的界面（最上面一个处理返回键的），没有时为 null。</summary>
        public UiPanel BackTarget
        {
            get
            {
                for (int i = _panels.Count - 1; i >= 0; i--)
                    if (!_panels[i].IsClosed && _panels[i].HandlesBack) return _panels[i];
                return null;
            }
        }

        /// <summary>第 index 个界面那一段的第 0 个号。</summary>
        int BandStart(int index) => Mathf.Min(_baseSorting + Band * index, _maxSorting - Band);

        void Reorder(int from)
        {
            for (int i = from; i < _panels.Count; i++)
            {
                var panel = _panels[i];
                int sorting = BandStart(i) + 1;
                panel.SortingOrder = sorting;
                if (panel.TryGetComponent<Canvas>(out var canvas)) canvas.sortingOrder = sorting;
            }
        }

        /// <summary>给进栈的界面加自己的画布（覆盖排序）和收点击的 GraphicRaycaster（覆盖排序的画布要自己的）。预制体不用带。</summary>
        public static void PrepareCanvas(UiPanel panel)
        {
            var go = panel.gameObject;
            if (!go.TryGetComponent<Canvas>(out var canvas)) canvas = go.AddComponent<Canvas>();
            canvas.overrideSorting = true;
            if (!go.TryGetComponent<GraphicRaycaster>(out _)) go.AddComponent<GraphicRaycaster>();
        }
    }
}
