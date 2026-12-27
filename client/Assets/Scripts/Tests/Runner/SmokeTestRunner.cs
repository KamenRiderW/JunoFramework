using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.UI;
using JunoFramework.Dev;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Generated;
using UnityEngine;

// 游戏/可选 Net 测试程序集要用框架测试的 runner 内部成员（LoginSdkBeforeRun、HasArgument 等），单向引用。
[assembly: InternalsVisibleTo("JunoFramework.Tests.Gameplay")]
[assembly: InternalsVisibleTo("JunoFramework.Tests.Framework.Net")]

namespace JunoFramework.Tests
{
    /// <summary>
    /// 跑全部冒烟测试：一组接一组跑，按每组预期的通过数核对，最后弹出汇总；Unity 里顺带查有没有忘了登记的组。
    /// 在设备上（手机、浏览器，没有 execute_code 可用）跑全部冒烟测试，并自动核对结果。开发者面板上的按钮：
    /// - Run Smoke Tests：等 Boot 进完第一个场景（登录场景；不用登录），切到 SampleScene，等那里的三组自动测试结束，
    ///   再按 Suites 的顺序依次挂上其余各组，按每组预期的 PASS 数、FAIL 数和预期的额外日志条数核对，
    ///   弹出汇总对话框，并打一条 [SmokeTestRunner] SUMMARY 日志。一组超过 SuiteTimeoutSeconds 没结束（卡住了）就停下、报出来。
    ///   日志从启动起就在统计，所以每次启动只能跑一次（SceneFlow 要求从刚进入的 SampleScene 开始），再跑要重启。
    /// - Download Large Test Content：下载 Preload_TestLarge（60 MB 测试资源，要先在 Editor 里用菜单生成并构建），
    ///   用来测大下载量的进度显示和用手机流量时的询问。
    /// 这个程序集只在 Editor 和开发包里编译，正式包里没有这些按钮。Editor 里也可以直接调 Run()，结果看 LastSummary。
    /// </summary>
    public sealed class SmokeTestRunner : MonoBehaviour
    {
        public const string RunLabel = "Run Smoke Tests";
        public const string LargeDownloadLabel = "Download Large Test Content";
        public const string SampleSceneKey = AssetKeys.Test_SampleScene;
        public const string FlowSceneKey = AssetKeys.Test_PreloadFlowTest;

        /// <summary>签到组会拨动整台开发服务器的业务时间，默认跳过；只在专用开发服务器上显式加这个启动参数（网页用同名网址参数）才跑。</summary>
        public const string AllowServerTimeShiftArgument = "-allowServerTimeShift";

        public static bool ServerTimeShiftAllowed => HasArgument(AllowServerTimeShiftArgument);

        /// <summary>默认跳过原因：签到组会拨动整台服务器时间；未显式开启时只算 opt-in 跳过，不计入产品能力 expectedSkip。</summary>
        public const string ServerTimeShiftSkipReason = "server time shift is off by default; run it alone on a dedicated dev server with -allowServerTimeShift (web: ?allowServerTimeShift)";

        // 平台相关常量只在这里定义；各套件预期通过数见各套件提供者（GameplayTestSuites / FrameworkTestSuites 等）与 docs/modules/testing-and-dev-tools.md，文档不复制具体数值。
#if UNITY_EDITOR
        public const int CodePass = 19; // Editor 多一项：随包/热更基准拷贝的方法体一致（BenchCopyHashMatches，读的是源码文件）
#else
        public const int CodePass = 18;
#endif
#if UNITY_WEBGL && !UNITY_EDITOR
        public const int RemoteContentPass = 45; // WebGL 不询问：询问相关的 11 项换成 3 项（见 RemoteContentSmokeTest）
        public const int EventBusPass = 21; // WebGL 没有线程：少了"别的线程 Post"的两项
        public const int FullDownloadPass = 2; // WebGL 不提供全部下载：只检查不提供
        public const int NetPass = 54; // WebGL 走浏览器的 WebSocket：传输层假服务器的 3 项不测（57 - 3；A-2 实测 54，原 53 是漏记的那 1 项）
#else
        public const int RemoteContentPass = 53;
        public const int EventBusPass = 23;
        public const int FullDownloadPass = 25;
        public const int NetPass = 57;
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
        public const int SdkPass = 54; // 安卓开发包上另外直接测原生 SDK（测试钩子）的 11 项（见 SdkSmokeTest）
        public const int InputPass = 59; // 安卓开发包上另外测原生返回键：转发层编进包时走测试钩子，没编进包时（默认）检查它不在（见 InputSmokeTest）
#else
        public const int SdkPass = 43;
        public const int InputPass = 58;
#endif
        /// <summary>
        /// 每组的标签和预期的 PASS 数，来自 <see cref="TestSuiteRegistry"/>：框架和游戏两个 provider 按 ordinal 合并成固定顺序。
        /// 前三组挂在 SampleScene 里、进场景时自己跑；其余按这里的顺序由 Run 依次挂上。
        /// 新加一组：写好测试类（检查和等待用 SmokeTest；类名以 SmokeTest 结尾），在对应程序集的 provider 里登记。
        /// 忘了登记的，Editor 里跑完的汇总报出来（UnregisteredSuites）。
        /// </summary>
        static IReadOnlyList<TestSuiteRegistry.Suite> Suites => TestSuiteRegistry.Suites;

