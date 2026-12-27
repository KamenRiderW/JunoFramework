using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets.Settings;

namespace JunoFramework.EditorTools
{
    /// <summary>出包检查表的入口：同一项检查在哪个 runner 里、按什么顺序、什么角色执行。</summary>
    public enum BuildCheckEntry
    {
        /// <summary>出包前检查。</summary>
        Build,
        /// <summary>构建前检查。</summary>
        Preflight,
        /// <summary>正式包内容检查。</summary>
        Release,
    }

    /// <summary>检查项在一次 runner 执行里的角色，决定成功、失败和日志怎么处理。</summary>
    public enum BuildCheckRole
    {
        /// <summary>前置条件：不通过时 Build/Preflight 中止。</summary>
        Precondition,
        /// <summary>普通检查：不通过时 Build/Preflight 中止，Release 记一行后继续。</summary>
        Check,
        /// <summary>准备步骤：执行副作用；只用于 Preflight。</summary>
        Prepare,
        /// <summary>清理步骤：前序全通过后才执行；只用于 Preflight。</summary>
        Cleanup,
        /// <summary>信息项：正常成功不改变总体，行文本进 Release 报告。</summary>
        Info,
        /// <summary>警告项：只记录警告，不改变总体。</summary>
        Warning,
    }

    /// <summary>binding 适用的包型组合；None 表示不限制。</summary>
    [Flags]
    public enum BuildCheckPackages
    {
        /// <summary>不限制包型。</summary>
        None = 0,
        /// <summary>开发包。</summary>
        Development = 1,
        /// <summary>本地测试正式包。</summary>
        ReleaseLocal = 2,
        /// <summary>正式包。</summary>
        Release = 4,
    }

    /// <summary>一次 runner 执行属于哪种包型，由开发包/本地测试正式包参数派生。</summary>
    public enum BuildCheckPackage
    {
        /// <summary>开发包。</summary>
        Development = 1,
        /// <summary>本地测试正式包。</summary>
        ReleaseLocal = 2,
        /// <summary>正式包。</summary>
        Release = 4,
    }

    /// <summary>binding 适用的目标平台组合；None 表示不限制。</summary>
    [Flags]
    public enum BuildCheckTargets
    {
        /// <summary>不限制平台。</summary>
        None = 0,
        /// <summary>安卓。</summary>
        Android = 1,
        /// <summary>WebGL。</summary>
        WebGL = 2,
        /// <summary>Windows（StandaloneWindows64）。</summary>
        Windows = 4,
        /// <summary>iOS。</summary>
        IOS = 8,
    }

    /// <summary>Release 检查在逐项 try/catch 的 Run 内还是 Run 外执行。</summary>
    public enum BuildCheckRunScope
    {
        /// <summary>在 Run 内：异常默认记成该项失败并继续。</summary>
        InsideRun,
        /// <summary>在 Run 外：异常按检查项的策略向上抛。</summary>
        OutsideRun,
    }

    /// <summary>检查项的副作用，用来核对工具元数据里的 Kind 和说明。</summary>
    [Flags]
    public enum BuildCheckEffects
    {
        /// <summary>不允许使用；每个 spec 必须声明具体副作用。</summary>
        None = 0,
        /// <summary>只读：不改项目文件。</summary>
        ReadOnly = 1,
        /// <summary>改项目文件（资产、设置、场景）。</summary>
        ModifiesProject = 2,
        /// <summary>清 Console。</summary>
        ClearsConsole = 4,
        /// <summary>打开场景或预制体。</summary>
        OpensScenes = 8,
        /// <summary>跑外部工具（Luban、protoc、javac 等）。</summary>
        RunsExternalTool = 16,
        /// <summary>写库或临时产物目录。</summary>
        WritesLibraryFiles = 32,
        /// <summary>写字体资源（动态字形）。</summary>
        WritesFont = 64,
    }

    /// <summary>检查委托抛异常时 runner 怎么处理。</summary>
    public enum BuildCheckExceptionPolicy
    {
        /// <summary>不捕获，异常向上传播。</summary>
        Propagate,
        /// <summary>捕获后记成失败并立即中止当前入口。</summary>
        CatchToAbort,
        /// <summary>捕获后记成失败；Release 继续跑下一项，Build/Preflight 仍按失败即停。</summary>
        CatchAsFailure,
        /// <summary>捕获后记成警告并继续，不改变总体。</summary>
        LogWarningAndContinue,
    }

    /// <summary>一项检查在一次执行里的结构化结果状态。</summary>
    public enum BuildCheckStatus
    {
        /// <summary>通过。</summary>
        Pass,
        /// <summary>失败。</summary>
        Fail,
        /// <summary>警告：不改变总体。</summary>
        Warning,
        /// <summary>信息项：正常成功不改变总体。</summary>
        Info,
        /// <summary>准备步骤成功。</summary>
        Prepared,
        /// <summary>清理步骤成功。</summary>
        Cleaned,
    }

