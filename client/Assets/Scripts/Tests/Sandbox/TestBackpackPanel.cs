using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Generated;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 演示背包：装着几千个道具的界面，用来看、测滚动复用列表 UiRecycleList。
    /// 开发者面板按钮 "Demo: Backpack" 打开（Test/TestBackpack，
    /// 测试分组，正式包里没有），或者启动参数 -openBackpack（WebGL 网址参数 ?openBackpack）一进第一个场景就打开。
    /// OpenAsync 的参数可以传道具个数（int，默认 5000）。
    /// - 三页：竖向网格、竖向列表、横向（上面横向列表、下面横向网格）。四个列表共用一份数据，各自的格子模板不同。
    /// - 顶栏：跳到第一个 / 中间 / 最后 / 随机一项（平滑滚动，作用在当前页的列表上）、删掉选中的、打乱顺序。点格子选中、高亮。
    /// - 第二行顶栏：Loop（首尾相接）、Auto（自动滚动）、Snap（翻页吸附：关 / 最近 / 一次一项轮换），四个列表一起切。
    ///   竖向网格配了滚动条：打开首尾相接以后由这里（业务代码）把滚动条从 ScrollRect 上去掉、隐藏，关掉时挂回去（控件不碰滚动条，见 docs/modules/ui-system.md）。
    ///   横向列表的格子一屏一张，看自动滚动、翻页吸附用。
    /// - 最下面一行显示当前页第一个列表看得到的范围和建了几个格子。
    /// 冒烟测试 RecycleListSmokeTest 也用它。
    /// </summary>
    public sealed class TestBackpackPanel : UiPanel
    {
        public const string DevAction = "Demo: Backpack";
        public const int DefaultItemCount = 5000;
        public const int GridPage = 0, ListPage = 1, RowPage = 2;

        [SerializeField] UiRecycleList _grid;
        [SerializeField] UiRecycleList _list;
        [SerializeField] UiRecycleList _rowList;
        [SerializeField] UiRecycleList _rowGrid;
        [SerializeField] GameObject[] _pages;
        [SerializeField] Button[] _tabs;
        [SerializeField] Button _first;
        [SerializeField] Button _middle;
        [SerializeField] Button _last;
        [SerializeField] Button _random;
        [SerializeField] Button _remove;
        [SerializeField] Button _shuffle;
        [SerializeField] Button _close;
        [SerializeField] Button _loopToggle;
        [SerializeField] Button _autoToggle;
        [SerializeField] Button _snapToggle;
        [SerializeField] Scrollbar _gridScrollbar;
        [SerializeField] TMP_Text _header;
        [SerializeField] TMP_Text _info;
        [SerializeField] TMP_Text _stats;
        [SerializeField] Sprite[] _icons;
        [SerializeField] Sprite[] _qualities;

        [Tooltip("顶栏跳转时平滑滚动的时长（秒）。")]
        [SerializeField] float _scrollDuration = 0.4f;

        readonly List<TestBackpackItem> _items = new List<TestBackpackItem>();
        System.Random _jumpRandom = new System.Random(12345);
        int _selectedId = -1;
        int _page = -1;
        int _shownFirst = -2, _shownLast = -2, _shownCells = -2;
        TMP_Text _loopLabel, _autoLabel, _snapLabel;

        public UiRecycleList Grid => _grid;
        public UiRecycleList List => _list;
        public UiRecycleList RowList => _rowList;
        public UiRecycleList RowGrid => _rowGrid;
        public IReadOnlyList<TestBackpackItem> Items => _items;
        public IReadOnlyList<Sprite> Icons => _icons;
        public int SelectedId => _selectedId;
        public int Page => _page;

        /// <summary>
        /// 最下面一行的"Showing a-b, N cells"跟着滚动更新（默认开）。测量时关掉（NestedCanvasBenchmark）：滚动时这行几乎每帧在变，
        /// 会让列表外面的整个窗口画布跟着重新合批，真实界面里一般没有这种东西。
        /// </summary>
        public bool ShowStats { get; set; } = true;

        /// <summary>bind / created / recycled 回调被调了几次（四个列表合计，测试用）。</summary>
        public int BindCalls { get; private set; }
        public int CreatedCalls { get; private set; }
        public int RecycledCalls { get; private set; }

        /// <summary>启动参数（WebGL 用网址参数 ?openBackpack）：进到第一个场景后自动打开演示背包（手机、浏览器上手动看用）。</summary>
        public const string OpenArgument = "-openBackpack";

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            DevOverlay.RegisterAction(DevGroups.TestsAndScenes, DevAction, $"Open the demo backpack ({DefaultItemCount}-item recycle list).", () =>
            {
                if (UiManager.Instance != null) UiManager.Instance.OpenAsync(AssetKeys.Test_TestBackpack).Forget();
            });
            if (SmokeTestRunner.HasArgument(OpenArgument)) OpenWhenReadyAsync().Forget();
        }

        static async UniTaskVoid OpenWhenReadyAsync()
        {
            await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null);
            await Services.Ui.OpenAsync(AssetKeys.Test_TestBackpack);
        }

        void Awake()
        {
            for (int i = 0; i < _tabs.Length; i++)
            {
                int page = i;
                _tabs[i].onClick.AddListener(() => ShowPage(page));
            }
            _first.onClick.AddListener(() => ScrollPage(0, UiRecycleList.Align.Start));
            _middle.onClick.AddListener(() => ScrollPage(_items.Count / 2, UiRecycleList.Align.Center));
            _last.onClick.AddListener(() => ScrollPage(_items.Count - 1, UiRecycleList.Align.End));
            _random.onClick.AddListener(() => ScrollPage(_jumpRandom.Next(Mathf.Max(1, _items.Count)), UiRecycleList.Align.Center));
            _remove.onClick.AddListener(RemoveSelected);
            _shuffle.onClick.AddListener(Shuffle);
            _close.onClick.AddListener(Close);
            _loopToggle.onClick.AddListener(() => SetLoop(!_grid.Loop));
            _autoToggle.onClick.AddListener(() => SetAutoScroll(!_grid.AutoScroll));
            _snapToggle.onClick.AddListener(() => SetSnap((UiRecycleList.SnapMode)(((int)_grid.Snap + 1) % 3)));
            _loopLabel = _loopToggle.GetComponentInChildren<TMP_Text>(true);
            _autoLabel = _autoToggle.GetComponentInChildren<TMP_Text>(true);
            _snapLabel = _snapToggle.GetComponentInChildren<TMP_Text>(true);
        }

        protected override void OnOpen(object args)
        {
            Fill(args is int count ? count : DefaultItemCount);
            _selectedId = -1;
            foreach (var list in Lists())
            {
                list.Setup<TestBackpackSlot>(Bind, Created, Recycled);
                list.SetCount(_items.Count);
            }
            ShowPage(GridPage);
            UpdateTexts();
            UpdateToggleTexts();
        }

        IEnumerable<UiRecycleList> Lists()
        {
            yield return _grid;
            yield return _list;
            yield return _rowList;
            yield return _rowGrid;
        }

        /// <summary>当前页上的列表（横向页有两个）。</summary>
        public IEnumerable<UiRecycleList> PageLists()
        {
            if (_page == GridPage) yield return _grid;
            else if (_page == ListPage) yield return _list;
            else
            {
                yield return _rowList;
                yield return _rowGrid;
            }
        }

        void Fill(int count)
        {
            _items.Clear();
            var random = new System.Random(20261011);
            for (int i = 0; i < count; i++)
            {
                int roll = random.Next(100);
                int quality = roll < 60 ? 0 : roll < 90 ? 1 : 2;
                _items.Add(new TestBackpackItem(i + 1, random.Next(Mathf.Max(1, _icons.Length)), quality, 1 + random.Next(999)));
            }
        }

        /// <summary>网格重新 Setup + SetCount（测量工具量打开的开销用）。</summary>
        public void ResetupGrid()
        {
            _grid.Setup<TestBackpackSlot>(Bind, Created, Recycled);
            _grid.SetCount(_items.Count);
        }

        /// <summary>和列表的 bind 回调一样显示第 index 项（测量工具对比"一次建好所有格子"时用）。</summary>
        public void Bind(TestBackpackSlot slot, int index)
        {
            BindCalls++;
            var item = _items[index];
            slot.Show(index, item, _icons[item.Icon % _icons.Length], _qualities[item.Quality % _qualities.Length], item.Id == _selectedId);
        }

        void Created(TestBackpackSlot slot)
        {
            CreatedCalls++;
            slot.Init(OnSlotClicked);
        }

        void Recycled(TestBackpackSlot slot, int index)
        {
            RecycledCalls++;
            slot.Clear();
        }

        void OnSlotClicked(TestBackpackSlot slot)
        {
            if (slot.Index < 0) return;
            _selectedId = _selectedId == slot.ItemId ? -1 : slot.ItemId;
            foreach (var list in Lists()) list.Refresh();
            UpdateTexts();
        }

        public void ShowPage(int page)
        {
            _page = page;
            for (int i = 0; i < _pages.Length; i++)
            {
                if (_pages[i].activeSelf != (i == page)) _pages[i].SetActive(i == page);
                _tabs[i].interactable = i != page;
            }
            _shownFirst = -2;
        }

        /// <summary>
        /// 四个列表一起开关首尾相接。打开以后由这里把竖向网格的滚动条从 ScrollRect 上去掉并隐藏（控件不碰滚动条；没去掉的话控件下一帧打 [UI] 警告），
        /// 关掉时挂回去、显示出来。
        /// </summary>
        public void SetLoop(bool on)
        {
            foreach (var list in Lists()) list.Loop = on;
            if (_gridScrollbar != null)
            {
                _grid.ScrollRect.verticalScrollbar = on ? null : _gridScrollbar;
                _gridScrollbar.gameObject.SetActive(!on);
            }
            UpdateToggleTexts();
        }

        /// <summary>四个列表一起开关自动滚动（只在首尾相接真的循环时才动）。</summary>
        public void SetAutoScroll(bool on)
        {
            foreach (var list in Lists()) list.AutoScroll = on;
            UpdateToggleTexts();
        }

        /// <summary>四个列表一起换翻页吸附。</summary>
        public void SetSnap(UiRecycleList.SnapMode mode)
        {
            foreach (var list in Lists()) list.Snap = mode;
            UpdateToggleTexts();
        }

        /// <summary>竖向网格的滚动条（测试用）。</summary>
        public Scrollbar GridScrollbar => _gridScrollbar;

        void UpdateToggleTexts()
        {
            _loopLabel.SetText(_grid.Loop ? "Loop: On" : "Loop: Off");
            _autoLabel.SetText(_grid.AutoScroll ? "Auto: On" : "Auto: Off");
            _snapLabel.SetText(_grid.Snap == UiRecycleList.SnapMode.Nearest ? "Snap: Near" : _grid.Snap == UiRecycleList.SnapMode.OnePage ? "Snap: Page" : "Snap: Off");
        }

        public void ScrollPage(int index, UiRecycleList.Align align)
        {
            foreach (var list in PageLists()) list.ScrollTo(index, align, _scrollDuration);
        }

        public void RemoveSelected()
        {
            int at = _items.FindIndex(item => item.Id == _selectedId);
            if (at < 0) return;
            _items.RemoveAt(at);
            _selectedId = -1;
            foreach (var list in Lists()) list.SetCount(_items.Count);
            UpdateTexts();
        }

        public void Shuffle()
        {
            for (int i = _items.Count - 1; i > 0; i--)
            {
                int j = _jumpRandom.Next(i + 1);
                (_items[i], _items[j]) = (_items[j], _items[i]);
            }
            foreach (var list in Lists()) list.Refresh();
        }

        void UpdateTexts()
        {
            _header.SetText("Backpack  {0} items", _items.Count);
            int at = _selectedId < 0 ? -1 : _items.FindIndex(item => item.Id == _selectedId);
            if (at < 0) _info.SetText("Tap an item to select it.");
            else _info.SetText("Selected #{0} (position {1}), x{2}", _selectedId, at, _items[at].Count);
            _remove.interactable = at >= 0;
        }

        void LateUpdate()
        {
            // 当前页第一个列表看得到的范围和建了几个格子；变了才改字（SetText 带参数，不分配内存）。
            UiRecycleList main = _page == ListPage ? _list : _page == RowPage ? _rowList : _grid;
            if (main == null || !ShowStats) return;
            int first = main.FirstVisible, last = main.LastVisible, cells = main.CreatedCount;
            if (first == _shownFirst && last == _shownLast && cells == _shownCells) return;
            _shownFirst = first;
            _shownLast = last;
            _shownCells = cells;
            _stats.SetText("Showing {0}-{1}, {2} cells", first, last, cells);
        }
    }
}
