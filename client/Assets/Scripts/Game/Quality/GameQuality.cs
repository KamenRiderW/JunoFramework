using System;
using System.Text;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace JunoFramework.Game.Quality
{
    /// <summary>画质档换了（玩家选、开发者面板切、启动时套用）。GameQuality 在主线程立即发布，这时 GameQuality.Tier 已经是新的。</summary>
    public sealed class QualityChangedEvent
    {
        public QualityChangedEvent(int tier, string tierName)
        {
            Tier = tier;
            TierName = tierName;
        }

        public int Tier { get; }
        public string TierName { get; }
    }

    /// <summary>现在的档是怎么来的。</summary>
    public enum QualitySource
    {
        /// <summary>设置资源里的默认档（玩家没选过）。</summary>
        Default,

        /// <summary>玩家选的（存在 PlayerPrefs 里）。</summary>
        Player,

        /// <summary>开发者面板、测试临时切的（不保存）。</summary>
        Dev,
    }

    /// <summary>
    /// 画质的统一入口：换画质档、按档降低 3D 画面的渲染比例都经它，记住玩家选的档。
    /// **业务代码不直接切 Quality 等级、换渲染管线、写 renderScale**（代码规矩第 12 条），都通过这里；
    /// 运行时每帧核对，Quality 等级被绕过入口改掉时打 [Quality] 错误日志并改回。
    /// - **档位** = Quality 设置里的等级（从低到高，每级一套 URP 资源：HDR、阴影、光源、后处理、SSAO……），设置资源 GameQualitySettings 里每级一项
    ///   （3D 渲染比例、像素上限）。默认档所有平台一样（设置资源里写，现在是高档），不按硬件参数猜；玩家选过就用玩家选的（PlayerPrefs，SetTier 保存，
    ///   UseDefaultTier 回到默认档）。换档后 GameTime 马上重新设帧率和垂直同步（Quality 等级自带垂直同步），再在 EventBus.Global 上发 QualityChangedEvent。
    /// - **渲染分辨率**：只降 3D 主相机（UiManager.SceneCamera；没有 UI 系统时是 Camera.main）——每次它开始画之前把当前 URP 资源的 renderScale
    ///   设成算好的比例，画完马上改回，资源文件里的值不变（Editor 里也不会写进文件）。界面相机、Loading 相机、两边填充的相机自己的比例不改：
    ///   单独画时是原分辨率；界面相机叠在主相机上时（UiManager.UsesSeparateCamera 为 false：竖屏模式，或者平台上界面相机不能直接画到屏幕）
    ///   画在主相机降过的画面上，界面跟着一起降，所以这时比例不低于叠加时的下限。比例 = 档位的比例，3D 画面超过像素上限时再降（不低于保底比例）。
    ///   见 PlanRenderScale。
    /// 第一个场景加载前挂上渲染回调；Bootstrap 应用 SystemSettings 后调 Initialize 套用存档或默认档（之前用 Player Settings 里平台的默认等级）。
    /// 开发者面板的 "Quality" 按钮显示 Describe()。仅限主线程。
    /// </summary>
    public static class GameQuality
    {
        /// <summary>玩家选的档存在这个 PlayerPrefs key 里（档位名字）。</summary>
        public const string PrefsKey = "JunoFramework.Quality.Tier";

        /// <summary>URP 把和 1 相差不到这么多的比例当成 1（UniversalRenderPipeline 里的 kRenderScaleThreshold）。</summary>
        const float UrpFullScaleThreshold = 0.05f;

        static GameQualitySettings _defaults;
        static string[] _names; // Play 里缓存 QualitySettings.names（每次调都新建数组；3D 主相机每帧开画都要用）
        static int _tier = -1;
        static bool _initialized;
        static bool _reportedMismatch;

        // 正在画的 3D 主相机改过的资源和原来的值（画完改回）
        static UniversalRenderPipelineAsset _scaledAsset;
        static float _restoreScale;
        static Camera _scaledCamera;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static float? _devRenderScale;
#endif

        /// <summary>现在用的设置：SystemSettings 引用的资源；没有时是一份默认值。</summary>
        public static GameQualitySettings Settings
        {
            get
            {
                var settings = SystemSettings.Current.Quality;
                if (settings != null) return settings;
                if (_defaults == null)
                {
                    _defaults = ScriptableObject.CreateInstance<GameQualitySettings>();
                    _defaults.name = "GameQuality (defaults)";
                    _defaults.hideFlags = HideFlags.HideAndDontSave;
                }
                return _defaults;
            }
        }

        /// <summary>Quality 等级的名字。Play 里缓存（运行时不会变；QualitySettings.names 每次都新建数组），编辑模式下每次现取。</summary>
        static string[] Names => Application.isPlaying ? _names ??= QualitySettings.names : QualitySettings.names;

        /// <summary>有几档（Quality 设置里的等级数）。</summary>
        public static int TierCount => Names.Length;

        /// <summary>现在的档（Quality 等级的序号，从低到高）。Initialize 之前是 Unity 现在的等级。</summary>
        public static int Tier => _tier >= 0 ? _tier : QualitySettings.GetQualityLevel();

        /// <summary>现在的档的名字。</summary>
        public static string TierName => NameOf(Tier);

        /// <summary>现在的档是怎么来的。</summary>
        public static QualitySource Source { get; private set; }

        /// <summary>档位的名字（Quality 等级的名字）；序号不对时是 "?"。</summary>
        public static string NameOf(int tier)
        {
            var names = Names;
            return tier >= 0 && tier < names.Length ? names[tier] : "?";
        }

        /// <summary>按名字找档位的序号（大小写要一样），没有时 -1。</summary>
        public static int IndexOf(string name) => string.IsNullOrEmpty(name) ? -1 : Array.IndexOf(Names, name);

        /// <summary>默认档（设置资源里写的；名字找不到时是最高的一档）。</summary>
        public static int DefaultTier
        {
            get
            {
                int index = IndexOf(Settings.DefaultTier);
                return index >= 0 ? index : TierCount - 1;
            }
        }

        /// <summary>玩家选过档（存档里有）。</summary>
        public static bool HasPlayerChoice => PlayerPrefs.HasKey(PrefsKey);

        /// <summary>设置资源里这一档的设置（按名字对；对不上时按序号；都没有时 null）。</summary>
        public static GameQualitySettings.Tier TierSettings(int tier)
        {
            var tiers = Settings.Tiers;
            if (tiers == null) return null;
            string name = NameOf(tier);
            foreach (var t in tiers)
                if (t != null && t.Name == name) return t;
            return tier >= 0 && tier < tiers.Length ? tiers[tier] : null;
        }

        /// <summary>玩家选档（设置界面调）：马上换，存进 PlayerPrefs，下次启动沿用。</summary>
        public static void SetTier(int tier)
        {
            CheckTier(tier);
            PlayerPrefs.SetString(PrefsKey, NameOf(tier));
            PlayerPrefs.Save();
            Apply(tier, QualitySource.Player);
        }

        /// <summary>按名字选档（同 SetTier(int)）。</summary>
        public static void SetTier(string name)
        {
            int index = IndexOf(name);
            if (index < 0) throw new ArgumentException($"No quality tier named '{name}' ({string.Join(", ", Names)}).", nameof(name));
            SetTier(index);
        }

        /// <summary>回到默认档（清掉玩家的选择）。</summary>
        public static void UseDefaultTier()
        {
            if (HasPlayerChoice)
            {
                PlayerPrefs.DeleteKey(PrefsKey);
                PlayerPrefs.Save();
            }
            Apply(DefaultTier, QualitySource.Default);
        }

        static void CheckTier(int tier)
        {
            if (tier < 0 || tier >= TierCount) throw new ArgumentOutOfRangeException(nameof(tier), $"Quality tier must be 0–{TierCount - 1}.");
        }

        // ---- 渲染分辨率 ----

        /// <summary>
        /// 3D 主相机的渲染比例（纯函数，测试也用它核对）：档位的比例；3D 画面（pixels 个像素）超过像素上限时按面积再降，但不低于保底比例
        /// （档位的比例本来就更低时不往上提）；界面跟着一起降时（uiShares）不低于叠加时的下限。结果在 0.1–1 之间；
        /// 和 1 相差不到 0.05 时直接取 1（URP 本来就按 1 画，这样显示的就是实际画的）。
        /// </summary>
        public static float PlanRenderScale(float tierScale, float maxMegapixels, long pixels, float minScale, bool uiShares, float minSharedScale)
        {
            float scale = Mathf.Clamp(tierScale, 0.1f, 1f);
            if (maxMegapixels > 0f && pixels > 0)
            {
                float cap = Mathf.Sqrt(maxMegapixels * 1e6f / pixels);
                if (cap < scale) scale = Mathf.Max(cap, Mathf.Min(minScale, scale));
            }
            if (uiShares) scale = Mathf.Max(scale, minSharedScale);
            scale = Mathf.Clamp(scale, 0.1f, 1f);
            return 1f - scale < UrpFullScaleThreshold ? 1f : scale;
        }

        /// <summary>界面相机叠在主相机上、跟着 3D 一起降（没有 UI 系统时也按 true 算）。</summary>
        public static bool UiSharesResolution => UiManager.Instance == null || !UiManager.Instance.UsesSeparateCamera;

        /// <summary>降分辨率的相机：当前场景的主相机（没有 UI 系统时是 Camera.main）。</summary>
        public static Camera SceneCamera => UiManager.Instance != null ? UiManager.Instance.SceneCamera : Camera.main;

        /// <summary>按现在的档、屏幕和界面相机的结构，这台相机（3D 主相机）该用的渲染比例。</summary>
        public static float RenderScaleFor(Camera camera)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (_devRenderScale.HasValue) return _devRenderScale.Value;
#endif
            var settings = Settings;
            var tier = TierSettings(Tier);
            long pixels = camera != null ? (long)camera.pixelWidth * camera.pixelHeight : 0;
            return PlanRenderScale(tier != null ? tier.RenderScale : 1f, tier != null ? tier.MaxMegapixels : 0f, pixels,
                settings.MinRenderScale, UiSharesResolution, settings.MinSharedRenderScale);
        }

        /// <summary>最近一次给 3D 主相机设的渲染比例、那是第几帧、哪台相机（测试、开发者面板看）。</summary>
        public static float LastRenderScale { get; private set; } = 1f;

        public static int LastScaledFrame { get; private set; } = -1;
        public static Camera LastScaledCamera { get; private set; }

        static void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            RestoreScale(); // 上一台出错没走到画完的回调时，先改回
            if (!Application.isPlaying || camera.cameraType != CameraType.Game || camera != SceneCamera) return;
            var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (asset == null) return;
            float scale = RenderScaleFor(camera);
            _scaledAsset = asset;
            _restoreScale = asset.renderScale;
            _scaledCamera = camera;
            asset.renderScale = scale;
            LastRenderScale = scale;
            LastScaledFrame = Time.frameCount;
            LastScaledCamera = camera;
        }

        static void OnEndCamera(ScriptableRenderContext context, Camera camera)
        {
            if (camera == _scaledCamera) RestoreScale();
        }

        static void RestoreScale()
        {
            if (_scaledAsset == null) return;
            _scaledAsset.renderScale = _restoreScale;
            _scaledAsset = null;
            _scaledCamera = null;
        }

        // ---- 开发者面板、测试 ----

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>开发者面板、测试切档：马上换，不保存（玩家的存档不动）。</summary>
        public static void DevSetTier(int tier)
        {
            CheckTier(tier);
            Apply(tier, QualitySource.Dev);
        }

        /// <summary>开发者面板临时指定 3D 主相机的渲染比例（null = 按档位算；不受保底、下限限制），不保存。</summary>
        public static void DevSetRenderScale(float? scale) => _devRenderScale = scale.HasValue ? Mathf.Clamp(scale.Value, 0.1f, 1f) : (float?)null;

        public static float? DevRenderScale => _devRenderScale;

        const string SsaoFeatureTypeName = "ScreenSpaceAmbientOcclusion"; // URP 的 SSAO 渲染器效果（类是 internal 的，按名字认）
        static readonly System.Collections.Generic.Dictionary<ScriptableRendererFeature, bool> DevSsaoOriginal =
            new System.Collections.Generic.Dictionary<ScriptableRendererFeature, bool>();
        static bool? _devSsao;
        static bool _devSsaoRestoreHooked;
        static bool _devSsaoStrippedWarned;

        /// <summary>
        /// 开发者面板临时关掉 / 打开 SSAO（在手机上量 SSAO 的耗时用）：改已加载的各档渲染器上 SSAO 效果的开关，不保存；
        /// null = 改回渲染器资源里原来的样子。退出时自动改回（Editor 里退出 Play 不会还原资源的改动，不改回会跟着项目一起存下来）。
        /// 包里要看到效果，出包时得有一档的渲染器开着 SSAO（见 DevSsaoInPackage）；都关着时打开会打一条警告。
        /// </summary>
        public static void DevSetSsao(bool? enabled)
        {
            if (!_devSsaoRestoreHooked)
            {
                _devSsaoRestoreHooked = true;
                Application.quitting += () => DevSetSsao(null);
            }
            bool anyOriginallyOn = false;
            foreach (var feature in Resources.FindObjectsOfTypeAll<ScriptableRendererFeature>())
            {
                if (feature == null || feature.GetType().Name != SsaoFeatureTypeName) continue;
                if (!DevSsaoOriginal.ContainsKey(feature)) DevSsaoOriginal[feature] = feature.isActive;
                if (DevSsaoOriginal[feature]) anyOriginallyOn = true;
                feature.SetActive(enabled ?? DevSsaoOriginal[feature]);
            }
            DevSsaoInPackage = Application.isEditor || anyOriginallyOn;
            if (enabled == true && !DevSsaoInPackage && !_devSsaoStrippedWarned)
            {
                _devSsaoStrippedWarned = true;
                GameLog.Warn("[Quality] Dev SSAO on: no quality tier had SSAO enabled when this package was built, so URP has probably stripped the shader " +
                             "variants that apply it. The SSAO pass runs (its cost shows) but the picture does not change. Enable SSAO on a tier's renderer before building to see it.");
            }
            _devSsao = enabled;
            if (enabled == null) DevSsaoOriginal.Clear();
        }

        /// <summary>开发者面板临时指定的 SSAO 开关（null = 按渲染器资源里的设置）。</summary>
        public static bool? DevSsao => _devSsao;

        /// <summary>
        /// 包里大概有没有应用 SSAO 的着色器变体：URP 出包时裁掉没开着的效果用的变体（Strip Unused Variants），所以出包时要有一档的渲染器开着 SSAO；
        /// 按已加载的渲染器原来的开关推断。Editor 里不裁，总是 true；调过 DevSetSsao 以后才准（之前是 true）。
        /// </summary>
        public static bool DevSsaoInPackage { get; private set; } = true;