    /// <summary>一项检查的身份、委托、副作用和它在各入口的 binding。</summary>
    public sealed class BuildCheckSpec
    {
        /// <summary>检查项的稳定 ID（如 scenes.first）；三个入口共用同一个 ID。</summary>
        public string Id { get; }

        /// <summary>检查项的名字；binding 可以覆盖。</summary>
        public string Name { get; }

        /// <summary>检查项的副作用声明。</summary>
        public BuildCheckEffects Effects { get; }

        /// <summary>检查委托；参数是本次执行的 context，返回结构化结果。</summary>
        public Func<BuildCheckContext, BuildCheckOutcome> Run { get; }

        /// <summary>这项检查在各入口的 binding；每项检查至少一个。</summary>
        public BuildCheckBinding[] Bindings { get; }

        /// <summary>建一项检查：ID、名字、副作用、委托和 binding。</summary>
        public BuildCheckSpec(string id, string name, BuildCheckEffects effects, Func<BuildCheckContext, BuildCheckOutcome> run,
            params BuildCheckBinding[] bindings)
        {
            Id = id;
            Name = name;
            Effects = effects;
            Run = run;
            Bindings = bindings ?? Array.Empty<BuildCheckBinding>();
        }
    }

    /// <summary>一项检查在某个入口的一次登记：顺序、角色、适用条件和失败策略。</summary>
    public sealed class BuildCheckBinding
    {
        /// <summary>这个 binding 属于哪个入口。</summary>
        public BuildCheckEntry Entry { get; }

        /// <summary>入口内的执行序号；同一入口内唯一。</summary>
        public int Order { get; }

        /// <summary>检查在这个入口里的角色。</summary>
        public BuildCheckRole Role { get; }

        /// <summary>Release 输出行的标签；为空时用 Name。</summary>
        public string Label { get; }

        /// <summary>覆盖 spec 的名字；为空时用 spec.Name。</summary>
        public string Name { get; }

        /// <summary>适用的包型；None 表示不限制。</summary>
        public BuildCheckPackages Packages { get; }

        /// <summary>适用的平台；None 表示不限制。</summary>
        public BuildCheckTargets Targets { get; }

        /// <summary>只在 context.CheckProtocolVersion 为 true 时执行。</summary>
        public bool OnlyIfCheckProtocolVersion { get; }

        /// <summary>Release 的 Run 内/外；Build/Preflight 忽略。</summary>
        public BuildCheckRunScope RunScope { get; }

        /// <summary>检查抛异常时的处理策略；Release 的 Run 内默认 CatchAsFailure，其余默认 Propagate。</summary>
        public BuildCheckExceptionPolicy ExceptionPolicy { get; }

        /// <summary>CatchToAbort 的失败文本；为空时用“检查出错：{异常消息}”。</summary>
        public Func<Exception, string> FailureText { get; }

        /// <summary>Release 行渲染；Release binding 必须提供，优先于 outcome.Line。</summary>
        public Func<BuildCheckOutcome, string> ReleaseLine { get; }

        /// <summary>所属的检查项，由 BuildCheckTable 在构造时填上。</summary>
        internal BuildCheckSpec Spec { get; set; }

        /// <summary>建一个 binding：入口、顺序、角色，其余条件和策略可选。</summary>
        public BuildCheckBinding(BuildCheckEntry entry, int order, BuildCheckRole role,
            BuildCheckPackages packages = BuildCheckPackages.None, BuildCheckTargets targets = BuildCheckTargets.None,
            bool onlyIfCheckProtocolVersion = false, BuildCheckRunScope runScope = BuildCheckRunScope.InsideRun,
            BuildCheckExceptionPolicy? exceptionPolicy = null, string label = null, string name = null,
            Func<Exception, string> failureText = null, Func<BuildCheckOutcome, string> releaseLine = null)
        {
            Entry = entry;
            Order = order;
            Role = role;
            Packages = packages;
            Targets = targets;
            OnlyIfCheckProtocolVersion = onlyIfCheckProtocolVersion;
            RunScope = runScope;
            ExceptionPolicy = exceptionPolicy ?? (entry == BuildCheckEntry.Release && runScope == BuildCheckRunScope.InsideRun
                ? BuildCheckExceptionPolicy.CatchAsFailure
                : BuildCheckExceptionPolicy.Propagate);
            Label = label;
            Name = name;
            FailureText = failureText;
            ReleaseLine = releaseLine;
        }
    }

    /// <summary>一次 runner 执行的输入：入口、包型、平台和检查之间传递的产出。</summary>
    public sealed class BuildCheckContext
    {
        /// <summary>这次执行的入口。</summary>
        public BuildCheckEntry Entry { get; set; }

        /// <summary>人类可读的操作名（出开发包、完整构建、正式包内容检查等）。</summary>
        public string Operation { get; set; }