        static IReadOnlyList<TestSuiteRegistry.Extra> Extras => TestSuiteRegistry.Extras;

        /// <summary>清单开头在场景里自动跑的组数。</summary>
        static int SceneSuites => TestSuiteRegistry.SceneSuiteCount;

        /// <summary>
        /// 自检：所有已加载测试程序集里名字以 SmokeTest 结尾的 MonoBehaviour，没在清单登记的（这组从来不跑、也没人发现）。
        /// 只在 Editor 里查：包里没被引用的类可能被裁掉，查不准。
        /// </summary>
        internal static List<string> UnregisteredSuites()
        {
            var known = new HashSet<Type>();
            foreach (var suite in TestSuiteRegistry.AllSuites)
                if (suite.Test != null) known.Add(suite.Test);
            var result = new List<string>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name;
                try
                {
                    name = assembly.GetName().Name;
                }
                catch (Exception)
                {
                    continue;
                }
                if (name == null || !name.StartsWith("JunoFramework.Tests", StringComparison.Ordinal)) continue;
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = Array.FindAll(e.Types, t => t != null);
                }
                catch (Exception)
                {
                    continue;
                }
                foreach (var type in types)
                    if (!type.IsAbstract && typeof(MonoBehaviour).IsAssignableFrom(type) && type.Name.EndsWith("SmokeTest", StringComparison.Ordinal) && !known.Contains(type))
                        result.Add(type.Name);
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        /// <summary>跑整套时当前所处的阶段；前三个和 TestExtraBucket 一一对应，日志按到达时的阶段记进对应的桶。</summary>
        enum RunPhase { PreRun, SceneSuites, Suites, Finished }

        static readonly string[] OkButton = { "OK" };

        /// <summary>冒烟测试用的语言（测试里写的预期文字是英文）。</summary>
        public const string TestLanguage = "en";

        const int MaxUnexpected = 30;

#if UNITY_ANDROID && !UNITY_EDITOR
        /// <summary>Android logcat 单条日志约 2048 B 就截断（实测）。按 UTF-16 计约 1024 个字符：2026-11-11 用 1800 重跑时，每块恰好只出现前 1024 个字符（块尾停在 1024 字符处，后半块丢失）。汇总每条控制在 1000，给 `[SmokeTestRunner] SUMMARY ` 前缀、换行和多字节字符留约 24 个字符余量。</summary>
        const int MaxSummaryLogChunk = 1000;
#else
        /// <summary>WebGL 单条 Debug.Log 的截断上限约 8191 字符（G6-S10）；汇总每条日志留出前缀和换行余量。</summary>
        const int MaxSummaryLogChunk = 8000;
#endif

        // ---- 从启动起统计日志 ----
        static readonly Dictionary<string, int> PassCounts = new Dictionary<string, int>();
        static readonly Dictionary<string, int> FailCounts = new Dictionary<string, int>();
        static readonly HashSet<string> Done = new HashSet<string>();
        const int PhaseCount = 4;
        static int[] ExtraCounts = new int[0];
        static int[] ExtraPhaseCounts = new int[0];
        static string[] ExtraFirstLines = new string[0];
        static RunPhase _phase;
        static readonly List<string> Unexpected = new List<string>();
        static readonly List<string> FailLines = new List<string>();
        static int _unexpectedTotal;
        static bool _ran;
        // Run() 开跑前 UiManager.DevOpenDiagnostics 的值；Start 的 finally 还原成它（不是硬写 true）。
        static bool? _devOpenDiagnosticsBefore;

        /// <summary>最近一次 Run 的汇总；还没跑完时为 null。</summary>
        public static string LastSummary { get; private set; }