#endif

        /// <summary>开发者面板显示的说明。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Quality: {TierName} ({Tier + 1}/{TierCount}, {Source}); default {NameOf(DefaultTier)}; saved {(HasPlayerChoice ? "'" + PlayerPrefs.GetString(PrefsKey) + "'" : "none")}");
            sb.AppendLine($"  tiers: {string.Join(", ", Names)}; pipeline {(GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.name : "none")}");
            var tier = TierSettings(Tier);
            var settings = Settings;
            var camera = SceneCamera;
            string planned = camera != null ? RenderScaleFor(camera).ToString("F2") : "-";
            sb.AppendLine($"  render scale: {planned} for {(camera != null ? $"'{camera.name}' ({camera.pixelWidth}x{camera.pixelHeight})" : "no scene camera")}; " +
                          $"tier {(tier != null ? tier.RenderScale.ToString("F2") : "-")}, cap {(tier != null && tier.MaxMegapixels > 0f ? tier.MaxMegapixels.ToString("F1") + " MP" : "none")}, " +
                          $"floor {settings.MinRenderScale:F2}, shared floor {settings.MinSharedRenderScale:F2} ({(UiSharesResolution ? "UI shares it" : "UI at full resolution")})");
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (_devRenderScale.HasValue) sb.AppendLine($"  dev render scale: {_devRenderScale.Value:F2}");
            if (_devSsao.HasValue) sb.AppendLine($"  dev SSAO: {(_devSsao.Value ? "on" : "off")} (all tiers, not saved)");