        /// <summary>Addressables 设置；只在需要的检查里读。</summary>
        public AddressableAssetSettings Settings { get; set; }

        /// <summary>本次执行的目标平台。</summary>
        public BuildTarget Target { get; set; }

        /// <summary>是否开发包。</summary>
        public bool Development { get; set; }

        /// <summary>是否本地测试正式包。</summary>
        public bool LocalTest { get; set; }

        /// <summary>
        /// 是否离线包（JUNOFRAMEWORK_OFFLINE，3a-3a）：CheckFirstScene 读 _offlineFirstSceneKey，不读 _firstSceneKey；
        /// 其它检查按同样的开发包/正式包口径跑。默认 false，不改变现有构造。
        /// </summary>
        public bool Offline { get; set; }

        /// <summary>是否检查协议版本。</summary>
        public bool CheckProtocolVersion { get; set; }

        BuildPlan _plan;
        BuildTargetFacts _targetFacts;

        /// <summary>
        /// 产品构建的计划（plan §4.2）：产品出包/Preflight 时由 ProductBuildRunner 的 scope 注入。
        /// 和 <see cref="TargetFacts"/> 互斥；<see cref="ProductId"/> 从这里派生，不单独存。
        /// editor-all 是合成 profile，不是产品，不能填在这里。
        /// </summary>
        public BuildPlan BuildPlan
        {
            get => _plan;
            set
            {
                if (value != null && _targetFacts != null)
                    throw new InvalidOperationException("BuildCheckContext：BuildPlan 和 TargetFacts 只能有一个来源。");
                if (value != null && (!value.IsProduct || value.Product == null))
                    throw new InvalidOperationException("BuildCheckContext：BuildPlan 只接受产品计划（editor-all 不是产品）。");
                _plan = value;
            }
        }

        /// <summary>
        /// 旧菜单 / 正式包内容检查 / 独立检查的事实来源（target/distribution/backend/update，plan §4.2）。
        /// 和 <see cref="BuildPlan"/> 互斥；产品构建不要用它冒充计划。
        /// </summary>
        public BuildTargetFacts TargetFacts
        {
            get => _targetFacts;
            set
            {
                if (value != null && _plan != null)
                    throw new InvalidOperationException("BuildCheckContext：BuildPlan 和 TargetFacts 只能有一个来源。");
                _targetFacts = value;
            }
        }

        /// <summary>产品 id；非产品上下文为 null。</summary>
        public string ProductId => _plan?.Product?.Id;

        /// <summary>检查读事实的统一入口：产品计划派生，或旧入口的 TargetFacts；都没有返回 null（测试夹具的兼容路径）。</summary>
        public BuildTargetFacts Facts => _targetFacts ?? (_plan != null && _plan.IsProduct ? BuildTargetFacts.FromPlan(_plan) : null);

        /// <summary>由 Development/LocalTest 派生的包型。</summary>
        public BuildCheckPackage Package { get; private set; }

        /// <summary>由 Target 派生的目标平台掩码。</summary>
        public BuildCheckTargets TargetMask { get; private set; }

        /// <summary>只给协议版本检查的 profile 名。</summary>
        public string ProtocolProfileName { get; set; }

        /// <summary>只给协议版本检查的分发方式。</summary>
        public AssetConventions.DistributionMode ProtocolDistributionMode { get; set; }

        /// <summary>包里的场景；由 scenes.build-settings 写入。</summary>
        public string[] Scenes { get; set; }

        /// <summary>第一个场景；由 scenes.first 写入。</summary>
        public string FirstScene { get; set; }

        /// <summary>
        /// 这次构建用来解析模块配置的 JSON 全路径（N1）：ProductBuildRunner 在进入 BuildPlanScope 前注入
        /// <see cref="ModuleResolveOptions"/>，context 构造时快照；菜单/旧入口用默认模块 JSON。
        /// 测试能力→提供者检查（G6-M4）也读同一份路径，避免自定义 modulesPath 的产品绕过检查。
        /// </summary>
        public string ModulesPath { get; set; }

        /// <summary>这次构建的项目根（N1）：注入时按注入值，否则默认项目根；相对 modulesPath 按它解析。</summary>
        public string ProjectRoot { get; set; }

        static ModuleResolveOptions _productResolveOptions;

        /// <summary>产品构建注入解析选项（N1）；ProductBuildRunner 在 PlayerBuild 前调用，finally 清掉。</summary>
        internal static void PushProductResolveOptions(ModuleResolveOptions options) => _productResolveOptions = options;

        /// <summary>清掉产品构建注入的解析选项；之后的检查/菜单回到默认路径。</summary>
        internal static void PopProductResolveOptions() => _productResolveOptions = null;

        /// <summary>当前产品构建的模块 JSON 全路径（N1）：注入值按注入的项目根解析，否则默认模块 JSON。</summary>
        public static string CurrentModulesPath =>
            _productResolveOptions != null ? _productResolveOptions.FullModulesPath : BuildPaths.Resolve(JunoFrameworkModuleCatalog.ModulesPath);

