using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 过渡挡板：窗口正在打开时挡住下面的点击，防止同时点两下，等久了显示转圈。
    /// 窗口栈的界面正在打开时挡住窗口栈和它下面（场景的界面、触屏控件）的点击。
    /// UiManager 在 Awake 里建（UI 根下一个常驻的画布，排序 UiManager.BlockerSorting，在窗口栈上面、系统栈下面：系统提示照样能点）。
    /// - 一块铺满的 UiRaycastBlocker 一直开着，挡不挡只切 raycastTarget：调用打开的那一刻（同步）立起，同一帧后面处理的指针就碰到它。
    /// - **挡到打开完（或失败、作废、被取消）的下一帧才撤**：预加载的窗口在点击的这一帧同步开完，它自己的遮罩这一帧还没画过（depth == -1），
    ///   挡不住同一帧的第二根手指，挡板替它挡住这一帧剩下的指针。
    /// - 等得久了（SystemSettings 的"打开界面多久以后显示转圈"）显示一个转圈，撤挡板时一起收。转圈用真实时间转。
    /// 计数由 UiManager 配对（finally 里撤）。仅限主线程。
    /// </summary>
    public sealed class UiTransitionBlocker : MonoBehaviour
    {
        const int Dots = 8;
        const float DotSize = 14f;
        const float Radius = 36f;
        const float DegreesPerSecond = 360f;

        UiRaycastBlocker _blocker;
        RectTransform _indicator;
        int _count;
        int _holdThroughFrame = -1;
        float _since;

        /// <summary>现在挡着（有界面正在打开，或者刚打开完的这一帧）。</summary>
        public bool IsBlocking => _blocker != null && _blocker.raycastTarget;

        /// <summary>正在打开、要挡的界面有几个。</summary>
        public int OpeningCount => _count;

        /// <summary>转圈正显示着。</summary>
        public bool IsIndicatorShowing => _indicator != null && _indicator.gameObject.activeSelf;

        /// <summary>挡板那块图形（测试看射线最上面是不是它）。</summary>
        public Graphic Graphic => _blocker;

        /// <summary>在这个画布下建挡板和转圈（dot 是转圈的点用的图，null 时没有转圈）。</summary>
        internal void Setup(Sprite dot, Color color)
        {
            _blocker = new GameObject("Blocker", typeof(RectTransform), typeof(CanvasRenderer)).AddComponent<UiRaycastBlocker>();
            Stretch(_blocker.rectTransform);
            _blocker.raycastTarget = false;
            _blocker.gameObject.layer = gameObject.layer;

            if (dot == null)
            {
                GameLog.Warn("[UI] UiRoot has no opening indicator sprite; slow window opens show no spinner.", this);
                return;
            }
            _indicator = new GameObject("Indicator", typeof(RectTransform)).GetComponent<RectTransform>();
            _indicator.SetParent(transform, false);
            _indicator.sizeDelta = new Vector2(Radius * 2f + DotSize, Radius * 2f + DotSize);
            for (int i = 0; i < Dots; i++)
            {
                var image = new GameObject("Dot" + i, typeof(RectTransform)).AddComponent<Image>();
                image.transform.SetParent(_indicator, false);
                image.sprite = dot;
                image.raycastTarget = false;
                var tint = color;
                tint.a = color.a * (i + 1) / Dots; // 一圈由淡到浓，转起来看得出方向
                image.color = tint;
                float angle = -i * Mathf.PI * 2f / Dots;
                image.rectTransform.anchoredPosition = new Vector2(Mathf.Sin(angle), Mathf.Cos(angle)) * Radius;
                image.rectTransform.sizeDelta = new Vector2(DotSize, DotSize);
            }
            _indicator.gameObject.SetActive(false);
            UiManager.SetLayerRecursively(gameObject, gameObject.layer);
        }

        void Stretch(RectTransform rect)
        {
            rect.SetParent(transform, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        /// <summary>开始挡（打开窗口的那一刻同步调）。</summary>
        internal void Raise()
        {
            if (_count == 0) _since = Time.realtimeSinceStartup; // 转圈从这一段等待开始算（上一段的挡板可能还在撤之前的那一帧）
            _count++;
            if (_blocker != null) _blocker.raycastTarget = true;
        }

        /// <summary>这一次打开结束（打开完、失败、作废、被取消）：挡到下一帧再撤。</summary>
        internal void Release()
        {
            if (_count > 0) _count--;
            _holdThroughFrame = Time.frameCount;
        }

        /// <summary>马上撤掉（重置时）。</summary>
        internal void Clear()
        {
            _count = 0;
            _holdThroughFrame = -1;
            if (_blocker != null) _blocker.raycastTarget = false;
            if (_indicator != null) _indicator.gameObject.SetActive(false);
        }

        void Update()
        {
            if (_blocker == null || !_blocker.raycastTarget) return;
            if (_count == 0 && Time.frameCount > _holdThroughFrame)
            {
                _blocker.raycastTarget = false;
                if (_indicator != null) _indicator.gameObject.SetActive(false);
                return;
            }
            if (_indicator == null) return;
            bool show = _count > 0 && Time.realtimeSinceStartup - _since >= SystemSettings.Current.UiOpeningIndicatorDelaySeconds;
            if (_indicator.gameObject.activeSelf != show) _indicator.gameObject.SetActive(show);
            if (show) _indicator.Rotate(0f, 0f, -DegreesPerSecond * Time.unscaledDeltaTime);
        }
    }
}