#endif
            sb.AppendLine($"  last scaled: {LastRenderScale:F2} at frame {LastScaledFrame}{(LastScaledCamera != null ? " on '" + LastScaledCamera.name + "'" : "")}");
            var ui = UiManager.Instance;
            if (ui != null)
                sb.AppendLine($"  UI camera: {(ui.UsesSeparateCamera ? "separate base camera (draws straight to the screen)" : "overlay on " + (ui.AttachedCamera != null ? "'" + ui.AttachedCamera.name + "'" : "nothing") + " (" + UiManager.SeparateCameraBlocker + ")")}");
            return sb.ToString().TrimEnd();
        }

        // ---- 内部 ----

        /// <summary>
        /// Bootstrap 应用 SystemSettings 之后调（只在第一次启动）：套用玩家选的档，没选过用默认档。存档里的档不存在了（改过档名）打一次警告、
        /// 删掉这个存档（不然每次启动都报，HasPlayerChoice 也一直是 true）。
        /// </summary>
        public static void Initialize()
        {
            if (SystemSettings.Current.Quality == null)
                GameLog.Error("[Quality] SystemSettings has no GameQuality settings; using the default values. Assign Assets/Data/System/GameQuality.asset in SystemSettings.");
            _names = null;
            CheckSettings();
            string saved = PlayerPrefs.GetString(PrefsKey, "");
            int index = IndexOf(saved);
            if (saved.Length > 0 && index < 0)
            {
                GameLog.Warn($"[Quality] The saved quality tier '{saved}' does not exist any more ({string.Join(", ", Names)}); using the default tier {NameOf(DefaultTier)} " +
                             "and forgetting the saved one.");
                PlayerPrefs.DeleteKey(PrefsKey);
                PlayerPrefs.Save();
            }
            Apply(index >= 0 ? index : DefaultTier, index >= 0 ? QualitySource.Player : QualitySource.Default);
        }

        /// <summary>设置资源和 Quality 设置对不上是本地配置问题（出包前的画质规矩会拦）：打一次错误，按序号继续用。</summary>
        static void CheckSettings()
        {
            if (_reportedMismatch) return;
            var tiers = Settings.Tiers ?? new GameQualitySettings.Tier[0];
            var names = Names;
            bool match = tiers.Length == names.Length;
            for (int i = 0; match && i < names.Length; i++) match = tiers[i] != null && tiers[i].Name == names[i];
            if (match && IndexOf(Settings.DefaultTier) >= 0) return;
            _reportedMismatch = true;
            GameLog.Error($"[Quality] GameQuality settings do not match the Quality levels: tiers [{string.Join(", ", Array.ConvertAll(tiers, t => t != null ? t.Name : "null"))}], " +
                          $"levels [{string.Join(", ", names)}], default '{Settings.DefaultTier}'. Fix Assets/Data/System/GameQuality.asset (JunoFramework/检查/画质规矩).");
        }

        static void Apply(int tier, QualitySource source)
        {
            bool changed = tier != _tier;
            _tier = tier;
            Source = source;
            if (QualitySettings.GetQualityLevel() != tier)
            {
                QualitySettings.SetQualityLevel(tier, true);
                GameTime.ReapplyAfterQualityChange();
            }
            if (changed) EventBus.Global.Publish(new QualityChangedEvent(tier, NameOf(tier)));
        }

        /// <summary>每帧核对（运行器调用）：Quality 等级被绕过入口改掉时打 [Quality] 错误并改回。</summary>
        internal static void Watch()
        {
            if (_tier < 0) return;
            int level = QualitySettings.GetQualityLevel();
            if (level == _tier) return;
            GameLog.Error($"[Quality] The quality level was changed outside GameQuality ({NameOf(level)}, expected {NameOf(_tier)}); restored. Use GameQuality.SetTier instead.");
            QualitySettings.SetQualityLevel(_tier, true);
            GameTime.ReapplyAfterQualityChange();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Unhook();
            _names = null;
            _tier = -1;
            _initialized = false;
            _reportedMismatch = false;
            Source = QualitySource.Default;
            LastRenderScale = 1f;
            LastScaledFrame = -1;
            LastScaledCamera = null;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            _devRenderScale = null;
            _devSsao = null;
            DevSsaoOriginal.Clear();
            _devSsaoRestoreHooked = false;
            _devSsaoStrippedWarned = false;
            DevSsaoInPackage = true;
#endif
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            if (_initialized) return;
            _initialized = true;
            Unhook();
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            RenderPipelineManager.endCameraRendering += OnEndCamera;
            Application.quitting += Unhook; // Editor 里退出 Play 时也会调：之后编辑模式的 Game 视图不再降分辨率

            var go = new GameObject("[GameQuality]");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<GameQualityRunner>();
        }

        static void Unhook()
        {
            RestoreScale();
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            RenderPipelineManager.endCameraRendering -= OnEndCamera;
            Application.quitting -= Unhook;
        }
    }
}