        /// <summary>当前产品构建的项目根（N1）：注入值或默认项目根。</summary>
        public static string CurrentProjectRoot =>
            _productResolveOptions != null ? _productResolveOptions.FullProjectRoot : BuildPaths.ProjectRoot;

        /// <summary>按入口、平台和开发包参数建 context，并派生 Package/TargetMask。</summary>
        public BuildCheckContext(BuildCheckEntry entry, string operation, BuildTarget target, bool development, bool localTest,
            bool checkProtocolVersion)
        {
            Entry = entry;
            Operation = operation;
            Target = target;
            Development = development;
            LocalTest = localTest;
            CheckProtocolVersion = checkProtocolVersion;
            Package = BuildCheckTable.PackageFor(development, localTest);
            TargetMask = BuildCheckTable.TargetMaskFor(target);
            ModulesPath = CurrentModulesPath;
            ProjectRoot = CurrentProjectRoot;
        }
    }

    /// <summary>检查委托的返回值：是否通过、失败原因、成功说明、行文本和警告。</summary>
    public sealed class BuildCheckOutcome
    {
        /// <summary>是否通过；Info/Warning 的正常路径也返回 true。</summary>
        public bool Ok { get; set; } = true;

        /// <summary>失败原因（中止文本或 Release 失败行）。</summary>
        public string Problem { get; set; }

        /// <summary>成功说明，进 checksReport。</summary>
        public string Report { get; set; }

        /// <summary>Release 简单行；binding.ReleaseLine 优先于它。</summary>
        public string Line { get; set; }

        /// <summary>非致命警告（如版本要求检查）。</summary>
        public string Warning { get; set; }

        /// <summary>菜单模式要显示全部严重级时用（如 check.keys）。</summary>
        public List<string> AllProblems { get; set; }

        /// <summary>建一个成功的返回值：成功说明和行文本可选。</summary>
        public static BuildCheckOutcome Success(string report = null, string line = null) =>
            new BuildCheckOutcome { Ok = true, Report = report, Line = line };

        /// <summary>建一个失败的返回值：失败原因和行文本可选。</summary>
        public static BuildCheckOutcome Failure(string problem, string line = null) =>
            new BuildCheckOutcome { Ok = false, Problem = problem, Line = line };

        /// <summary>建一个警告的返回值：警告文本进 Warning，成功说明可选。</summary>
        public static BuildCheckOutcome Warn(string warning, string report = null) =>
            new BuildCheckOutcome { Ok = true, Warning = warning, Report = report };
    }

    /// <summary>runner 执行一项 binding 后的结构化结果，供报告渲染和测试断言。</summary>
    public sealed class BuildCheckResult
    {
        /// <summary>所属入口。</summary>
        public BuildCheckEntry Entry { get; }

        /// <summary>检查项 ID。</summary>
        public string Id { get; }

        /// <summary>检查项名字（binding 覆盖后的）。</summary>
        public string Name { get; }

        /// <summary>Release 行标签（为空时用 Name）。</summary>
        public string Label { get; }

        /// <summary>入口内的执行序号。</summary>
        public int Order { get; }

        /// <summary>检查在这个入口里的角色。</summary>
        public BuildCheckRole Role { get; }

        /// <summary>执行结果状态。</summary>
        public BuildCheckStatus Status { get; }

        /// <summary>失败原因；通过时为空。</summary>
        public string Problem { get; }

        /// <summary>成功说明。</summary>
        public string Report { get; }

        /// <summary>Release 行（binding.ReleaseLine 优先）；不输出行的检查为空。</summary>
        public string Line { get; }

        /// <summary>检查抛出的异常；没有异常时为空。</summary>
        public Exception Exception { get; }

        /// <summary>由 runner 填写一项执行结果。</summary>
        internal BuildCheckResult(BuildCheckBinding binding, BuildCheckStatus status, string problem = null, string report = null,
            string line = null, Exception exception = null)
        {
            Entry = binding.Entry;
            Order = binding.Order;
            Role = binding.Role;
            Id = binding.Spec != null ? binding.Spec.Id : null;
            Name = !string.IsNullOrEmpty(binding.Name) ? binding.Name : binding.Spec != null ? binding.Spec.Name : null;
            Label = !string.IsNullOrEmpty(binding.Label) ? binding.Label : Name;
            Status = status;
            Problem = problem;
            Report = report;
            Line = line;
            Exception = exception;
        }

        /// <summary>是不是失败结果。</summary>
        public bool Failed => Status == BuildCheckStatus.Fail;
    }

    /// <summary>出包检查的定义表：校验配置、按入口和条件挑出要执行的 binding。</summary>
    public sealed class BuildCheckTable
    {
        /// <summary>协议版本检查的 ID；OnlyIfCheckProtocolVersion 只允许出现在它上面。</summary>
        public const string ProtocolVersionSpecId = "preflight.protocol-version";

