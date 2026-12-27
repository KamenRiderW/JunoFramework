using System.Collections.Generic;
#if UNITY_EDITOR
using System;
using System.Reflection;
#endif
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Quality;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 系统设置：启动检查、下载、帧率、屏幕、声音、语言、网络这些系统策略值放在一个资源里，改值不用改代码。
    /// 把写死的值挪进资源。有这些：启动时 catalog 检查的时限和重试、下载重试、用手机流量时询问的阈值、
    /// "全部下载"的分批、默认帧率、屏幕模式（第 11 项）、拖动阈值（第 12 项）、声音（第 15 项）、语言（第 17 项）、网络、画质分档的设置（第 19 项，单独的资源）。资源在 Assets/Data/System/SystemSettings.asset，由 Boot 场景里的 Bootstrap 引用——随安装包，
    /// 启动时 catalog 检查之前就要用，所以不能热更；改了要发新安装包，但不用改代码。字段的初始值只是新建资源时的默认值，实际用的是资源里的值。
    /// Bootstrap 第一次启动时 Apply；各服务的默认值从 Current 取（没 Apply 过时是一份默认值，比如测试里单独建的对象）。
    /// </summary>
    [CreateAssetMenu(menuName = "JunoFramework/System Settings", fileName = "SystemSettings")]
    public sealed class SystemSettings : ScriptableObject
    {
        [Header("启动时的检查（catalog、版本要求）")]
        [Tooltip("检查总共最多等多久（秒，含自动重试）。到时间还没检查完，用本机的 catalog 继续（离线）。强更检查的版本要求文件同时取、同样最多等这么久，" +
                 "到时间没取到就不管它；服务器说\"需要更新\"时再查一次也用它。")]
        [SerializeField] float _catalogTimeBudgetSeconds = 5f;

        [Tooltip("检查失败后自动重试的间隔（秒），个数就是自动重试的次数（版本要求文件也用它）。")]
        [SerializeField] float[] _catalogRetryDelays = { 1f, 2f };

        [Header("下载")]
        [Tooltip("下载遇到网络问题后自动重试的间隔（秒），个数就是自动重试的次数。进场景前的下载阶段和\"全部下载\"共用。")]
        [SerializeField] float[] _downloadRetryDelays = { 2f, 5f };

        [Tooltip("用手机流量时，进场景前一次要下载达到多少 MB 先问玩家（\"全部下载\"不管大小都问）。")]
        [SerializeField] float _mobileDataAskMb = 50f;

        [Tooltip("\"全部下载\"每批最多几个包：切到手机流量时，在一批下完后暂停。")]
        [Min(1)] [SerializeField] int _fullDownloadBatchBundles = 8;

        [Tooltip("\"全部下载\"每批最多多少 MB。")]
        [SerializeField] float _fullDownloadBatchMb = 8f;

        [Tooltip("\"全部下载\"时每隔多久看一次是不是切到了手机流量（秒）。")]
        [SerializeField] float _mobileDataCheckSeconds = 0.5f;

        [Tooltip("更新 catalog 后清理旧缓存前，最多等下载缓存准备好多久（秒）。")]
        [SerializeField] float _cacheReadyTimeoutSeconds = 5f;

        [Header("帧率")]
        [Tooltip("默认帧率（GameTime 的设置值，所有平台统一）。")]
        [Min(1)] [SerializeField] int _defaultFrameRate = 60;

        [Header("屏幕")]
        [Tooltip("屏幕模式。横屏：设计区 1280×720，所有设备锁横屏、铺满。竖屏：设计区 720×1280，手机锁竖屏、铺满；非手机（平板等）锁横屏，" +
                 "中间显示竖条、两边填充。Player Settings 的方向设置要和它一致（出包前检查；菜单 JunoFramework/出包/屏幕方向套用到 Player Settings）。")]
        [SerializeField] ScreenMode _screenMode = ScreenMode.Portrait;

        [Tooltip("竖屏模式下，屏幕长边 / 短边小于这个值的设备算非手机（4:3 的 iPad、3:2 的 Surface、16:10 的平板、折叠屏展开），锁横屏、显示中间竖条。")]
        [SerializeField] float _nonPhoneAspectBelow = 1.7f;

        [Tooltip("竖屏模式下画面区域最宽的宽高比（宽:高）。显示区域比它宽时，居中显示这个比例的竖条、两边填充；不比它宽（竖着拿的手机）时铺满。")]
        [SerializeField] Vector2 _portraitMaxAspect = new Vector2(9f, 16f);

        [Tooltip("Windows 包窗口模式可选的窗口大小（横屏模式），只列出放得进显示器的。")]
        [SerializeField] Vector2Int[] _landscapeWindowSizes = { new Vector2Int(1280, 720), new Vector2Int(1600, 900), new Vector2Int(1920, 1080), new Vector2Int(2560, 1440) };

        [Tooltip("Windows 包窗口模式可选的窗口大小（竖屏模式），只列出放得进显示器的。")]
        [SerializeField] Vector2Int[] _portraitWindowSizes = { new Vector2Int(450, 800), new Vector2Int(540, 960), new Vector2Int(720, 1280), new Vector2Int(900, 1600) };

        [Tooltip("窗口大小要比显示器的高度至少小这么多像素才列出来（窗口标题栏和任务栏）。")]
        [SerializeField] int _windowHeightMargin = 80;

        [Header("画质")]
        [Tooltip("画质分档的设置（Assets/Data/System/GameQuality.asset：默认档、每档的 3D 渲染比例和像素上限）。没配时用一份默认值并打错误日志。")]
        [SerializeField] GameQualitySettings _quality;

        [Header("输入")]
        [Tooltip("手指（鼠标）按下后移动超过多少毫米才算拖动，按屏幕 DPI 换成像素。太小时点格子、按钮容易被当成拖动（滚动列表里的点击被取消）；" +
                 "拿不到 DPI 时用 Unity 的默认值（10 像素）。")]
        [SerializeField] float _dragThresholdMillimeters = 2f;

        [Header("界面")]
        [Tooltip("打开窗口要等（加载、下载）超过多少秒（真实时间），过渡挡板上显示一个转圈。等的这段时间窗口和下面的界面都点不了，返回键取消这一次打开。" +
                 "也用作慢打开诊断日志（[UI] Slow open）的阈值：一次打开从入口到结束超过这个秒数就记一条 Warn；0 或负数 = 每次打开都记。")]
        [Min(0f)] [SerializeField] float _uiOpeningIndicatorDelaySeconds = 0.5f;

        [Header("声音")]
        [Tooltip("音乐音量的默认值（0–1）：玩家没调过时用它。玩家调过的存在玩家存档里。")]
        [Range(0f, 1f)] [SerializeField] float _defaultMusicVolume = 0.8f;

        [Tooltip("音效音量的默认值（0–1，界面音效、玩法音效和环境声共用）。")]
        [Range(0f, 1f)] [SerializeField] float _defaultSoundVolume = 1f;

        [Tooltip("界面音效（2D）同时最多几个声音源（按需建）。都在用时停掉最早开始的那个。" +
                 "四类声音源加音乐的 2 条轨，总数最好不超过项目设置 Audio 里的 Real Voices（Unity 同时真正发声的上限，32）。")]
        [Min(1)] [SerializeField] int _uiVoices = 6;

        [Tooltip("玩法音效（3D，一次性）同时最多几个声音源。都在用时停掉最不响的那个；新的比在放的都轻就不放。")]
        [Min(1)] [SerializeField] int _sfxVoices = 16;

        [Tooltip("循环的玩法音效（3D）同时最多响几个。再多时只让最响的几个出声，其余静着（不占声音源），靠近了自己接上。")]
        [Min(1)] [SerializeField] int _loopVoices = 6;

        [Tooltip("环境声（2D 立体声循环）同时最多响几个。再多时只让最响的几个出声，一样响时先开的出声。")]
        [Min(1)] [SerializeField] int _ambienceVoices = 2;

        [Tooltip("循环音、环境声在\"出声 / 静着\"之间切换和停掉时的淡入淡出时长（秒；SoundLoop.Stop 不给时长时也用它）。")]
        [Min(0f)] [SerializeField] float _loopFadeSeconds = 0.2f;

        [Tooltip("正在出声的循环音要被比它响多少（比例）的才换掉，免得站在两个声源中间时来回切。0.2 = 响 20%。")]
        [Min(0f)] [SerializeField] float _loopSwitchMargin = 0.2f;

        [Tooltip("换音乐时默认的交叉淡入淡出时长（秒）。")]
        [SerializeField] float _musicFadeSeconds = 1f;

        [Tooltip("离开场景时，场景自己的音乐淡出的时长（秒）。场景的音乐随场景卸载，要在新场景加载前淡完。")]
        [SerializeField] float _sceneMusicFadeOutSeconds = 0.3f;

        [Header("语言")]
        [Tooltip("上线的语言：文本表（Tables/Datas/Text.xlsx）的列名。转换表格和出包前查：这些列每一行都不能空。加一种语言要发新版本（文本表的结构、字体都会变）。")]
        [SerializeField] string[] _languages = { "zh", "en" };

        [Tooltip("后备语言（要在上线的语言里）：当前语言的某条文字是空的时用它；系统语言不在下面的对照表里时，第一次启动也用它。")]
        [SerializeField] string _fallbackLanguage = "en";

        [Tooltip("第一次启动时按系统语言选语言（玩家自己选过的存在玩家存档里，以玩家选的为准）。没列出的系统语言用后备语言。")]
        [SerializeField] SystemLanguageChoice[] _systemLanguages =
        {
            new SystemLanguageChoice(SystemLanguage.ChineseSimplified, "zh"),
            new SystemLanguageChoice(SystemLanguage.ChineseTraditional, "zh"),
            new SystemLanguageChoice(SystemLanguage.Chinese, "zh"),
        };

        [Header("网络")]
        [Tooltip("游戏服务器的地址（ws:// 或 wss://；网页是 https 时浏览器只允许 wss）。开发包可以用命令行参数 -gameServer=<地址> 或 WebGL 网址参数 ?gameServer=<地址> 换掉。" +
                 "出正式包时不能是本机地址（本地测试正式包除外）。")]
        [SerializeField] string _serverUrl = "ws://127.0.0.1:59339/ws";

        [Tooltip("开连接 + 握手最多等多少秒。")]
        [SerializeField] float _connectTimeoutSeconds = 10f;

        [Tooltip("连着时多少秒发一次心跳。")]
        [SerializeField] float _heartbeatIntervalSeconds = 10f;

        [Tooltip("多少秒没收到服务器的任何消息算断线（服务器那边是 30 秒）。")]
        [SerializeField] float _heartbeatTimeoutSeconds = 20f;

        [Tooltip("一个请求发出去多少秒还没回算断线（重连后用同一个编号重发）。")]
        [SerializeField] float _requestTimeoutSeconds = 10f;

        [Tooltip("断线后第一次马上重连；之后每次失败按这些间隔（秒）再试，用完后一直用最后一个。")]
        [SerializeField] float[] _reconnectDelays = { 1f, 2f, 4f, 8f };

        [Tooltip("从断线开始多少秒还没连上就放弃（让玩家选重试或回登录界面）。最少 1 秒：业务服务先 Send 拿到编号再登记在等的请求，" +
                 "Send 里不能同步就放弃、回出失败。")]
        [Min(1f)] [SerializeField] float _reconnectGiveUpSeconds = 30f;

        [Tooltip("回到前台时马上发一次心跳，多少秒没回就当断线。")]
        [SerializeField] float _resumeCheckSeconds = 3f;

        [Tooltip("点登录后最多等多少秒（含连接服务器的时间），超过算登录超时。")]
        [SerializeField] float _loginTimeoutSeconds = 15f;

        [Tooltip("断线后重连多少秒还没连上，才显示挡住操作的\"正在重新连接…\"（短暂的断线不打扰玩家）。")]
        [SerializeField] float _reconnectOverlayDelaySeconds = 1f;

        [Header("登录 SDK")]
        [Tooltip("本项目自己的 SDK 的账号服务器地址（安卓、iOS 上的原生 SDK 用；http:// 或 https://）。开发包可以用命令行参数 -sdkServer=<地址> 换掉。" +
                 "出安卓、iOS 正式包时要是 https:// 且不是本机（本地测试正式包除外）。")]
        [SerializeField] string _sdkServerUrl = "http://127.0.0.1:59339/sdk";

        [Tooltip("只走网络、不弹界面的 SDK 调用（初始化、自动登录、登出、上报角色信息）最多等多少秒。")]
        [SerializeField] float _sdkTimeoutSeconds = 10f;

        [Tooltip("上报给登录 SDK 的区服编号（现在只有一台服务器，以后分区分服时换成登录时选的服）。")]
        [SerializeField] string _sdkServerId = "1";

        [Tooltip("上报给登录 SDK 的区服名字（同上）。")]
        [SerializeField] string _sdkServerName = "JunoFramework";

        const float BytesPerMb = 1024f * 1024f;

        // 致命值的回退只报一次：属性可能每帧被读，不能每次都打错误日志。
        [System.NonSerialized] bool _warnedFullDownloadBatchBundles;
        [System.NonSerialized] bool _warnedDefaultFrameRate;

        public float CatalogTimeBudgetSeconds => _catalogTimeBudgetSeconds;
        public IReadOnlyList<float> CatalogRetryDelays => _catalogRetryDelays;
        public IReadOnlyList<float> DownloadRetryDelays => _downloadRetryDelays;
        public long MobileDataAskBytes => (long)(_mobileDataAskMb * BytesPerMb);
        /// <summary>每批最多几个包。小于 1 时按 1 用并打一次 [Settings] 错误（出包前的 SystemSettingsCheck 会拦）。</summary>
        public int FullDownloadBatchBundles
        {
            get
            {
                if (_fullDownloadBatchBundles >= 1) return _fullDownloadBatchBundles;
                if (!_warnedFullDownloadBatchBundles)
                {
                    _warnedFullDownloadBatchBundles = true;
                    GameLog.Error($"[Settings] FullDownloadBatchBundles is {_fullDownloadBatchBundles}; it must be at least 1. Using 1. " +
                                  "Fix the SystemSettings asset (the pre-build SystemSettingsCheck reports this).");
                }
                return 1;
            }
        }
        public long FullDownloadBatchBytes => (long)(_fullDownloadBatchMb * BytesPerMb);
        public float MobileDataCheckSeconds => _mobileDataCheckSeconds;
        public float CacheReadyTimeoutSeconds => _cacheReadyTimeoutSeconds;
        /// <summary>默认帧率。小于 1 时按 1 用并打一次 [Settings] 错误（出包前的 SystemSettingsCheck 会拦）。</summary>
        public int DefaultFrameRate
        {
            get
            {
                if (_defaultFrameRate >= 1) return _defaultFrameRate;
                if (!_warnedDefaultFrameRate)
                {
                    _warnedDefaultFrameRate = true;
                    GameLog.Error($"[Settings] DefaultFrameRate is {_defaultFrameRate}; it must be at least 1. Using 1. " +
                                  "Fix the SystemSettings asset (the pre-build SystemSettingsCheck reports this).");
                }
                return 1;
            }
        }
        public ScreenMode ScreenMode => _screenMode;
        public float NonPhoneAspectBelow => _nonPhoneAspectBelow;

        /// <summary>画质分档的设置（没配时为 null，GameQuality 用默认值）。</summary>
        public GameQualitySettings Quality => _quality;

        /// <summary>竖屏模式下画面区域最宽的宽高比（宽 / 高，例如 9:16 = 0.5625）。</summary>
        public float PortraitMaxAspect => _portraitMaxAspect.y > 0f ? _portraitMaxAspect.x / _portraitMaxAspect.y : 9f / 16f;

        public IReadOnlyList<Vector2Int> WindowSizes(ScreenMode mode) => mode == ScreenMode.Portrait ? _portraitWindowSizes : _landscapeWindowSizes;
        public int WindowHeightMargin => _windowHeightMargin;
        public float DragThresholdMillimeters => _dragThresholdMillimeters;
        public float UiOpeningIndicatorDelaySeconds => _uiOpeningIndicatorDelaySeconds;
        public float DefaultMusicVolume => _defaultMusicVolume;
        public float DefaultSoundVolume => _defaultSoundVolume;
        public int UiVoices => _uiVoices;
        public int SfxVoices => _sfxVoices;
        public int LoopVoices => _loopVoices;
        public int AmbienceVoices => _ambienceVoices;
        public float LoopFadeSeconds => _loopFadeSeconds;
        public float LoopSwitchMargin => _loopSwitchMargin;
        public float MusicFadeSeconds => _musicFadeSeconds;
        public float SceneMusicFadeOutSeconds => _sceneMusicFadeOutSeconds;
        public IReadOnlyList<string> Languages => _languages;
        public string FallbackLanguage => _fallbackLanguage;
        public IReadOnlyList<SystemLanguageChoice> SystemLanguages => _systemLanguages;
        public string ServerUrl => _serverUrl;
        public float ConnectTimeoutSeconds => _connectTimeoutSeconds;
        public float HeartbeatIntervalSeconds => _heartbeatIntervalSeconds;
        public float HeartbeatTimeoutSeconds => _heartbeatTimeoutSeconds;
        public float RequestTimeoutSeconds => _requestTimeoutSeconds;
        public IReadOnlyList<float> ReconnectDelays => _reconnectDelays;
        public float ReconnectGiveUpSeconds => _reconnectGiveUpSeconds;
        public float ResumeCheckSeconds => _resumeCheckSeconds;
        public float LoginTimeoutSeconds => _loginTimeoutSeconds;
        public float ReconnectOverlayDelaySeconds => _reconnectOverlayDelaySeconds;
        public string SdkServerUrl => _sdkServerUrl;
        public float SdkTimeoutSeconds => _sdkTimeoutSeconds;
        public string SdkServerId => _sdkServerId;
        public string SdkServerName => _sdkServerName;

#if UNITY_EDITOR
        /// <summary>
        /// Inspector 提示和出包前检查共用的坏值清单：每个数值、数值数组、向量的每个分量都要有限、不低于下限
        /// （字段上的 [Min] / [Range]；都没写时下限是 0）。只读，不改资产。
        /// </summary>
        public IReadOnlyList<string> ValueProblems()
        {
            var problems = new List<string>();
            foreach (var field in typeof(SystemSettings).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!field.IsDefined(typeof(SerializeField), inherit: false) || !IsNumeric(field.FieldType)) continue;
                object value = field.GetValue(this);
                if (value == null)
                {
                    problems.Add($"{field.Name} 是空的（null），要填上");
                    continue;
                }
                AddProblems(problems, field.Name, field.FieldType, value, MinimumOf(field));
            }
            return problems;
        }

        // Inspector 里的提示：只打警告，不改资产。坏值仍然保存得下来，出包前的 SystemSettingsCheck 会拦下。
        void OnValidate()
        {
            foreach (string problem in ValueProblems())
                GameLog.Warn($"[Settings] {name}：{problem}");
        }

        static float MinimumOf(FieldInfo field)
        {
            var min = field.GetCustomAttribute<MinAttribute>();
            if (min != null) return min.min;
            var range = field.GetCustomAttribute<RangeAttribute>();
            if (range != null) return range.min;
            return 0f;
        }

        static bool IsNumeric(Type type)
        {
            if (type == typeof(float) || type == typeof(int) ||
                type == typeof(Vector2) || type == typeof(Vector2Int) ||
                type == typeof(Vector3) || type == typeof(Vector3Int)) return true;
            return type.IsArray && IsNumeric(type.GetElementType());
        }

        static void AddProblems(List<string> problems, string path, Type type, object value, float min)
        {
            if (type == typeof(float))
            {
                CheckFloat(problems, path, (float)value, min);
            }
            else if (type == typeof(int))
            {
                CheckInt(problems, path, (int)value, min);
            }
            else if (type == typeof(Vector2))
            {
                var v = (Vector2)value;
                CheckFloat(problems, path + ".x", v.x, min);
                CheckFloat(problems, path + ".y", v.y, min);
            }
            else if (type == typeof(Vector2Int))
            {
                var v = (Vector2Int)value;
                CheckInt(problems, path + ".x", v.x, min);
                CheckInt(problems, path + ".y", v.y, min);
            }
            else if (type == typeof(Vector3))
            {
                var v = (Vector3)value;
                CheckFloat(problems, path + ".x", v.x, min);
                CheckFloat(problems, path + ".y", v.y, min);
                CheckFloat(problems, path + ".z", v.z, min);
            }
            else if (type == typeof(Vector3Int))
            {
                var v = (Vector3Int)value;
                CheckInt(problems, path + ".x", v.x, min);
                CheckInt(problems, path + ".y", v.y, min);
                CheckInt(problems, path + ".z", v.z, min);
            }
            else if (type.IsArray)
            {
                var array = (Array)value;
                Type element = type.GetElementType();
                for (int i = 0; i < array.Length; i++)
                    AddProblems(problems, $"{path}[{i}]", element, array.GetValue(i), min);
            }
        }

        static void CheckFloat(List<string> problems, string path, float value, float min)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                problems.Add($"{path} 是 {value}，要是有限数（不能是 NaN 或 Infinity）");
                return;
            }
            if (value < min) problems.Add($"{path} 是 {value}，不能小于 {min}");
        }

        static void CheckInt(List<string> problems, string path, int value, float min)
        {
            if (value < min) problems.Add($"{path} 是 {value}，不能小于 {min}");
        }