        /// <summary>最近一次 Run 是否全部符合预期。</summary>
        public static bool LastRunOk { get; private set; }

        public static bool IsRunning { get; private set; }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            Application.logMessageReceived -= OnLog;
            TestSuiteRegistry.Reset();
            TestEnvironmentHooks.Clear();
            TestEnvironmentLoginSdks.Clear();
            ExtraCounts = new int[0];
            ExtraPhaseCounts = new int[0];
            ExtraFirstLines = new string[0];
            PassCounts.Clear();
            FailCounts.Clear();
            Done.Clear();
            _phase = RunPhase.PreRun;
            Unexpected.Clear();
            FailLines.Clear();
            _unexpectedTotal = 0;
            _ran = false;
            _devOpenDiagnosticsBefore = null;
            IsRunning = false;
            LastSummary = null;
            LastRunOk = false;
            LoginSdkBeforeRun = null;
        }

        /// <summary>
        /// 命令行参数：启动后自动 Run（设备上不用手点）。安卓：adb shell am start -n 包名/com.unity3d.player.UnityPlayerActivity -e unity "-runSmokeTests"。
        /// WebGL 没有命令行，改用网址参数（去掉开头的 -）：index.html?runSmokeTests。
        /// </summary>
        public const string RunArgument = "-runSmokeTests";

        /// <summary>命令行参数：跑完后自动退出（Windows 包自动化用；结果看 Player.log 里的 SUMMARY）。WebGL 上不起作用。</summary>
        public const string QuitArgument = "-quitAfterSmokeTests";

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            // 先把两个测试程序集的 provider 找出来、合并好清单；OnLog 从这时起只用这一份（profile 也在 Build 时定下）。
            TestSuiteRegistry.EnsureBuilt();
            AllocateExtraBuffers();
            Application.logMessageReceived += OnLog;
            DevOverlay.RegisterAction(DevGroups.TestsAndScenes, RunLabel, "Run all smoke tests (once per launch).", Run);
            DevOverlay.RegisterAction(DevGroups.TestsAndScenes, LargeDownloadLabel, "Download the 60 MB test content (build it with the menu first).", () => DownloadLargeAsync().Forget());
            if (HasArgument(RunArgument))
            {
                Debug.Log($"[SmokeTestRunner] {RunArgument} given, running automatically.");
                Run();
            }
        }

        static void AllocateExtraBuffers()
        {
            int extraCount = Extras.Count;
            ExtraCounts = new int[extraCount];
            ExtraPhaseCounts = new int[extraCount * PhaseCount];
            ExtraFirstLines = new string[extraCount];
        }

        /// <summary>
        /// Editor 专用：按模拟的产品 profile/能力/ExpectedSkip 跑整套（A-3；产品 Player 构建由编译宏决定，不用这个）。
        /// 拷贝副本没有游戏测试程序集时用 <c>FrameworkOnly</c> + 空能力；负例用 <c>Full</c> 期望缺游戏程序集报红。
        /// 必须在本次启动还没跑过时调用（SceneFlow 要求从刚进入的 SampleScene 开始，跑过一次只能重启）。
        /// </summary>
        public static void RunWithOptions(TestProfile profile, IReadOnlyCollection<string> capabilities,
            IReadOnlyCollection<string> expectedSkip = null)
        {
#if UNITY_EDITOR
            if (IsRunning)
            {
                Debug.Log("[SmokeTestRunner] RunWithOptions ignored: a run is already in progress.");
                return;
            }
            if (_ran)
            {
                Debug.Log("[SmokeTestRunner] Already ran in this session; restart the app to run again.");
                ShowSummary();
                return;
            }
            TestSuiteRegistry.ConfigureForEditor(profile, capabilities, expectedSkip);
            TestSuiteRegistry.Reset();
            TestSuiteRegistry.EnsureBuilt();
            AllocateExtraBuffers();
            Debug.Log($"[SmokeTestRunner] RunWithOptions profile={TestSuiteRegistry.Profile} " +
                      $"capabilities=[{string.Join(", ", TestSuiteRegistry.ExpectedCapabilities)}] " +
                      $"skip=[{string.Join(", ", TestSuiteRegistry.SkippedSuites.Select(suite => suite.Tag))}]");
            RunCore(true);
#else
            Debug.LogError("[SmokeTestRunner] RunWithOptions is Editor-only; product players use the build macros.");
#endif
        }

        internal static bool HasArgument(string name)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return HasUrlParameter(Application.absoluteURL, name.TrimStart('-'));