        /// <summary>Release 的 Run 外信息行 ID。</summary>
        public const string HeatCodeInfoSpecId = "release.heat-code-info";

        /// <summary>Release 的 Run 内信息行 ID。</summary>
        public const string AddressablesInfoSpecId = "release.addressables-info";

        /// <summary>Release 的依赖分析信息行 ID：内部 catch，正常只影响这一行。</summary>
        public const string DependenciesInfoSpecId = "release.dependencies-info";

        const string ScenesBuildSettingsSpecId = "scenes.build-settings";
        const string ScenesFirstSpecId = "scenes.first";
        const string ScenesCamerasSpecId = "scenes.cameras";
        const string PreflightSettingsSpecId = "preflight.settings";
        const string RecoverLeftoversSpecId = "preflight.recover-leftovers";
        const string AtlasOrganizeSpecId = "preflight.atlas-organize";
        const string KeyValidationSpecId = "preflight.key-validation";
        const string ClearFontSpecId = "preflight.clear-font";

        readonly BuildCheckSpec[] _specs;

        /// <summary>表里的检查项；顺序不影响执行，执行顺序由 binding.Order 决定。</summary>
        public IReadOnlyList<BuildCheckSpec> Specs => _specs;

        /// <summary>用一组检查项建表，并给每个 binding 填上所属的 spec。</summary>
        public BuildCheckTable(IEnumerable<BuildCheckSpec> specs)
        {
            _specs = specs == null ? Array.Empty<BuildCheckSpec>() : specs.ToArray();
            foreach (var spec in _specs)
            {
                if (spec == null || spec.Bindings == null) continue;
                foreach (var binding in spec.Bindings)
                    if (binding != null) binding.Spec = spec;
            }
        }

        /// <summary>由开发包/本地测试参数派生包型：开发包优先，其次本地测试正式包，否则正式包。</summary>
        public static BuildCheckPackage PackageFor(bool development, bool localTest) =>
            development ? BuildCheckPackage.Development : localTest ? BuildCheckPackage.ReleaseLocal : BuildCheckPackage.Release;

        /// <summary>由 BuildTarget 派生平台掩码；只支持 Windows、安卓、WebGL、iOS。</summary>
        public static BuildCheckTargets TargetMaskFor(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.Android: return BuildCheckTargets.Android;
                case BuildTarget.WebGL: return BuildCheckTargets.WebGL;
                case BuildTarget.StandaloneWindows64: return BuildCheckTargets.Windows;
                case BuildTarget.iOS: return BuildCheckTargets.IOS;
                default:
                    throw new ArgumentOutOfRangeException(nameof(target), target, "检查表只支持 Windows、安卓、WebGL、iOS。");
            }
        }

        /// <summary>一个 binding 是否适用于这次执行：入口、包型、平台和协议版本开关都要对上。</summary>
        public bool Matches(BuildCheckBinding binding, BuildCheckContext context)
        {
            if (binding == null || context == null || binding.Entry != context.Entry) return false;
            if (binding.Packages != BuildCheckPackages.None && (binding.Packages & (BuildCheckPackages)context.Package) == 0) return false;
            if (binding.Targets != BuildCheckTargets.None && (binding.Targets & context.TargetMask) == 0) return false;
            if (binding.OnlyIfCheckProtocolVersion && !context.CheckProtocolVersion) return false;
            return true;
        }

        /// <summary>这次执行要跑的全部 binding，按 Order 从小到大；不适用条件的不返回。</summary>
        public IReadOnlyList<BuildCheckBinding> BindingsFor(BuildCheckContext context)
        {
            var result = new List<BuildCheckBinding>();
            if (context == null) return result;
            foreach (var spec in _specs)
            {
                if (spec == null || spec.Bindings == null) continue;
                foreach (var binding in spec.Bindings)
                    if (Matches(binding, context)) result.Add(binding);
            }
            result.Sort((a, b) => a.Order.CompareTo(b.Order));
            return result;
        }