#endif

        /// <summary>系统语言对应的语言（对照表里没有时是后备语言）。</summary>
        public string LanguageFor(SystemLanguage system)
        {
            foreach (var choice in _systemLanguages)
                if (choice.System == system && !string.IsNullOrEmpty(choice.Language)) return choice.Language;
            return _fallbackLanguage;
        }

        static SystemSettings _current;
        static SystemSettings _fallback;

        /// <summary>现在用的设置：Bootstrap Apply 过的资源；没有时是一份默认值。</summary>
        public static SystemSettings Current => _current != null ? _current : Fallback;

        /// <summary>Bootstrap 第一次启动时 Apply 过没有（没配资源时 Apply 的是一份默认值）。GameScreen 等它为 true 才按配置锁方向。</summary>
        public static bool IsApplied => _current != null;

        static SystemSettings Fallback
        {
            get
            {
                if (_fallback == null)
                {
                    _fallback = CreateInstance<SystemSettings>();
                    _fallback.name = "SystemSettings (defaults)";
                    _fallback.hideFlags = HideFlags.HideAndDontSave;
                }
                return _fallback;
            }
        }

        /// <summary>Bootstrap 第一次启动时调。没配资源是本地配置问题：打错误日志，用默认值继续。</summary>
        public static void Apply(SystemSettings settings)
        {
            if (settings == null)
            {
                GameLog.Error("[Boot] Bootstrap has no SystemSettings asset; using the default values. Assign Assets/Data/System/SystemSettings.asset in the Boot scene.");
                _current = Fallback; // 用默认值，但也算 Apply 过了：不然 GameScreen 一直不锁方向、Bootstrap 每次回到 Boot 都重做"第一次启动"的事
                return;
            }
            _current = settings;
        }

        // 每次进入 Play 前回到"没 Apply 过"（也兼容关闭 Domain Reload 时静态数据跨 Play 保留）。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => _current = null;
    }

    /// <summary>系统语言 → 语言（文本表的列名）的一条对照。</summary>
    [System.Serializable]
    public struct SystemLanguageChoice
    {
        [SerializeField] SystemLanguage _system;
        [SerializeField] string _language;

        public SystemLanguageChoice(SystemLanguage system, string language)
        {
            _system = system;
            _language = language;
        }

        public SystemLanguage System => _system;
        public string Language => _language;
    }
}
