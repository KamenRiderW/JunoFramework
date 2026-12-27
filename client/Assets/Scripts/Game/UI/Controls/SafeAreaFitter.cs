using UnityEngine;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 贴合安全区：把节点缩进安全区，界面上能点的东西放在它里面，就不会被刘海、圆角挡住。
    /// 让 RectTransform 贴合安全区（刘海屏、挖孔、圆角）。挂在画布下铺满的节点上，内容放在它里面（界面控件，第 8 项挪进 Controls）。
    /// 安全区来自 GameScreen（起：画面区域里的安全区，竖屏模式在平板、电脑上是中间竖条里的那一块；测试能模拟刘海），
    /// 按所在根画布的像素区域换算成锚点。屏幕、安全区或画布区域变化时（转屏、改窗口大小）自动更新。
    /// 界面上能点的控件都要放在它里面（出包前检查，界面适配规矩）。
    /// </summary>
    [RequireComponent(typeof(RectTransform))]
    public sealed class SafeAreaFitter : MonoBehaviour
    {
        int _version = -1;
        Rect _canvasRect;
        Canvas _root;

        void OnEnable()
        {
            _root = null;
            Apply(true);
        }

        void OnTransformParentChanged()
        {
            _root = null;
            Apply(true);
        }

        void Update() => Apply(false);

        void Apply(bool force)
        {
            if (_root == null)
            {
                var canvas = GetComponentInParent<Canvas>();
                _root = canvas != null ? canvas.rootCanvas : null;
            }
            var area = _root != null ? _root.pixelRect : new Rect(0f, 0f, Screen.width, Screen.height);
            if (!force && _version == GameScreen.Version && area == _canvasRect) return;
            if (area.width <= 0f || area.height <= 0f) return;
            _version = GameScreen.Version;
            _canvasRect = area;

            var anchors = GameScreen.SafeAnchorsIn(area);
            var rt = (RectTransform)transform;
            rt.anchorMin = anchors.min;
            rt.anchorMax = anchors.max;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }
    }
}