        /// <summary>校验整张表；返回问题清单，空表示可以执行。</summary>
        public List<string> Validate()
        {
            var problems = new List<string>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var entrySpecs = new HashSet<string>(StringComparer.Ordinal);
            var orders = new HashSet<string>(StringComparer.Ordinal);
            var all = new List<KeyValuePair<BuildCheckSpec, BuildCheckBinding>>();
            bool hasHeatCode = false;
            int outsideRunCount = 0;

            foreach (var spec in _specs)
            {
                if (spec == null)
                {
                    problems.Add("检查表里有空的 spec。");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(spec.Id)) problems.Add("spec 的 Id 为空。");
                else if (!ids.Add(spec.Id)) problems.Add($"spec ID 重复：{spec.Id}。");
                if (string.IsNullOrWhiteSpace(spec.Name)) problems.Add($"spec {DisplayId(spec)} 的 Name 为空。");
                if (spec.Run == null) problems.Add($"spec {DisplayId(spec)} 没有 Run 委托。");
                ValidateEffects(spec, problems);

                if (spec.Bindings == null || spec.Bindings.Length == 0)
                {
                    problems.Add($"spec {DisplayId(spec)} 没有 binding。");
                    continue;
                }
                foreach (var binding in spec.Bindings)
                {
                    if (binding == null)
                    {
                        problems.Add($"spec {DisplayId(spec)} 有空的 binding。");
                        continue;
                    }
                    all.Add(new KeyValuePair<BuildCheckSpec, BuildCheckBinding>(spec, binding));

                    if (!Enum.IsDefined(typeof(BuildCheckEntry), binding.Entry))
                    {
                        problems.Add($"binding 的 Entry 未定义：{binding.Entry}（spec {DisplayId(spec)}）。");
                        continue;
                    }
                    if (!Enum.IsDefined(typeof(BuildCheckRole), binding.Role))
                    {
                        problems.Add($"binding 的 Role 未定义：{binding.Role}（{binding.Entry}/{DisplayId(spec)}）。");
                        continue;
                    }
                    if (!RoleAllowed(binding.Entry, binding.Role))
                        problems.Add($"角色 {binding.Role} 不能用于 {binding.Entry}：{DisplayId(spec)} order {binding.Order}。");

                    if (!entrySpecs.Add(binding.Entry + "\0" + spec.Id))
                        problems.Add($"同一入口重复登记同一 spec：{binding.Entry}/{DisplayId(spec)}。");
                    if (!orders.Add(binding.Entry + "\0" + binding.Order))
                        problems.Add($"{binding.Entry} 的 order 重复：{binding.Order}（spec {DisplayId(spec)}）。");

                    ValidateConditions(spec, binding, problems);

                    if (binding.Entry == BuildCheckEntry.Release)
                    {
                        if (binding.ReleaseLine == null)
                            problems.Add($"Release binding 必须提供 ReleaseLine：{DisplayId(spec)} order {binding.Order}。");
                        if (binding.RunScope == BuildCheckRunScope.OutsideRun) outsideRunCount++;
                        if (binding.RunScope == BuildCheckRunScope.OutsideRun && binding.Role != BuildCheckRole.Info)
                            problems.Add($"OutsideRun 只允许 Info：{DisplayId(spec)} order {binding.Order} 是 {binding.Role}。");
                        if (binding.RunScope == BuildCheckRunScope.OutsideRun &&
                            binding.ExceptionPolicy != BuildCheckExceptionPolicy.Propagate)
                            problems.Add($"OutsideRun 的异常策略必须是 Propagate：{DisplayId(spec)} order {binding.Order}。");
                        if (spec.Id == HeatCodeInfoSpecId)
                        {
                            hasHeatCode = true;
                            if (binding.RunScope != BuildCheckRunScope.OutsideRun)
                                problems.Add($"{HeatCodeInfoSpecId} 必须是 OutsideRun：order {binding.Order}。");
                        }
                        if (spec.Id == AddressablesInfoSpecId && binding.RunScope != BuildCheckRunScope.InsideRun)
                            problems.Add($"{AddressablesInfoSpecId} 必须是 InsideRun：order {binding.Order}。");
                        if (spec.Id == AddressablesInfoSpecId &&
                            binding.ExceptionPolicy != BuildCheckExceptionPolicy.CatchAsFailure)
                            problems.Add($"{AddressablesInfoSpecId} 的异常策略必须是 CatchAsFailure：order {binding.Order}。");
                        if (spec.Id == DependenciesInfoSpecId && binding.RunScope != BuildCheckRunScope.InsideRun)
                            problems.Add($"{DependenciesInfoSpecId} 必须是 InsideRun：order {binding.Order}。");
                        if (spec.Id == DependenciesInfoSpecId &&
                            binding.ExceptionPolicy != BuildCheckExceptionPolicy.CatchAsFailure)
                            problems.Add($"{DependenciesInfoSpecId} 的异常策略必须是 CatchAsFailure：order {binding.Order}。");
                    }

                    if (spec.Id == AtlasOrganizeSpecId)
                    {
                        if (binding.Entry == BuildCheckEntry.Preflight &&
                            binding.ExceptionPolicy != BuildCheckExceptionPolicy.CatchToAbort)
                            problems.Add($"{AtlasOrganizeSpecId} 在 Preflight 的异常策略必须是 CatchToAbort：order {binding.Order}。");
                        if (binding.Entry == BuildCheckEntry.Release &&
                            binding.ExceptionPolicy != BuildCheckExceptionPolicy.CatchAsFailure)
                            problems.Add($"{AtlasOrganizeSpecId} 在 Release 的异常策略必须是 CatchAsFailure：order {binding.Order}。");
                    }
                }
            }

            bool hasRelease = all.Any(p => p.Value.Entry == BuildCheckEntry.Release);
            if (all.Count == 0)
                problems.Add("检查表没有任何 binding。");
            if (hasRelease && !hasHeatCode)
                problems.Add($"Release 必须有 {HeatCodeInfoSpecId}（OutsideRun 的 Info binding）。");
            else if (hasRelease && outsideRunCount != 1)
                problems.Add($"Release 要恰好有一条 OutsideRun（当前 {outsideRunCount} 条）。");

            ValidateOrdering(all, problems);
            ValidateReachability(all, problems);
            return problems;
        }

