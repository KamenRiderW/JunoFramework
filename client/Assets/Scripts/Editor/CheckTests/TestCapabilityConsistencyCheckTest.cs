using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 测试能力表检查：生成表与模块 JSON 的 providesCapabilities 对账。
    /// <c>TestCapabilityTable</c>（<c>Assets/Scripts/Tests/Generated/TestCapabilityTable.cs</c>）
    /// 由本文件的生成器生成，<c>TestCapabilities</c> 只读这份生成表；
    /// 这里对账生成表（经 <c>TestCapabilities</c>）和模块 JSON，生成表过期/改名/缺提供者/未知能力都要红。
    /// N1：检查接受自定义 modulesPath/projectRoot（ProductBuildRunner 从 ResolveOptions 注入，经 BuildCheckContext 传递）；
    /// N2：能力满足 = 至少一个启用的提供者模块（构建期按 plan.Modules.Enabled，运行时按编译进包的模块宏），
    /// 不再要求全部提供者；单提供者产品是正例，零提供者是负例。
    /// CheckTest 跑全量正反例；构建期入口（OnPreprocessBuild）只对当前产品在 BuildPlan 里声明的能力对账，
    /// 产品没有声明能力（仅框架层 capabilities=[]）或没有产品 scope 时跳过，不拦新项目的构建。
    /// </summary>
    public static class TestCapabilityConsistencyCheckTest
    {
        const string Tag = "[TestCapabilityConsistencyCheckTest]";
        const string TestCapabilitiesTypeName = "JunoFramework.Tests.TestCapabilities";
        const string TestFrameworkAssemblyName = "JunoFramework.Tests.Framework";
        const string TestFrameworkAsmdef = "Assets/Scripts/Tests/JunoFramework.Tests.Framework.asmdef";

        /// <summary>M4 生成表的位置（项目相对路径）；改模块 JSON 后用 <see cref="RegenerateTable"/> 重新生成。</summary>
        public const string GeneratedTablePath = "Assets/Scripts/Tests/Generated/TestCapabilityTable.cs";

        static int _pass, _fail;
        static readonly List<string> _failed = new List<string>();

        /// <summary>一条框架侧的能力要求：能力名 + 必须启用的模块 id（从 JUNOFRAMEWORK_MODULE_* 宏名转来）。</summary>
        public sealed class CapabilityRule
        {
            /// <summary>能力名（如 Server）。</summary>
            public string Capability;

            /// <summary>框架测试表要求提供这个能力的模块 id（如 game-net、game-login）。</summary>
            public IReadOnlyList<string> Modules;

            /// <summary>建一条能力要求。</summary>
            public CapabilityRule(string capability, IReadOnlyList<string> modules)
            {
                Capability = capability;
                Modules = modules ?? Array.Empty<string>();
            }
        }

        /// <summary>一个模块在 JSON/catalog 里声明的 providesCapabilities。</summary>
        public sealed class ModuleProviders
        {
            /// <summary>模块 id（如 game-net）。</summary>
            public string ModuleId;

            /// <summary>这个模块声明提供的能力。</summary>
            public IReadOnlyList<string> Capabilities;

            /// <summary>建一个模块声明。</summary>
            public ModuleProviders(string moduleId, IReadOnlyList<string> capabilities)
            {
                ModuleId = moduleId;
                Capabilities = capabilities ?? Array.Empty<string>();
            }
        }

        internal enum TableRead
        {
            Ok,
            Skipped,
            Broken,
        }

        /// <summary>
        /// 提供者三态（默认重载判框架模块 <c>JunoFrameworkModuleCatalog.CreateFrameworkModules()</c> ∪ 仓库 JunoFrameworkModules.json 的 modules 的 providesCapabilities；不看 id 前缀）：
        /// TryLoad 成功且任一 providesCapabilities 非空 → HasProviders；全部为空 → NoProviders（仅框架层模板/新项目占位）；
        /// TryLoad 失败/非法 → Indeterminate（不得当无提供者跳过，表/仓库用例照跑报错）；三参重载可显式传 frameworkModules（JSON-only 用例传空列表）。
        /// </summary>
        internal enum ModuleProviderProbe
        {
            HasProviders,
            NoProviders,
            Indeterminate,
        }

        /// <summary>门控动作：Run=运行；Skip=环境形状不适用，跳过并记一条可见 PASS 说明；Kill=没有框架测试表（只带框架层时没有框架测试），整组跳过。</summary>
        internal enum TableGateAction
        {
            Run,
            Skip,
            Kill,
        }

        internal sealed class TableGateItem
        {
            public readonly TableGateAction Action;
            public readonly string Reason;

            public TableGateItem(TableGateAction action, string reason)
            {
                Action = action;
                Reason = reason ?? "";
            }
        }

        /// <summary>DecideTableGate 的返回值：按用例方法名逐项给 run/skip/kill 与跳过原因。</summary>
        internal sealed class TableGatePlan
        {
            readonly Dictionary<string, TableGateItem> _items = new Dictionary<string, TableGateItem>(StringComparer.Ordinal);

            public TableGateItem this[string caseName] => _items[caseName];
            public IEnumerable<string> CaseNames => _items.Keys;

            internal void Add(string caseName, TableGateAction action, string reason = "") =>
                _items.Add(caseName, new TableGateItem(action, reason));
        }

        /// <summary>
        /// 跑正反例：按环境（框架测试表读取结果 + 仓库模块 JSON 提供者三态 + 表里有没有规则/Server 规则）逐项决定运行或跳过；
        /// 纯合成 9 项始终运行；DecideTableGate/ModuleProviderProbe 的合成正反例始终运行。返回 PASS/FAIL 摘要。
        /// </summary>
        public static string Run()
        {
            _pass = _fail = 0;
            _failed.Clear();
            try
            {
                List<CapabilityRule> rules = ReadFrameworkTable(BuildPaths.ProjectRoot, out TableRead read, out string readProblem);
                bool tableHasRules = rules.Count > 0;
                bool tableHasServerRule = rules.Any(rule => string.Equals(rule.Capability, "Server", StringComparison.Ordinal));
                ModuleProviderProbe probe = ProbeModuleProviders(null, out string probeDetail);
                TableGatePlan gate = DecideTableGate(read, probe, tableHasRules, tableHasServerRule);
                Debug.Log($"{Tag} 环境：TableRead={read}（规则 {rules.Count} 个；tableHasRules={tableHasRules}；tableHasServerRule={tableHasServerRule}）" +
                          $"，ModuleProviderProbe={probe}" +
                          (string.IsNullOrEmpty(probeDetail) ? "" : $"（{probeDetail}）") +
                          (read == TableRead.Broken && readProblem != null ? $"；表问题：{readProblem}" : ""));
                foreach (string note in GateLogNotes(read, probe))
                    Debug.Log(note);

                CheckTableGateCases();

                RunGated(gate, nameof(CheckRealRepository), CheckRealRepository);
                RunGated(gate, nameof(CheckGeneratedTableFreshness), CheckGeneratedTableFreshness);
                RunGated(gate, nameof(CheckSyntheticPositive), CheckSyntheticPositive);
                RunGated(gate, nameof(CheckRenamedProviderNegative), CheckRenamedProviderNegative);
                RunGated(gate, nameof(CheckMissingProviderNegative), CheckMissingProviderNegative);
                RunGated(gate, nameof(CheckUnknownCapabilityNegative), CheckUnknownCapabilityNegative);
                RunGated(gate, nameof(CheckRenamedProviderFileNegative), CheckRenamedProviderFileNegative);
                RunGated(gate, nameof(CheckNoDeclaredCapabilitiesPositive), CheckNoDeclaredCapabilitiesPositive);
                RunGated(gate, nameof(CheckDeclaredSubsetPositive), CheckDeclaredSubsetPositive);
                RunGated(gate, nameof(CheckDeclaredCapabilityMismatchNegative), CheckDeclaredCapabilityMismatchNegative);
                RunGated(gate, nameof(CheckDeclaredUnknownCapabilityNegative), CheckDeclaredUnknownCapabilityNegative);
                RunGated(gate, nameof(CheckCustomPathPositive), CheckCustomPathPositive);
                RunGated(gate, nameof(CheckCustomPathNegative), CheckCustomPathNegative);
                RunGated(gate, nameof(CheckBuildCheckContextInjection), CheckBuildCheckContextInjection);
                RunGated(gate, nameof(CheckBuildTimeProviderSemantics), CheckBuildTimeProviderSemantics);
                RunGated(gate, nameof(CheckRuntimeProviderSemantics), CheckRuntimeProviderSemantics);
            }
            catch (Exception e)
            {
                Fail($"测试自身异常：{e}");
            }
            Debug.Log($"{Tag} 完成：PASS {_pass} / FAIL {_fail}");
            return _fail == 0
                ? $"{Tag} PASS {_pass} / FAIL 0"
                : $"{Tag} PASS {_pass} / FAIL {_fail}；失败：{string.Join("；", _failed)}";
        }

        static void RunGated(TableGatePlan gate, string caseName, Action action)
        {
            TableGateItem item = gate[caseName];
            if (item.Action == TableGateAction.Run)
            {
                action();
                return;
            }
            if (item.Action == TableGateAction.Skip)
            {
                Check(true, $"{caseName} 跳过：{item.Reason}");
                return;
            }
            Debug.Log($"{Tag} 跳过 {caseName}：{item.Reason}");
        }

        /// <summary>
        /// 仓库模块 JSON 的提供者三态（默认重载把框架模块并进判定）；modulesPath 为空时用默认仓库 JunoFrameworkModules.json。不看模块 id 前缀。
        /// </summary>
        internal static ModuleProviderProbe ProbeModuleProviders(string modulesPath, out string detail) =>
            ProbeModuleProviders(modulesPath, FrameworkModules(), out detail);

        /// <summary>
        /// 提供者三态（与 CheckProblems 同口径）：TryLoad 失败 → Indeterminate；成功且框架模块与 JSON modules 中
        /// 任一 providesCapabilities 非空 → HasProviders；全部为空 → NoProviders。
        /// </summary>
        internal static ModuleProviderProbe ProbeModuleProviders(string modulesPath, IReadOnlyList<ModuleProviders> frameworkModules,
            out string detail)
        {
            detail = null;
            string path = Resolve(modulesPath, null);
            var report = new ResolutionReport();
            if (!JunoFrameworkModulesConfig.TryLoad(path, report, out JunoFrameworkModulesConfig.ModulesFile file))
            {
                detail = $"{path} 不可读/非法：" +
                         string.Join("；", report.Errors.Select(issue => issue.RuleId + ": " + issue.Message));
                return ModuleProviderProbe.Indeterminate;
            }
            foreach (ModuleProviders module in frameworkModules ?? Array.Empty<ModuleProviders>())
            {
                if (module == null) continue;
                if ((module.Capabilities ?? Array.Empty<string>())
                    .Any(capability => !string.IsNullOrWhiteSpace(capability)))
                {
                    detail = $"{path}：框架模块 {module.ModuleId} 的 providesCapabilities 非空";
                    return ModuleProviderProbe.HasProviders;
                }
            }
            var modules = file.Modules ?? new List<JunoFrameworkModulesConfig.ModuleConfig>();
            foreach (JunoFrameworkModulesConfig.ModuleConfig module in modules)
            {
                if (module == null) continue;
                if ((module.ProvidesCapabilities ?? new List<string>())
                    .Any(capability => !string.IsNullOrWhiteSpace(capability)))
                {
                    detail = $"{path}：module {module.Id} 的 providesCapabilities 非空";
                    return ModuleProviderProbe.HasProviders;
                }
            }
            detail = $"{path}：{modules.Count} 个 module，providesCapabilities 全空";
            return ModuleProviderProbe.NoProviders;
        }

        /// <summary>框架自带模块的 providesCapabilities 声明（按 JunoFrameworkModuleCatalog 转成和 JSON module 同一形状）。</summary>
        static IReadOnlyList<ModuleProviders> FrameworkModules()
        {
            var modules = new List<ModuleProviders>();
            foreach (ModuleDefinition module in JunoFrameworkModuleCatalog.CreateFrameworkModules())
                modules.Add(new ModuleProviders(module.Id, module.ProvidesCapabilities));
            return modules;
        }

        /// <summary>
        /// Run() 的环境日志说明（纯函数）：TableRead.Skipped 优先于 ModuleProviderProbe=Indeterminate，
        /// Skipped 只输出跳过说明；Ok/Broken × Indeterminate 只输出照跑报错说明；其余组合不输出。
        /// </summary>
        internal static IReadOnlyList<string> GateLogNotes(TableRead read, ModuleProviderProbe probe)
        {
            if (read == TableRead.Skipped)
                return new[] { $"{Tag} 跳过：没有 {TestFrameworkAsmdef}（只带框架层时没有框架测试），依赖框架测试表/运行时类型的用例跳过；纯合成用例照跑。" };
            if (probe == ModuleProviderProbe.Indeterminate)
                return new[] { $"{Tag} ModuleProviderProbe=Indeterminate（仓库模块 JSON 不可读/非法），不按无提供者跳过，表/仓库用例照跑报错。" };
            return Array.Empty<string>();
        }

        /// <summary>
        /// 纯函数逐项门控（16 个用例的 run/skip/kill 表）：纯合成 9 项始终 Run。
        /// read==Skipped → 7 个表/运行时相关用例 Kill（只带框架层时没有框架测试）；read==Broken → 7 个都 Run（照跑报错，不跳过）。
        /// read==Ok：CheckRealRepository/CheckGeneratedTableFreshness 只在 probe==NoProviders 时 Skip（HasProviders/Indeterminate 照跑）；
        /// 3 个自带合成模块 JSON 用例在 tableHasServerRule 时 Run；CheckNoDeclaredCapabilitiesPositive 在 tableHasRules 时 Run；
        /// CheckRuntimeProviderSemantics 在 tableHasServerRule 时 Run。
        /// </summary>
        internal static TableGatePlan DecideTableGate(TableRead read, ModuleProviderProbe probe,
            bool tableHasRules, bool tableHasServerRule)
        {
            var plan = new TableGatePlan();
            foreach (string pure in PureSyntheticCaseNames())
                plan.Add(pure, TableGateAction.Run, "纯合成用例始终运行");

            if (read == TableRead.Skipped)
            {
                const string reason = "没有框架测试表（只带框架层时没有框架测试）";
                foreach (string caseName in GatedCaseNames())
                    plan.Add(caseName, TableGateAction.Kill, reason);
                return plan;
            }

            if (read == TableRead.Broken)
            {
                const string reason = "框架测试表读取失败，表相关用例照跑报错";
                foreach (string caseName in GatedCaseNames())
                    plan.Add(caseName, TableGateAction.Run, reason);
                return plan;
            }

            TableGateAction repositoryAction = probe == ModuleProviderProbe.NoProviders
                ? TableGateAction.Skip
                : TableGateAction.Run;
            string repositoryReason = probe == ModuleProviderProbe.NoProviders
                ? "仅框架层模板/无能力提供者（ModuleProviderProbe=NoProviders）"
                : probe == ModuleProviderProbe.Indeterminate
                    ? "ModuleProviderProbe=Indeterminate（模块 JSON 不可读/非法），照跑报错"
                    : "ModuleProviderProbe=HasProviders，照跑";
            plan.Add(nameof(CheckRealRepository), repositoryAction, repositoryReason);
            plan.Add(nameof(CheckGeneratedTableFreshness), repositoryAction, repositoryReason);

            TableGateAction syntheticFileAction = tableHasServerRule ? TableGateAction.Run : TableGateAction.Skip;
            string syntheticFileReason = tableHasServerRule
                ? "框架测试表有 Server 规则，跑自带合成模块 JSON 夹具"
                : "框架测试表没有 Server 规则，跳过自带合成 JSON 用例";
            plan.Add(nameof(CheckRenamedProviderFileNegative), syntheticFileAction, syntheticFileReason);
            plan.Add(nameof(CheckCustomPathPositive), syntheticFileAction, syntheticFileReason);
            plan.Add(nameof(CheckCustomPathNegative), syntheticFileAction, syntheticFileReason);

            plan.Add(nameof(CheckNoDeclaredCapabilitiesPositive),
                tableHasRules ? TableGateAction.Run : TableGateAction.Skip,
                tableHasRules ? "框架测试表有能力规则，照跑" : "框架测试表没有能力规则，跳过");
            plan.Add(nameof(CheckRuntimeProviderSemantics),
                tableHasServerRule ? TableGateAction.Run : TableGateAction.Skip,
                tableHasServerRule ? "框架测试表有 Server 规则，跑运行时单提供者语义" : "框架测试表没有 Server 规则，跳过运行时语义用例");
            return plan;
        }

        static IEnumerable<string> PureSyntheticCaseNames()
        {
            yield return nameof(CheckSyntheticPositive);
            yield return nameof(CheckRenamedProviderNegative);
            yield return nameof(CheckMissingProviderNegative);
            yield return nameof(CheckUnknownCapabilityNegative);
            yield return nameof(CheckDeclaredSubsetPositive);
            yield return nameof(CheckDeclaredCapabilityMismatchNegative);
            yield return nameof(CheckDeclaredUnknownCapabilityNegative);
            yield return nameof(CheckBuildCheckContextInjection);
            yield return nameof(CheckBuildTimeProviderSemantics);
        }

        static IEnumerable<string> GatedCaseNames()
        {
            yield return nameof(CheckRealRepository);
            yield return nameof(CheckGeneratedTableFreshness);
            yield return nameof(CheckRenamedProviderFileNegative);
            yield return nameof(CheckNoDeclaredCapabilitiesPositive);
            yield return nameof(CheckCustomPathPositive);
            yield return nameof(CheckCustomPathNegative);
            yield return nameof(CheckRuntimeProviderSemantics);
        }

        /// <summary>检查当前仓库的 JunoFrameworkModules.json 是否和框架测试表一致；不一致时 problem 列出每条差异。</summary>
        public static bool Check(out string problem) => Check(out problem, out _);

        /// <summary>同上；<paramref name="compared"/> 为 false 表示没有框架测试程序集、检查被跳过（仅框架层）。</summary>
        public static bool Check(out string problem, out bool compared)
        {
            List<string> problems = CheckProblems(JunoFrameworkModuleCatalog.ModulesPath, null, null, null, out compared);
            problem = problems.Count == 0 ? null : string.Join("\n", problems);
            return problems.Count == 0;
        }

        /// <summary>
        /// 构建期入口用：只核对 <paramref name="declaredCapabilities"/>（当前产品在 BuildPlan 里声明的能力）的提供者；
        /// 产品没有声明能力时没有可对账项，返回 true 且 <paramref name="compared"/> 为 false（仅框架层产品 capabilities=[]）。
        /// 路径用默认项目根/模块 JSON；构建期入口应改用带 modulesPath/projectRoot/enabledModules 的重载。
        /// </summary>
        public static bool CheckDeclared(IReadOnlyList<string> declaredCapabilities, out string problem, out bool compared) =>
            CheckDeclared(null, null, declaredCapabilities, null, out problem, out compared);

        /// <summary>
        /// N1/N2 主入口：在 <paramref name="modulesPath"/>（相对路径按 <paramref name="projectRoot"/> 解析）上对账；
        /// <paramref name="enabledModules"/> 非 null 时（构建期）要求产品声明的每个能力至少有一个提供者在启用列表里。
        /// </summary>
        internal static bool CheckDeclared(string modulesPath, string projectRoot,
            IReadOnlyList<string> declaredCapabilities, IReadOnlyList<string> enabledModules,
            out string problem, out bool compared)
        {
            List<string> problems = CheckProblems(modulesPath, projectRoot, declaredCapabilities, enabledModules, out compared);
            problem = problems.Count == 0 ? null : string.Join("\n", problems);
            return problems.Count == 0;
        }

        /// <summary>按给定模块 JSON 路径跑同一检查（负例用临时文件，不碰仓库配置）。</summary>
        internal static List<string> CheckProblems(string modulesPath) =>
            CheckProblems(modulesPath, null, null, null, out _);

        /// <summary>
        /// 全量对账（<paramref name="declaredCapabilities"/> 为 null），或只对给定产品声明的能力对账（构建期入口）。
        /// 产品没有声明能力时 compared=false：仅框架层没有 game-* 提供者也不拦。
        /// <paramref name="projectRoot"/> 为 null 时用默认项目根；<paramref name="enabledModules"/> 只影响声明能力的满足判定。
        /// </summary>
        static List<string> CheckProblems(string modulesPath, string projectRoot,
            IReadOnlyList<string> declaredCapabilities, IReadOnlyList<string> enabledModules, out bool compared)
        {
            compared = false;
            var problems = new List<string>();
            string root = string.IsNullOrWhiteSpace(projectRoot) ? BuildPaths.ProjectRoot : Path.GetFullPath(projectRoot);
            List<CapabilityRule> rules = ReadFrameworkTable(root, out TableRead read, out string readProblem);
            if (read == TableRead.Skipped)
            {
                Debug.Log($"{Tag} 跳过：没有 {TestFrameworkAsmdef}（只带框架层时没有框架测试），没有测试侧能力表可对账。");
                return problems;
            }
            if (read == TableRead.Broken)
            {
                problems.Add(readProblem);
                return problems;
            }
            bool hasDeclared = declaredCapabilities != null &&
                               declaredCapabilities.Any(capability => !string.IsNullOrWhiteSpace(capability));
            compared = declaredCapabilities == null || hasDeclared;

            string fullPath = Resolve(modulesPath, root);
            var report = new ResolutionReport();
            if (!JunoFrameworkModulesConfig.TryLoad(fullPath, report, out JunoFrameworkModulesConfig.ModulesFile file))
            {
                foreach (ResolutionIssue issue in report.Errors) problems.Add($"{issue.RuleId}: {issue.Message}");
                if (problems.Count == 0) problems.Add($"{fullPath} 读不了");
                return problems;
            }

            var modules = new List<ModuleProviders>();
            foreach (ModuleDefinition framework in JunoFrameworkModuleCatalog.CreateFrameworkModules())
                modules.Add(new ModuleProviders(framework.Id, framework.ProvidesCapabilities));
            foreach (JunoFrameworkModulesConfig.ModuleConfig config in file.Modules ?? new List<JunoFrameworkModulesConfig.ModuleConfig>())
                modules.Add(new ModuleProviders(config.Id, config.ProvidesCapabilities));
            problems.AddRange(Compare(rules, modules, declaredCapabilities, enabledModules));
            return problems;
        }

        /// <summary>项目相对/绝对路径解析：相对路径按 <paramref name="projectRoot"/>，空值回退默认模块 JSON。</summary>
        static string Resolve(string path, string projectRoot)
        {
            string root = string.IsNullOrWhiteSpace(projectRoot) ? BuildPaths.ProjectRoot : Path.GetFullPath(projectRoot);
            string value = string.IsNullOrWhiteSpace(path) ? JunoFrameworkModuleCatalog.ModulesPath : path;
            return Path.IsPathRooted(value) ? value : Path.Combine(root, value);
        }

        /// <summary>
        /// 纯比较：框架要求的能力/模块集合必须和 providesCapabilities 的提供者集合完全一致。
        /// <paramref name="declaredCapabilities"/> 为 null 时全量对账（CheckTest 正反例）；
        /// 非 null 时只对产品声明的能力对账（构建期入口），未声明能力的提供者差异不拦，
        /// 产品没有声明能力时返回 0 问题（仅框架层 capabilities=[]）。
        /// <paramref name="enabledModules"/> 非 null 时（构建期 plan.Modules.Enabled）：声明能力的满足 =
        /// 至少一个提供者在启用列表里（N2）；null 时不做启用过滤（纯表/JSON 对账）。
        /// </summary>
        internal static List<string> Compare(IReadOnlyList<CapabilityRule> rules, IReadOnlyList<ModuleProviders> modules,
            IReadOnlyList<string> declaredCapabilities = null, IReadOnlyList<string> enabledModules = null)
        {
            var problems = new List<string>();
            var known = new HashSet<string>(rules.Select(rule => rule.Capability), StringComparer.Ordinal);
            HashSet<string> declared = null;
            if (declaredCapabilities != null)
            {
                declared = new HashSet<string>(
                    declaredCapabilities.Where(capability => !string.IsNullOrWhiteSpace(capability)), StringComparer.Ordinal);
                foreach (string capability in declared.OrderBy(value => value, StringComparer.Ordinal))
                {
                    if (known.Contains(capability)) continue;
                    problems.Add($"产品声明了能力 {capability}，但框架测试表 TestCapabilities 不认识；" +
                                 "请在模块 JSON 的 providesCapabilities 里补提供者并重新生成 TestCapabilityTable，或改产品的 capabilities");
                }
            }
            var rulesToCheck = declared == null
                ? rules
                : rules.Where(rule => declared.Contains(rule.Capability)).ToList();
            var providersByCapability = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            foreach (ModuleProviders module in modules ?? Array.Empty<ModuleProviders>())
            {
                foreach (string capability in module.Capabilities ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(capability)) continue;
                    if (!providersByCapability.TryGetValue(capability, out SortedSet<string> providers))
                    {
                        providers = new SortedSet<string>(StringComparer.Ordinal);
                        providersByCapability[capability] = providers;
                    }
                    providers.Add(module.ModuleId);
                }
            }
            foreach (var pair in providersByCapability)
            {
                if (known.Contains(pair.Key)) continue;
                if (declared != null) continue; // 只对产品声明的能力对账；声明了未知能力时上面已单独报
                problems.Add($"模块 {string.Join(", ", pair.Value)} 的 providesCapabilities 声明了能力 {pair.Key}，" +
                             "但框架测试表 TestCapabilities 不认识；请同步模块 providesCapabilities 和生成的 TestCapabilityTable（TestCapabilityConsistencyCheckTest.RegenerateTable）");
            }
            foreach (CapabilityRule rule in rulesToCheck)
            {
                providersByCapability.TryGetValue(rule.Capability, out SortedSet<string> actualSet);
                var actual = actualSet == null ? new List<string>() : actualSet.ToList();
                var expected = rule.Modules.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
                var actualLookup = new HashSet<string>(actual, StringComparer.Ordinal);
                var expectedLookup = new HashSet<string>(expected, StringComparer.Ordinal);
                var missing = expected.Where(id => !actualLookup.Contains(id)).ToList();
                var extra = actual.Where(id => !expectedLookup.Contains(id)).ToList();
                if (missing.Count > 0 || actual.Count == 0)
                    problems.Add($"能力 {rule.Capability}：框架测试表要求模块 [{string.Join(", ", expected)}]，" +
                                 $"但 JunoFrameworkModules.json 的 providesCapabilities 里只有 [{string.Join(", ", actual)}] 提供" +
                                 $"（缺 {string.Join(", ", missing.Count > 0 ? missing : expected)}）");
                if (extra.Count > 0)
                    problems.Add($"能力 {rule.Capability}：JunoFrameworkModules.json 的 providesCapabilities 里 " +
                                 $"[{string.Join(", ", extra)}] 也提供它，但框架测试表只认 [{string.Join(", ", expected)}]；" +
                                 "改名/新增提供模块后要同步模块 JSON 和生成的 TestCapabilityTable（RegenerateTable）");
            }
            // N2：构建期按 plan.Modules.Enabled 过滤；声明了能力但一个提供者都没启用 = 配置错误。
            if (enabledModules != null)
            {
                var enabled = new HashSet<string>(
                    enabledModules.Where(module => !string.IsNullOrWhiteSpace(module)), StringComparer.Ordinal);
                foreach (CapabilityRule rule in rulesToCheck)
                {
                    providersByCapability.TryGetValue(rule.Capability, out SortedSet<string> actualSet);
                    var providers = actualSet == null ? new List<string>() : actualSet.ToList();
                    if (providers.Count == 0) continue; // 表/JSON 不一致上面已报
                    var enabledProviders = providers.Where(enabled.Contains).ToList();
                    if (enabledProviders.Count > 0) continue;
                    problems.Add($"产品声明了能力 {rule.Capability}，但这次构建启用的模块里没有它的提供者" +
                                 $"（提供者：[{string.Join(", ", providers)}]；已启用：[{string.Join(", ", enabled.OrderBy(id => id, StringComparer.Ordinal))}]）；" +
                                 "至少启用一个提供者，或从产品 capabilities 去掉这个能力");
                }
            }
            return problems;
        }

        static List<CapabilityRule> ReadFrameworkTable(string projectRoot, out TableRead read, out string problem)
        {
            problem = null;
            var rules = new List<CapabilityRule>();
            Type type = FindCapabilitiesType();
            if (type == null)
            {
                if (File.Exists(Resolve(TestFrameworkAsmdef, projectRoot)))
                {
                    read = TableRead.Broken;
                    problem = $"找不到 {TestCapabilitiesTypeName}（{TestFrameworkAssemblyName} 存在但类型没加载），无法核对测试侧能力表";
                }
                else
                {
                    read = TableRead.Skipped;
                }
                return rules;
            }

            FieldInfo allField = type.GetField("All", BindingFlags.Public | BindingFlags.Static);
            MethodInfo knownMethod = Method(type, "Known");
            MethodInfo modulesMethod = Method(type, "Modules");
            MethodInfo moduleIdMethod = Method(type, "ModuleId");
            if (allField == null || knownMethod == null || modulesMethod == null || moduleIdMethod == null)
            {
                read = TableRead.Broken;
                problem = $"{TestCapabilitiesTypeName} 缺少 All/Known/Modules/ModuleId，检查器要跟进框架表的接口变化";
                return rules;
            }

            var all = allField.GetValue(null) as string[];
            if (all == null)
            {
                read = TableRead.Broken;
                problem = $"{TestCapabilitiesTypeName}.All 不是 string[]";
                return rules;
            }
            foreach (string capability in all)
            {
                if (!(bool)knownMethod.Invoke(null, new object[] { capability }))
                    problem = Join(problem, $"能力 {capability} 在 TestCapabilities.All 里，但 Known() 不认");
                var defines = modulesMethod.Invoke(null, new object[] { capability }) as IReadOnlyList<string>;
                if (defines == null)
                {
                    problem = Join(problem, $"能力 {capability} 的 Modules() 不是 IReadOnlyList<string>");
                    continue;
                }
                var ids = new List<string>();
                foreach (string define in defines)
                {
                    string id = moduleIdMethod.Invoke(null, new object[] { define }) as string;
                    if (string.IsNullOrEmpty(id))
                        problem = Join(problem, $"能力 {capability} 的模块宏 {define} 转不出模块 id");
                    else
                        ids.Add(id);
                }
                rules.Add(new CapabilityRule(capability, ids));
            }
            read = problem == null ? TableRead.Ok : TableRead.Broken;
            return rules;
        }

        static MethodInfo Method(Type type, string name) =>
            type.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);

        static Type FindCapabilitiesType()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type;
                try
                {
                    type = assembly.GetType(TestCapabilitiesTypeName, false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (type != null) return type;
            }
            try
            {
                return Assembly.Load(TestFrameworkAssemblyName).GetType(TestCapabilitiesTypeName, false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        static string Join(string current, string next) => current == null ? next : current + "；" + next;

        // ---- M4 生成器 ----

        /// <summary>
        /// M4：按模块 JSON 的 providesCapabilities 重新生成测试能力表（默认 <see cref="GeneratedTablePath"/>）。
        /// 改模块 JSON 之后调用；<paramref name="outputPath"/> 用于检查里的临时生成对比，不触发资产导入。
        /// </summary>
        public static string RegenerateTable(string modulesPath = null, string outputPath = null)
        {
            string root = BuildPaths.ProjectRoot;
            string fullPath = Resolve(modulesPath, root);
            var report = new ResolutionReport();
            if (!JunoFrameworkModulesConfig.TryLoad(fullPath, report, out JunoFrameworkModulesConfig.ModulesFile file))
                return $"{Tag} 重新生成失败：{string.Join("；", report.Errors.Select(issue => issue.RuleId + ": " + issue.Message))}";
            SortedDictionary<string, SortedSet<string>> providers = CollectProviders(file);
            string content = BuildGeneratedTable(providers);
            string relative = string.IsNullOrWhiteSpace(outputPath) ? GeneratedTablePath : outputPath;
            string destination = Resolve(relative, root);
            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? root);
            File.WriteAllText(destination, content, new System.Text.UTF8Encoding(false));
            if (string.IsNullOrWhiteSpace(outputPath))
                AssetDatabase.ImportAsset(GeneratedTablePath, ImportAssetOptions.ForceUpdate);
            int providerCount = providers.Values.Sum(set => set.Count);
            return $"{Tag} 已重新生成 {relative}：能力 {providers.Count} 个，提供模块 {providerCount} 个";
        }

        /// <summary>能力 → 提供模块 id（框架模块 + 模块 JSON；同一模块重复声明只算一次）。</summary>
        static SortedDictionary<string, SortedSet<string>> CollectProviders(JunoFrameworkModulesConfig.ModulesFile file)
        {
            var map = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in JunoFrameworkModuleCatalog.CreateFrameworkModules())
                AddProviders(map, module.Id, module.ProvidesCapabilities);
            foreach (JunoFrameworkModulesConfig.ModuleConfig module in file.Modules ?? new List<JunoFrameworkModulesConfig.ModuleConfig>())
                AddProviders(map, module.Id, module.ProvidesCapabilities);
            return map;
        }

        static void AddProviders(SortedDictionary<string, SortedSet<string>> map, string moduleId,
            IReadOnlyList<string> capabilities)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) return;
            foreach (string capability in capabilities ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(capability)) continue;
                if (!map.TryGetValue(capability, out SortedSet<string> providers))
                {
                    providers = new SortedSet<string>(StringComparer.Ordinal);
                    map[capability] = providers;
                }
                providers.Add(moduleId);
            }
        }

        /// <summary>生成确定性的 C# 表（能力/模块都按 ordinal 排序）；生成器本身是唯一写这份文件的地方。</summary>
        static string BuildGeneratedTable(SortedDictionary<string, SortedSet<string>> providers)
        {
            SortedSet<string> providerModules = new SortedSet<string>(StringComparer.Ordinal);
            foreach (SortedSet<string> set in providers.Values)
                foreach (string module in set) providerModules.Add(module);

            var sb = new System.Text.StringBuilder();
            sb.Append("// <auto-generated>\n");
            sb.Append("// M4：测试能力→提供模块表由模块 JSON 生成，不要手改。\n");
            sb.Append("// 来源：ProjectSettings/JunoFrameworkModules.json 的 modules[].providesCapabilities（框架模块同规则）。\n");
            sb.Append("// 重新生成：JunoFramework.EditorTools.TestCapabilityConsistencyCheckTest.RegenerateTable()\n");
            sb.Append("// </auto-generated>\n");
            sb.Append("using System;\n");
            sb.Append("using System.Collections.Generic;\n");
            sb.Append("\n");
            sb.Append("namespace JunoFramework.Tests\n");
            sb.Append("{\n");
            sb.Append("    /// <summary>测试能力和提供模块的生成表（M4）；TestCapabilities 只读这份表。</summary>\n");
            sb.Append("    public static class TestCapabilityTable\n");
            sb.Append("    {\n");
            sb.Append("        /// <summary>模块 JSON 里出现过的能力（按 ordinal 排序）。</summary>\n");
            sb.Append("        public static readonly string[] Capabilities =\n");
            sb.Append("        {\n");
            foreach (string capability in providers.Keys)
                sb.Append("            \"").Append(capability).Append("\",\n");
            sb.Append("        };\n");
            sb.Append("\n");
            sb.Append("        static readonly Dictionary<string, string[]> Providers = new Dictionary<string, string[]>(StringComparer.Ordinal)\n");
            sb.Append("        {\n");
            foreach (var pair in providers)
            {
                sb.Append("            { \"").Append(pair.Key).Append("\", new[] { ");
                sb.Append(string.Join(", ", pair.Value.Select(module => "\"" + ModuleResolver.ModuleMacro(module) + "\"")));
                sb.Append(" } },\n");
            }
            sb.Append("        };\n");
            sb.Append("\n");
            sb.Append("        /// <summary>能力的所有提供模块宏（按 ordinal 排序）；未知能力返回空数组。</summary>\n");
            sb.Append("        public static string[] Modules(string capability)\n");
            sb.Append("        {\n");
            sb.Append("            string[] modules;\n");
            sb.Append("            return capability != null && Providers.TryGetValue(capability, out modules) ? modules : Array.Empty<string>();\n");
            sb.Append("        }\n");
            sb.Append("\n");
            sb.Append("        /// <summary>这次 Player 编译进包的能力（JUNOFRAMEWORK_TEST_CAP_*，由 ModuleResolver 按产品能力写）。</summary>\n");
            sb.Append("        public static string[] FromMacros()\n");
            sb.Append("        {\n");
            sb.Append("            var result = new List<string>();\n");
            foreach (string capability in providers.Keys)
            {
                sb.Append("#if ").Append(CapabilityMacro(capability)).Append("\n");
                sb.Append("            result.Add(\"").Append(capability).Append("\");\n");
                sb.Append("#endif\n");
            }
            sb.Append("            return result.ToArray();\n");
            sb.Append("        }\n");
            sb.Append("\n");
            sb.Append("        /// <summary>Player 里提供模块的宏是否定义；Editor 由 TestCapabilities 的调试钩子接管。</summary>\n");
            sb.Append("        public static bool CompiledIn(string macro)\n");
            sb.Append("        {\n");
            sb.Append("#if UNITY_EDITOR\n");
            sb.Append("            return false;\n");
            sb.Append("#else\n");
            sb.Append("            switch (macro)\n");
            sb.Append("            {\n");
            foreach (string module in providerModules)
            {
                string moduleMacro = ModuleResolver.ModuleMacro(module);
                sb.Append("#if ").Append(moduleMacro).Append("\n");
                sb.Append("                case \"").Append(moduleMacro).Append("\": return true;\n");
                sb.Append("#endif\n");
            }
            sb.Append("                default: return false;\n");
            sb.Append("            }\n");
            sb.Append("#endif\n");
            sb.Append("        }\n");
            sb.Append("    }\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        /// <summary>能力名 → JUNOFRAMEWORK_TEST_CAP_* 宏；和 ModuleResolver.UpperToken 同算法（字母数字大写，其它字符换成下划线）。</summary>
        static string CapabilityMacro(string capability)
        {
            var chars = new char[capability.Length];
            for (int i = 0; i < capability.Length; i++)
            {
                char c = capability[i];
                chars[i] = char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_';
            }
            return "JUNOFRAMEWORK_TEST_CAP_" + new string(chars);
        }

        static MethodInfo StaticMethod(Type type, string name) =>
            type.GetMethod(name, BindingFlags.Public | BindingFlags.Static);

        static Type FindType(string typeName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type;
                try
                {
                    type = assembly.GetType(typeName, false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (type != null) return type;
            }
            return null;
        }

        // ---- 正反例 ----

        static void CheckRealRepository()
        {
            bool ok = Check(out string problem);
            Check(ok, "正例：当前 JunoFrameworkModules.json 的 providesCapabilities 和生成的 TestCapabilityTable（经 TestCapabilities）一致"
                      + (problem == null ? "" : "：" + problem));
            ModuleProviderProbe repositoryProbe = ProbeModuleProviders(null, out string repositoryDetail);
            Check(repositoryProbe == ModuleProviderProbe.HasProviders &&
                  repositoryDetail != null && repositoryDetail.Contains("JunoFrameworkModules.json"),
                "ModuleProviderProbe：默认重载对真实仓库（框架模块 ∪ JunoFrameworkModules.json）→ HasProviders" + Detail(repositoryDetail));
        }

        static List<CapabilityRule> FixtureRules() => new List<CapabilityRule>
        {
            new CapabilityRule("Server", new[] { "game-net", "game-login" }),
            new CapabilityRule("RemoteContent", new[] { "game-scenes" }),
            new CapabilityRule("HotUpdate", new[] { "game-services" }),
            new CapabilityRule("MainSceneContent", new[] { "game-scenes" }),
        };

        static List<ModuleProviders> FixtureModules() => new List<ModuleProviders>
        {
            new ModuleProviders("game-net", new[] { "Server" }),
            new ModuleProviders("game-login", new[] { "Server" }),
            new ModuleProviders("game-scenes", new[] { "RemoteContent", "MainSceneContent" }),
            new ModuleProviders("game-services", new[] { "HotUpdate" }),
        };

        /// <summary>
        /// DecideTableGate 合成正反例 + GateLogNotes 分支断言 + ModuleProviderProbe 三态夹具
        /// + SyntheticModulesJson 自洽派生断言（始终运行，不依赖框架表/仓库 JSON）。
        /// </summary>
        static void CheckTableGateCases()
        {
            CheckGatePlan("Skipped", TableRead.Skipped, ModuleProviderProbe.HasProviders, true, true,
                TableGateAction.Kill, TableGateAction.Kill, TableGateAction.Kill, TableGateAction.Kill);
            CheckGatePlan("Skipped+Indeterminate", TableRead.Skipped, ModuleProviderProbe.Indeterminate, true, true,
                TableGateAction.Kill, TableGateAction.Kill, TableGateAction.Kill, TableGateAction.Kill);
            CheckGatePlan("Ok+NoProviders", TableRead.Ok, ModuleProviderProbe.NoProviders, true, true,
                TableGateAction.Skip, TableGateAction.Run, TableGateAction.Run, TableGateAction.Run);
            CheckGatePlan("Ok+HasProviders", TableRead.Ok, ModuleProviderProbe.HasProviders, true, true,
                TableGateAction.Run, TableGateAction.Run, TableGateAction.Run, TableGateAction.Run);
            CheckGatePlan("Ok+Indeterminate", TableRead.Ok, ModuleProviderProbe.Indeterminate, true, true,
                TableGateAction.Run, TableGateAction.Run, TableGateAction.Run, TableGateAction.Run);
            CheckGatePlan("Broken（表形状全空也照跑）", TableRead.Broken, ModuleProviderProbe.NoProviders, false, false,
                TableGateAction.Run, TableGateAction.Run, TableGateAction.Run, TableGateAction.Run);
            CheckGatePlan("Ok+HasProviders+无Server规则", TableRead.Ok, ModuleProviderProbe.HasProviders, true, false,
                TableGateAction.Run, TableGateAction.Skip, TableGateAction.Run, TableGateAction.Skip);
            CheckGatePlan("Ok+HasProviders+无能力规则", TableRead.Ok, ModuleProviderProbe.HasProviders, false, false,
                TableGateAction.Run, TableGateAction.Skip, TableGateAction.Skip, TableGateAction.Skip);
            CheckGatePlan("Ok+NoProviders+无能力规则", TableRead.Ok, ModuleProviderProbe.NoProviders, false, false,
                TableGateAction.Skip, TableGateAction.Skip, TableGateAction.Skip, TableGateAction.Skip);
            CheckGateLogNotesCases();
            CheckModuleProviderProbeCases();
            CheckSyntheticModulesJsonCases();
        }

        /// <summary>GateLogNotes 全分支合成断言：Skipped 只输出跳过说明；Ok/Broken × Indeterminate 只输出照跑报错说明；其余组合为空列表。</summary>
        static void CheckGateLogNotesCases()
        {
            CheckGateLogNote("Skipped+Indeterminate", TableRead.Skipped, ModuleProviderProbe.Indeterminate,
                "跳过：没有", "纯合成用例照跑", "照跑报错");
            CheckGateLogNote("Skipped+HasProviders", TableRead.Skipped, ModuleProviderProbe.HasProviders,
                "跳过：没有", "纯合成用例照跑", "照跑报错");
            CheckGateLogNote("Ok+Indeterminate", TableRead.Ok, ModuleProviderProbe.Indeterminate,
                "ModuleProviderProbe=Indeterminate", "表/仓库用例照跑报错", "跳过：没有");
            CheckGateLogNote("Broken+Indeterminate", TableRead.Broken, ModuleProviderProbe.Indeterminate,
                "ModuleProviderProbe=Indeterminate", "表/仓库用例照跑报错", "跳过：没有");
            CheckGateLogNoteEmpty("Ok+HasProviders", TableRead.Ok, ModuleProviderProbe.HasProviders);
            CheckGateLogNoteEmpty("Ok+NoProviders", TableRead.Ok, ModuleProviderProbe.NoProviders);
            CheckGateLogNoteEmpty("Broken+HasProviders", TableRead.Broken, ModuleProviderProbe.HasProviders);
        }

        static void CheckGateLogNote(string label, TableRead read, ModuleProviderProbe probe,
            string requiredA, string requiredB, string forbidden)
        {
            IReadOnlyList<string> notes = GateLogNotes(read, probe);
            bool ok = notes.Count == 1 &&
                      notes[0].Contains(requiredA) && notes[0].Contains(requiredB) && !notes[0].Contains(forbidden);
            Check(ok,
                $"GateLogNotes 分支（{label}）：只输出一条说明（含「{requiredA}」「{requiredB}」，不含「{forbidden}」）" +
                (ok ? "" : (notes.Count == 0 ? "：实际为空" : "：实际 " + string.Join(" | ", notes))));
        }

        static void CheckGateLogNoteEmpty(string label, TableRead read, ModuleProviderProbe probe)
        {
            IReadOnlyList<string> notes = GateLogNotes(read, probe);
            Check(notes.Count == 0,
                $"GateLogNotes 分支（{label}）：空列表（不输出说明）" +
                (notes.Count == 0 ? "" : "：实际 " + string.Join(" | ", notes)));
        }

        static void CheckGatePlan(string label, TableRead read, ModuleProviderProbe probe,
            bool tableHasRules, bool tableHasServerRule,
            TableGateAction repository, TableGateAction syntheticFile, TableGateAction noDeclared, TableGateAction runtime)
        {
            TableGatePlan plan = DecideTableGate(read, probe, tableHasRules, tableHasServerRule);
            var mismatches = new List<string>();
            foreach (string pure in PureSyntheticCaseNames())
                ExpectGate(mismatches, plan, pure, TableGateAction.Run);
            ExpectGate(mismatches, plan, nameof(CheckRealRepository), repository);
            ExpectGate(mismatches, plan, nameof(CheckGeneratedTableFreshness), repository);
            ExpectGate(mismatches, plan, nameof(CheckRenamedProviderFileNegative), syntheticFile);
            ExpectGate(mismatches, plan, nameof(CheckCustomPathPositive), syntheticFile);
            ExpectGate(mismatches, plan, nameof(CheckCustomPathNegative), syntheticFile);
            ExpectGate(mismatches, plan, nameof(CheckNoDeclaredCapabilitiesPositive), noDeclared);
            ExpectGate(mismatches, plan, nameof(CheckRuntimeProviderSemantics), runtime);
            Check(mismatches.Count == 0,
                $"DecideTableGate 逐项门控（{label}）：16 项 run/skip/kill 符合预期" +
                (mismatches.Count == 0 ? "" : "；不符：" + string.Join("；", mismatches)));
        }

        static void ExpectGate(List<string> mismatches, TableGatePlan plan, string caseName, TableGateAction expected)
        {
            if (!plan.CaseNames.Contains(caseName, StringComparer.Ordinal))
            {
                mismatches.Add($"{caseName} 不在门控表里");
                return;
            }
            TableGateItem item = plan[caseName];
            if (item.Action != expected) mismatches.Add($"{caseName} 期望 {expected} 实际 {item.Action}");
            if (item.Action != TableGateAction.Run && string.IsNullOrWhiteSpace(item.Reason))
                mismatches.Add($"{caseName} 跳过/终止缺少原因");
        }

        static void CheckModuleProviderProbeCases()
        {
            string directory = Path.Combine(BuildPaths.ProjectRoot, "Temp", "TestCapabilityConsistencyCheck", "probe");
            try
            {
                Directory.CreateDirectory(directory);
                string customProvider = Path.Combine(directory, "probe-custom-provider.json");
                File.WriteAllText(customProvider,
                    "{\n  \"schemaVersion\": 2,\n  \"modules\": [\n" +
                    "    { \"id\": \"custom-provider\", \"providesCapabilities\": [\"CustomCapability\"] }\n" +
                    "  ],\n  \"products\": [],\n  \"hotOrder\": []\n}\n");
                ModuleProviderProbe has = ProbeModuleProviders(customProvider, Array.Empty<ModuleProviders>(), out string hasDetail);
                Check(has == ModuleProviderProbe.HasProviders,
                    "ModuleProviderProbe：任意 module 的 providesCapabilities 非空 → HasProviders（不看 id 前缀）" + Detail(hasDetail));

                string emptyCapabilities = Path.Combine(directory, "probe-empty-capabilities.json");
                File.WriteAllText(emptyCapabilities,
                    "{\n  \"schemaVersion\": 2,\n  \"modules\": [\n" +
                    "    { \"id\": \"game-net\", \"providesCapabilities\": [] },\n" +
                    "    { \"id\": \"custom-provider\" }\n" +
                    "  ],\n  \"products\": [],\n  \"hotOrder\": []\n}\n");
                ModuleProviderProbe none = ProbeModuleProviders(emptyCapabilities, Array.Empty<ModuleProviders>(), out string noneDetail);
                Check(none == ModuleProviderProbe.NoProviders,
                    "ModuleProviderProbe：TryLoad 成功且 providesCapabilities 全空 → NoProviders" + Detail(noneDetail));

                string noModules = Path.Combine(directory, "probe-no-modules.json");
                File.WriteAllText(noModules, "{\n  \"schemaVersion\": 2,\n  \"modules\": [],\n  \"products\": [],\n  \"hotOrder\": []\n}\n");
                ModuleProviderProbe emptyList = ProbeModuleProviders(noModules, Array.Empty<ModuleProviders>(), out string emptyDetail);
                Check(emptyList == ModuleProviderProbe.NoProviders,
                    "ModuleProviderProbe：模板形状 modules=[] → NoProviders" + Detail(emptyDetail));

                string brokenJson = Path.Combine(directory, "probe-broken.json");
                File.WriteAllText(brokenJson, "{\n  \"schemaVersion\": 2,\n  \"modules\": [\n");
                ModuleProviderProbe broken = ProbeModuleProviders(brokenJson, Array.Empty<ModuleProviders>(), out string brokenDetail);
                Check(broken == ModuleProviderProbe.Indeterminate,
                    "ModuleProviderProbe：JSON 非法 → Indeterminate（不得当 NoProviders 跳过）" + Detail(brokenDetail));

                string badSchema = Path.Combine(directory, "probe-bad-schema.json");
                File.WriteAllText(badSchema, "{\n  \"schemaVersion\": 1,\n  \"modules\": [],\n  \"products\": [],\n  \"hotOrder\": []\n}\n");
                ModuleProviderProbe schema = ProbeModuleProviders(badSchema, Array.Empty<ModuleProviders>(), out string schemaDetail);
                Check(schema == ModuleProviderProbe.Indeterminate,
                    "ModuleProviderProbe：schemaVersion 不支持 → Indeterminate" + Detail(schemaDetail));

                string missing = Path.Combine(directory, "probe-missing.json");
                ModuleProviderProbe missingProbe = ProbeModuleProviders(missing, Array.Empty<ModuleProviders>(), out string missingDetail);
                Check(missingProbe == ModuleProviderProbe.Indeterminate,
                    "ModuleProviderProbe：文件不存在/读不了 → Indeterminate" + Detail(missingDetail));

                var frameworkProviders = new[] { new ModuleProviders("framework-core", new[] { "FrameworkCapability" }) };
                ModuleProviderProbe frameworkHas = ProbeModuleProviders(noModules, frameworkProviders, out string frameworkHasDetail);
                Check(frameworkHas == ModuleProviderProbe.HasProviders &&
                      frameworkHasDetail != null && frameworkHasDetail.Contains("框架模块") && frameworkHasDetail.Contains("framework-core"),
                    "ModuleProviderProbe：框架模块 providesCapabilities 非空 + JSON 全空 → HasProviders（并集口径）" + Detail(frameworkHasDetail));

                var frameworkNoProviders = new[] { new ModuleProviders("core", Array.Empty<string>()) };
                ModuleProviderProbe frameworkNone = ProbeModuleProviders(emptyCapabilities, frameworkNoProviders, out string frameworkNoneDetail);
                Check(frameworkNone == ModuleProviderProbe.NoProviders,
                    "ModuleProviderProbe：框架模块 providesCapabilities 全空 + JSON 全空 → NoProviders" + Detail(frameworkNoneDetail));

                ModuleProviderProbe frameworkBroken = ProbeModuleProviders(brokenJson, frameworkProviders, out string frameworkBrokenDetail);
                Check(frameworkBroken == ModuleProviderProbe.Indeterminate,
                    "ModuleProviderProbe：框架模块有能力 + JSON 非法 → Indeterminate（TryLoad 优先）" + Detail(frameworkBrokenDetail));

                ModuleProviderProbe bothProviders = ProbeModuleProviders(customProvider, frameworkProviders, out string bothProvidersDetail);
                Check(bothProviders == ModuleProviderProbe.HasProviders,
                    "ModuleProviderProbe：框架模块有能力 + JSON 有提供者 → HasProviders" + Detail(bothProvidersDetail));
            }
            finally
            {
                try
                {
                    if (Directory.Exists(directory))
                    {
                        foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
                        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"{Tag} 清理 ModuleProviderProbe 夹具失败：{e.Message}");
                }
            }
        }

        static string Detail(string detail) => string.IsNullOrEmpty(detail) ? "" : "：" + detail;

        static void CheckSyntheticPositive()
        {
            List<string> problems = Compare(FixtureRules(), FixtureModules());
            Check(problems.Count == 0,
                "正例：能力表与 providesCapabilities 完全一致时 0 问题" + Describe(problems));
        }

        static void CheckRenamedProviderNegative()
        {
            var modules = FixtureModules();
            modules[0] = new ModuleProviders("game-net-renamed", new[] { "Server" });
            List<string> problems = Compare(FixtureRules(), modules);
            Check(problems.Count >= 1 &&
                  problems.Any(p => p.Contains("Server") && p.Contains("game-net-renamed")),
                "负例：提供模块改名（game-net → game-net-renamed）必须报能力 Server 的提供者不一致" + Describe(problems));
        }

        static void CheckMissingProviderNegative()
        {
            var modules = FixtureModules();
            modules.RemoveAt(1); // 去掉 game-login
            List<string> problems = Compare(FixtureRules(), modules);
            Check(problems.Count >= 1 &&
                  problems.Any(p => p.Contains("Server") && p.Contains("game-login") && p.Contains("缺")),
                "负例：缺提供模块（删掉 game-login）必须报能力 Server 缺 game-login" + Describe(problems));
        }

        static void CheckUnknownCapabilityNegative()
        {
            var modules = FixtureModules();
            modules.Add(new ModuleProviders("game-new", new[] { "NewCapability" }));
            List<string> problems = Compare(FixtureRules(), modules);
            Check(problems.Count >= 1 && problems.Any(p => p.Contains("NewCapability") && p.Contains("不认识")),
                "负例：JSON 声明框架测试表不认识的能力必须报未知能力" + Describe(problems));
        }

        static void CheckRenamedProviderFileNegative()
        {
            if (!TryReadDerivedRules("负例（自带合成 JSON 改名）", out List<CapabilityRule> rules)) return;
            string renamedFrom = FirstServerProviderModuleId(rules);
            string directory = Path.Combine(BuildPaths.ProjectRoot, "Temp", "TestCapabilityConsistencyCheck");
            string fixture = Path.Combine(directory, "modules-renamed.json");
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(fixture, SyntheticModulesJson(rules, renamedFrom));
                List<string> problems = CheckProblems(fixture);
                Check(problems.Count >= 1 &&
                      problems.Any(p => p.Contains("Server") && p.Contains(renamedFrom) && p.Contains("缺")),
                    $"负例：自带合成 JSON 改名（{renamedFrom} → {renamedFrom}-renamed，走真实的 TryLoad 路径）必须报能力 Server 缺原提供模块" + Describe(problems));
            }
            finally
            {
                CleanupFixture(directory, fixture);
            }
        }

        static bool TryReadDerivedRules(string label, out List<CapabilityRule> rules)
        {
            rules = ReadFrameworkTable(BuildPaths.ProjectRoot, out TableRead read, out string readProblem);
            if (read != TableRead.Ok)
            {
                Fail($"{label}：框架测试表读取失败（read={read}），无法派生合成模块 JSON" +
                     (readProblem == null ? "" : "：" + readProblem));
                rules = null;
                return false;
            }
            if (FirstServerProviderModuleId(rules) == null)
            {
                Fail($"{label}：框架测试表没有 Server 提供者模块，无法派生合成模块 JSON");
                rules = null;
                return false;
            }
            return true;
        }

        static string FirstServerProviderModuleId(IReadOnlyList<CapabilityRule> rules)
        {
            CapabilityRule server = rules?.FirstOrDefault(rule => string.Equals(rule.Capability, "Server", StringComparison.Ordinal));
            if (server == null) return null;
            return server.Modules
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .OrderBy(id => id, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        /// <summary>
        /// 按框架测试表规则派生自带合成模块 JSON：从 capability → module ids 反推模块 id → 能力列表
        /// （模块 id 与能力都按 ordinal 排序、去重）；renameModuleId 非空时把该模块 id 改成 renameModuleId + "-renamed"。
        /// 不读仓库 JunoFrameworkModules.json 字面量，也不写死提供者 id。
        /// </summary>
        internal static string SyntheticModulesJson(IReadOnlyList<CapabilityRule> rules, string renameModuleId = null)
        {
            var capabilitiesByModule = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            foreach (CapabilityRule rule in rules ?? Array.Empty<CapabilityRule>())
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.Capability)) continue;
                foreach (string moduleId in rule.Modules ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(moduleId)) continue;
                    if (!capabilitiesByModule.TryGetValue(moduleId, out SortedSet<string> capabilities))
                    {
                        capabilities = new SortedSet<string>(StringComparer.Ordinal);
                        capabilitiesByModule[moduleId] = capabilities;
                    }
                    capabilities.Add(rule.Capability);
                }
            }
            var sb = new System.Text.StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"schemaVersion\": 2,\n");
            sb.Append("  \"modules\": [\n");
            bool first = true;
            foreach (var pair in capabilitiesByModule)
            {
                string id = !string.IsNullOrEmpty(renameModuleId) && string.Equals(pair.Key, renameModuleId, StringComparison.Ordinal)
                    ? renameModuleId + "-renamed"
                    : pair.Key;
                if (!first) sb.Append(",\n");
                first = false;
                sb.Append("    { \"id\": \"").Append(id).Append("\", \"providesCapabilities\": [");
                sb.Append(string.Join(", ", pair.Value.Select(capability => "\"" + capability + "\"")));
                sb.Append("] }");
            }
            if (!first) sb.Append("\n");
            sb.Append("  ],\n");
            sb.Append("  \"products\": [],\n");
            sb.Append("  \"hotOrder\": []\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        /// <summary>纯合成断言：SyntheticModulesJson 按给定规则的 capability → module ids 反推模块/能力并 ordinal 排序（同一模块被多个能力引用时累加去重）；rename 改指定模块 id。</summary>
        static void CheckSyntheticModulesJsonCases()
        {
            var customRules = new List<CapabilityRule>
            {
                new CapabilityRule("Server", new[] { "custom-auth" }),
                new CapabilityRule("RemoteContent", new[] { "custom-cdn" }),
            };
            string derived = SyntheticModulesJson(customRules);
            const string expectedDerived =
                "{\n" +
                "  \"schemaVersion\": 2,\n" +
                "  \"modules\": [\n" +
                "    { \"id\": \"custom-auth\", \"providesCapabilities\": [\"Server\"] },\n" +
                "    { \"id\": \"custom-cdn\", \"providesCapabilities\": [\"RemoteContent\"] }\n" +
                "  ],\n" +
                "  \"products\": [],\n" +
                "  \"hotOrder\": []\n" +
                "}\n";
            Check(derived == expectedDerived,
                "SyntheticModulesJson 自洽自定义规则（Server→[custom-auth]、RemoteContent→[custom-cdn]）：派生 JSON 形状精确一致" +
                (derived == expectedDerived ? "" : "：实际 " + derived.Replace("\n", "\\n")));
            Check(derived.Contains("\"custom-auth\"") && derived.Contains("\"custom-cdn\"") &&
                  !derived.Contains("\"game-net\"") && !derived.Contains("\"game-login\""),
                "SyntheticModulesJson 自洽自定义规则：含 custom-auth/custom-cdn，不含 game-net/game-login");

            string renamed = SyntheticModulesJson(customRules, "custom-auth");
            const string expectedRenamed =
                "{\n" +
                "  \"schemaVersion\": 2,\n" +
                "  \"modules\": [\n" +
                "    { \"id\": \"custom-auth-renamed\", \"providesCapabilities\": [\"Server\"] },\n" +
                "    { \"id\": \"custom-cdn\", \"providesCapabilities\": [\"RemoteContent\"] }\n" +
                "  ],\n" +
                "  \"products\": [],\n" +
                "  \"hotOrder\": []\n" +
                "}\n";
            Check(renamed == expectedRenamed,
                "SyntheticModulesJson rename custom-auth：改名后的 JSON 形状精确一致" +
                (renamed == expectedRenamed ? "" : "：实际 " + renamed.Replace("\n", "\\n")));
            Check(renamed.Contains("\"custom-auth-renamed\"") && !renamed.Contains("\"id\": \"custom-auth\""),
                "SyntheticModulesJson rename custom-auth：含 custom-auth-renamed 且不含原 id \"custom-auth\"");

            var sharedRules = new List<CapabilityRule>
            {
                new CapabilityRule("Server", new[] { "custom-auth" }),
                new CapabilityRule("RemoteContent", new[] { "custom-auth" }),
            };
            string shared = SyntheticModulesJson(sharedRules);
            const string expectedShared =
                "{\n" +
                "  \"schemaVersion\": 2,\n" +
                "  \"modules\": [\n" +
                "    { \"id\": \"custom-auth\", \"providesCapabilities\": [\"RemoteContent\", \"Server\"] }\n" +
                "  ],\n" +
                "  \"products\": [],\n" +
                "  \"hotOrder\": []\n" +
                "}\n";
            Check(shared == expectedShared,
                "SyntheticModulesJson 多能力模块累加（Server→[custom-auth]、RemoteContent→[custom-auth]）：custom-auth 的 providesCapabilities 累加为 [\"RemoteContent\", \"Server\"]（ordinal 排序）" +
                (shared == expectedShared ? "" : "：实际 " + shared.Replace("\n", "\\n")));
        }

        /// <summary>
        /// 负例（G6 coldcopy Play 阻断）：产品 capabilities=[] 时构建期入口不拦。
        /// 用仅框架层形状的临时 JSON（modules=[]，没有 game-* 提供者）证明过滤前会报、过滤后跳过。
        /// </summary>
        static void CheckNoDeclaredCapabilitiesPositive()
        {
            string directory = Path.Combine(BuildPaths.ProjectRoot, "Temp", "TestCapabilityConsistencyCheck");
            string fixture = Path.Combine(directory, "modules-coldcopy.json");
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(fixture,
                    "{\n  \"schemaVersion\": 2,\n  \"modules\": [],\n  \"products\": [],\n  \"hotOrder\": []\n}\n");
                List<string> full = CheckProblems(fixture);
                Check(full.Count > 0,
                    "对照：仅框架层形状的 JSON（没有 game-* 提供者）在全量对账下会报缺失提供者" + Describe(full));
                bool ok = CheckDeclared(fixture, null, Array.Empty<string>(), null, out string problem, out bool compared);
                Check(ok && problem == null && !compared,
                    "负例：产品没有声明能力时不拦（capabilities=[] 跳过对账）" + (problem == null ? "" : "：" + problem));
            }
            finally
            {
                CleanupFixture(directory, fixture);
            }
        }

        /// <summary>正例：只对产品声明的能力对账，未声明能力的提供者差异不拦。</summary>
        static void CheckDeclaredSubsetPositive()
        {
            var modules = FixtureModules();
            modules.RemoveAt(2); // 去掉 game-scenes：RemoteContent/MainSceneContent 没有提供者
            List<string> problems = Compare(FixtureRules(), modules, new[] { "Server" });
            Check(problems.Count == 0,
                "正例：只对产品声明的能力对账（未声明的 RemoteContent/MainSceneContent 缺提供者不拦）" + Describe(problems));
        }

        /// <summary>负例：产品声明了能力，提供者不符时仍要拦。</summary>
        static void CheckDeclaredCapabilityMismatchNegative()
        {
            var modules = FixtureModules();
            modules.RemoveAt(1); // 去掉 game-login
            List<string> problems = Compare(FixtureRules(), modules, new[] { "Server" });
            Check(problems.Count >= 1 &&
                  problems.Any(p => p.Contains("Server") && p.Contains("game-login") && p.Contains("缺")),
                "负例：产品声明了能力 Server 但提供者不符时必须报缺 game-login" + Describe(problems));
        }

        /// <summary>负例：产品声明了框架测试表不认识的能力，构建期入口也要拦。</summary>
        static void CheckDeclaredUnknownCapabilityNegative()
        {
            List<string> problems = Compare(FixtureRules(), FixtureModules(), new[] { "NewCapability" });
            Check(problems.Count >= 1 && problems.Any(p => p.Contains("NewCapability") && p.Contains("不认识")),
                "负例：产品声明了框架测试表不认识的能力必须报" + Describe(problems));
        }

        /// <summary>M4 正例：生成器按仓库 JSON 生成的内容和仓库里的生成表逐字节一致（生成表过期会红）。</summary>
        static void CheckGeneratedTableFreshness()
        {
            string directory = Path.Combine(BuildPaths.ProjectRoot, "Temp", "TestCapabilityConsistencyCheck");
            string generated = Path.Combine(directory, "TestCapabilityTable.regenerated.cs");
            try
            {
                Directory.CreateDirectory(directory);
                string message = RegenerateTable(null, generated);
                string expected = File.ReadAllText(generated);
                string committedPath = Resolve(GeneratedTablePath, null);
                bool exists = File.Exists(committedPath);
                string committed = exists ? File.ReadAllText(committedPath) : "";
                Check(exists && expected == committed,
                    "M4 正例：仓库的 TestCapabilityTable 和按 JunoFrameworkModules.json 重新生成的内容一致" +
                    (exists ? (expected == committed ? "" : "：" + message) : "：缺 " + GeneratedTablePath));
            }
            finally
            {
                CleanupFixture(directory, generated);
            }
        }

        /// <summary>N1 夹具：自定义项目根下的相对模块 JSON（按已读出的框架测试表规则派生；renameProvider 时把一个 Server 提供者模块改名）。</summary>
        static string CreateCustomRootFixture(string fileName, bool renameProvider, IReadOnlyList<CapabilityRule> rules)
        {
            string directory = Path.Combine(BuildPaths.ProjectRoot, "Temp", "TestCapabilityConsistencyCheck", "customroot", "config");
            Directory.CreateDirectory(directory);
            string fixture = Path.Combine(directory, fileName);
            string renameModuleId = renameProvider ? FirstServerProviderModuleId(rules) : null;
            File.WriteAllText(fixture, SyntheticModulesJson(rules, renameModuleId));
            return fixture;
        }

        /// <summary>N1 正例：相对 modulesPath 按自定义 projectRoot 解析（默认项目根下没有这个文件）；派生 JSON 全量对账 0 问题。</summary>
        static void CheckCustomPathPositive()
        {
            if (!TryReadDerivedRules("N1 正例", out List<CapabilityRule> rules)) return;
            string fixture = CreateCustomRootFixture("custom-modules.json", false, rules);
            string root = Path.GetDirectoryName(Path.GetDirectoryName(fixture));
            try
            {
                bool ok = CheckDeclared("config/custom-modules.json", root, new[] { "Server" }, null,
                    out string problem, out bool compared);
                Check(ok && problem == null && compared,
                    "N1 正例：模块 JSON 相对路径按自定义 projectRoot 解析" + (problem == null ? "" : "：" + problem));
                List<string> full = CheckProblems(fixture);
                Check(full.Count == 0,
                    "N1 正例：派生模块 JSON 全量对账 CheckProblems 0 问题" + Describe(full));
            }
            finally
            {
                CleanupFixture(Path.GetDirectoryName(fixture), fixture);
            }
        }

        /// <summary>N1 负例：自定义路径/项目根下的改名提供者也要报能力缺模块。</summary>
        static void CheckCustomPathNegative()
        {
            if (!TryReadDerivedRules("N1 负例", out List<CapabilityRule> rules)) return;
            string serverProviderId = FirstServerProviderModuleId(rules);
            string fixture = CreateCustomRootFixture("custom-modules-renamed.json", true, rules);
            string root = Path.GetDirectoryName(Path.GetDirectoryName(fixture));
            try
            {
                bool ok = CheckDeclared("config/custom-modules-renamed.json", root, new[] { "Server" }, null,
                    out string problem, out bool compared);
                Check(!ok && compared && problem != null && problem.Contains("Server") &&
                      problem.Contains("缺") && problem.Contains(serverProviderId),
                    $"N1 负例：自定义路径/项目根下的改名提供者必须报能力 Server 缺原提供模块 {serverProviderId}" +
                    (problem == null ? "" : "：" + problem));
            }
            finally
            {
                CleanupFixture(Path.GetDirectoryName(fixture), fixture);
            }
        }

        /// <summary>N1：BuildCheckContext 从 ProductBuildOptions.ResolveOptions 注入的路径派生；清掉后回默认。</summary>
        static void CheckBuildCheckContextInjection()
        {
            string root = Path.Combine(BuildPaths.ProjectRoot, "Temp", "TestCapabilityConsistencyCheck", "inject-root");
            Directory.CreateDirectory(Path.Combine(root, "config"));
            try
            {
                var options = new ModuleResolveOptions
                {
                    ProjectRoot = root,
                    ModulesPath = "config/injected-modules.json",
                };
                BuildCheckContext.PushProductResolveOptions(options);
                try
                {
                    var context = new BuildCheckContext(BuildCheckEntry.Build, "N1 check",
                        BuildTarget.StandaloneWindows64, false, false, false);
                    string expectedModules = Path.GetFullPath(Path.Combine(root, "config", "injected-modules.json"));
                    Check(Path.GetFullPath(context.ModulesPath) == expectedModules &&
                          context.ProjectRoot == Path.GetFullPath(root),
                        "N1 正例：BuildCheckContext 的 ModulesPath/ProjectRoot 由注入的 ResolveOptions 派生" +
                        $"（modules={context.ModulesPath}；root={context.ProjectRoot}）");
                }
                finally
                {
                    BuildCheckContext.PopProductResolveOptions();
                }
                var fallback = new BuildCheckContext(BuildCheckEntry.Build, "N1 fallback",
                    BuildTarget.StandaloneWindows64, false, false, false);
                Check(fallback.ModulesPath == BuildPaths.Resolve(JunoFrameworkModuleCatalog.ModulesPath) &&
                      fallback.ProjectRoot == BuildPaths.ProjectRoot,
                    "N1 对照：清掉注入后 BuildCheckContext 回到默认路径/项目根");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception e) { Debug.LogWarning($"{Tag} 清理 N1 注入夹具失败：{e.Message}"); }
            }
        }

        /// <summary>N2 构建期：plan.Modules.Enabled 里至少一个提供者即满足；零提供者红。</summary>
        static void CheckBuildTimeProviderSemantics()
        {
            List<string> loginOnly = Compare(FixtureRules(), FixtureModules(), new[] { "Server" }, new[] { "core", "game-login" });
            Check(loginOnly.Count == 0,
                "N2 正例：构建期只启用 game-login（单提供者）时能力 Server 满足" + Describe(loginOnly));
            List<string> netOnly = Compare(FixtureRules(), FixtureModules(), new[] { "Server" }, new[] { "core", "game-net" });
            Check(netOnly.Count == 0,
                "N2 正例：构建期只启用 game-net（单提供者）时能力 Server 满足" + Describe(netOnly));
            List<string> zero = Compare(FixtureRules(), FixtureModules(), new[] { "Server" }, new[] { "core", "game-services" });
            Check(zero.Count >= 1 && zero.Any(p => p.Contains("Server") && p.Contains("没有它的提供者")),
                "N2 负例：构建期声明 Server 但没启用任何提供者时必须红" + Describe(zero));
        }

        /// <summary>N2 运行时：按生成表里 Server 的提供者模块派生场景；至少一个提供者在包里即满足，全部都不在才报。</summary>
        static void CheckRuntimeProviderSemantics()
        {
            Type capType = FindType(TestCapabilitiesTypeName);
            Type registryType = FindType("JunoFramework.Tests.TestSuiteRegistry");
            Type profileType = FindType("JunoFramework.Tests.TestProfile");
            if (capType == null || registryType == null || profileType == null)
            {
                Fail("N2：找不到 JunoFramework.Tests.TestCapabilities/TestSuiteRegistry/TestProfile，无法验证运行时单提供者语义");
                return;
            }
            MethodInfo reset = StaticMethod(registryType, "Reset");
            MethodInfo configure = StaticMethod(registryType, "ConfigureForEditor");
            MethodInfo schema = StaticMethod(registryType, "SchemaProblems");
            MethodInfo mark = StaticMethod(capType, "DebugMarkModuleMissing");
            MethodInfo clearModules = StaticMethod(capType, "DebugClearMissingModules");
            MethodInfo clearOverrides = StaticMethod(registryType, "ClearRunOverrides");
            MethodInfo satisfied = StaticMethod(capType, "Satisfied");
            MethodInfo modules = Method(capType, "Modules");
            MethodInfo moduleId = Method(capType, "ModuleId");
            if (reset == null || configure == null || schema == null || mark == null || clearModules == null ||
                clearOverrides == null || satisfied == null || modules == null || moduleId == null)
            {
                Fail("N2：TestCapabilities/TestSuiteRegistry 缺少 N2 需要的接口（Satisfied/Modules/ModuleId/Reset/ConfigureForEditor/SchemaProblems/DebugMarkModuleMissing/DebugClearMissingModules/ClearRunOverrides）");
                return;
            }
            var providerMacros = modules.Invoke(null, new object[] { "Server" }) as IReadOnlyList<string>;
            if (providerMacros == null || providerMacros.Count == 0)
            {
                Fail("N2：TestCapabilities.Modules(\"Server\") 没有返回 Server 的提供者模块宏，无法验证运行时单提供者语义");
                return;
            }
            var providerIds = providerMacros.Select(macro => (string)moduleId.Invoke(null, new object[] { macro })).ToList();
            object full = Enum.Parse(profileType, "Full");
            try
            {
                for (int i = 0; i < providerMacros.Count; i++)
                {
                    var missing = new List<string>();
                    for (int j = 0; j < providerMacros.Count; j++)
                    {
                        if (j != i) missing.Add(providerMacros[j]);
                    }
                    RunRuntimeScenario(reset, configure, mark, clearModules, full, missing);
                    List<string> problems = ServerProblems(schema);
                    Check(problems.Count == 0 && (bool)satisfied.Invoke(null, new object[] { "Server" }),
                        $"N2 正例：运行时只有 {providerIds[i]} 提供者时能力 Server 满足" + Describe(problems));
                }
                RunRuntimeScenario(reset, configure, mark, clearModules, full, providerMacros);
                List<string> zero = ServerProblems(schema);
                Check(zero.Count >= 1 && !(bool)satisfied.Invoke(null, new object[] { "Server" }),
                    $"N2 负例：运行时提供者（{string.Join(", ", providerIds)}）都不在包里时能力 Server 不满足且汇总报问题" + Describe(zero));
            }
            finally
            {
                clearOverrides.Invoke(null, null);
                reset.Invoke(null, null);
            }
        }

        static void RunRuntimeScenario(MethodInfo reset, MethodInfo configure, MethodInfo mark,
            MethodInfo clearModules, object full, IReadOnlyList<string> missingModules)
        {
            clearModules.Invoke(null, null);
            foreach (string macro in missingModules ?? Array.Empty<string>())
                mark.Invoke(null, new object[] { macro });
            configure.Invoke(null, new object[] { full, new List<string> { "Server" }, null });
            reset.Invoke(null, null);
        }

        static List<string> ServerProblems(MethodInfo schema)
        {
            var all = (List<string>)schema.Invoke(null, null);
            return all.Where(problem => problem.Contains("Server")).ToList();
        }

        static void CleanupFixture(string directory, string fixture)
        {
            try
            {
                if (File.Exists(fixture)) File.Delete(fixture);
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} 清理临时夹具失败：{e.Message}");
            }
        }

        static string Describe(List<string> problems) =>
            problems.Count == 0 ? "" : "：" + string.Join("；", problems);

        static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {what}");
            }
            else
            {
                _fail++;
                _failed.Add(what);
                Debug.LogError($"{Tag} FAIL {what}");
            }
        }

        static void Fail(string what) => Check(false, what);
    }

    /// <summary>
    /// 出包前跑同一份一致性检查（构建期入口）：只对当前产品在 BuildPlan 里声明的能力对账，
    /// 声明能力的 providesCapabilities 和测试侧能力表不一致时让构建失败。
    /// 产品没有声明能力（仅框架层 capabilities=[]）、没有产品 scope（旧入口）或没有框架测试程序集时自动跳过，
    /// 不拦新项目的构建；CheckTest 本身仍跑全量正反例。
    /// </summary>
    sealed class TestCapabilityConsistencyBuildCheck : IPreprocessBuildWithReport
    {
        /// <summary>在 HybridCLR 开关（-100）和安卓返回键（-90）之后、普通构建步骤之前跑。</summary>
        public int callbackOrder => -80;

        public void OnPreprocessBuild(BuildReport report)
        {
            BuildPlanScope scope = BuildPlanScope.Current;
            if (scope == null)
            {
                Debug.Log("[Build] 测试能力→提供者模块映射检查跳过：没有产品构建 scope（旧入口），没有产品声明的能力可对账。");
                return;
            }
            List<string> declared = scope.Plan?.Tests?.Capabilities;
            if (declared == null || declared.Count == 0)
            {
                Debug.Log($"[Build] 测试能力→提供者模块映射检查跳过：产品 {scope.ProductId} 没有声明能力。");
                return;
            }
            // N1：用这次构建实际解析的 modulesPath/projectRoot（ProductBuildRunner 从 ResolveOptions 注入）；
            // N2：能力满足 = plan.Modules.Enabled 里至少一个提供者。
            string modulesPath = BuildCheckContext.CurrentModulesPath;
            string projectRoot = BuildCheckContext.CurrentProjectRoot;
            List<string> enabled = scope.Plan?.Modules?.Enabled;
            bool ok = TestCapabilityConsistencyCheckTest.CheckDeclared(modulesPath, projectRoot, declared, enabled,
                out string problem, out bool compared);
            if (!ok)
            {
                throw new BuildFailedException(
                    "[Build] 测试能力→提供者模块映射和模块 JSON 不一致：\n" + problem +
                    $"\n模块 JSON：{modulesPath}" +
                    $"\n产品 {scope.ProductId} 声明的能力：{string.Join(", ", declared)}" +
                    "\n修法：改模块的 providesCapabilities 并重新生成 TestCapabilityTable（TestCapabilityConsistencyCheckTest.RegenerateTable），" +
                    "或改产品的 capabilities；能力至少要有启用的提供者模块。");
            }
            Debug.Log(compared
                ? $"[Build] 测试能力→提供者模块映射和模块 JSON 一致（构建期检查，产品 {scope.ProductId} 声明：{string.Join(", ", declared)}；JSON：{modulesPath}）。"
                : "[Build] 测试能力→提供者模块映射检查跳过：没有框架测试程序集（仅框架层）。");
        }
    }
}
