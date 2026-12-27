using Unity.Cinemachine;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 相机适配：挂在基础相机上，让相机只画在画面区域里，任何宽高比下设计视野都完整显示。
    /// 视口设成 GameScreen 的画面区域，并保证"设计视野"在任何宽高比下都完整显示——
    /// 设计视野是设计宽高比（GameScreen.DesignAspect：竖屏 9:16、横屏 16:9）下的视野；屏幕比它宽就左右多看到一些，比它窄（高）就上下多看到一些。
    ///
    /// - 正交相机：设计视野 = DesignOrthographicSize（设计宽高比下的半高）。
    /// - 透视相机：设计视野 = DesignFieldOfView（设计宽高比下的竖直视角）；实际的水平、竖直视角都不小于设计值。
    /// - **相机上有 CinemachineBrain 时**：Brain 每帧把当前虚拟相机（或几台之间的过渡）的镜头写到相机上之后
    ///   （CinemachineCore.CameraUpdatedEvent），把写进来的视角 / 正交尺寸当作这一帧的设计值再修正——所有虚拟相机和过渡都自动满足
    ///   "设计视野完整显示"，玩法只管虚拟相机镜头的视角（就是设计宽高比下的竖直视角）。没有虚拟相机在用时（Brain 不写镜头）照旧用
    ///   DesignFieldOfView / DesignOrthographicSize；Brain 被关掉时（拍照模式、过场）也马上套回它们。视口一直由这里设。
    /// 每个场景的主相机都要挂（出包前检查）；Loading 相机也挂（视角由 LoadingView 设进 DesignFieldOfView）。
    /// 屏幕、模式、设计值变了的那一帧重新套用；别的代码不要再直接改这个相机的 rect、fieldOfView、orthographicSize（改设计值或虚拟相机的镜头）。
    /// </summary>
    [RequireComponent(typeof(Camera))]
    [DisallowMultipleComponent]
    public sealed class CameraFit : MonoBehaviour
    {
        [Tooltip("透视相机：设计宽高比下的竖直视角（度）。0 = 用相机上原来的值（启用时记下）。")]
        [SerializeField] float _designFieldOfView;

        [Tooltip("正交相机：设计宽高比下的正交尺寸（半高，世界单位）。0 = 用相机上原来的值（启用时记下）。")]
        [SerializeField] float _designOrthographicSize;

        Camera _camera;
        CinemachineBrain _brain;
        int _version = -1;
        float _appliedFov, _appliedSize;
        bool _appliedOrthographic;

        /// <summary>最近一次套用的竖直视角 / 正交尺寸（修正后的，测试看）。</summary>
        public float AppliedFieldOfView => _appliedFov;
        public float AppliedOrthographicSize => _appliedSize;

        /// <summary>最近一次套用时用的是 Brain 写进来的镜头（有虚拟相机在用），不是自己的设计值。</summary>
        public bool UsedBrainLens { get; private set; }

        /// <summary>设计宽高比下的竖直视角（透视相机）。</summary>
        public float DesignFieldOfView
        {
            get => _designFieldOfView;
            set
            {
                _designFieldOfView = value;
                Apply(true);
            }
        }

        /// <summary>设计宽高比下的正交尺寸（正交相机）。</summary>
        public float DesignOrthographicSize
        {
            get => _designOrthographicSize;
            set
            {
                _designOrthographicSize = value;
                Apply(true);
            }
        }

        /// <summary>
        /// 保证设计视野完整显示的竖直视角（纯函数）：aspect 不小于 designAspect 时就是设计值，否则按设计的水平视角反推。
        /// </summary>
        public static float FitFieldOfView(float designFov, float designAspect, float aspect)
        {
            if (aspect <= 0f || designAspect <= 0f || aspect >= designAspect) return designFov;
            float halfHorizontal = Mathf.Atan(Mathf.Tan(designFov * 0.5f * Mathf.Deg2Rad) * designAspect);
            return 2f * Mathf.Atan(Mathf.Tan(halfHorizontal) / aspect) * Mathf.Rad2Deg;
        }

        /// <summary>保证设计视野完整显示的正交尺寸（纯函数）：aspect 不小于 designAspect 时就是设计值，否则按比例放大。</summary>
        public static float FitOrthographicSize(float designSize, float designAspect, float aspect) =>
            aspect <= 0f || designAspect <= 0f || aspect >= designAspect ? designSize : designSize * designAspect / aspect;

        void Reset()
        {
            var c = GetComponent<Camera>();
            _designFieldOfView = c.fieldOfView;
            _designOrthographicSize = c.orthographicSize;
        }

        void Awake()
        {
            _camera = GetComponent<Camera>();
            _brain = GetComponent<CinemachineBrain>();
            // 运行时补加的（UiManager.AdoptScene）、没填设计值的：用相机上原来的值。
            if (_designFieldOfView <= 0f) _designFieldOfView = _camera.fieldOfView;
            if (_designOrthographicSize <= 0f) _designOrthographicSize = _camera.orthographicSize;
        }

        void OnEnable()
        {
            CinemachineCore.CameraUpdatedEvent.AddListener(OnBrainUpdated);
            Apply(true);
        }

        void OnDisable() => CinemachineCore.CameraUpdatedEvent.RemoveListener(OnBrainUpdated);

        // 有 Brain 时在它的事件里套用（它每帧都写镜头）；没有时自己每帧看要不要重新套用。
        // Brain 刚被关掉（拍照模式、过场）时相机上还是它最后写的、修正过的镜头，"没变"的判断看不出来：上一次用的是 Brain 的镜头就强制套回自己的设计值。
        void LateUpdate()
        {
            if (_brain == null || !_brain.isActiveAndEnabled) Apply(UsedBrainLens);
        }

        void OnBrainUpdated(CinemachineBrain brain)
        {
            if (brain == null || brain.OutputCamera != _camera) return; // 别的相机上的 Brain
            _brain = brain; // 运行时才加上的 Brain 也认
            var state = brain.State;
            if ((state.BlendHint & CameraState.BlendHints.NoLens) != 0)
            {
                Apply(UsedBrainLens); // 刚从虚拟相机切回自己的设计值：重新套一次
                return;
            }
            Fit(state.Lens.FieldOfView, state.Lens.OrthographicSize, true); // Brain 这一帧刚写过镜头，每次都要套
        }

        /// <summary>按现在的屏幕套用自己的设计值（force：不管有没有变化）。</summary>
        public void Apply(bool force)
        {
            if (_camera == null) _camera = GetComponent<Camera>();
            if (!force && _version == GameScreen.Version && _appliedOrthographic == _camera.orthographic &&
                (_camera.orthographic ? _camera.orthographicSize == _appliedSize : _camera.fieldOfView == _appliedFov)) return;
            Fit(_designFieldOfView, _designOrthographicSize, false);
        }

        void Fit(float designFov, float designSize, bool fromBrain)
        {
            if (_camera == null) _camera = GetComponent<Camera>();
            UsedBrainLens = fromBrain;
            _version = GameScreen.Version;
            var rect = GameScreen.ViewportRect;
            if (_camera.rect != rect) _camera.rect = rect;
            var content = GameScreen.ContentRect;
            float aspect = content.height > 0f ? content.width / content.height : _camera.aspect;
            _appliedOrthographic = _camera.orthographic;
            if (_camera.orthographic)
            {
                _appliedSize = FitOrthographicSize(designSize, GameScreen.DesignAspect, aspect);
                _camera.orthographicSize = _appliedSize;
            }
            else
            {
                _appliedFov = FitFieldOfView(designFov, GameScreen.DesignAspect, aspect);
                _camera.fieldOfView = _appliedFov;
            }
        }
    }
}