        static void ValidateEffects(BuildCheckSpec spec, List<string> problems)
        {
            const BuildCheckEffects all = BuildCheckEffects.ReadOnly | BuildCheckEffects.ModifiesProject | BuildCheckEffects.ClearsConsole |
                                           BuildCheckEffects.OpensScenes | BuildCheckEffects.RunsExternalTool |
                                           BuildCheckEffects.WritesLibraryFiles | BuildCheckEffects.WritesFont;
            if (spec.Effects == BuildCheckEffects.None)
                problems.Add($"spec {DisplayId(spec)} 没有声明 Effects。");
            if ((spec.Effects & ~all) != 0)
                problems.Add($"spec {DisplayId(spec)} 有未定义的 Effects 位：{spec.Effects}。");
            if ((spec.Effects & BuildCheckEffects.ReadOnly) != 0 && spec.Effects != BuildCheckEffects.ReadOnly)
                problems.Add($"spec {DisplayId(spec)} 的 ReadOnly 不能和其他 Effects 位组合：{spec.Effects}。");
        }

        static void ValidateConditions(BuildCheckSpec spec, BuildCheckBinding binding, List<string> problems)
        {
            const BuildCheckPackages allPackages = BuildCheckPackages.Development | BuildCheckPackages.ReleaseLocal | BuildCheckPackages.Release;
            const BuildCheckTargets allTargets = BuildCheckTargets.Android | BuildCheckTargets.WebGL | BuildCheckTargets.Windows |
                                                 BuildCheckTargets.IOS;
            if ((binding.Packages & ~allPackages) != 0)
                problems.Add($"binding 的 Packages 有未定义的位：{binding.Packages}（{binding.Entry}/{DisplayId(spec)}）。");
            if (binding.Entry == BuildCheckEntry.Preflight && binding.Packages != BuildCheckPackages.None)
                problems.Add($"Preflight 不支持包型条件：{DisplayId(spec)} order {binding.Order}（Preflight 的 context 包型固定为 Release）。");
            if ((binding.Targets & ~allTargets) != 0)
                problems.Add($"binding 的 Targets 有未定义的位：{binding.Targets}（{binding.Entry}/{DisplayId(spec)}）。");

            bool protocolVersion = spec.Id == ProtocolVersionSpecId;
            if (binding.OnlyIfCheckProtocolVersion)
            {
                if (!protocolVersion || binding.Entry != BuildCheckEntry.Preflight)
                    problems.Add($"OnlyIfCheckProtocolVersion 只允许出现在 Preflight 的 {ProtocolVersionSpecId} 上：" +
                                 $"{binding.Entry}/{DisplayId(spec)} order {binding.Order}。");
            }
            else if (protocolVersion && binding.Entry == BuildCheckEntry.Preflight)
            {
                problems.Add($"Preflight 的 {ProtocolVersionSpecId} 必须设置 OnlyIfCheckProtocolVersion：order {binding.Order}。");
            }
            else if (protocolVersion && binding.Entry == BuildCheckEntry.Release)
            {
                // Release 固定按 Production 比，不受 checkProtocolVersion 门控；false 是正确值。
            }
        }