#else
            try
            {
                return Array.IndexOf(Environment.GetCommandLineArgs(), name) >= 0;
            }
            catch (Exception)
            {
                return false;
            }
#endif
        }

        /// <summary>网址的查询部分里有没有这个参数（?a&amp;b=1 里的 a、b 都算），区分大小写。</summary>
        static bool HasUrlParameter(string url, string name)
        {
            if (string.IsNullOrEmpty(url)) return false;
            int start = url.IndexOf('?');
            if (start < 0) return false;
            int end = url.IndexOf('#', start);
            string query = end < 0 ? url.Substring(start + 1) : url.Substring(start + 1, end - start - 1);
            foreach (var part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if ((eq < 0 ? part : part.Substring(0, eq)) == name) return true;
            }
            return false;
        }

        /// <summary>开始跑（已经在跑或本次启动已经跑过时，只重新显示汇总）。
        /// 正常 Run 先清掉上一次 RunWithOptions 留下的产品模拟（G6-S18），按程序集/编译宏推断本次 profile。</summary>
        public static void Run() => RunCore(false);

        /// <summary>正常的菜单/命令行 Run 传 false；RunWithOptions 刚配置好产品模拟，传 true 保留到本次运行结束。</summary>
        static void RunCore(bool keepEditorConfiguration)
        {
            if (IsRunning) return;
            if (_ran)
            {
                Debug.Log("[SmokeTestRunner] Already ran in this session; restart the app to run again.");
                ShowSummary();
                return;
            }
            if (!keepEditorConfiguration) TestSuiteRegistry.ClearRunOverrides();
            // 跑的时候关掉慢打开诊断：正常用应用时的慢打开不该算进测试的额外日志；先记下运行前的值，Start 的 finally 还原。
            _devOpenDiagnosticsBefore = UiManager.DevOpenDiagnostics;
            UiManager.DevOpenDiagnostics = false;
            Debug.Log($"[SmokeTestRunner] DevOpenDiagnostics {_devOpenDiagnosticsBefore.Value} -> false (restored after the run).");
            var go = new GameObject("SmokeTestRunner");
            DontDestroyOnLoad(go);
            go.AddComponent<SmokeTestRunner>();
        }

        static void OnLog(string message, string stackTrace, LogType type)
        {
            string first = FirstLine(message);
            // 不在跑的时候（启动到 Run 之前、跑完之后）出现的慢打开诊断不算测试日志。
            if (!IsRunning && first.StartsWith("[UI] Slow open", StringComparison.Ordinal)) return;
            foreach (var (tag, _, _) in Suites)
            {
                if (!first.StartsWith(tag, StringComparison.Ordinal)) continue;
                string rest = first.Substring(tag.Length);
                if (rest.StartsWith(" PASS", StringComparison.Ordinal)) Increment(PassCounts, tag);
                else if (rest.StartsWith(" FAIL", StringComparison.Ordinal))
                {
                    Increment(FailCounts, tag);
                    if (FailLines.Count < MaxUnexpected) FailLines.Add(first);
                }
                else if (rest.StartsWith(" DONE", StringComparison.Ordinal)) Done.Add(tag);
                return; // 测试自己的其他日志（-- 用例名、initialized）不算额外日志
            }
            if (first.StartsWith("[SmokeTestRunner]", StringComparison.Ordinal)) return;
#if JUNOFRAMEWORK_OFFLINE && !UNITY_EDITOR
            // 离线包的首场景是 TargetPractice 玩法场景（OfflineGameEntry，3a-3a）；冒烟测试切到 SampleScene 时，
            // 玩法入口的池可能还持有一个实例，释放时打一条 [Pool] 警告。这条时序相关、不保证每次出现，也不是
            // 测试产生的日志，不参与预期/意外统计（玩法场景的资源归还由玩法工作线自己复核）。
            if (first.StartsWith("[Pool] 'Char/PracticeTarget'", StringComparison.Ordinal)) return;
#endif

            bool isError = type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
            bool isWarning = type == LogType.Warning;
            if (!isError && !isWarning) return;
            var extras = Extras;
            for (int i = 0; i < extras.Count && i < ExtraCounts.Length; i++)
            {
                if (extras[i].Error == isError && first.Contains(extras[i].Contains))
                {
                    ExtraCounts[i]++;
                    ExtraPhaseCounts[i * PhaseCount + (int)_phase]++;
                    if (ExtraFirstLines[i] == null) ExtraFirstLines[i] = first;
                    return;
                }
            }
            _unexpectedTotal++;
            if (Unexpected.Count < MaxUnexpected) Unexpected.Add((isError ? "E: " : "W: ") + first);
        }

        async void Start()
        {
            IsRunning = true;
            _ran = true;
            _phase = RunPhase.SceneSuites;
            try
            {
                // Run In Background 要在第一次 WaitAsync 之前保存并打开（等场景时窗口不在前台也要走帧）；Prepare 在场景进来以后才调，
                // 那时再设就晚了。Player 里同样要开（工程设置是 runInBackground=0 时，窗口失焦会停帧，RecycleList 这类计时测试会假失败）。
                // 这里先建好环境对象，Prepare 的内容稍后 Configure 到同一个对象上，跑完一起 Restore。
                _environment = new TestEnvironment();
                _environment.SaveAndSetRunInBackground();
                Debug.Log("[SmokeTestRunner] waiting for the scene and the automatic tests");
                DevOverlay.SetStatus("Smoke tests: waiting for the scene...");
                // 要等 SceneLoader 真正进了场景：只看"没在切场景"不够，启动时 catalog 检查、Boot 预加载期间也不在切场景（-runSmokeTests 时实测踩到）。
                if (!await WaitAsync(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, EnterTimeoutSeconds))
                {
                    Finish($"No scene was entered through SceneLoader within {EnterTimeoutSeconds} s (offline and waiting for Retry? a scene without SceneEntry?).");
                    return;
                }
                // 跑之前要处理的全局状态（TestEnvironment，和性能巡检共用；挪过去）：
                // 测试里写的预期文字是英文：先切到英文（不存档），跑完换回来；各语言另外在 Text 组里测。
                // 登录 SDK 换成假的：各组按"开发包里的假 SDK"写，真 SDK 只在 Sdk 组里直接测。
                // 测试会登录、进主界面：关掉"全部下载"的提示和登录后自动弹的签到窗口（签到那组测它时自己临时打开）。
                // 玩法场景的失焦暂停由各组自己处理；Run In Background 已经在等待场景之前保存并打开（上面）。
                _environment.Configure("[SmokeTestRunner]", TestLanguage, false, false);
                LoginSdkBeforeRun = _environment.LoginSdkBefore;
                // Boot 进的是登录场景（不用登录）；自动测试在 SampleScene 里，进场景时开始跑。
                if (Services.Scenes.CurrentSceneKey != SampleSceneKey)
                {
                    if (DoneCount(0, SceneSuites) > 0)
                    {
                        Finish("SampleScene was already visited in this session. Start from Boot and run this before switching scenes.");
                        return;
                    }
                    DevOverlay.SetStatus("Smoke tests: switching to SampleScene...");
                    await Services.Scenes.LoadAsync(SampleSceneKey);
                }
                int shownDone = -1;
                if (!await WaitAsync(() =>
                    {
                        int done = DoneCount(0, SceneSuites);
                        if (done != shownDone)
                        {
                            shownDone = done;
                            DevOverlay.SetStatus($"Smoke tests: waiting for the automatic tests ({done}/{SceneSuites})...");
                        }
                        return done == SceneSuites;
                    }, AutoTestsTimeoutSeconds))
                {
                    Finish($"The automatic tests in SampleScene did not all finish within {AutoTestsTimeoutSeconds} s.");
                    return;
                }

                _phase = RunPhase.Suites;
                int runnable = Suites.Count(suite => suite.SkipReason == null);
                int started = SceneSuites;
                for (int i = SceneSuites; i < Suites.Count; i++)
                {
                    var suite = Suites[i];
                    var (tag, _, test) = suite;
                    if (suite.SkipReason != null)
                    {
                        Debug.Log($"[SmokeTestRunner] SKIP {tag}: {suite.SkipReason}");
                        continue;
                    }
                    started++;
                    Debug.Log($"[SmokeTestRunner] starting {test.Name}");
                    DevOverlay.SetStatus($"Smoke tests: running {test.Name} ({started}/{runnable})...");
                    float start = Time.realtimeSinceStartup;
                    var go = new GameObject(test.Name);
                    go.AddComponent(test);
                    // 测试结束时（DONE 或异常）会销毁自己的物体。卡住的不再往下跑：它可能还在动全局的东西，后面的组跑出来的结果不可信。
                    if (!await WaitAsync(() => Done.Contains(tag) || go == null, SuiteTimeoutSeconds))
                    {
                        Finish($"{test.Name} did not finish within {SuiteTimeoutSeconds} s (stuck?); the groups after it were not run.");
                        return;
                    }
                    Debug.Log($"[SmokeTestRunner] {test.Name} took {Time.realtimeSinceStartup - start:F1} s");
                    await UniTask.NextFrame(destroyCancellationToken);
                }
                Finish(null);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Finish($"Runner failed: {e}");
            }
            finally
            {
                if (_devOpenDiagnosticsBefore.HasValue)
                {
                    UiManager.DevOpenDiagnostics = _devOpenDiagnosticsBefore.Value;
                    _devOpenDiagnosticsBefore = null;
                }
                IsRunning = false;
                _environment?.Restore();
                _environment = null;
                LoginSdkBeforeRun = null;
                DevOverlay.SetStatus(null);
                if (this != null) Destroy(gameObject);
            }
        }

        TestEnvironment _environment;

        /// <summary>跑整套时换下来的登录 SDK（安卓开发包上是真 SDK；本来就是假的时为 null）。Sdk 组用它核对启动时选了哪个。
        /// 类型是 object：框架测试不引用 Login 实现类型，Sdk 组自己转成接口（3b-B）。</summary>
        internal static object LoginSdkBeforeRun { get; private set; }

        // 正常情况下十几秒就够；断网等异常时不要让人干等太久（手机上实测 300 秒太长，看起来像没反应）。
        const float EnterTimeoutSeconds = 120f;
        const float AutoTestsTimeoutSeconds = 120f;
        // 一组最多跑多久（正常最慢的一组也就几十秒）。超过就当卡住了。
        const float SuiteTimeoutSeconds = 180f;

        /// <summary>等条件成立，超时返回 false（真实时间，不受 timeScale 影响）。</summary>
        async UniTask<bool> WaitAsync(Func<bool> condition, float timeoutSeconds)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            while (!condition())
            {
                if (Time.realtimeSinceStartup > deadline) return false;
                await UniTask.Yield(destroyCancellationToken);
            }
            return true;
        }

        static int DoneCount(int from, int count)
        {
            int done = 0;
            for (int i = from; i < from + count; i++)
                if (Done.Contains(Suites[i].Tag)) done++;
            return done;
        }

        /// <summary>登记表自身的检查：名字、来源/匹配子串非空（重名、级别 + 子串重复、条数为正由 TestSuiteRegistry.SchemaProblems 查）。改表时错一眼就能看出来。</summary>
        static List<string> ExpectedExtraSchemaProblems()
        {
            var problems = new List<string>();
            var extras = Extras;
            for (int i = 0; i < extras.Count; i++)
            {
                var item = extras[i];
                if (string.IsNullOrEmpty(item.Name)) problems.Add($"row {i}: no name");
                if (string.IsNullOrEmpty(item.Contains)) problems.Add($"'{item.Name}': no match substring");
                if (string.IsNullOrEmpty(item.Source)) problems.Add($"'{item.Name}': no source");
            }
            return problems;
        }

        static string BucketName(TestExtraBucket bucket) => bucket == TestExtraBucket.Any ? "any" : PhaseName((int)bucket);

        static string PhaseName(int phase) => phase == (int)RunPhase.PreRun ? "pre-run"
            : phase == (int)RunPhase.SceneSuites ? "scene suites"
            : phase == (int)RunPhase.Suites ? "suites" : "after finish";

        /// <summary>登记项实际命中的阶段和条数（按到达顺序）；用来看"本该这组打的日志是不是在别处出现"。</summary>
        static string SeenPhases(int index)
        {
            var sb = new StringBuilder();
            for (int phase = 0; phase < PhaseCount; phase++)
            {
                int n = ExtraPhaseCounts[index * PhaseCount + phase];
                if (n == 0) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(PhaseName(phase)).Append(' ').Append(n);
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }

        static void Finish(string problem)
        {
            _phase = RunPhase.Finished;
            var sb = new StringBuilder();
            bool ok = problem == null;
            if (problem != null) sb.AppendLine($"PROBLEM: {problem}").AppendLine();
            var schemaProblems = TestSuiteRegistry.SchemaProblems();
            schemaProblems.AddRange(ExpectedExtraSchemaProblems());
            if (schemaProblems.Count > 0)
            {
                ok = false;
                sb.AppendLine($"PROBLEM: test list / ExpectedExtra schema: {string.Join("; ", schemaProblems)}").AppendLine();
            }
#if UNITY_EDITOR
            var unregistered = UnregisteredSuites();
            if (unregistered.Count > 0)
            {
                ok = false;
                sb.AppendLine($"PROBLEM: smoke test classes not registered in a test suite provider (they never run): {string.Join(", ", unregistered)}").AppendLine();
            }
#endif

            int totalPass = 0, totalFail = 0;
            var suites = Suites;
            var skipped = suites.Where(suite => suite.SkipReason != null).ToList();
            var capabilitySkipped = skipped.Where(suite => !TestSuiteRegistry.IsDefaultOptInSkip(suite)).ToList();
            var optInSkipped = skipped.Where(suite => TestSuiteRegistry.IsDefaultOptInSkip(suite)).ToList();
            var capabilityProblems = suites.Where(suite => suite.CapabilityProblem != null).ToList();
            sb.AppendLine($"Profile: {TestSuiteRegistry.Profile} (expected {TestSuiteRegistry.ExpectedProfile}, {suites.Count} suites, {skipped.Count} skipped, {TestEnvironmentHooks.Count} environment hooks)").AppendLine();
            sb.AppendLine($"Capabilities: declared [{string.Join(", ", TestSuiteRegistry.ExpectedCapabilities)}]; " +
                          $"not declared [{string.Join(", ", TestSuiteRegistry.SkippedCapabilities)}]").AppendLine();
            var expectedSkip = TestSuiteRegistry.ExpectedSkipTags;
            sb.AppendLine($"Skip set: actual [{string.Join(", ", capabilitySkipped.Select(suite => suite.Tag))}]" +
                          (expectedSkip != null ? $"; expected [{string.Join(", ", expectedSkip)}]" : "; expected (not supplied)") +
                          (optInSkipped.Count > 0 ? $"; opt-in [{string.Join(", ", optInSkipped.Select(suite => suite.Tag))}]" : "")).AppendLine();
            foreach (var suite in suites)
            {
                var (tag, expected, _) = suite;
                if (suite.SkipReason != null)
                {
                    sb.AppendLine(TestSuiteRegistry.IsDefaultOptInSkip(suite)
                        ? $"SKIP (opt-in) {tag} ({suite.SkipReason})"
                        : $"SKIP {tag} ({suite.SkipReason})");
                    continue;
                }
                PassCounts.TryGetValue(tag, out int pass);
                FailCounts.TryGetValue(tag, out int fail);
                bool done = Done.Contains(tag);
                bool suiteOk = done && pass == expected && fail == 0 && suite.CapabilityProblem == null;
                ok &= suiteOk;
                totalPass += pass;
                totalFail += fail;
                sb.AppendLine($"{(suiteOk ? "OK " : "BAD")} {tag} {pass}/{expected} PASS, {fail} FAIL{(done ? "" : ", not DONE")}" +
                              (suite.CapabilityProblem != null ? $"; {suite.CapabilityProblem}" : ""));
            }
            if (capabilityProblems.Count > 0)
            {
                ok = false;
                sb.AppendLine().AppendLine("Capability configuration problems (declared but missing module; must FAIL, not SKIP):");
                foreach (var suite in capabilityProblems) sb.AppendLine($"  {suite.Tag}: {suite.CapabilityProblem}");
            }

            sb.AppendLine().AppendLine("Expected extra logs:");
            var extras = Extras;
            for (int i = 0; i < extras.Count; i++)
            {
                var item = extras[i];
                bool match = i < ExtraCounts.Length && ExtraCounts[i] == item.Count;
                ok &= match;
                sb.AppendLine($"{(match ? "OK " : "BAD")} {item.Name}: {(i < ExtraCounts.Length ? ExtraCounts[i] : 0)} (expected {item.Count}; bucket {BucketName(item.Bucket)}; seen {(i < ExtraCounts.Length ? SeenPhases(i) : "none")}) source: {item.Source}");
                sb.AppendLine($"    first: {(i < ExtraFirstLines.Length ? ExtraFirstLines[i] : null) ?? "(no match)"}");
            }
            ok &= _unexpectedTotal == 0;
            sb.AppendLine().AppendLine($"Unexpected errors / warnings: {_unexpectedTotal}");
            foreach (var line in Unexpected) sb.AppendLine("  " + line);
            if (FailLines.Count > 0)
            {
                sb.AppendLine().AppendLine("FAIL lines:");
                foreach (var line in FailLines) sb.AppendLine("  " + line);
            }

            sb.AppendLine().AppendLine($"Platform: {Application.platform}, Unity {Application.unityVersion}, App {Application.version}");
            sb.AppendLine($"Boot timing: {Bootstrap.LastTiming ?? "(not recorded)"}");
            sb.AppendLine($"Remote catalog: {(Services.IsReady ? Services.Assets.RemoteCatalogUrl ?? "none" : "not initialized")}");
            if (Services.IsReady)
            {
                var (inPackage, remote) = Services.Assets.CountBundles();
                sb.AppendLine($"Bundles: {inPackage} in package, {remote} remote");
            }

            LastRunOk = ok;
            LastSummary = $"{(ok ? "ALL OK" : "PROBLEMS FOUND")}: {totalPass} PASS, {totalFail} FAIL\n\n{sb}";
            LogSummary(LastSummary);
            // RunWithOptions 的产品模拟和负例钩子只对本次运行生效（G6-S18）：汇总已经取过 profile/能力/Skip，
            // 这里清掉，后续正常 Run() 回到按程序集/编译宏推断。
            TestSuiteRegistry.ClearRunOverrides();
            ShowSummary();
#if !UNITY_EDITOR
            if (HasArgument(QuitArgument)) Application.Quit(ok ? 0 : 1);
#endif
        }

        /// <summary>
        /// Unity WebGL 在把单条 <c>Debug.Log</c> 交给 JS 前会截断在约 8191 字符（G6-S10 实证，
        /// CDP 拿到的 console 参数长度就是 8191）：完整汇总按换行切成多条日志，每条（含第一行的
        /// <c>[SmokeTestRunner] SUMMARY </c> 前缀）不超过 <see cref="MaxSummaryLogChunk"/>，不再丢
        /// <c>Unexpected errors / warnings: 0</c> / <c>Platform:</c> / 额外日志尾行。
        /// 只有第一条带 SUMMARY 前缀：后续条目是原汇总消息的续行，`check_smoke_counts` 仍按一条 SUMMARY 头行解析。
        /// </summary>
        static void LogSummary(string summary)
        {
            const string prefix = "[SmokeTestRunner] SUMMARY ";
            if (string.IsNullOrEmpty(summary))
            {
                Debug.Log(prefix);
                return;
            }
            int start = 0;
            bool first = true;
            while (start < summary.Length)
            {
                int budget = MaxSummaryLogChunk - (first ? prefix.Length : 0);
                int end = Math.Min(start + budget, summary.Length);
                if (end < summary.Length)
                {
                    int newline = summary.LastIndexOf('\n', end - 1, end - start);
                    if (newline >= start) end = newline + 1;
                }
                string chunk = summary.Substring(start, end - start);
                Debug.Log(first ? prefix + chunk : chunk);
                start = end;
                first = false;
            }
        }

        static void ShowSummary()
        {
            if (LastSummary == null) return;
            // 开发者模式关着时 ShowDialogAsync 直接返回，汇总只在日志里。
            DevOverlay.ShowDialogAsync(LastRunOk ? "Smoke tests: ALL OK" : "Smoke tests: PROBLEMS FOUND", LastSummary, OkButton, 0).Forget();
        }

        // ---- A1：大下载量 ----

        static bool _downloading;

        static async UniTaskVoid DownloadLargeAsync()
        {
            if (_downloading || !Services.IsReady || Services.Scenes.IsLoading || LoadingScreen.Instance == null) return;
            _downloading = true;
            var screen = LoadingScreen.Instance;
            try
            {
                var labels = new[] { AssetLabels.Preload_TestLarge };
                long size = await Services.Scenes.RemoteContent.GetDownloadSizeAsync(labels, default);
                Debug.Log($"[LargeDownload] {RemoteContent.FormatSize(size)} to download (network: {Application.internetReachability}).");
                var progress = screen.Begin();
                var outcome = await Services.Scenes.RemoteContent.DownloadAsync(labels, "LargeTest", progress.Range(0f, 1f), default);
                await screen.EndAsync();
                Debug.Log($"[LargeDownload] {outcome}");
            }
            catch (Exception e)
            {
                screen.Hide();
                Debug.LogException(e);
            }
            finally
            {
                _downloading = false;
            }
        }

        static void Increment(Dictionary<string, int> counts, string key)
        {
            counts.TryGetValue(key, out int n);
            counts[key] = n + 1;
        }

        static string FirstLine(string message)
        {
            if (string.IsNullOrEmpty(message)) return "";
            int nl = message.IndexOf('\n');
            return (nl >= 0 ? message.Substring(0, nl) : message).TrimEnd('\r');
        }
    }
}
