using System;
using System.Collections.Generic;
using JunoFramework.Game.Quality;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板的样子：左边一列分组，右边这一组的按钮，每个按钮旁边一行英文说明，两边都能滚动。
    /// 上面一行标题和开发者模式开关、一行简短的包信息；中间左边一列分组（当前组高亮），右边这一组的按钮，
    /// 每行"按钮 + 一行英文说明"（轮换行第二行是 Now: 现在的值），两边都能滚动；下面一行隐藏操作的提示和 Close。
    /// 打开面板时回到上次看的组（只记在内存里），第一次是 Tests &amp; Scenes。组内按按钮文字排序（随包的几个类之间登记的先后不确定）。
    /// 面板只在打开、换组、点轮换行时重建或重画，不每帧做。
    /// </summary>
    public sealed partial class DevOverlay
    {
        // 面板的大小（参考分辨率 1280×720 下的像素）。放不下时按安全区收窄、变矮，中间两列各自滚动。
        const float PanelMaxWidth = 780f;
        const float PanelMaxHeight = 660f;
        const float PanelMinWidth = 320f;
        const float PanelMinHeight = 280f;
        const float PanelMargin = 16f; // 面板离安全区边的最小距离
        const float Padding = 16f;
        const float HeaderHeight = 48f;
        const float InfoHeight = 24f;
        const float FooterHeight = 52f;
        const float Gap = 10f;
        const float NarrowWidth = 700f; // 比这窄（竖屏）时分组列窄一些
        const float GroupsWidthWide = 180f;
        const float GroupsWidthNarrow = 150f;
        const float GroupButtonHeight = 40f;
        const float ActionRowHeight = 56f;
        const float SettingRowHeight = 70f;
        const float RowButtonHeight = 48f;
        const float RowButtonFraction = 0.42f; // 按钮占一行宽度的比例，剩下的给说明
        const float ScrollbarWidth = 8f;

        sealed class RowView
        {
            public DevAction Action;
            public Button Button;
            public Text Now;
        }

        static string _selectedGroup;

        GameObject _panel;
        Toggle _devToggle;
        Text _panelInfo;
        RectTransform _panelBox;
        RectTransform _groupsArea;
        RectTransform _groupsContent;
        ScrollRect _groupsScroll;
        RectTransform _rowsArea;
        RectTransform _rowsContent;
        ScrollRect _rowsScroll;
        readonly Dictionary<string, Button> _groupButtons = new Dictionary<string, Button>();
        readonly List<RowView> _rows = new List<RowView>();
        readonly List<string> _groupNames = new List<string>();
        Vector2 _laidOutFor = new Vector2(-1f, -1f);
        int _builtVersion = -1;
        string _builtGroup;
        int _refreshNowAtFrame = -1;

        public bool IsPanelOpen => _panel.activeSelf;
        public bool PanelToggleIsOn => _devToggle.isOn;
        public void ClickPanelToggle() => _devToggle.isOn = !_devToggle.isOn;

        /// <summary>面板顶上那一行简短的包信息。</summary>
        public string PanelInfoText => _panelInfo.text;

        /// <summary>现在右边显示的是哪一组。</summary>
        public string SelectedGroup => _builtGroup;

        /// <summary>左边列出的组（有按钮的），从上到下。</summary>
        public IReadOnlyList<string> GroupNames => _groupNames;

        /// <summary>右边现在显示的按钮文字，从上到下。</summary>
        public IReadOnlyList<string> VisibleActionLabels => _rows.ConvertAll(r => r.Action.Label);

        /// <summary>左边分组那一列的滚动区域（组多到放不下时能滚；测试用滚轮滚它）。</summary>
        public ScrollRect GroupsScroll => _groupsScroll;

        /// <summary>右边这一组的行那一列的滚动区域（一组的行放不下时能滚；测试滚到要点的那一行）。</summary>
        public ScrollRect RowsScroll => _rowsScroll;

        /// <summary>左边那一组的按钮（测试经射线点它）；没有这一组时返回 null。</summary>
        public RectTransform GroupButtonRect(string group) => _groupButtons.TryGetValue(group, out var b) ? (RectTransform)b.transform : null;

        /// <summary>右边显示着的按钮（测试经射线点它）；不在当前组时返回 null。</summary>
        public RectTransform ActionButtonRect(string label) => _rows.Find(r => r.Action.Label == label)?.Button.transform as RectTransform;

        /// <summary>右边显示着的轮换行上 "Now: " 后面的值；不在当前组或不是轮换行时返回 null。</summary>
        public string NowTextOf(string label)
        {
            var now = _rows.Find(r => r.Action.Label == label)?.Now;
            return now != null ? now.text.Substring(NowPrefix.Length) : null;
        }

        const string NowPrefix = "Now: ";

        public void OpenPanel()
        {
            // URP 的渲染调试界面排序比面板高、会盖住面板：打开面板时关掉它（左上角连点、` 键不经界面射线，盖住了也能打开面板）
            if (RenderingDebugger.IsOpen) RenderingDebugger.DevClose();
            _devToggle.SetIsOnWithoutNotify(DevMode.Enabled);
            _panelInfo.text = $"{(Debug.isDebugBuild ? "Development" : "Release")} build    {Application.platform}    App {Application.version}";
            _panel.SetActive(true);
            Rebuild();
            LayoutPanel();
            _rowsScroll.verticalNormalizedPosition = 1f; // 每次打开从这一组的第一行开始
        }

        public void ClosePanel() => _panel.SetActive(false);

        public void TogglePanel()
        {
            if (IsPanelOpen) ClosePanel();
            else OpenPanel();
        }

        /// <summary>切到另一组（和点左边的分组按钮一样）。没有这一组时什么都不做。</summary>
        public void SelectGroup(string group)
        {
            if (!_groupButtons.ContainsKey(group)) return;
            _selectedGroup = group;
            Rebuild();
            _rowsScroll.verticalNormalizedPosition = 1f;
        }

        /// <summary>面板开着时每帧：转屏、改窗口大小时重排；登记表变了重建；点过轮换行的下一帧再画一次 Now。不分配内存。</summary>
        void UpdatePanel()
        {
            if (SafeSize() != _laidOutFor) LayoutPanel();
            if (_builtVersion != DevActionRegistry.Version) Rebuild();
            if (_refreshNowAtFrame >= 0 && Time.frameCount >= _refreshNowAtFrame)
            {
                _refreshNowAtFrame = -1;
                RefreshNow();
            }
        }

        /// <summary>点了轮换行：马上重画 Now，下一帧再画一次（换分辨率、转屏这类值帧末才生效）。</summary>
        void OnSettingChanged()
        {
            if (!IsPanelOpen) return;
            RefreshNow();
            _refreshNowAtFrame = Time.frameCount + 1;
        }

        void RefreshNow()
        {
            foreach (var row in _rows)
                if (row.Now != null) row.Now.text = NowPrefix + SafeCurrent(row.Action);
        }

        /// <summary>按登记表重建左边的分组和右边当前组的行（登记表没变、组也没变时只重画 Now）。</summary>
        void Rebuild()
        {
            var groups = OrderedGroups();
            string group = _selectedGroup != null && groups.Exists(g => g.Name == _selectedGroup) ? _selectedGroup
                : groups.Exists(g => g.Name == DevGroups.TestsAndScenes.Name) ? DevGroups.TestsAndScenes.Name
                : groups.Count > 0 ? groups[0].Name : null;
            _selectedGroup = group;
            if (_builtVersion == DevActionRegistry.Version && _builtGroup == group)
            {
                RefreshNow();
                return;
            }

            if (_builtVersion != DevActionRegistry.Version)
            {
                Clear(_groupsContent);
                _groupButtons.Clear();
                _groupNames.Clear();
                foreach (var g in groups)
                {
                    string groupName = g.Name;
                    var button = DevUi.CreateButton(groupName, _groupsContent, groupName, 18, () => SelectGroup(groupName));
                    var label = DevUi.GetLabel(button);
                    FitLabel(label, 12, 18);
                    button.gameObject.AddComponent<LayoutElement>().preferredHeight = GroupButtonHeight;
                    _groupButtons[groupName] = button;
                    _groupNames.Add(groupName);
                }
            }
            foreach (var pair in _groupButtons)
            {
                bool selected = pair.Key == group;
                ((Image)pair.Value.targetGraphic).color = selected ? DevUi.AccentColor : DevUi.ButtonColor;
                DevUi.GetLabel(pair.Value).color = selected ? Color.black : DevUi.TextColor;
            }

            Clear(_rowsContent);
            _rows.Clear();
            if (group != null)
                foreach (var action in ActionsOf(group))
                    _rows.Add(CreateRow(action));

            _builtVersion = DevActionRegistry.Version;
            _builtGroup = group;
            RefreshNow();
        }

        RowView CreateRow(DevAction action)
        {
            var row = DevUi.CreateRect(action.Label, _rowsContent);
            row.gameObject.AddComponent<LayoutElement>().preferredHeight = action.IsSetting ? SettingRowHeight : ActionRowHeight;

            var button = DevUi.CreateButton("Button", row, action.Label, 18, () => Invoke(action));
            DevUi.Place((RectTransform)button.transform, new Vector2(0f, 0.5f), new Vector2(RowButtonFraction, 0.5f),
                new Vector2(0f, -RowButtonHeight / 2), new Vector2(0f, RowButtonHeight / 2));
            var label = DevUi.GetLabel(button);
            FitLabel(label, 12, 18);
            DevUi.Place(label.rectTransform, Vector2.zero, Vector2.one, new Vector2(6, 2), new Vector2(-6, -2));

            var description = DevUi.CreateText("Description", row, action.Description, 16, TextAnchor.MiddleLeft);
            FitLabel(description, 11, 16);
            Text now = null;
            if (action.IsSetting)
            {
                description.alignment = TextAnchor.LowerLeft;
                DevUi.Place(description.rectTransform, new Vector2(RowButtonFraction, 0.4f), Vector2.one, new Vector2(12, 0), new Vector2(0, -2));
                now = DevUi.CreateText("Now", row, NowPrefix, 16, TextAnchor.UpperLeft);
                now.color = DevUi.AccentColor;
                FitLabel(now, 11, 16);
                DevUi.Place(now.rectTransform, new Vector2(RowButtonFraction, 0f), new Vector2(1f, 0.4f), new Vector2(12, 2), new Vector2(0, -2));
            }
            else
            {
                DevUi.Place(description.rectTransform, new Vector2(RowButtonFraction, 0f), Vector2.one, new Vector2(12, 2), new Vector2(0, -2));
            }
            return new RowView { Action = action, Button = button, Now = now };
        }

        static void FitLabel(Text text, int min, int max)
        {
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = min;
            text.resizeTextMaxSize = max;
        }

        static void Clear(RectTransform content)
        {
            for (int i = content.childCount - 1; i >= 0; i--)
            {
                var old = content.GetChild(i);
                old.SetParent(null, false); // Destroy 到帧末才生效，先摘下来，免得这一帧的布局里新旧都在
                Destroy(old.gameObject);
            }
        }

        /// <summary>有按钮的组，按顺序号、再按名字。同名的组算一个（取先登记的那个的顺序号）。</summary>
        static List<DevGroup> OrderedGroups()
        {
            var groups = new List<DevGroup>();
            foreach (var action in DevActionRegistry.Actions)
                if (!groups.Exists(g => g.Name == action.Group.Name))
                    groups.Add(action.Group);
            groups.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : string.CompareOrdinal(a.Name, b.Name));
            return groups;
        }

        /// <summary>一组的按钮，按按钮文字排序（不分大小写）。</summary>
        static List<DevAction> ActionsOf(string group)
        {
            var list = new List<DevAction>();
            foreach (var action in DevActionRegistry.Actions)
                if (action.Group.Name == group) list.Add(action);
            list.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <summary>按安全区排面板：居中，放得下时 780×660，放不下时收窄、变矮；中间两列的高度跟着面板。</summary>
        void LayoutPanel()
        {
            var safe = SafeSize();
            _laidOutFor = safe;
            float width = safe.x > 0f ? Mathf.Clamp(safe.x - 2f * PanelMargin, PanelMinWidth, PanelMaxWidth) : PanelMaxWidth;
            float height = safe.y > 0f ? Mathf.Clamp(safe.y - 2f * PanelMargin, PanelMinHeight, PanelMaxHeight) : PanelMaxHeight;
            DevUi.Place(_panelBox, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-width / 2, -height / 2), new Vector2(width / 2, height / 2));

            float groupsWidth = width < NarrowWidth ? GroupsWidthNarrow : GroupsWidthWide;
            float top = Padding + HeaderHeight + InfoHeight + Gap;
            float bottom = Padding + FooterHeight + Gap;
            DevUi.Place(_groupsArea, Vector2.zero, new Vector2(0f, 1f), new Vector2(Padding, bottom), new Vector2(Padding + groupsWidth, -top));
            DevUi.Place(_rowsArea, Vector2.zero, Vector2.one, new Vector2(Padding + groupsWidth + Gap, bottom), new Vector2(-Padding, -top));
        }

        /// <summary>安全区在画布上的大小（参考分辨率下的像素；还没排版时为 0）。</summary>
        Vector2 SafeSize() => _panelBox != null && _panelBox.parent is RectTransform safe ? safe.rect.size : Vector2.zero;

        void BuildPanel()
        {
            var dim = DevUi.CreateImage("DevPanel", transform, DevUi.DimColor);
            DevUi.Stretch(dim.rectTransform);
            _panel = dim.gameObject;

            var box = DevUi.CreateImage("Box", CreateSafeRect(dim.transform), DevUi.PanelColor).rectTransform;
            _panelBox = box;

            // 上面：标题、开发者模式开关一行，下面一行简短的包信息（完整的在 Status 组的 Build Info）。
            var title = DevUi.CreateText("Title", box, "Developer Panel", 26, TextAnchor.MiddleLeft);
            title.fontStyle = FontStyle.Bold;
            DevUi.Place(title.rectTransform, new Vector2(0, 1), Vector2.one, new Vector2(Padding, -Padding - HeaderHeight), new Vector2(-260, -Padding));

            _devToggle = DevUi.CreateToggle("DevModeToggle", box, "Developer Mode", 22);
            DevUi.Place((RectTransform)_devToggle.transform, Vector2.one, Vector2.one, new Vector2(-250, -Padding - HeaderHeight), new Vector2(-Padding, -Padding));
            _devToggle.onValueChanged.AddListener(value => DevMode.Enabled = value);

            _panelInfo = DevUi.CreateText("Info", box, "", 16, TextAnchor.MiddleLeft);
            _panelInfo.color = DevUi.MutedTextColor;
            _panelInfo.horizontalOverflow = HorizontalWrapMode.Overflow;
            DevUi.Place(_panelInfo.rectTransform, new Vector2(0, 1), Vector2.one, new Vector2(Padding, -Padding - HeaderHeight - InfoHeight), new Vector2(-Padding, -Padding - HeaderHeight));

            // 中间：左边分组、右边这一组的行，各自滚动（位置在 LayoutPanel 里按面板大小定）。
            _groupsArea = CreateScrollList("Groups", box, 6f, out _groupsContent, out _groupsScroll);
            _rowsArea = CreateScrollList("Actions", box, 6f, out _rowsContent, out _rowsScroll);

            // 下面：隐藏操作的提示、Close。
            var hint = DevUi.CreateText("Hint", box, "Open / close: tap the top-left corner 5 times within 2 s, or press ` (backquote).", 15, TextAnchor.MiddleLeft);
            hint.color = DevUi.MutedTextColor;
            FitLabel(hint, 11, 15);
            DevUi.Place(hint.rectTransform, Vector2.zero, new Vector2(1, 0), new Vector2(Padding, Padding), new Vector2(-Padding - 140 - Gap, Padding + FooterHeight));

            var close = DevUi.CreateButton("Close", box, "Close", 22, ClosePanel);
            DevUi.Place((RectTransform)close.transform, new Vector2(1, 0), new Vector2(1, 0), new Vector2(-Padding - 140, Padding), new Vector2(-Padding, Padding + FooterHeight));

            LayoutPanel();
            _panel.SetActive(false);
        }

        /// <summary>
        /// 能滚动的竖排列表：透明的视口收行与行之间的拖动和滚轮，内容按子物体的 LayoutElement 高度往下排；右边一条滚动条，都放得下时自动藏起来。
        /// 返回整个区域（视口 + 滚动条）。
        /// </summary>
        static RectTransform CreateScrollList(string name, Transform parent, float spacing, out RectTransform content, out ScrollRect scroll)
        {
            var area = DevUi.CreateRect(name, parent);
            var viewport = DevUi.CreateImage("Viewport", area, Color.clear);
            DevUi.Place(viewport.rectTransform, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(-(ScrollbarWidth + 4f), 0f));
            viewport.gameObject.AddComponent<RectMask2D>();

            content = DevUi.CreateRect("Content", viewport.transform);
            content.anchorMin = new Vector2(0f, 1f);
            content.anchorMax = Vector2.one;
            content.pivot = new Vector2(0.5f, 1f);
            content.anchoredPosition = Vector2.zero;
            content.sizeDelta = Vector2.zero;
            var layout = content.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.spacing = spacing;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.viewport = viewport.rectTransform;
            scroll.content = content;
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;

            var track = DevUi.CreateImage("Scrollbar", area, DevUi.AreaColor);
            DevUi.Place(track.rectTransform, new Vector2(1f, 0f), Vector2.one, new Vector2(-ScrollbarWidth, 0f), Vector2.zero);
            var handle = DevUi.CreateImage("Handle", track.transform, DevUi.MutedTextColor);
            DevUi.Stretch(handle.rectTransform);
            var scrollbar = track.gameObject.AddComponent<Scrollbar>();
            scrollbar.handleRect = handle.rectTransform;
            scrollbar.targetGraphic = handle;
            scrollbar.direction = Scrollbar.Direction.BottomToTop;
            scroll.verticalScrollbar = scrollbar;
            scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
            return area;
        }
    }
}