        static void ValidateOrdering(List<KeyValuePair<BuildCheckSpec, BuildCheckBinding>> all, List<string> problems)
        {
            var build = all.Where(p => p.Value.Entry == BuildCheckEntry.Build).ToList();
            if (build.Count > 0)
            {
                if (build.All(p => p.Key.Id != ScenesBuildSettingsSpecId))
                    problems.Add($"Build 必须包含 producer spec：{ScenesBuildSettingsSpecId}。");
                if (build.All(p => p.Key.Id != ScenesFirstSpecId))
                    problems.Add($"Build 必须包含 producer spec：{ScenesFirstSpecId}。");
                var buildSettings = Find(build, ScenesBuildSettingsSpecId);
                var cameras = Find(build, ScenesCamerasSpecId);
                if (buildSettings != null && cameras != null && buildSettings.Order > cameras.Order)
                    problems.Add($"producer 顺序错误：{ScenesBuildSettingsSpecId}（{buildSettings.Order}）要早于 " +
                                 $"{ScenesCamerasSpecId}（{cameras.Order}）。");
            }

            var preflight = all.Where(p => p.Value.Entry == BuildCheckEntry.Preflight).ToList();
            if (preflight.Count > 0)
            {
                var settings = Find(preflight, PreflightSettingsSpecId);
                if (settings == null)
                {
                    problems.Add($"Preflight 必须包含 {PreflightSettingsSpecId}。");
                }
                else if (preflight.Any(p => p.Value.Order < settings.Order))
                {
                    problems.Add($"{PreflightSettingsSpecId} 必须是 Preflight 的第一项：当前 order {settings.Order}。");
                }
                var recover = Find(preflight, RecoverLeftoversSpecId);
                var atlas = Find(preflight, AtlasOrganizeSpecId);
                var key = Find(preflight, KeyValidationSpecId);
                var clearFont = Find(preflight, ClearFontSpecId);
                if (recover != null && atlas != null && recover.Order > atlas.Order)
                    problems.Add($"producer 顺序错误：{RecoverLeftoversSpecId}（{recover.Order}）要早于 " +
                                 $"{AtlasOrganizeSpecId}（{atlas.Order}）。");
                if (atlas != null && key != null && atlas.Order > key.Order)
                    problems.Add($"producer 顺序错误：{AtlasOrganizeSpecId}（{atlas.Order}）要早于 " +
                                 $"{KeyValidationSpecId}（{key.Order}）。");
                if (clearFont != null && preflight.Any(p => p.Value.Order > clearFont.Order))
                    problems.Add($"{ClearFontSpecId} 必须是 Preflight 的最后一项：当前 order {clearFont.Order}。");
            }

            var release = all.Where(p => p.Value.Entry == BuildCheckEntry.Release).ToList();
            var releaseAtlas = Find(release, AtlasOrganizeSpecId);
            var releaseKey = Find(release, KeyValidationSpecId);
            if (releaseAtlas != null && releaseKey != null && releaseAtlas.Order > releaseKey.Order)
                problems.Add($"producer 顺序错误：{AtlasOrganizeSpecId}（{releaseAtlas.Order}）要早于 " +
                             $"{KeyValidationSpecId}（{releaseKey.Order}）。");
        }

        static void ValidateReachability(List<KeyValuePair<BuildCheckSpec, BuildCheckBinding>> all, List<string> problems)
        {
            foreach (var pair in all)
            {
                if (IsReachable(pair.Value)) continue;
                problems.Add($"binding 在任何包型/平台组合下都不会执行：{pair.Value.Entry}/{DisplayId(pair.Key)} " +
                             $"order {pair.Value.Order}。");
            }
        }

        static bool IsReachable(BuildCheckBinding binding)
        {
            var packages = binding.Entry == BuildCheckEntry.Build
                ? new[] { BuildCheckPackage.Development, BuildCheckPackage.ReleaseLocal, BuildCheckPackage.Release }
                : new[] { BuildCheckPackage.Release };
            var targets = new[] { BuildTarget.Android, BuildTarget.WebGL, BuildTarget.StandaloneWindows64, BuildTarget.iOS };
            foreach (var package in packages)
            {
                bool development = package == BuildCheckPackage.Development;
                bool localTest = package == BuildCheckPackage.ReleaseLocal;
                foreach (var target in targets)
                {
                    var context = new BuildCheckContext(binding.Entry, "Validate", target, development, localTest, true);
                    if (MatchesStatic(binding, context)) return true;
                }
            }
            return false;
        }

        static bool MatchesStatic(BuildCheckBinding binding, BuildCheckContext context)
        {
            if (binding.Entry != context.Entry) return false;
            if (binding.Packages != BuildCheckPackages.None && (binding.Packages & (BuildCheckPackages)context.Package) == 0) return false;
            if (binding.Targets != BuildCheckTargets.None && (binding.Targets & context.TargetMask) == 0) return false;
            if (binding.OnlyIfCheckProtocolVersion && !context.CheckProtocolVersion) return false;
            return true;
        }

        static BuildCheckBinding Find(List<KeyValuePair<BuildCheckSpec, BuildCheckBinding>> list, string id)
        {
            foreach (var pair in list)
                if (pair.Key.Id == id) return pair.Value;
            return null;
        }

        static bool RoleAllowed(BuildCheckEntry entry, BuildCheckRole role)
        {
            switch (entry)
            {
                case BuildCheckEntry.Build: return role == BuildCheckRole.Precondition || role == BuildCheckRole.Check;
                case BuildCheckEntry.Preflight:
                    return role == BuildCheckRole.Precondition || role == BuildCheckRole.Check ||
                           role == BuildCheckRole.Prepare || role == BuildCheckRole.Cleanup;
                case BuildCheckEntry.Release:
                    return role == BuildCheckRole.Check || role == BuildCheckRole.Info || role == BuildCheckRole.Warning;
                default: return false;
            }
        }

        static string DisplayId(BuildCheckSpec spec) => spec != null && !string.IsNullOrEmpty(spec.Id) ? spec.Id : "（无 ID）";
    }
}
