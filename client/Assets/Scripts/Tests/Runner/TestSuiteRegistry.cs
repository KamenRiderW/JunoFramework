using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace JunoFramework.Tests
{
    /// <summary>冒烟测试的两套清单：完整项目（框架 + 游戏测试都在）和只拷走框架的 L3 副本。由来历：3a-0 测试程序集拆分。</summary>
    public enum TestProfile
    {
        /// <summary>只有 <c>JunoFramework.Tests.Framework</c> 时的清单。</summary>
        FrameworkOnly,

        /// <summary>框架和游戏测试程序集都在时的完整清单。</summary>
        Full,
    }

    /// <summary>预期额外日志出现的阶段；和 runner 的日志分桶一一对应。</summary>
    public enum TestExtraBucket
    {
        PreRun,
        SceneSuites,
        Suites,
        Any,
    }

    /// <summary>
    /// 标在测试程序集的 provider 静态类上；<see cref="TestSuiteRegistry"/> 启动时找到它并调用 <c>Register()</c>。
    /// 程序集里没有 provider 也没关系（只拷框架的副本只有框架 provider）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class TestSuiteProviderAttribute : Attribute
    {
    }

    /// <summary>
    /// 产品能力：产品可以声明具备哪些能力（BuildPlan 的 capabilities，编译成 JUNOFRAMEWORK_TEST_CAP_*）；
    /// 测试组用 <c>AddFrameworkSuite</c>/<c>AddGameSuite</c> 的 <c>capability:</c> 参数标出自己需要什么。产品没声明的能力对应的组 SKIP，
    /// 声明了却缺模块是配置错误（FAIL），不是 SKIP。
    /// </summary>
    public static class TestCapabilities
    {
        public const string Server = "Server";
        public const string RemoteContent = "RemoteContent";
        public const string HotUpdate = "HotUpdate";

        /// <summary>主场景里的内容（Audio 的 SceneEntry.Music/按钮音效、Screen 的 SafeAreaFitter/主场景 UI）；
        /// 只有带 game-scenes 模块、能进游戏主场景的产品才声明，离线/仅框架层不声明这两组就 SKIP（A-3 M2）。</summary>
        public const string MainSceneContent = "MainSceneContent";

        /// <summary>Editor 默认（editor-all 是完整项目）可用的能力；拷贝副本没有游戏模块时用 RunWithOptions 传空。
        /// M4：不再手写——由模块 JSON 的 providesCapabilities 生成到 <c>Tests/Generated/TestCapabilityTable.cs</c>。</summary>
        public static readonly string[] All = TestCapabilityTable.Capabilities;

#if UNITY_EDITOR
        // Editor 里没有产品构建的模块宏（BuildPlanScope 只在出包期间写、Dispose 还原）；所有模块都在 Editor 程序集里，
        // 默认算可用。负例（能力缺模块 FAIL）用这两个钩子模拟。
        static readonly HashSet<string> MissingModulesForTest = new HashSet<string>(StringComparer.Ordinal);

        public static void DebugMarkModuleMissing(string module) => MissingModulesForTest.Add(module);
        public static void DebugClearMissingModules() => MissingModulesForTest.Clear();

        /// <summary>Editor 负例用：假装 <c>JunoFramework.Tests.Gameplay</c> 没编进包（Full 期望缺游戏测试程序集必须红）。</summary>
        public static bool DebugAssumeGameTestsMissing { get; set; }
#endif

        /// <summary>能力是否在生成表里（模块 JSON 的 providesCapabilities 至少有一个提供者）。</summary>
        public static bool Known(string capability) =>
            capability != null && Array.IndexOf(TestCapabilityTable.Capabilities, capability) >= 0;

        /// <summary>能力的所有提供模块宏（生成表；如 <c>JUNOFRAMEWORK_MODULE_GAME_NET</c>）。</summary>
        public static IReadOnlyList<string> Modules(string capability) =>
            capability == null ? Array.Empty<string>() : TestCapabilityTable.Modules(capability);

        /// <summary>
        /// N2：能力满足 = 至少一个提供者模块在包里（旧语义要求全部 RequiredModules 都在）。
        /// 运行时看编译进包的模块宏；Editor 用调试钩子模拟缺模块。
        /// </summary>
        public static bool Satisfied(string capability)
        {
            foreach (string module in TestCapabilityTable.Modules(capability))
            {
                if (ModuleAvailable(module)) return true;
            }
            return false;
        }

        /// <summary>能力表里的模块宏名 → 模块 id（<c>JUNOFRAMEWORK_MODULE_GAME_NET</c> → <c>game-net</c>）；
        /// 构建期一致性检查也用它，保证错误信息和 JSON 的模块 id 同口径。</summary>
        public static string ModuleId(string define)
        {
            const string prefix = "JUNOFRAMEWORK_MODULE_";
            string value = define != null && define.StartsWith(prefix, StringComparison.Ordinal)
                ? define.Substring(prefix.Length)
                : define;
            return value?.Replace('_', '-').ToLowerInvariant();
        }

        /// <summary>编译进这次 Player 的能力（JUNOFRAMEWORK_TEST_CAP_*）；Editor 不用它（editor-all 默认 All）。
        /// M4：宏判断由生成表给出（能力名来自模块 JSON）。</summary>
        public static string[] FromMacros() => TestCapabilityTable.FromMacros();

        /// <summary>模块是否在包里。Editor 默认全在（负例靠 DebugMarkModuleMissing）；Player 看产品宏（生成表）。</summary>
        public static bool ModuleAvailable(string module)
        {
#if UNITY_EDITOR
            return !MissingModulesForTest.Contains(module);
#else
            return TestCapabilityTable.CompiledIn(module);
#endif
        }
    }

    /// <summary>
    /// 冒烟测试的套件和预期额外日志登记表：两个测试程序集各自在 provider 里按 ordinal 登记，这里合并成固定顺序。
    /// 只有框架 provider 时自动切到 <see cref="TestProfile.FrameworkOnly"/>；产品构建的 profile 和能力由编译宏给出，
    /// Editor 用 <see cref="ConfigureForEditor"/> 模拟产品（A-3）。
    /// </summary>
    public static class TestSuiteRegistry
    {
        /// <summary>一个冒烟测试套件；<see cref="Test"/> 为场景里自动跑的组也要填，供未登记自检用。</summary>
        public readonly struct Suite
        {
            public Suite(int ordinal, string tag, int pass, Type test, bool sceneAttached, bool game,
                string capability = null, string skipReason = null, string capabilityProblem = null)
            {
                Ordinal = ordinal;
                Tag = tag;
                Pass = pass;
                Test = test;
                SceneAttached = sceneAttached;
                Game = game;
                Capability = capability;
                SkipReason = skipReason;
                CapabilityProblem = capabilityProblem;
            }

            public int Ordinal { get; }
            public string Tag { get; }
            public int Pass { get; }
            public Type Test { get; }
            public bool SceneAttached { get; }
            public bool Game { get; }

            /// <summary>这个组需要哪个产品能力；null = 不需要能力（纯框架测试）。</summary>
            public string Capability { get; }

            /// <summary>产品没声明这个能力时为 SKIP 原因（组不跑，不计 PASS/FAIL）；null = 要跑。</summary>
            public string SkipReason { get; }

            /// <summary>产品声明了能力但缺模块时的配置错误（这种组不 SKIP，跑出来并标 BAD；汇总也报问题）。</summary>
            public string CapabilityProblem { get; }

            /// <summary>按 (Tag, Pass, Test) 拆开，runner 原来的写法不用改。</summary>
            public void Deconstruct(out string tag, out int pass, out Type test)
            {
                tag = Tag;
                pass = Pass;
                test = Test;
            }

            public Suite WithSkip(string skipReason, string capabilityProblem) =>
                new Suite(Ordinal, Tag, Pass, Test, SceneAttached, Game, Capability, skipReason, capabilityProblem);

            /// <summary>可选测试程序集在时可绑定真实测试类型；没编进来时保持 null（这组按能力 SKIP）。</summary>
            public Suite WithTest(Type test) =>
                new Suite(Ordinal, Tag, Pass, test, SceneAttached, Game, Capability, SkipReason, CapabilityProblem);
        }

        /// <summary>当前 profile 下的一条预期额外日志。</summary>
        public readonly struct Extra
        {
            public Extra(string name, bool error, string contains, int count, string source, TestExtraBucket bucket,
                string capability = null)
            {
                Name = name;
                Error = error;
                Contains = contains;
                Count = count;
                Source = source;
                Bucket = bucket;
                Capability = capability;
            }

            public string Name { get; }
            public bool Error { get; }
            public string Contains { get; }
            public int Count { get; }
            public string Source { get; }
            public TestExtraBucket Bucket { get; }

            /// <summary>依赖的能力；对应组 SKIP 时这条预期日志一起不期待（否则离线包会找一条永远不会出现的日志）。</summary>
            public string Capability { get; }
        }

        readonly struct ExtraDef
        {
            public ExtraDef(int ordinal, string name, bool error, string contains, int fullCount, int frameworkCount,
                string source, TestExtraBucket bucket, bool game, string capability)
            {
                Ordinal = ordinal;
                Name = name;
                Error = error;
                Contains = contains;
                FullCount = fullCount;
                FrameworkCount = frameworkCount;
                Source = source;
                Bucket = bucket;
                Game = game;
                Capability = capability;
            }

            public int Ordinal { get; }
            public string Name { get; }
            public bool Error { get; }
            public string Contains { get; }
            public int FullCount { get; }
            public int FrameworkCount { get; }
            public string Source { get; }
            public TestExtraBucket Bucket { get; }

            /// <summary>游戏 provider 登记的项只出现在完整 profile；框架 provider 的项可以只在一个 profile 出现。</summary>
            public bool Game { get; }

            public string Capability { get; }
        }

        const string TestAssemblyPrefix = "JunoFramework.Tests";
        const string GameplayTestAssembly = "JunoFramework.Tests.Gameplay";

        static readonly List<Suite> RegisteredSuites = new List<Suite>();
        static readonly List<ExtraDef> RegisteredExtras = new List<ExtraDef>();
        static readonly List<string> BuildProblems = new List<string>();
        static readonly Dictionary<string, Type> OptionalSuiteTests = new Dictionary<string, Type>(StringComparer.Ordinal);
        static List<Suite> _suites;
        static List<Extra> _extras;
        static bool _built;
        static bool _building;
        static TestProfile _profile;
        static bool _gameAssemblyLoaded;
        static string[] _skippedCapabilities = Array.Empty<string>();

        // Editor 的产品模拟（RunWithOptions）：默认不配置，完整 Editor 按"游戏测试程序集在不在"推断 Full/FrameworkOnly；
        // 产品 Player 构建没有配置，profile/能力来自编译宏（A-3）。
        static bool _configured;
        static TestProfile _configuredProfile;
        static string[] _configuredCapabilities = Array.Empty<string>();
        static string[] _configuredExpectedSkip;

        /// <summary>完整清单的套件顺序；provider 的 ordinal 排错时在汇总里报问题（3a-0 顺序自检）。</summary>
        static readonly string[] FullTagOrder =
        {
            "[AssetSmokeTest]", "[PoolSmokeTest]", "[PreloadSmokeTest]", "[CodeSmokeTest]", "[DevModeSmokeTest]",
            "[PerfHudSmokeTest]", "[SceneFlowSmokeTest]", "[RemoteContentSmokeTest]", "[HotUpdateFlowSmokeTest]",
            "[FullDownloadSmokeTest]", "[GameplaySmokeTest]",
            "[EventBusSmokeTest]",
            "[ObservableSmokeTest]", "[LoginSmokeTest]", "[GameplayUiWindowSmokeTest]", "[SdkSmokeTest]", "[UiSmokeTest]", "[LoadingSmokeTest]",
            "[LoadingInterfaceSmokeTest]",
            "[AppUpdateSmokeTest]", "[GameTimeSmokeTest]", "[TablesSmokeTest]", "[GrowthSmokeTest]", "[GrowthLogicSmokeTest]",
            "[DailyRewardSmokeTest]", "[DailyRewardLogicSmokeTest]", "[RecycleListSmokeTest]", "[AudioSmokeTest]",
            "[TextSmokeTest]", "[NetSmokeTest]", "[UiWindowContractSmokeTest]", "[InputSmokeTest]", "[CameraSmokeTest]", "[QualitySmokeTest]",
            "[Audio3DSmokeTest]", "[ScreenSmokeTest]", "[GameServicesSmokeTest]",
        };

        /// <summary>只有框架测试程序集时的套件顺序；L3 副本跑这一套。</summary>
        static readonly string[] FrameworkTagOrder =
        {
            "[AssetSmokeTest]", "[PoolSmokeTest]", "[PreloadSmokeTest]", "[DevModeSmokeTest]", "[PerfHudSmokeTest]",
            "[SceneFlowSmokeTest]", "[RemoteContentSmokeTest]", "[HotUpdateFlowSmokeTest]", "[EventBusSmokeTest]",
            "[ObservableSmokeTest]", "[LoadingInterfaceSmokeTest]", "[GameTimeSmokeTest]", "[RecycleListSmokeTest]", "[AudioSmokeTest]",
            "[NetSmokeTest]", "[UiWindowContractSmokeTest]", "[ScreenSmokeTest]",
        };

        /// <summary>当前清单（完整项目或只有框架），按 ordinal 排好。</summary>
        public static IReadOnlyList<Suite> Suites
        {
            get
            {
                EnsureBuilt();
                return _suites;
            }
        }

        /// <summary>当前清单的预期额外日志；完整 profile 用 full 条数，框架 profile 用 framework 条数。</summary>
        public static IReadOnlyList<Extra> Extras
        {
            get
            {
                EnsureBuilt();
                return _extras;
            }
        }

        /// <summary>所有已登记的套件（不过滤 profile），未登记自检用。</summary>
        public static IReadOnlyList<Suite> AllSuites
        {
            get
            {
                EnsureBuilt();
                return RegisteredSuites;
            }
        }

        public static TestProfile Profile
        {
            get
            {
                EnsureBuilt();
                return _profile;
            }
        }

        /// <summary>这次运行期望的 profile：产品构建看 JUNOFRAMEWORK_TEST_PROFILE_* 宏；Editor 默认按程序集推断，RunWithOptions 可覆盖。</summary>
        public static TestProfile ExpectedProfile
        {
            get
            {
                if (_configured) return _configuredProfile;
#if UNITY_EDITOR
                return _gameAssemblyLoaded || RegisteredSuites.Any(s => s.Game) ? TestProfile.Full : TestProfile.FrameworkOnly;
#else
#if JUNOFRAMEWORK_TEST_PROFILE_FRAMEWORKONLY
                return TestProfile.FrameworkOnly;
#else
                return TestProfile.Full;
#endif
#endif
            }
        }

        /// <summary>这次运行声明具备的能力：Editor 默认 All；产品 Player 看 JUNOFRAMEWORK_TEST_CAP_*；RunWithOptions 可覆盖。</summary>
        public static IReadOnlyList<string> ExpectedCapabilities
        {
            get
            {
                if (_configured) return _configuredCapabilities;
#if UNITY_EDITOR
                return TestCapabilities.All;
#else
                return TestCapabilities.FromMacros();
#endif
            }
        }

        /// <summary>
        /// Editor 的产品模拟：profile、能力、预期 SKIP 集合（ExpectedSkip）。产品构建不用这个；
        /// 传 null 的 expectedSkip 表示只按能力推导、不核对产品 JSON 里的 ExpectedSkip（Player 里没有这份数据）。
        /// 只影响下一次 <see cref="Reset"/> 之后的清单。
        /// </summary>
        public static void ConfigureForEditor(TestProfile profile, IReadOnlyCollection<string> capabilities,
            IReadOnlyCollection<string> expectedSkip = null)
        {
            _configured = true;
            _configuredProfile = profile;
            _configuredCapabilities = (capabilities ?? Array.Empty<string>()).Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.Ordinal).ToArray();
            _configuredExpectedSkip = expectedSkip?.Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.Ordinal).ToArray();
        }

        /// <summary>清掉 Editor 的产品模拟，回到按程序集/编译宏推断（测试和重复运行用）。</summary>
        public static void ClearEditorConfiguration()
        {
            _configured = false;
            _configuredProfile = default;
            _configuredCapabilities = Array.Empty<string>();
            _configuredExpectedSkip = null;
        }

        /// <summary>
        /// 一次运行开始（正常 Run）或结束时（SmokeTestRunner.Finish）清掉 Editor 的临时覆盖：
        /// <see cref="ConfigureForEditor"/> 的产品模拟和负例调试钩子只对本次 RunWithOptions 生效，
        /// 后续正常 <c>Run()</c> 回到按程序集/编译宏推断（G6-S18；产品 Player 里没有这些覆盖，等于空操作）。
        /// </summary>
        public static void ClearRunOverrides()
        {
            ClearEditorConfiguration();
#if UNITY_EDITOR
            TestCapabilities.DebugClearMissingModules();
            TestCapabilities.DebugAssumeGameTestsMissing = false;
#endif
        }

        /// <summary>当前清单里因为产品没声明能力而 SKIP 的组。</summary>
        public static IReadOnlyList<Suite> SkippedSuites
        {
            get
            {
                EnsureBuilt();
                return _suites.Where(s => s.SkipReason != null).ToList();
            }
        }

        /// <summary>当前清单里声明了能力但缺模块的组（配置错误；不 SKIP，汇总标红）。</summary>
        public static IReadOnlyList<Suite> CapabilityProblemSuites
        {
            get
            {
                EnsureBuilt();
                return _suites.Where(s => s.CapabilityProblem != null).ToList();
            }
        }

        /// <summary>当前清单里被跳过的能力（按能力名排序）。</summary>
        public static IReadOnlyList<string> SkippedCapabilities
        {
            get
            {
                EnsureBuilt();
                return _skippedCapabilities;
            }
        }

        /// <summary>产品 JSON 的 ExpectedSkip（仅 Editor RunWithOptions 传入时非 null）；和实际 SKIP 集合核对。</summary>
        public static IReadOnlyList<string> ExpectedSkipTags => _configuredExpectedSkip;

        /// <summary>清单开头在场景里自动跑的组数（框架的 Asset/Pool/Preload 三组）。</summary>
        public static int SceneSuiteCount
        {
            get
            {
                EnsureBuilt();
                return _suites.Count(s => s.SceneAttached);
            }
        }

        /// <summary>框架测试程序集的 provider 登记一组；<paramref name="sceneAttached"/> 为 true 表示挂在 SampleScene 里自己跑。</summary>
        public static void AddFrameworkSuite(int ordinal, string tag, int pass, Type test, bool sceneAttached = false,
            string capability = null) =>
            AddSuite(new Suite(ordinal, tag, pass, test, sceneAttached, false, capability));

        /// <summary>
        /// 可选测试程序集的 provider 登记一组测试的真实类型：框架 provider 里的同名项先按占位登记（Test 为 null），
        /// 可选程序集没编进来时 tag/顺序/预期 PASS 数仍然在（产品没声明能力就 SKIP），编进来时这里把真实类型绑上去。
        /// 不用 <c>typeof</c> 跨程序集引用，框架测试程序集不必认识可选模块。
        /// </summary>
        public static void AddOptionalSuiteTest(string tag, Type test)
        {
            if (string.IsNullOrEmpty(tag) || test == null)
            {
                BuildProblems.Add($"optional suite test registration is incomplete: tag '{tag}', type '{test?.FullName}'");
                return;
            }
            if (OptionalSuiteTests.ContainsKey(tag))
            {
                BuildProblems.Add($"optional suite test '{tag}' is registered more than once");
                return;
            }
            OptionalSuiteTests.Add(tag, test);
        }

        /// <summary>游戏测试程序集的 provider 登记一组；只在完整 profile 里出现。</summary>
        public static void AddGameSuite(int ordinal, string tag, int pass, Type test, string capability = null) =>
            AddSuite(new Suite(ordinal, tag, pass, test, false, true, capability));

        /// <summary>
        /// 框架 provider 登记一条预期额外日志；<paramref name="fullCount"/> 是完整 profile 的条数，
        /// <paramref name="frameworkCount"/> 是只有框架测试时的条数（0 表示框架 profile 里不出现）。
        /// <paramref name="capability"/> 不为空时，这个能力对应的组 SKIP 后这条预期日志一起不期待。
        /// </summary>
        public static void AddFrameworkExtra(int ordinal, string name, bool error, string contains, int fullCount,
            int frameworkCount, string source, TestExtraBucket bucket, string capability = null) =>
            AddExtra(new ExtraDef(ordinal, name, error, contains, fullCount, frameworkCount, source, bucket, false,
                capability));

        /// <summary>游戏 provider 登记一条只在完整 profile 里出现的预期额外日志。</summary>
        public static void AddGameExtra(int ordinal, string name, bool error, string contains, int count, string source,
            TestExtraBucket bucket, string capability = null) =>
            AddExtra(new ExtraDef(ordinal, name, error, contains, count, 0, source, bucket, true, capability));

        /// <summary>下次取清单时重新找 provider；runner 在 Reset 阶段调，关掉 Domain Reload 时也不留上一次的登记。
        /// Editor 的产品模拟（<see cref="ConfigureForEditor"/>）不在 Reset 里清，RunWithOptions 先配置再 Reset；
        /// 运行开始/结束时由 <see cref="ClearRunOverrides"/> 清。</summary>
        public static void Reset()
        {
            RegisteredSuites.Clear();
            RegisteredExtras.Clear();
            BuildProblems.Clear();
            OptionalSuiteTests.Clear();
            _suites = null;
            _extras = null;
            _built = false;
            _building = false;
            _gameAssemblyLoaded = false;
            _skippedCapabilities = Array.Empty<string>();
        }

        /// <summary>顺序、重名等自检；runner 的汇总有问题时标红。</summary>
        public static List<string> SchemaProblems()
        {
            EnsureBuilt();
            var problems = new List<string>(BuildProblems);
            var expected = _profile == TestProfile.Full ? FullTagOrder : FrameworkTagOrder;
            var actual = _suites.Select(s => s.Tag).ToList();
            if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
                problems.Add($"suite order is {string.Join(", ", actual)}; expected {string.Join(", ", expected)}");

            // 可选测试程序集在、但没把类型绑上（provider 没登记）：这组不是 SKIP 却在跑的时候会空引用，按登记表错误报出来。
            foreach (var suite in _suites)
                if (suite.SkipReason == null && suite.Test == null)
                    problems.Add($"suite {suite.Tag} has no test type (optional test assembly is not in this build?)");
            foreach (var duplicate in RegisteredSuites.GroupBy(s => s.Ordinal).Where(g => g.Count() > 1))
                problems.Add($"duplicate suite ordinal {duplicate.Key}: {string.Join(", ", duplicate.Select(s => s.Tag))}");
            foreach (var duplicate in RegisteredSuites.GroupBy(s => s.Tag).Where(g => g.Count() > 1))
                problems.Add($"duplicate suite tag {duplicate.Key}");
            foreach (var duplicate in RegisteredExtras.GroupBy(e => e.Ordinal).Where(g => g.Count() > 1))
                problems.Add($"duplicate expected extra ordinal {duplicate.Key}: {string.Join(", ", duplicate.Select(e => e.Name))}");
            foreach (var duplicate in _extras.GroupBy(e => e.Name).Where(g => g.Count() > 1))
                problems.Add($"duplicate expected extra name {duplicate.Key}");
            foreach (var duplicate in _extras.GroupBy(e => (e.Error ? "E|" : "W|") + e.Contains).Where(g => g.Count() > 1))
                problems.Add($"duplicate expected extra level + match substring {duplicate.First().Contains}");
            // 能力标注：拼错、给场景组标能力都是登记表错误（A-3）。
            foreach (var suite in RegisteredSuites)
            {
                if (suite.Capability != null && !TestCapabilities.Known(suite.Capability))
                    problems.Add($"suite {suite.Tag} requires unknown capability '{suite.Capability}'");
                if (suite.SceneAttached && suite.Capability != null)
                    problems.Add($"scene-attached suite {suite.Tag} cannot require a capability");
            }
            // 过滤前的登记项：游戏 extra 必须在完整 profile 有正条数；框架 extra 至少一个 profile 有正条数（否则哪个 profile 都看不到）。
            foreach (var extra in RegisteredExtras)
            {
                if (extra.Game)
                {
                    if (extra.FullCount <= 0)
                        problems.Add($"expected extra '{extra.Name}' is registered by the game provider but has count {extra.FullCount} in the full profile");
                }
                else if (extra.FullCount <= 0 && extra.FrameworkCount <= 0)
                {
                    problems.Add($"expected extra '{extra.Name}' has count 0 in both profiles");
                }
            }
            return problems;
        }

        internal static void EnsureBuilt()
        {
            if (_built || _building) return;
            _building = true;
            try
            {
                _gameAssemblyLoaded = false;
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
                    if (name == null || !name.StartsWith(TestAssemblyPrefix, StringComparison.Ordinal)) continue;
                    if (name == GameplayTestAssembly) _gameAssemblyLoaded = true;
#if UNITY_EDITOR
                    if (name == GameplayTestAssembly && TestCapabilities.DebugAssumeGameTestsMissing)
                    {
                        _gameAssemblyLoaded = false;
                        continue;
                    }
#endif
                    RegisterProviders(assembly);
                }

                BindOptionalSuiteTests();
                RegisteredSuites.Sort((a, b) => a.Ordinal.CompareTo(b.Ordinal));
                RegisteredExtras.Sort((a, b) =>
                {
                    var byOrdinal = a.Ordinal.CompareTo(b.Ordinal);
                    return byOrdinal != 0 ? byOrdinal : string.CompareOrdinal(a.Name, b.Name);
                });

                var expectedProfile = ExpectedProfile;
                var expectedCapabilities = ExpectedCapabilities;
                var declared = new HashSet<string>(expectedCapabilities, StringComparer.Ordinal);
                _profile = expectedProfile;
                ValidateProfile(expectedProfile);
                ValidateCapabilities(expectedCapabilities);
                _skippedCapabilities = TestCapabilities.All
                    .Where(capability => !declared.Contains(capability))
                    .OrderBy(capability => capability, StringComparer.Ordinal)
                    .ToArray();

                if (_profile == TestProfile.Full && _gameAssemblyLoaded && !RegisteredSuites.Any(s => s.Game))
                    BuildProblems.Add($"{GameplayTestAssembly} is loaded but registered no suites");

                _suites = RegisteredSuites
                    .Where(s => _profile == TestProfile.Full || !s.Game)
                    .Select(s => s.WithSkip(SkipReasonFor(s, declared), CapabilityProblemFor(s, declared)))
                    .ToList();
                _extras = RegisteredExtras
                    .Where(e => _profile == TestProfile.Full ? e.FullCount > 0 : e.FrameworkCount > 0)
                    .Where(e => e.Capability == null || !_skippedCapabilities.Contains(e.Capability))
                    .Select(e => new Extra(e.Name, e.Error, e.Contains,
                        _profile == TestProfile.Full ? e.FullCount : e.FrameworkCount, e.Source, e.Bucket, e.Capability))
                    .ToList();
                ValidateExpectedSkip();
                var sceneSuites = _suites.Count(s => s.SceneAttached);
                if (_suites.Take(sceneSuites).Any(s => !s.SceneAttached) || _suites.Skip(sceneSuites).Any(s => s.SceneAttached))
                    BuildProblems.Add("scene-attached suites must be the first entries");
            }
            finally
            {
                _building = false;
                _built = true;
            }
        }

        static void ValidateProfile(TestProfile expected)
        {
            if (expected == TestProfile.Full && !_gameAssemblyLoaded)
                BuildProblems.Add($"expected test profile Full but {GameplayTestAssembly} is not loaded (game tests are not in this build)");
            if (expected == TestProfile.FrameworkOnly && _gameAssemblyLoaded && !_configured)
                BuildProblems.Add($"expected test profile FrameworkOnly but {GameplayTestAssembly} is loaded");
        }

        static void ValidateCapabilities(IReadOnlyList<string> capabilities)
        {
            var reported = new HashSet<string>(StringComparer.Ordinal);
            foreach (string capability in capabilities)
            {
                if (!TestCapabilities.Known(capability))
                {
                    if (reported.Add("unknown:" + capability))
                        BuildProblems.Add($"unknown test capability '{capability}'");
                    continue;
                }
                // N2：至少一个提供者模块在包里即满足；全部不在才是配置错误（不能 SKIP）。
                if (TestCapabilities.Satisfied(capability)) continue;
                if (reported.Add("missing:" + capability))
                    BuildProblems.Add($"test capability {capability} is declared but none of its provider modules " +
                                      $"({Providers(capability)}) is enabled");
            }
        }

        static string SkipReasonFor(Suite suite, HashSet<string> declared)
        {
            if (suite.Tag == "[DailyRewardSmokeTest]" && !SmokeTestRunner.ServerTimeShiftAllowed)
                return SmokeTestRunner.ServerTimeShiftSkipReason;
            if (suite.Capability == null || !TestCapabilities.Known(suite.Capability)) return null;
            return declared.Contains(suite.Capability)
                ? null
                : $"capability {suite.Capability} is not declared by this product";
        }

        static string CapabilityProblemFor(Suite suite, HashSet<string> declared)
        {
            if (suite.Capability == null || !declared.Contains(suite.Capability)) return null;
            if (!TestCapabilities.Known(suite.Capability)) return $"unknown capability {suite.Capability}";
            return TestCapabilities.Satisfied(suite.Capability)
                ? null
                : $"capability {suite.Capability} is declared but none of its provider modules ({Providers(suite.Capability)}) is enabled";
        }

        static string Providers(string capability) =>
            string.Join(", ", TestCapabilities.Modules(capability).Select(TestCapabilities.ModuleId));

        /// <summary>默认时间拨动跳过（未显式开启）：属可选运行条件，不是产品能力缺口，不参与 expectedSkip 能力核对。</summary>
        public static bool IsDefaultOptInSkip(Suite suite) =>
            suite.Tag == "[DailyRewardSmokeTest]" && suite.SkipReason == SmokeTestRunner.ServerTimeShiftSkipReason;

        static void ValidateExpectedSkip()
        {
            if (_configuredExpectedSkip == null) return;
            var expected = _configuredExpectedSkip.OrderBy(tag => tag, StringComparer.Ordinal).ToList();
            var actual = _suites.Where(suite => suite.SkipReason != null && !IsDefaultOptInSkip(suite))
                .Select(suite => suite.Tag).OrderBy(tag => tag, StringComparer.Ordinal).ToList();
            if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
                BuildProblems.Add($"expected skip is [{string.Join(", ", expected)}] but actual skip is [{string.Join(", ", actual)}]");
        }

        /// <summary>可选测试程序集的 provider 登记的真实类型，按 tag 绑到框架 provider 的占位项上。</summary>
        static void BindOptionalSuiteTests()
        {
            if (OptionalSuiteTests.Count == 0) return;
            for (int i = 0; i < RegisteredSuites.Count; i++)
            {
                Suite suite = RegisteredSuites[i];
                if (suite.Test != null) continue;
                if (!OptionalSuiteTests.TryGetValue(suite.Tag, out Type test)) continue;
                RegisteredSuites[i] = suite.WithTest(test);
            }
            foreach (var pair in OptionalSuiteTests)
                if (!RegisteredSuites.Any(suite => suite.Tag == pair.Key))
                    BuildProblems.Add($"optional suite test '{pair.Key}' has no suite entry in the framework provider");
        }

        static void RegisterProviders(Assembly assembly)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = e.Types.Where(t => t != null).ToArray();
            }
            catch (Exception e)
            {
                BuildProblems.Add($"{assembly.GetName().Name}: cannot read types ({e.Message})");
                return;
            }

            foreach (var type in types)
            {
                if (type.GetCustomAttribute<TestSuiteProviderAttribute>() == null) continue;
                var register = type.GetMethod("Register", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null, Type.EmptyTypes, null);
                if (register == null)
                {
                    BuildProblems.Add($"{type.FullName} has [TestSuiteProvider] but no static Register()");
                    continue;
                }
                try
                {
                    register.Invoke(null, null);
                }
                catch (TargetInvocationException e)
                {
                    BuildProblems.Add($"{type.FullName}.Register failed: {e.InnerException?.Message ?? e.Message}");
                }
                catch (Exception e)
                {
                    BuildProblems.Add($"{type.FullName}.Register failed: {e.Message}");
                }
            }
        }

        static void AddSuite(Suite suite)
        {
            if (_built) BuildProblems.Add($"suite {suite.Tag} registered after the list was built");
            else RegisteredSuites.Add(suite);
        }

        static void AddExtra(ExtraDef extra)
        {
            if (_built) BuildProblems.Add($"expected extra {extra.Name} registered after the list was built");
            else RegisteredExtras.Add(extra);
        }
    }
}
