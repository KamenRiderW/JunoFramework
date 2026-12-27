using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Quality;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace JunoFramework.Game
{
    /// <summary>
    /// 画面区域两边的填充：竖屏游戏在平板、电脑上只占中间一条，两边由它补上图片。
    /// 预制体 Assets/Prefabs/Boot/ScreenFrame.prefab，随包，Bootstrap 在 UI 系统之后创建，跨场景常驻。
    /// 竖屏模式在平板、电脑上画面区域是中间的竖条（GameScreen.HasBars），两边由这里画：
    /// - 填充相机：URP 基础相机，深度最低（-100，最先画），整屏清成预制体里设的颜色，只渲染 ScreenFrame 层；只在有填充时开启。
    ///  其他相机的视口都是画面区域，不会画到两边。用界面渲染器（不带任何效果；只画两块图，用不着档位的 SSAO、后处理）。
    /// - 填充画布（走填充相机，ScreenFrame 层）：左右两块 _left / _right 的锚点按画面区域摆，里面放图片（默认是黑色图片）。
    ///   **换成别的图：改这个预制体里 Left / Right 下面的图片**（可以带透明，底下是清屏颜色）。
    /// - "请横过来"的提示（_rotateHint，不走相机的画布，盖在游戏画面上）：横屏模式下手机浏览器竖着拿时显示（GameScreen.NeedsRotation；原生手机锁了方向，不会出现）。
    /// </summary>
    public sealed class ScreenFrame : MonoBehaviour
    {
        [Tooltip("填充相机（URP 基础相机，深度 -100，只渲染 ScreenFrame 层）。")]
        [SerializeField] Camera _camera;

        [Tooltip("左边填充的区域（锚点由代码按画面区域设），里面放图片。")]
        [SerializeField] RectTransform _left;

        [Tooltip("右边填充的区域（同上）。")]
        [SerializeField] RectTransform _right;

        [Tooltip("\"请横过来\"的提示（横屏模式下手机浏览器竖着拿时显示）。")]
        [SerializeField] GameObject _rotateHint;

        int _version = -1;

        public static ScreenFrame Instance { get; private set; }

        /// <summary>填充相机（测试用）。</summary>
        public Camera FrameCamera => _camera;

        /// <summary>正在画两边的填充。</summary>
        public bool IsShowingBars => _camera != null && _camera.enabled;

        /// <summary>正在显示"请横过来"。</summary>
        public bool IsShowingRotateHint => _rotateHint != null && _rotateHint.activeSelf;

        /// <summary>从预制体创建；已存在则直接返回。没配预制体是本地配置问题：打错误日志、返回 null（没有填充，两边可能留着旧画面）。</summary>
        public static ScreenFrame EnsureCreated(ScreenFrame prefab)
        {
            if (Instance != null) return Instance;
            if (prefab == null)
            {
                GameLog.Error("[Screen] Bootstrap has no ScreenFrame prefab; the bars beside the portrait column will not be drawn. Assign Assets/Prefabs/Boot/ScreenFrame.prefab in the Boot scene.");
                return null;
            }
            var frame = Instantiate(prefab);
            frame.name = prefab.name;
            DontDestroyOnLoad(frame.gameObject);
            return frame;
        }

        void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            if (_camera != null && _camera.TryGetComponent<UniversalAdditionalCameraData>(out var data)) data.SetRenderer(GameQuality.Settings.UiRendererIndex);
            Apply(true);
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        void OnEnable() => GameText.LanguageChanged += RefreshHintText;

        void OnDisable() => GameText.LanguageChanged -= RefreshHintText;

        void LateUpdate() => Apply(false);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => Instance = null;

        void Apply(bool force)
        {
            if (!force && _version == GameScreen.Version) return;
            _version = GameScreen.Version;

            bool bars = GameScreen.HasBars;
            if (_camera != null) _camera.enabled = bars;
            var screen = GameScreen.ScreenSize;
            var content = GameScreen.ContentRect;
            if (screen.x > 0)
            {
                float left = content.xMin / screen.x, right = content.xMax / screen.x;
                if (_left != null) Place(_left, new Vector2(0f, 0f), new Vector2(left, 1f));
                if (_right != null) Place(_right, new Vector2(right, 0f), new Vector2(1f, 1f));
            }
            if (_rotateHint != null && _rotateHint.activeSelf != GameScreen.NeedsRotation)
            {
                _rotateHint.SetActive(GameScreen.NeedsRotation);
                RefreshHintText();
            }
        }

        /// <summary>"请横过来"的文字按当前语言取（随包的启动阶段文字）：显示时取一次，显示期间换了语言再取一次。</summary>
        void RefreshHintText()
        {
            if (_rotateHint == null || !_rotateHint.activeSelf) return;
            var label = _rotateHint.GetComponentInChildren<Text>(true);
            if (label != null) label.text = GameText.Get(LoadingTexts.RotateDevice);
        }

        static void Place(RectTransform rt, Vector2 min, Vector2 max)
        {
            rt.anchorMin = min;
            rt.anchorMax = max;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }
    }
}
