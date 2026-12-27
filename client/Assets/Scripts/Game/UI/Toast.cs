using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 飘字：屏幕正中飘过、自己淡出的一行字，几条同时出现时往上叠，不挡点击。
    /// 预制体 key UI/Toast，在提示层，盖在 Loading 上面。只开一份，里面同时显示多条：
    /// - 新的一条出现在屏幕正中（淡入 FadeInSeconds），已有的往上推一格（MoveSeconds）；每条从自己出现时计时，最后 FadeOutSeconds 淡出、消失。
    /// - 最多同时 MaxVisible 条：再来一条时最旧的提前快速淡出（DropSeconds）。
    /// - 同样的文字（完全相同，区分大小写）屏幕上只留一条、总在最新的位置：再来时旧的快速淡出，新的放到正中重新计时。
    /// - 同一帧到达的按到达顺序。
    /// **不拦截任何点击**（根节点的 CanvasGroup 不挡射线）：视觉上可能盖住下面的界面，下面照常能点；返回键不管它。
    /// 全部消失后自己关闭。计时用真实时间（暂停、Loading 期间照常）。用 UiManager.ShowToast 显示（业务代码走 NoticeCenter / NoticeEvent）。
    /// 文字是 TextMeshPro（样式 Notice）：服务器下发的任意中文由中文补充字体显示（UiFonts）。
    /// </summary>
    public sealed class Toast : UiPanel
    {
        // 表现参数在预制体上（写死的值挪进资源；这里的初始值只是新建时的默认值）。
        [Tooltip("没给时长时的显示时长（秒，真实时间），含淡入、淡出。")]
        [SerializeField] float _defaultSeconds = 2f;

        [Tooltip("出现时的淡入时间（秒，真实时间）。")]
        [SerializeField] float _fadeInSeconds = 0.15f;

        [Tooltip("最后的淡出时间（秒，真实时间），算在显示时长里。")]
        [SerializeField] float _fadeOutSeconds = 0.6f;

        [Tooltip("最多同时显示几条。")]
        [SerializeField] int _maxVisible = 3;

        [Tooltip("往上推一格用的时间（秒）。")]
        [SerializeField] float _moveSeconds = 0.15f;

        [Tooltip("被挤掉、被同样文字替换的那条提前淡出用的时间（秒）。")]
        [SerializeField] float _dropSeconds = 0.15f;

        [Tooltip("相邻两格的间距（界面单位，也就是设计区的坐标；一条高 72）。")]
        [SerializeField] float _slotSpacing = 80f;

        public float DefaultSeconds => _defaultSeconds;
        public float FadeInSeconds => _fadeInSeconds;
        public float FadeOutSeconds => _fadeOutSeconds;
        public int MaxVisible => _maxVisible;
        public float MoveSeconds => _moveSeconds;
        public float DropSeconds => _dropSeconds;
        public float SlotSpacing => _slotSpacing;

        public sealed class Options
        {
            public Options(string text, float seconds)
            {
                Text = text ?? "";
                Seconds = seconds;
            }

            public string Text { get; }

            /// <summary>显示时长（秒），含淡入、淡出；0 或负数 = 用飘字预制体上的默认时长。</summary>
            public float Seconds { get; }
        }

        sealed class Item
        {
            public RectTransform Rect;
            public TMP_Text Label;
            public CanvasGroup Group;
            public float ShownAt;
            public float HideAt;
            public bool Dropping;
            public float DropAt;
            public float DropFromAlpha;
            public float TargetY;

            public string Text => Label.text;
        }

        [SerializeField] RectTransform _itemTemplate;
        [SerializeField] CanvasGroup _group;

        // 从新到旧：[0] 是最新的（正中）。正在提前淡出的也在里面，但不占格子。
        readonly List<Item> _items = new List<Item>();
        readonly Stack<Item> _pool = new Stack<Item>();

        public override UiLayer Layer => UiLayer.Notice;
        public override bool HandlesBack => false;

        /// <summary>正在显示的提示（不含正在提前淡出的），从新到旧：[0] 在正中，往后依次往上。</summary>
        public List<string> VisibleTexts
        {
            get
            {
                var list = new List<string>();
                foreach (var item in _items)
                    if (!item.Dropping) list.Add(item.Text);
                return list;
            }
        }

        /// <summary>正在显示的条数（不含正在提前淡出的）。</summary>
        public int VisibleCount => VisibleTexts.Count;

        /// <summary>最新一条的文字；没有时为空串。</summary>
        public string Text => Newest != null ? Newest.Text : "";

        /// <summary>最新一条的底框（测试用：确认在屏幕正中）；没有时为 null。</summary>
        public RectTransform Box => Newest?.Rect;

        /// <summary>最新一条的透明度。</summary>
        public float Alpha => Newest != null ? Newest.Group.alpha : 0f;

        /// <summary>最新一条还剩多久消失（秒）。</summary>
        public float Remaining => Newest != null ? Mathf.Max(0f, Newest.HideAt - Time.unscaledTime) : 0f;

        /// <summary>这段文字（正在显示的那条）的底框；没有时为 null。</summary>
        public RectTransform BoxOf(string text) => Find(text)?.Rect;

        /// <summary>这段文字（正在显示的那条）的透明度；没有时为 -1。</summary>
        public float AlphaOf(string text) => Find(text)?.Group.alpha ?? -1f;

        Item Newest
        {
            get
            {
                foreach (var item in _items)
                    if (!item.Dropping) return item;
                return null;
            }
        }

        Item Find(string text)
        {
            foreach (var item in _items)
                if (!item.Dropping && item.Text == text) return item;
            return null;
        }

        void Awake()
        {
            if (_group == null) _group = gameObject.AddComponent<CanvasGroup>();
            // 提示不参与交互：不挡射线，下面的界面照常能点。
            _group.blocksRaycasts = false;
            _group.interactable = false;
            if (_itemTemplate != null) _itemTemplate.gameObject.SetActive(false);
        }

        protected internal override void OnOpen(object args) => Add(args);

        protected internal override void OnReopen(object args) => Add(args);

        void Add(object args)
        {
            var options = args as Options ?? new Options(args as string, 0f);
            float seconds = options.Seconds > 0f ? options.Seconds : _defaultSeconds;
            float now = Time.unscaledTime;

            // 同样的文字本来就是最新的一条（在正中）：原地重新计时、马上完全显示，不动。
            var newest = Newest;
            if (newest != null && newest.Text == options.Text)
            {
                newest.ShownAt = now - FadeInSeconds;
                newest.HideAt = now + seconds;
                UpdateItems(now, 0f);
                return;
            }

            // 同样的文字在别的位置：旧的快速淡出，新的放到正中。
            foreach (var old in _items)
                if (!old.Dropping && old.Text == options.Text) Drop(old, now);

            var item = Take();
            item.Label.text = options.Text;
            item.ShownAt = now;
            item.HideAt = now + seconds;
            item.Dropping = false;
            item.TargetY = 0f;
            item.Rect.anchoredPosition = Vector2.zero;
            item.Rect.SetAsLastSibling(); // 最新的画在最上面
            item.Group.alpha = 0f;
            _items.Insert(0, item);

            // 最多 MaxVisible 条：最旧的提前淡出。
            int visible = 0;
            foreach (var other in _items)
            {
                if (other.Dropping) continue;
                if (++visible > MaxVisible) Drop(other, now);
            }
            AssignSlots();
            UpdateItems(now, 0f);
        }

        void Update()
        {
            UpdateItems(Time.unscaledTime, Time.unscaledDeltaTime);
            if (_items.Count == 0) Close();
        }

        void UpdateItems(float now, float deltaTime)
        {
            bool removed = false;
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                var item = _items[i];
                float alpha;
                if (item.Dropping)
                    alpha = item.DropFromAlpha * (1f - (now - item.DropAt) / DropSeconds);
                else if (now >= item.HideAt)
                    alpha = 0f;
                else
                    alpha = Mathf.Min((now - item.ShownAt) / FadeInSeconds, (item.HideAt - now) / FadeOutSeconds);

                if (alpha <= 0f && (item.Dropping || now >= item.HideAt))
                {
                    _items.RemoveAt(i);
                    Recycle(item);
                    removed = true;
                    continue;
                }
                item.Group.alpha = Mathf.Clamp01(alpha);

                var position = item.Rect.anchoredPosition;
                float step = deltaTime > 0f ? SlotSpacing / MoveSeconds * deltaTime : 0f;
                position.y = Mathf.MoveTowards(position.y, item.TargetY, step);
                item.Rect.anchoredPosition = position;
            }
            if (removed) AssignSlots(); // 有一条消失了：上面的往下补位
        }

        /// <summary>按从新到旧给没在提前淡出的分格子：最新的在正中，往后每条往上一格。</summary>
        void AssignSlots()
        {
            int slot = 0;
            foreach (var item in _items)
            {
                if (item.Dropping) continue;
                item.TargetY = slot * SlotSpacing;
                slot++;
            }
        }

        static void Drop(Item item, float now)
        {
            item.Dropping = true;
            item.DropAt = now;
            item.DropFromAlpha = item.Group.alpha;
        }

        Item Take()
        {
            if (_pool.Count > 0)
            {
                var pooled = _pool.Pop();
                pooled.Rect.gameObject.SetActive(true);
                return pooled;
            }
            var rect = Instantiate(_itemTemplate, _itemTemplate.parent, false);
            rect.name = "Notice";
            rect.gameObject.SetActive(true);
            var group = rect.GetComponent<CanvasGroup>();
            if (group == null) group = rect.gameObject.AddComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            group.interactable = false;
            return new Item { Rect = rect, Label = rect.GetComponentInChildren<TMP_Text>(true), Group = group };
        }

        void Recycle(Item item)
        {
            item.Rect.gameObject.SetActive(false);
            _pool.Push(item);
        }
    }
}
