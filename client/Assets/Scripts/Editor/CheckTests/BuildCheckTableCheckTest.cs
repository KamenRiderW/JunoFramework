using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>出包检查表的正反例：校验配置、适用条件、runner 顺序和异常策略。</summary>
    public static class BuildCheckTableCheckTest
    {
        const string Tag = "[BuildCheckTableCheckTest]";
        const BuildCheckEffects ReadOnly = BuildCheckEffects.ReadOnly;
        const BuildCheckEffects ModifiesProject = BuildCheckEffects.ModifiesProject;
        const BuildCheckEffects OpensScenes = BuildCheckEffects.OpensScenes;
        const BuildCheckEffects FontAndProject = BuildCheckEffects.WritesFont | BuildCheckEffects.ModifiesProject;

        static int _pass, _fail;

        static string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        public static void Run()
        {
            _pass = _fail = 0;
            ValidatePositive();
            ValidatePartialTables();
            ValidateNegative();
            MatchTruthTable();
            FrozenProductionMatrix();
            FrozenTruthTable();
            MatrixMutationDetectsChanges();
            RunnerFailFast();
            RunnerRunAll();
            RunnerWarningAndInfo();
            RunnerPrepareAndCleanup();
            RunnerExceptionPolicies();
            RunnerReportAndReleaseLine();
            ToolMapCoverage();
            ToolMapFixtures();
            FirstSceneExamples();
            OfflineGameKitFirstSceneLimitExamples();
            ContextFactsExamples();
            PlanConsumerExamples();
            ResourceMatrixCheckOutcome();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // ---- 常见表 ----

        static BuildCheckSpec Spec(string id, BuildCheckEffects effects, Func<BuildCheckContext, BuildCheckOutcome> run,
            params BuildCheckBinding[] bindings) => new BuildCheckSpec(id, id, effects, run, bindings);

        static BuildCheckBinding Bind(BuildCheckEntry entry, int order, BuildCheckRole role,
            BuildCheckPackages packages = BuildCheckPackages.None, BuildCheckTargets targets = BuildCheckTargets.None,
            bool onlyIf = false, BuildCheckRunScope runScope = BuildCheckRunScope.InsideRun,
            BuildCheckExceptionPolicy? policy = null, string label = null, string name = null,
            Func<Exception, string> failureText = null, Func<BuildCheckOutcome, string> releaseLine = null)
        {
            if (entry == BuildCheckEntry.Release && packages == BuildCheckPackages.None)
                packages = BuildCheckPackages.Release;
            if (entry == BuildCheckEntry.Release && releaseLine == null)
            {
                string text = label ?? name ?? "行";
                releaseLine = outcome => $"{text}：{(outcome.Ok ? outcome.Report ?? outcome.Line ?? "通过" : outcome.Problem)}";
            }
            return new BuildCheckBinding(entry, order, role, packages, targets, onlyIf, runScope, policy, label, name,
                failureText, releaseLine);
        }

        static BuildCheckBinding Copy(BuildCheckBinding binding, int? order = null, BuildCheckRole? role = null,
            BuildCheckPackages? packages = null, BuildCheckTargets? targets = null, bool? onlyIf = null,
            BuildCheckRunScope? runScope = null, BuildCheckExceptionPolicy? policy = null, string label = null,
            bool clearReleaseLine = false, Func<BuildCheckOutcome, string> releaseLine = null,
            Func<Exception, string> failureText = null) =>
            new BuildCheckBinding(binding.Entry, order ?? binding.Order, role ?? binding.Role, packages ?? binding.Packages,
                targets ?? binding.Targets, onlyIf ?? binding.OnlyIfCheckProtocolVersion, runScope ?? binding.RunScope,
                policy ?? binding.ExceptionPolicy, label ?? binding.Label, binding.Name, failureText ?? binding.FailureText,
                clearReleaseLine ? null : releaseLine ?? binding.ReleaseLine);

        static BuildCheckSpec Rebind(BuildCheckSpec spec, params BuildCheckBinding[] bindings) =>
            new BuildCheckSpec(spec.Id, spec.Name, spec.Effects, spec.Run, bindings);

        static BuildCheckSpec Change(BuildCheckSpec spec, BuildCheckEntry entry, Func<BuildCheckBinding, BuildCheckBinding> change) =>
            Rebind(spec, spec.Bindings.Select(b => b.Entry == entry ? change(b) : b).ToArray());

        static List<BuildCheckSpec> ValidSpecs()
        {
            return new List<BuildCheckSpec>
            {
                Spec("build.play", ReadOnly, Outcome(), Bind(BuildCheckEntry.Build, 10, BuildCheckRole.Precondition),
                    Bind(BuildCheckEntry.Preflight, 20, BuildCheckRole.Precondition)),
                Spec("scenes.build-settings", ReadOnly, Outcome("scenes"),
                    Bind(BuildCheckEntry.Build, 40, BuildCheckRole.Check),
                    Bind(BuildCheckEntry.Release, 10, BuildCheckRole.Check, label: "包里的场景")),
                Spec("scenes.first", ReadOnly, Outcome("first"),
                    Bind(BuildCheckEntry.Build, 50, BuildCheckRole.Check),
                    Bind(BuildCheckEntry.Release, 20, BuildCheckRole.Check, label: "第一个场景")),
                Spec("scenes.cameras", OpensScenes, Outcome("cameras"),
                    Bind(BuildCheckEntry.Build, 60, BuildCheckRole.Check),
                    Bind(BuildCheckEntry.Release, 30, BuildCheckRole.Check, label: "场景相机")),
                Spec("preflight.settings", ReadOnly, Outcome(), Bind(BuildCheckEntry.Preflight, 10, BuildCheckRole.Precondition)),
                Spec("preflight.recover-leftovers", ModifiesProject, Outcome("recover"),
                    Bind(BuildCheckEntry.Preflight, 50, BuildCheckRole.Prepare)),
                Spec("preflight.atlas-organize", ModifiesProject, Outcome("atlas"),
                    Bind(BuildCheckEntry.Preflight, 60, BuildCheckRole.Prepare, policy: BuildCheckExceptionPolicy.CatchToAbort,
                        failureText: e => "整理图集清单失败：" + e.Message),
                    Bind(BuildCheckEntry.Release, 110, BuildCheckRole.Check, policy: BuildCheckExceptionPolicy.CatchAsFailure,
                        label: "图集清单")),
                Spec("preflight.key-validation", ReadOnly, Outcome("keys"),
                    Bind(BuildCheckEntry.Preflight, 70, BuildCheckRole.Check),
                    Bind(BuildCheckEntry.Release, 120, BuildCheckRole.Check, label: "Key 和分组校验")),
                Spec("preflight.protocol-version", ReadOnly, Outcome("protocol"),
                    Bind(BuildCheckEntry.Preflight, 120, BuildCheckRole.Check, onlyIf: true),
                    Bind(BuildCheckEntry.Release, 100, BuildCheckRole.Check, label: "协议版本")),
                Spec("preflight.clear-font", FontAndProject, Outcome(),
                    Bind(BuildCheckEntry.Preflight, 210, BuildCheckRole.Cleanup)),
                Spec("release.heat-code-info", ReadOnly, Outcome("heat"),
                    Bind(BuildCheckEntry.Release, 75, BuildCheckRole.Info, runScope: BuildCheckRunScope.OutsideRun,
                        policy: BuildCheckExceptionPolicy.Propagate, label: "热更代码",
                        releaseLine: o => "热更代码：" + (o.Line ?? o.Report))),
                Spec("release.addressables-info", ReadOnly, Outcome("addressables"),
                    Bind(BuildCheckEntry.Release, 210, BuildCheckRole.Info, policy: BuildCheckExceptionPolicy.CatchAsFailure,
                        label: "Addressables", releaseLine: o => "Addressables：" + (o.Line ?? o.Report))),
            };
        }

        static BuildCheckTable ValidTable() => new BuildCheckTable(ValidSpecs());

        static List<BuildCheckSpec> WithSpec(List<BuildCheckSpec> specs, string id, Func<BuildCheckSpec, BuildCheckSpec> change) =>
            specs.Select(s => s.Id == id ? change(s) : s).ToList();

        static Func<BuildCheckContext, BuildCheckOutcome> Outcome(string report = null, string line = null) =>
            _ => BuildCheckOutcome.Success(report, line);

        static Func<BuildCheckContext, BuildCheckOutcome> Failing(string problem) => _ => BuildCheckOutcome.Failure(problem);

        static Func<BuildCheckContext, BuildCheckOutcome> Throwing(string message) =>
            _ => throw new InvalidOperationException(message);

        static BuildCheckSpec WithRun(BuildCheckSpec spec, Func<BuildCheckContext, BuildCheckOutcome> run) =>
            new BuildCheckSpec(spec.Id, spec.Name, spec.Effects, run, spec.Bindings);

        static Func<BuildCheckContext, BuildCheckOutcome> Mark(List<string> executed, string id, BuildCheckOutcome outcome) =>
            _ =>
            {
                executed.Add(id);
                return outcome;
            };

        static BuildCheckContext Context(BuildCheckEntry entry, bool development = false, bool localTest = false,
            bool checkProtocolVersion = true) =>
            new BuildCheckContext(entry, "测试", BuildTarget.StandaloneWindows64, development, localTest, checkProtocolVersion);

        // ---- Validate ----

        static void ValidatePositive()
        {
            var problems = ValidTable().Validate();
            Check(problems.Count == 0, "正例：三入口的代表表通过 Validate" + Describe(problems));
        }

        static void ValidatePartialTables()
        {
            var buildOnly = new BuildCheckTable(BuildOnlySpecs(true)).Validate();
            Check(buildOnly.Count == 0, "部分表：Build-only 代表表通过" + Describe(buildOnly));

            var buildMissing = new BuildCheckTable(BuildOnlySpecs(false)).Validate();
            Check(buildMissing.Any(p => p.Contains("Build 必须包含 producer spec：scenes.first")),
                "部分表：Build-only 缺 producer 失败" + Describe(buildMissing));

            var preflightWithSettings = new BuildCheckTable(PreflightOnlySpecs(true)).Validate();
            Check(preflightWithSettings.Count == 0, "部分表：Preflight-only 有 settings 通过" + Describe(preflightWithSettings));

            var preflightMissing = new BuildCheckTable(PreflightOnlySpecs(false)).Validate();
            Check(preflightMissing.Any(p => p.Contains("Preflight 必须包含 preflight.settings")),
                "部分表：Preflight-only 缺 settings 失败" + Describe(preflightMissing));

            var releaseWithHeatCode = new BuildCheckTable(ReleaseOnlySpecs(true)).Validate();
            Check(releaseWithHeatCode.Count == 0, "部分表：Release-only 有 heat-code 通过" + Describe(releaseWithHeatCode));

            var releaseMissing = new BuildCheckTable(ReleaseOnlySpecs(false)).Validate();
            Check(releaseMissing.Any(p => p.Contains("Release 必须有 release.heat-code-info")),
                "部分表：Release-only 缺 heat-code 失败" + Describe(releaseMissing));

            var empty = new BuildCheckTable(Array.Empty<BuildCheckSpec>()).Validate();
            Check(empty.Count == 1 && empty[0].Contains("检查表没有任何 binding"),
                "部分表：空表失败" + Describe(empty));
        }

        static List<BuildCheckSpec> BuildOnlySpecs(bool withFirst)
        {
            var specs = new List<BuildCheckSpec>
            {
                Spec("build.play", ReadOnly, Outcome(), Bind(BuildCheckEntry.Build, 10, BuildCheckRole.Precondition)),
                Spec("scenes.build-settings", ReadOnly, Outcome(), Bind(BuildCheckEntry.Build, 40, BuildCheckRole.Check)),
            };
            if (withFirst)
                specs.Add(Spec("scenes.first", ReadOnly, Outcome(), Bind(BuildCheckEntry.Build, 50, BuildCheckRole.Check)));
            return specs;
        }

        static List<BuildCheckSpec> PreflightOnlySpecs(bool withSettings)
        {
            var specs = new List<BuildCheckSpec>();
            if (withSettings)
                specs.Add(Spec("preflight.settings", ReadOnly, Outcome(), Bind(BuildCheckEntry.Preflight, 10, BuildCheckRole.Precondition)));
            specs.Add(Spec("preflight.recover-leftovers", ModifiesProject, Outcome(),
                Bind(BuildCheckEntry.Preflight, 50, BuildCheckRole.Prepare)));
            specs.Add(Spec("preflight.atlas-organize", ModifiesProject, Outcome(),
                Bind(BuildCheckEntry.Preflight, 60, BuildCheckRole.Prepare, policy: BuildCheckExceptionPolicy.CatchToAbort)));
            specs.Add(Spec("preflight.key-validation", ReadOnly, Outcome(),
                Bind(BuildCheckEntry.Preflight, 70, BuildCheckRole.Check)));
            specs.Add(Spec("preflight.clear-font", FontAndProject, Outcome(),
                Bind(BuildCheckEntry.Preflight, 210, BuildCheckRole.Cleanup)));
            return specs;
        }

        static List<BuildCheckSpec> ReleaseOnlySpecs(bool withHeatCode)
        {
            var specs = new List<BuildCheckSpec>
            {
                Spec("preflight.atlas-organize", ModifiesProject, Outcome(),
                    Bind(BuildCheckEntry.Release, 110, BuildCheckRole.Check,
                        policy: BuildCheckExceptionPolicy.CatchAsFailure, label: "图集清单")),
                Spec("preflight.key-validation", ReadOnly, Outcome(),
                    Bind(BuildCheckEntry.Release, 120, BuildCheckRole.Check, label: "Key 和分组校验")),
                Spec("release.addressables-info", ReadOnly, Outcome(),
                    Bind(BuildCheckEntry.Release, 210, BuildCheckRole.Info,
                        policy: BuildCheckExceptionPolicy.CatchAsFailure, label: "Addressables")),
            };
            if (withHeatCode)
                specs.Add(Spec("release.heat-code-info", ReadOnly, Outcome(),
                    Bind(BuildCheckEntry.Release, 75, BuildCheckRole.Info,
                        runScope: BuildCheckRunScope.OutsideRun, policy: BuildCheckExceptionPolicy.Propagate, label: "热更代码")));
            return specs;
        }

        static void ValidateNegative()
        {
            var specs = ValidSpecs();
            ExpectProblem("ID 重复", new BuildCheckTable(specs.Concat(new[]
            {
                Spec("scenes.first", ReadOnly, Outcome(), Bind(BuildCheckEntry.Release, 999, BuildCheckRole.Check, label: "重复")),
            })), "ID 重复");

            ExpectProblem("order 重复", new BuildCheckTable(WithSpec(specs, "scenes.first",
                s => Change(s, BuildCheckEntry.Build, b => Copy(b, order: 40)))), "order 重复");

            ExpectProblem("(Entry, Spec) 重复", new BuildCheckTable(WithSpec(specs, "scenes.first",
                s => Rebind(s, s.Bindings.Concat(new[]
                {
                    Bind(BuildCheckEntry.Release, 999, BuildCheckRole.Check, label: "重复"),
                }).ToArray()))), "重复登记同一 spec");

            ExpectProblem("role 与 entry 不兼容", new BuildCheckTable(specs.Concat(new[]
            {
                Spec("bad.role", ReadOnly, Outcome(), Bind(BuildCheckEntry.Build, 999, BuildCheckRole.Prepare)),
            })), "角色 Prepare 不能用于 Build");

            ExpectProblem("空 spec", new BuildCheckTable(specs.Concat(new BuildCheckSpec[] { null })), "空的 spec");

            ExpectProblem("spec 零 binding", new BuildCheckTable(specs.Concat(new[]
            {
                Spec("orphan", ReadOnly, Outcome()),
            })), "没有 binding");

            ExpectProblem("Packages 未知位", new BuildCheckTable(WithSpec(specs, "scenes.build-settings",
                s => Change(s, BuildCheckEntry.Build, b => Copy(b, packages: (BuildCheckPackages)16)))), "未定义的位");

            ExpectProblem("Targets 未知位", new BuildCheckTable(WithSpec(specs, "scenes.build-settings",
                s => Change(s, BuildCheckEntry.Build, b => Copy(b, targets: (BuildCheckTargets)16)))), "未定义的位");

            ExpectProblem("onlyIf 出现在非 protocol-version", new BuildCheckTable(WithSpec(specs, "preflight.key-validation",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, onlyIf: true)))), "OnlyIfCheckProtocolVersion 只允许");

            ExpectProblem("protocol-version Preflight 缺 onlyIf", new BuildCheckTable(WithSpec(specs, "preflight.protocol-version",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, onlyIf: false)))), "必须设置 OnlyIfCheckProtocolVersion");

            ExpectProblem("Release binding 缺 ReleaseLine", new BuildCheckTable(WithSpec(specs, "release.addressables-info",
                s => Rebind(s, s.Bindings.Select(b => b.Entry == BuildCheckEntry.Release ? Copy(b, clearReleaseLine: true) : b).ToArray()))),
                "必须提供 ReleaseLine");

            ExpectProblem("heat-code 不是 OutsideRun", new BuildCheckTable(WithSpec(specs, "release.heat-code-info",
                s => Change(s, BuildCheckEntry.Release, b => Copy(b, runScope: BuildCheckRunScope.InsideRun,
                    policy: BuildCheckExceptionPolicy.CatchAsFailure)))), "必须是 OutsideRun");

            ExpectProblem("addressables-info 不是 InsideRun", new BuildCheckTable(WithSpec(specs, "release.addressables-info",
                s => Change(s, BuildCheckEntry.Release, b => Copy(b, runScope: BuildCheckRunScope.OutsideRun,
                    policy: BuildCheckExceptionPolicy.Propagate)))), "必须是 InsideRun");

            var dependencySpecs = ValidSpecs();
            dependencySpecs.Add(Spec("release.dependencies-info", ReadOnly, Outcome("deps"),
                Bind(BuildCheckEntry.Release, 230, BuildCheckRole.Info, label: "依赖分析")));
            ExpectProblem("dependencies-info 不是 InsideRun", new BuildCheckTable(WithSpec(dependencySpecs,
                "release.dependencies-info", s => Change(s, BuildCheckEntry.Release,
                    b => Copy(b, runScope: BuildCheckRunScope.OutsideRun, policy: BuildCheckExceptionPolicy.Propagate)))),
                "release.dependencies-info 必须是 InsideRun");
            ExpectProblem("dependencies-info 不是 CatchAsFailure", new BuildCheckTable(WithSpec(dependencySpecs,
                "release.dependencies-info", s => Change(s, BuildCheckEntry.Release,
                    b => Copy(b, policy: BuildCheckExceptionPolicy.Propagate)))),
                "release.dependencies-info 的异常策略必须是 CatchAsFailure");

            ExpectProblem("OutsideRun 用在非 Info", new BuildCheckTable(WithSpec(specs, "preflight.key-validation",
                s => Change(s, BuildCheckEntry.Release, b => Copy(b, runScope: BuildCheckRunScope.OutsideRun)))), "OutsideRun 只允许 Info");

            ExpectProblem("Release 缺 heat-code", new BuildCheckTable(specs.Where(s => s.Id != "release.heat-code-info")),
                "Release 必须有 release.heat-code-info");

            ExpectProblem("Build 缺 scenes.first", new BuildCheckTable(specs.Where(s => s.Id != "scenes.first")),
                "Build 必须包含 producer spec：scenes.first");

            ExpectProblem("Preflight 缺 settings", new BuildCheckTable(specs.Where(s => s.Id != "preflight.settings")),
                "Preflight 必须包含 preflight.settings");

            ExpectProblem("Preflight 带包型条件", new BuildCheckTable(WithSpec(specs, "build.play",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, packages: BuildCheckPackages.Development)))),
                "Preflight 不支持包型条件");

            ExpectProblem("Preflight settings 不是第一项", new BuildCheckTable(WithSpec(specs, "preflight.settings",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, order: 25)))), "必须是 Preflight 的第一项");

            ExpectProblem("Build producer 顺序错", new BuildCheckTable(WithSpec(specs, "scenes.cameras",
                s => Change(s, BuildCheckEntry.Build, b => Copy(b, order: 30)))), "要早于 scenes.cameras");

            ExpectProblem("Preflight recover 晚于 atlas", new BuildCheckTable(WithSpec(specs, "preflight.atlas-organize",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, order: 45)))), "preflight.recover-leftovers");

            ExpectProblem("Preflight key 早于 atlas", new BuildCheckTable(WithSpec(specs, "preflight.key-validation",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, order: 55)))), "preflight.atlas-organize");

            ExpectProblem("Release key 早于 atlas", new BuildCheckTable(WithSpec(specs, "preflight.key-validation",
                s => Change(s, BuildCheckEntry.Release, b => Copy(b, order: 90)))), "preflight.atlas-organize");

            ExpectProblem("clear-font 不是最后一项", new BuildCheckTable(WithSpec(specs, "preflight.clear-font",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, order: 115)))), "必须是 Preflight 的最后一项");

            ExpectProblem("Release binding 永远不会执行", new BuildCheckTable(WithSpec(specs, "scenes.first",
                s => Change(s, BuildCheckEntry.Release, b => Copy(b, packages: BuildCheckPackages.Development)))),
                "不会执行");

            ExpectProblem("Effects 为空", new BuildCheckTable(specs.Concat(new[]
            {
                Spec("no.effects", BuildCheckEffects.None, Outcome(), Bind(BuildCheckEntry.Build, 999, BuildCheckRole.Check)),
            })), "没有声明 Effects");

            ExpectProblem("ReadOnly 与副作用混用", new BuildCheckTable(specs.Concat(new[]
            {
                Spec("mixed.effects", ReadOnly | ModifiesProject, Outcome(),
                    Bind(BuildCheckEntry.Build, 999, BuildCheckRole.Check)),
            })), "ReadOnly 不能");

            ExpectProblem("Preflight atlas 策略错", new BuildCheckTable(WithSpec(specs, "preflight.atlas-organize",
                s => Change(s, BuildCheckEntry.Preflight, b => Copy(b, policy: BuildCheckExceptionPolicy.CatchAsFailure)))),
                "必须是 CatchToAbort");

            ExpectProblem("Release atlas 策略错", new BuildCheckTable(WithSpec(specs, "preflight.atlas-organize",
                s => Change(s, BuildCheckEntry.Release, b => Copy(b, policy: BuildCheckExceptionPolicy.CatchToAbort)))),
                "必须是 CatchAsFailure");

            ExpectProblem("OutsideRun 策略错", new BuildCheckTable(WithSpec(specs, "release.heat-code-info",
                s => Change(s, BuildCheckEntry.Release, b => Copy(b, policy: BuildCheckExceptionPolicy.CatchAsFailure)))),
                "OutsideRun 的异常策略必须是 Propagate");
        }

        static void ExpectProblem(string name, BuildCheckTable table, string contains)
        {
            var problems = table.Validate();
            Check(problems.Any(p => p.Contains(contains)), $"{name}：{Describe(problems)}");
        }

        static string Describe(List<string> problems) =>
            problems.Count == 0 ? "没有报告问题" : $"{problems.Count} 个问题：" + string.Join("；", problems);

        // ---- Matches 真值表 ----

        static void MatchTruthTable()
        {
            Check(BuildCheckTable.PackageFor(true, true) == BuildCheckPackage.Development, "PackageFor：开发包优先");
            Check(BuildCheckTable.PackageFor(true, false) == BuildCheckPackage.Development, "PackageFor：开发包");
            Check(BuildCheckTable.PackageFor(false, true) == BuildCheckPackage.ReleaseLocal, "PackageFor：本地测试正式包");
            Check(BuildCheckTable.PackageFor(false, false) == BuildCheckPackage.Release, "PackageFor：正式包");

            Check(BuildCheckTable.TargetMaskFor(BuildTarget.Android) == BuildCheckTargets.Android, "TargetMaskFor：安卓");
            Check(BuildCheckTable.TargetMaskFor(BuildTarget.WebGL) == BuildCheckTargets.WebGL, "TargetMaskFor：WebGL");
            Check(BuildCheckTable.TargetMaskFor(BuildTarget.StandaloneWindows64) == BuildCheckTargets.Windows, "TargetMaskFor：Windows");
            Check(BuildCheckTable.TargetMaskFor(BuildTarget.iOS) == BuildCheckTargets.IOS, "TargetMaskFor：iOS");

            var context = new BuildCheckContext(BuildCheckEntry.Build, "测试", BuildTarget.Android, false, true, true);
            Check(context.Package == BuildCheckPackage.ReleaseLocal && context.TargetMask == BuildCheckTargets.Android,
                "Context：Package/TargetMask 派生正确");

            var table = new BuildCheckTable(Array.Empty<BuildCheckSpec>());
            var cases = new List<MatchCase>
            {
                MatchCase.Create("不限制", BuildCheckEntry.Build, null, null, (p, t) => true),
                MatchCase.Create("只开发包", BuildCheckEntry.Build, BuildCheckPackages.Development, null, (p, t) => p == BuildCheckPackage.Development),
                MatchCase.Create("本地测试+正式包", BuildCheckEntry.Build, BuildCheckPackages.ReleaseLocal | BuildCheckPackages.Release,
                    null, (p, t) => p != BuildCheckPackage.Development),
                MatchCase.Create("只安卓", BuildCheckEntry.Build, null, BuildCheckTargets.Android, (p, t) => t == BuildCheckTargets.Android),
                MatchCase.Create("开发包+WebGL", BuildCheckEntry.Build, BuildCheckPackages.Development, BuildCheckTargets.WebGL,
                    (p, t) => p == BuildCheckPackage.Development && t == BuildCheckTargets.WebGL),
                MatchCase.Create("本地/正式+Windows/iOS", BuildCheckEntry.Build,
                    BuildCheckPackages.ReleaseLocal | BuildCheckPackages.Release, BuildCheckTargets.Windows | BuildCheckTargets.IOS,
                    (p, t) => p != BuildCheckPackage.Development && (t == BuildCheckTargets.Windows || t == BuildCheckTargets.IOS)),
                MatchCase.Create("所有平台", BuildCheckEntry.Build, null,
                    BuildCheckTargets.Android | BuildCheckTargets.WebGL | BuildCheckTargets.Windows | BuildCheckTargets.IOS,
                    (p, t) => true),
                MatchCase.Create("协议开关打开", BuildCheckEntry.Preflight, null, null, (p, t) => true, onlyIf: true),
            };
            var packages = new[]
            {
                BuildCheckPackage.Development, BuildCheckPackage.ReleaseLocal, BuildCheckPackage.Release,
            };
            var targets = new[]
            {
                BuildCheckTargets.Android, BuildCheckTargets.WebGL, BuildCheckTargets.Windows, BuildCheckTargets.IOS,
            };
            foreach (var item in cases)
            {
                int wrong = 0;
                string detail = null;
                foreach (var package in packages)
                foreach (var target in targets)
                {
                    var matchContext = ContextFor(package, target, item.Binding.Entry, true);
                    bool expected = item.Expected(package, target);
                    bool actual = table.Matches(item.Binding, matchContext);
                    if (expected == actual) continue;
                    wrong++;
                    detail = detail ?? $"{package}/{target} 期望 {expected} 实际 {actual}";
                }
                Check(wrong == 0, $"{item.Name}：{wrong} 个组合不符（{detail}）");
            }

            var gated = MatchCase.Create("协议开关关闭", BuildCheckEntry.Preflight, null, null, (p, t) => false, onlyIf: true);
            int gatedWrong = 0;
            foreach (var package in packages)
            foreach (var target in targets)
                if (table.Matches(gated.Binding, ContextFor(package, target, BuildCheckEntry.Preflight, false))) gatedWrong++;
            Check(gatedWrong == 0, $"协议开关关闭：{gatedWrong} 个组合仍匹配");

            var buildOnly = Bind(BuildCheckEntry.Build, 10, BuildCheckRole.Check);
            Check(!table.Matches(buildOnly, Context(BuildCheckEntry.Release)), "入口不同：不匹配");
        }

        static BuildCheckContext ContextFor(BuildCheckPackage package, BuildCheckTargets target, BuildCheckEntry entry,
            bool checkProtocolVersion)
        {
            bool development = package == BuildCheckPackage.Development;
            bool localTest = package == BuildCheckPackage.ReleaseLocal;
            BuildTarget buildTarget;
            switch (target)
            {
                case BuildCheckTargets.Android: buildTarget = BuildTarget.Android; break;
                case BuildCheckTargets.WebGL: buildTarget = BuildTarget.WebGL; break;
                case BuildCheckTargets.Windows: buildTarget = BuildTarget.StandaloneWindows64; break;
                case BuildCheckTargets.IOS: buildTarget = BuildTarget.iOS; break;
                default: throw new ArgumentOutOfRangeException(nameof(target));
            }
            return new BuildCheckContext(entry, "测试", buildTarget, development, localTest, checkProtocolVersion);
        }

        /// <summary>真值表的一行：binding 和每个包型/平台组合的期望。</summary>
        sealed class MatchCase
        {
            public string Name;
            public BuildCheckBinding Binding;
            public Func<BuildCheckPackage, BuildCheckTargets, bool> Expected;

            public static MatchCase Create(string name, BuildCheckEntry entry, BuildCheckPackages? packages, BuildCheckTargets? targets,
                Func<BuildCheckPackage, BuildCheckTargets, bool> expected, bool onlyIf = false) =>
                new MatchCase
                {
                    Name = name,
                    Binding = new BuildCheckBinding(entry, 10, BuildCheckRole.Check, packages ?? BuildCheckPackages.None,
                        targets ?? BuildCheckTargets.None, onlyIf),
                    Expected = expected,
                };
        }

        // ---- runner ----

        static void RunnerFailFast()
        {
            var executed = new List<string>();
            var specs = WithSpec(ValidSpecs(), "scenes.cameras",
                s => Rebind(s, s.Bindings.Where(b => b.Entry != BuildCheckEntry.Build).ToArray()));
            specs = WithSpec(specs, "build.play",
                s => WithRun(s, Mark(executed, "play", BuildCheckOutcome.Success("play"))));
            specs = WithSpec(specs, "scenes.build-settings",
                s => WithRun(s, Mark(executed, "scenes", BuildCheckOutcome.Success("scenes"))));
            specs = WithSpec(specs, "scenes.first",
                s => WithRun(s, Mark(executed, "first", BuildCheckOutcome.Success("first"))));
            specs.Add(Spec("rules.code", ReadOnly, Mark(executed, "code", BuildCheckOutcome.Failure("code bad")),
                Bind(BuildCheckEntry.Build, 80, BuildCheckRole.Check)));
            var report = new BuildCheckRunner(new BuildCheckTable(specs)).Run(BuildCheckEntry.Build, Context(BuildCheckEntry.Build));
            Check(report.ConfigurationValid && !report.Ok && report.Stopped, "Build fail-fast：失败后停下");
            Check(report.Results.Count == 4 && report.Results[3].Id == "rules.code" && report.Results[3].Failed,
                $"Build fail-fast：结果到 rules.code 为止（{report.Results.Count} 项）");
            Check(executed.SequenceEqual(new[] { "play", "scenes", "first", "code" }), "Build fail-fast：后面的检查没有执行");
            Check(report.ChecksReport == "play\nscenes\nfirst\n", $"Build fail-fast：checksReport 顺序（{report.ChecksReport}）");
        }

        static void RunnerRunAll()
        {
            var executed = new List<string>();
            var specs = ValidSpecs();
            specs.Add(Spec("rules.code", ReadOnly, Mark(executed, "code", BuildCheckOutcome.Failure("code bad")),
                Bind(BuildCheckEntry.Release, 50, BuildCheckRole.Check, label: "代码规矩")));
            specs.Add(Spec("rules.quality", ReadOnly, Mark(executed, "quality", BuildCheckOutcome.Success("quality")),
                Bind(BuildCheckEntry.Release, 60, BuildCheckRole.Check, label: "画质")));
            var report = new BuildCheckRunner(new BuildCheckTable(specs)).Run(BuildCheckEntry.Release, Context(BuildCheckEntry.Release));
            Check(!report.Ok && !report.Stopped, "Release run-all：有失败但不提前停");
            Check(executed.Contains("quality"), "Release run-all：失败后面的检查照常执行");
            Check(report.Results.Count == 10 && report.Results.Count(r => r.Failed) == 1,
                $"Release run-all：10 项、1 个失败（{report.Results.Count}/{report.Results.Count(r => r.Failed)}）");
            var lines = report.ReleaseLines;
            Check(lines.Count == 10 && lines[3] == "代码规矩：code bad" && lines[4] == "画质：quality",
                $"Release run-all：行按 order 排列（{lines.Count} 行，第 5 行 {lines.ElementAtOrDefault(4)}）");
        }

        static void RunnerWarningAndInfo()
        {
            var executed = new List<string>();
            var specs = ValidSpecs();
            specs = WithSpec(specs, "scenes.build-settings",
                s => WithRun(s, Mark(executed, "scenes", BuildCheckOutcome.Success("scenes"))));
            specs = WithSpec(specs, "scenes.first",
                s => WithRun(s, Mark(executed, "first", BuildCheckOutcome.Success("first"))));
            specs = WithSpec(specs, "preflight.key-validation",
                s => WithRun(s, Mark(executed, "keys", BuildCheckOutcome.Success("keys"))));
            specs = WithSpec(specs, "release.addressables-info",
                s => WithRun(s, Mark(executed, "addressables", BuildCheckOutcome.Success("addressables"))));
            specs.Add(Spec("warn.check", ReadOnly, Mark(executed, "warn", BuildCheckOutcome.Warn("小心")),
                Bind(BuildCheckEntry.Release, 50, BuildCheckRole.Warning, label: "警告项")));
            var report = new BuildCheckRunner(new BuildCheckTable(specs)).Run(BuildCheckEntry.Release, Context(BuildCheckEntry.Release));
            Check(report.Ok && !report.Stopped, "Warning/Info：正常成功不改变总体");
            Check(report.Results.Single(r => r.Id == "warn.check").Status == BuildCheckStatus.Warning, "Warning：结果是 Warning");
            Check(report.Results.Single(r => r.Id == "release.heat-code-info").Status == BuildCheckStatus.Info, "Info：结果是 Info");
            Check(executed.Contains("addressables") && executed.Contains("keys"), "Warning：后面的检查照常执行");
            Check(report.ReleaseLines.Contains("热更代码：heat"), "Info：行文本进 ReleaseLines");

            executed.Clear();
            var failingSpecs = WithSpec(ValidSpecs(), "release.addressables-info",
                s => WithRun(s, Failing("addressables bad")));
            failingSpecs.Add(Spec("preflight.distribution", ReadOnly,
                Mark(executed, "distribution", BuildCheckOutcome.Success("distribution")),
                Bind(BuildCheckEntry.Release, 220, BuildCheckRole.Check, label: "分发方式")));
            var failing = new BuildCheckRunner(new BuildCheckTable(failingSpecs)).Run(BuildCheckEntry.Release, Context(BuildCheckEntry.Release));
            Check(!failing.Ok && failing.Results.Single(r => r.Id == "release.addressables-info").Failed,
                "Info：返回 false 时记失败");
            Check(failing.Results.Any(r => r.Id == "preflight.distribution"),
                "Info：失败后 Release 继续跑");
        }

        static void RunnerPrepareAndCleanup()
        {
            var executed = new List<string>();
            var specs = ValidSpecs();
            specs = WithSpec(specs, "preflight.settings",
                s => WithRun(s, Mark(executed, "settings", BuildCheckOutcome.Success())));
            specs = WithSpec(specs, "build.play",
                s => WithRun(s, Mark(executed, "play", BuildCheckOutcome.Success())));
            specs = WithSpec(specs, "preflight.recover-leftovers",
                s => WithRun(s, Mark(executed, "recover", BuildCheckOutcome.Success("recover"))));
            specs = WithSpec(specs, "preflight.atlas-organize",
                s => WithRun(s, Mark(executed, "atlas", BuildCheckOutcome.Success("atlas"))));
            specs = WithSpec(specs, "preflight.key-validation",
                s => WithRun(s, Mark(executed, "keys", BuildCheckOutcome.Success("keys"))));
            specs = WithSpec(specs, "preflight.clear-font",
                s => WithRun(s, Mark(executed, "clear", BuildCheckOutcome.Success())));
            var report = new BuildCheckRunner(new BuildCheckTable(specs)).Run(BuildCheckEntry.Preflight, Context(BuildCheckEntry.Preflight));
            Check(report.Ok && !report.Stopped, "Prepare/Cleanup：全通过时成功");
            Check(executed.SequenceEqual(new[] { "settings", "play", "recover", "atlas", "keys", "clear" }),
                "Prepare/Cleanup：按 order 执行");
            Check(report.Results.Where(r => r.Role == BuildCheckRole.Prepare).All(r => r.Status == BuildCheckStatus.Prepared),
                "Prepare：成功状态是 Prepared");
            Check(report.Results.Single(r => r.Role == BuildCheckRole.Cleanup).Status == BuildCheckStatus.Cleaned,
                "Cleanup：成功状态是 Cleaned");
            Check(report.ChecksReport == "recover\natlas\nkeys\nprotocol\n",
                $"Prepare/Cleanup：checksReport 只拼成功的说明（{report.ChecksReport}）");

            executed.Clear();
            var failingSpecs = WithSpec(ValidSpecs(), "preflight.atlas-organize",
                s => WithRun(s, Mark(executed, "atlas", BuildCheckOutcome.Failure("atlas bad"))));
            failingSpecs = WithSpec(failingSpecs, "preflight.key-validation",
                s => WithRun(s, Mark(executed, "keys", BuildCheckOutcome.Success("keys"))));
            failingSpecs = WithSpec(failingSpecs, "preflight.clear-font",
                s => WithRun(s, Mark(executed, "clear", BuildCheckOutcome.Success())));
            var failing = new BuildCheckRunner(new BuildCheckTable(failingSpecs))
                .Run(BuildCheckEntry.Preflight, Context(BuildCheckEntry.Preflight));
            Check(!failing.Ok && failing.Stopped && !executed.Contains("keys") && !executed.Contains("clear"),
                "Prepare 失败：停下，Cleanup 不执行");

            executed.Clear();
            var abortSpecs = WithSpec(ValidSpecs(), "preflight.atlas-organize", s => WithRun(s, Throwing("boom")));
            abortSpecs = WithSpec(abortSpecs, "preflight.key-validation",
                s => WithRun(s, Mark(executed, "keys", BuildCheckOutcome.Success("keys"))));
            abortSpecs = WithSpec(abortSpecs, "preflight.clear-font",
                s => WithRun(s, Mark(executed, "clear", BuildCheckOutcome.Success())));
            var aborted = new BuildCheckRunner(new BuildCheckTable(abortSpecs))
                .Run(BuildCheckEntry.Preflight, Context(BuildCheckEntry.Preflight));
            Check(aborted.Stopped && aborted.Results.Last().Problem == "整理图集清单失败：boom" && !executed.Contains("keys"),
                "CatchToAbort：atlas 异常用 FailureText 并中止");
        }

        static void RunnerExceptionPolicies()
        {
            Debug.LogWarning($"{Tag} 注意：下面会出现一条故意抛出的 InvalidOperationException（CatchAsFailure 会打印异常栈），" +
                             "这是测试用例，不是失败；以最后的 ALL OK 为准。");
            var propagateSpecs = WithSpec(ValidSpecs(), "scenes.cameras", s => WithRun(s, Throwing("boom")));
            bool propagated = false;
            try
            {
                new BuildCheckRunner(new BuildCheckTable(propagateSpecs)).Run(BuildCheckEntry.Build, Context(BuildCheckEntry.Build));
            }
            catch (InvalidOperationException e)
            {
                propagated = e.Message == "boom";
            }
            Check(propagated, "Propagate：异常向上抛");

            var executed = new List<string>();
            var catchAsFailureSpecs = WithSpec(ValidSpecs(), "preflight.atlas-organize", s => WithRun(s, Throwing("boom")));
            catchAsFailureSpecs = WithSpec(catchAsFailureSpecs, "preflight.key-validation",
                s => WithRun(s, Mark(executed, "keys", BuildCheckOutcome.Success("keys"))));
            catchAsFailureSpecs = WithSpec(catchAsFailureSpecs, "release.addressables-info",
                s => WithRun(s, Mark(executed, "addressables", BuildCheckOutcome.Success("addressables"))));
            var report = new BuildCheckRunner(new BuildCheckTable(catchAsFailureSpecs))
                .Run(BuildCheckEntry.Release, Context(BuildCheckEntry.Release));
            var failed = report.Results.Single(r => r.Id == "preflight.atlas-organize");
            Check(failed.Failed && failed.Exception != null && failed.Line == "图集清单：检查出错：boom",
                $"CatchAsFailure：记失败行（{failed.Line}）");
            Check(executed.Contains("keys") && executed.Contains("addressables") && !report.Stopped,
                "CatchAsFailure：Release 继续");

            executed.Clear();
            var catchToAbortSpecs = WithSpec(ValidSpecs(), "preflight.key-validation", s => WithRun(s, Throwing("boom")));
            catchToAbortSpecs = WithSpec(catchToAbortSpecs, "preflight.key-validation",
                s => Change(s, BuildCheckEntry.Release,
                    b => Copy(b, policy: BuildCheckExceptionPolicy.CatchToAbort, failureText: e => "自定义：" + e.Message)));
            catchToAbortSpecs = WithSpec(catchToAbortSpecs, "release.addressables-info",
                s => WithRun(s, Mark(executed, "late", BuildCheckOutcome.Success())));
            var aborted = new BuildCheckRunner(new BuildCheckTable(catchToAbortSpecs))
                .Run(BuildCheckEntry.Release, Context(BuildCheckEntry.Release));
            Check(aborted.Stopped && aborted.Results.Last().Problem == "自定义：boom",
                "CatchToAbort：Release 也立即停下并用 FailureText");
            Check(!executed.Contains("late"), "CatchToAbort：后面的检查没有执行");

            executed.Clear();
            var warningSpecs = WithSpec(ValidSpecs(), "scenes.cameras",
                s => Change(s, BuildCheckEntry.Build, b => Copy(b, policy: BuildCheckExceptionPolicy.LogWarningAndContinue)));
            warningSpecs = WithSpec(warningSpecs, "scenes.cameras", s => WithRun(s, Throwing("boom")));
            warningSpecs.Add(Spec("after.warning", ReadOnly,
                Mark(executed, "after-warning", BuildCheckOutcome.Success("quality")),
                Bind(BuildCheckEntry.Build, 90, BuildCheckRole.Check)));
            var warning = new BuildCheckRunner(new BuildCheckTable(warningSpecs))
                .Run(BuildCheckEntry.Build, Context(BuildCheckEntry.Build));
            Check(warning.Ok && !warning.Stopped, "LogWarningAndContinue：不改变总体");
            Check(warning.Results.Single(r => r.Id == "scenes.cameras").Status == BuildCheckStatus.Warning,
                "LogWarningAndContinue：结果是 Warning");
            Check(executed.Contains("after-warning"), "LogWarningAndContinue：后面照常执行");
        }

        static void RunnerReportAndReleaseLine()
        {
            var orderSpecs = ValidSpecs();
            orderSpecs = WithSpec(orderSpecs, "scenes.build-settings", s => WithRun(s, Outcome("A")));
            orderSpecs = WithSpec(orderSpecs, "scenes.first", s => WithRun(s, Outcome("B")));
            orderSpecs = WithSpec(orderSpecs, "scenes.cameras", s => WithRun(s, Outcome()));
            orderSpecs.Add(Spec("rules.code", ReadOnly, Outcome("C"), Bind(BuildCheckEntry.Build, 80, BuildCheckRole.Check)));
            var ordered = new BuildCheckRunner(new BuildCheckTable(orderSpecs))
                .Run(BuildCheckEntry.Build, Context(BuildCheckEntry.Build));
            Check(ordered.ChecksReport == "A\nB\nC\n", $"checksReport：按执行顺序拼接（{ordered.ChecksReport}）");

            var emptyReportSpecs = new List<BuildCheckSpec>
            {
                Spec("preflight.settings", ReadOnly, Outcome(), Bind(BuildCheckEntry.Preflight, 10, BuildCheckRole.Precondition)),
                Spec("preflight.key-validation", ReadOnly, Outcome(), Bind(BuildCheckEntry.Preflight, 70, BuildCheckRole.Check)),
            };
            var emptyReport = new BuildCheckRunner(new BuildCheckTable(emptyReportSpecs))
                .Run(BuildCheckEntry.Preflight, Context(BuildCheckEntry.Preflight));
            Check(emptyReport.ChecksReport == "", "checksReport：没有成功说明时是空字符串，不是 null");

            var prioritySpecs = ValidSpecs();
            prioritySpecs.Add(Spec("custom.line", ReadOnly, _ => BuildCheckOutcome.Success("report", "raw"),
                Bind(BuildCheckEntry.Release, 50, BuildCheckRole.Check, label: "自定义标签",
                    releaseLine: o => "自定义：" + o.Report)));
            var priority = new BuildCheckRunner(new BuildCheckTable(prioritySpecs))
                .Run(BuildCheckEntry.Release, Context(BuildCheckEntry.Release));
            Check(priority.Results.Single(r => r.Id == "custom.line").Line == "自定义：report",
                "ReleaseLine：优先于 outcome.Line");

            var fallbackSpecs = ValidSpecs();
            fallbackSpecs.Add(Spec("custom.line", ReadOnly, Failing("bad"),
                Bind(BuildCheckEntry.Release, 50, BuildCheckRole.Check, label: "自定义标签", releaseLine: o => null)));
            var fallback = new BuildCheckRunner(new BuildCheckTable(fallbackSpecs))
                .Run(BuildCheckEntry.Release, Context(BuildCheckEntry.Release));
            Check(fallback.Results.Single(r => r.Id == "custom.line").Line == "自定义标签：bad",
                "ReleaseLine：返回 null 时失败行安全回退");
        }

        // ---- 单项检查工具映射（tool ID → spec ID） ----

        static void ToolMapCoverage()
        {
            var table = BuildCheckDefinitions.Table;
            var tableProblems = table.Validate();
            Check(tableProblems.Count == 0, "生产表：BuildCheckDefinitions.Table.Validate() 没有报告问题" + Describe(tableProblems));

            var expectedNames = new Dictionary<string, string[]>
            {
                { "check.code", new[] { "Code", "CheckCodeRules" } },
                { "check.quality", new[] { "Quality", "CheckQualityRules" } },
                { "check.audio", new[] { "Audio", "CheckAudio" } },
                { "check.3d-assets", new[] { "ThreeD", "CheckThreeDAssets" } },
                { "check.input", new[] { "Input", "CheckInput" } },
                { "check.tables", new[] { "Tables", "CheckTables" } },
                { "check.protocol", new[] { "Protocol", "CheckProtocol" } },
                { "check.duplicates", new[] { "Duplicates", "CheckDuplicates" } },
                { "check.ui-assets", new[] { "UiAssets", "CheckUiAssets" } },
                { "check.ui-text", new[] { "UiText", "CheckUiText" } },
                { "check.ui-layout", new[] { "UiLayout", "CheckUiLayout" } },
                { "check.android-sdk", new[] { "AndroidSdk", "CheckAndroidSdk" } },
                { "check.keys", new[] { "Keys", "CheckKeyValidation" } },
                { "check.resource-matrix", new[] { "ResourceMatrix", "CheckResourceMatrix" } },
            };
            var toolIds = new HashSet<string>(JunoFrameworkTools.All.Select(t => t.Id));
            var mappedTools = new HashSet<string>();
            var mappedSpecs = new HashSet<string>();
            foreach (var mapping in BuildCheckToolMap.Mappings)
            {
                Check(toolIds.Contains(mapping.ToolId), $"映射：工具 {mapping.ToolId} 在工具清单里");
                Check(mappedTools.Add(mapping.ToolId), $"映射：工具 {mapping.ToolId} 只对应一个 spec");
                Check(mappedSpecs.Add(mapping.SpecId), $"映射：spec {mapping.SpecId} 只被一个工具对应");

                var spec = table.Specs.FirstOrDefault(s => s.Id == mapping.SpecId);
                Check(spec != null, $"映射：{mapping.ToolId} → {mapping.SpecId} 的 spec 在 BuildCheckDefinitions.Table 里");
                if (spec == null) continue;
                Check(spec.Effects == mapping.Effects,
                    $"映射：{mapping.SpecId} 的 Effects 是 {spec.Effects}（期望 {mapping.Effects}）");
                foreach (var entry in mapping.Entries)
                {
                    var bindings = spec.Bindings.Where(b => b.Entry == entry).ToList();
                    Check(bindings.Count == 1 && bindings[0].Role == BuildCheckRole.Check,
                        $"映射：{mapping.SpecId} 在 {entry} 恰好一条 Check binding（{bindings.Count} 条）");
                }

                var actualEntries = spec.Bindings.Where(b => b.Role == BuildCheckRole.Check)
                    .Select(b => b.Entry).OrderBy(e => e).ToList();
                var expectedEntries = mapping.Entries.Distinct().OrderBy(e => e).ToList();
                Check(actualEntries.SequenceEqual(expectedEntries),
                    $"映射：{mapping.SpecId} 的 Check binding 入口正好是 {string.Join("、", mapping.Entries)}" +
                    $"（实际 {string.Join("、", actualEntries)}）");

                var names = expectedNames[mapping.ToolId];
                Check(mapping.Underlying.Method.Name == names[0],
                    $"映射：{mapping.ToolId} 的底层委托是 {names[0]}（实际 {mapping.Underlying.Method.Name}）");
                Check(spec.Run.Method.Name == names[1],
                    $"映射：{mapping.SpecId} 的 Run 是 {names[1]}（实际 {spec.Run.Method.Name}）");

                var tool = JunoFrameworkTools.All.FirstOrDefault(t => t.Id == mapping.ToolId);
                Check(tool != null && tool.Kind == JunoFrameworkTools.Kind.ReadOnly && !tool.NeedsConfirm,
                    $"映射：{mapping.ToolId} 仍是只读、不弹确认");
                Check(tool != null && tool.Menu.StartsWith(JunoFrameworkTools.Root + "检查/", StringComparison.Ordinal),
                    $"映射：{mapping.ToolId} 的菜单还在 JunoFramework/检查/ 下");
                Check(tool != null && tool.Action != null && tool.Action.Method.DeclaringType == mapping.MenuType &&
                      tool.Action.Method.Name == mapping.MenuMethod,
                    $"映射：{mapping.ToolId} 的菜单包装是 {mapping.MenuType.Name}.{mapping.MenuMethod}" +
                    (tool?.Action == null ? "（没有 Action）" : $"（实际 {tool.Action.Method.DeclaringType?.Name}.{tool.Action.Method.Name}）"));
            }

            var menuOnly = new HashSet<string>();
            foreach (var item in BuildCheckToolMap.MenuOnly)
            {
                Check(toolIds.Contains(item.ToolId), $"菜单例外：{item.ToolId} 在工具清单里");
                Check(!mappedTools.Contains(item.ToolId), $"菜单例外：{item.ToolId} 不在映射表里");
                Check(menuOnly.Add(item.ToolId), $"菜单例外：{item.ToolId} 只登记一次");
            }
            var menuOnlyIds = new[]
            {
                "check.release", "check.ui-layout-sheets",
                "check.dependencies", "check.dependencies-all", "check.dependencies-build",
                "check.resource-matrix-full", "check.resource-paths",
            };
            Check(menuOnly.SetEquals(menuOnlyIds),
                $"菜单例外：正好是 {string.Join("、", menuOnlyIds)}（{string.Join(", ", menuOnly)}）");
            Check(JunoFrameworkTools.Get("check.release").Kind == JunoFrameworkTools.Kind.ModifiesProject &&
                  JunoFrameworkTools.Get("check.release").NeedsConfirm,
                "菜单例外：check.release 仍是会改项目文件、要确认的整入口");
            Check(JunoFrameworkTools.Get("check.ui-layout-sheets").Kind == JunoFrameworkTools.Kind.LocalState &&
                  !JunoFrameworkTools.Get("check.ui-layout-sheets").NeedsConfirm,
                "菜单例外：check.ui-layout-sheets 仍是本机状态的截图工具");
            var dependencyMenuTypes = new Dictionary<string, string>
            {
                ["check.dependencies"] = nameof(DependencyReportMenus.CheckMenu),
                ["check.dependencies-all"] = nameof(DependencyReportMenus.CheckAllMenu),
                ["check.dependencies-build"] = nameof(DependencyReportMenus.CheckBuildMenu),
            };
            foreach (var pair in dependencyMenuTypes)
            {
                var tool = JunoFrameworkTools.Get(pair.Key);
                Check(tool.Kind == JunoFrameworkTools.Kind.ReadOnly && !tool.NeedsConfirm &&
                      tool.Menu.StartsWith(JunoFrameworkTools.Root + "检查/", StringComparison.Ordinal) &&
                      tool.Action.Method.DeclaringType == typeof(DependencyReportMenus) &&
                      tool.Action.Method.Name == pair.Value,
                    $"菜单例外：{pair.Key} 是只读、不确认的依赖报告菜单（{tool.Action.Method.DeclaringType?.Name}.{tool.Action.Method.Name}）");
            }
            var matrixFull = JunoFrameworkTools.Get("check.resource-matrix-full");
            Check(matrixFull.Kind == JunoFrameworkTools.Kind.Slow && matrixFull.NeedsConfirm &&
                  matrixFull.Changes != null && matrixFull.Changes.Contains("Library") &&
                  BuildCheckToolMap.MenuOnly.First(m => m.ToolId == "check.resource-matrix-full")
                      .Reason.Contains("不进 preflight/Release"),
                "菜单例外：check.resource-matrix-full 是会写 Library 的慢工具，只在菜单跑");
            var resourcePaths = JunoFrameworkTools.Get("check.resource-paths");
            Check(resourcePaths.Kind == JunoFrameworkTools.Kind.ReadOnly && !resourcePaths.NeedsConfirm &&
                  BuildCheckToolMap.MenuOnly.First(m => m.ToolId == "check.resource-paths")
                      .Reason.Contains("preflight.resource-matrix"),
                "菜单例外：check.resource-paths 是只读单项清单诊断，自动入口由复合检查覆盖");

            var checkTools = JunoFrameworkTools.All.Where(t => t.Id.StartsWith("check.", StringComparison.Ordinal))
                .Select(t => t.Id).ToList();
            var uncovered = checkTools.Where(id => !mappedTools.Contains(id) && !menuOnly.Contains(id)).ToList();
            Check(uncovered.Count == 0, $"映射：每个 check.* 工具都在映射表或菜单例外里（缺 {string.Join(", ", uncovered)}）");

            var keys = BuildCheckToolMap.Mappings.First(m => m.ToolId == "check.keys");
            Check(keys.SeverityDifference && !string.IsNullOrEmpty(keys.Note) && keys.Note.Contains("Error") &&
                  keys.Note.Contains("Warning"),
                "check.keys：菜单显示全部严重级、runner 只取 Error 的差异已记录");
            Check(BuildCheckToolMap.Mappings.Where(m => m.ToolId != "check.keys").All(m => !m.SeverityDifference),
                "check.keys：只有这一项记录严重级差异");
        }

        static void ToolMapFixtures()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            Check(settings != null, "映射夹具：Addressables 设置存在（只读取，不改 Settings）");
            if (settings == null) return;

            // check.keys 的菜单 wrapper 和 spec 都走 ValidateAll（含场景/预制体/SO 内容扫描）；本测试只验证
            // 两者结论一致，不需要打开场景，注入返回空的假扫描器（不开场景、不改生产默认，finally 复位）。
            var previousScan = AssetKeyValidator.ContentScanOverride;
            AssetKeyValidator.ContentScanOverride = _ => new List<AssetIssue>();
            try
            {
                var table = BuildCheckDefinitions.Table;
                var wanted = new[]
                {
                    "check.code", "check.quality", "check.input", "check.tables", "check.protocol",
                    "check.ui-assets", "check.keys",
                };
                foreach (var toolId in wanted)
                {
                    var mapping = BuildCheckToolMap.Mappings.First(m => m.ToolId == toolId);
                    var spec = table.Specs.First(s => s.Id == mapping.SpecId);
                    var context = FixtureContext(mapping.FixtureEntry, settings);
                    BuildCheckOutcome menuOutcome = null, specOutcome = null;
                    try
                    {
                        menuOutcome = mapping.Underlying(context);
                        specOutcome = spec.Run(context);
                    }
                    catch (Exception e)
                    {
                        Check(false, $"映射夹具：{toolId} 跑检查时抛异常：{e.GetType().Name}: {e.Message}");
                        continue;
                    }
                    Check(menuOutcome != null && specOutcome != null && menuOutcome.Ok == specOutcome.Ok,
                        $"映射夹具：{toolId} 菜单底层结论和 spec {mapping.SpecId} 一致（菜单 {menuOutcome?.Ok} / spec {specOutcome?.Ok}）");
                }

                // check.keys：菜单走 AssetKeyValidator.ValidateAll 的规则部分（全部严重级），runner 只用 Error 决定通过/失败。
                int errors = 0, warnings = 0;
                foreach (var issue in AssetKeyValidator.Validate(settings))
                    if (issue.Severity == IssueSeverity.Error) errors++;
                    else warnings++;
                var keysSpec = table.Specs.First(s => s.Id == "preflight.key-validation");
                var keysOutcome = keysSpec.Run(FixtureContext(BuildCheckEntry.Preflight, settings));
                Check(keysOutcome.Ok == (errors == 0),
                    $"check.keys：runner 结论只由 Error 决定（Error {errors}、Warning {warnings}，spec Ok={keysOutcome.Ok}）");
            }
            finally
            {
                AssetKeyValidator.ContentScanOverride = previousScan;
            }
        }

        static BuildCheckContext FixtureContext(BuildCheckEntry entry, AddressableAssetSettings settings) =>
            new BuildCheckContext(entry, "test.build-check-table", BuildTarget.StandaloneWindows64, false, false, true)
            {
                Settings = settings,
            };

        /// <summary>
        /// CheckFirstScene 的正反例（3a-3a）：在线读 _firstSceneKey、离线读 _offlineFirstSceneKey（必须填、在 Addressables、正式包不能在 Test 组）。
        /// 正向用例读真实的 Boot.unity，负向用例用文本片段，不依赖改场景文件。
        /// </summary>
        static void FirstSceneExamples()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            string boot = File.ReadAllText(PlayerBuild.BootScenePath);
            bool online = PlayerBuild.CheckFirstSceneText(boot, development: false, offline: false, settings,
                out string onlineKey, out string onlineProblem);
            Check(online && onlineKey == "Scene/Login" && onlineProblem == null,
                $"第一个场景正例：在线读 _firstSceneKey，不受 _offlineFirstSceneKey 影响（{onlineKey}；{onlineProblem}）");
            bool offline = PlayerBuild.CheckFirstSceneText(boot, development: false, offline: true, settings,
                out string offlineKey, out string offlineProblem);
            Check(offline && offlineKey == "Scene/TargetPractice" && offlineProblem == null,
                $"第一个场景正例：离线读 _offlineFirstSceneKey（{offlineKey}；{offlineProblem}）");

            Check(!PlayerBuild.CheckFirstSceneText("  _firstSceneKey: Scene/Login\n", false, true, settings, out _, out string missing) &&
                  missing != null && missing.Contains("_offlineFirstSceneKey"),
                $"第一个场景反例：离线没有 _offlineFirstSceneKey 要红（{missing}）");
            Check(!PlayerBuild.CheckFirstSceneText("  _offlineFirstSceneKey: \n", false, true, settings, out _, out string empty) &&
                  empty != null && empty.Contains("_offlineFirstSceneKey"),
                $"第一个场景反例：离线 _offlineFirstSceneKey 空着要红（{empty}）");
            Check(!PlayerBuild.CheckFirstSceneText("  _offlineFirstSceneKey: Scene/DoesNotExist\n", false, true, settings, out _, out string missingEntry) &&
                  missingEntry != null && missingEntry.Contains("不在 Addressables"),
                $"第一个场景反例：离线 key 不在 Addressables 要红（{missingEntry}）");
            Check(!PlayerBuild.CheckFirstSceneText("  _offlineFirstSceneKey: Test/SampleScene\n", false, true, settings, out _, out string testGroup) &&
                  testGroup != null && testGroup.Contains("Test 组"),
                $"第一个场景反例：正式包的离线 key 在 Test 组要红（{testGroup}）");
            Check(PlayerBuild.CheckFirstSceneText("  _offlineFirstSceneKey: Test/SampleScene\n", true, true, settings, out _, out _),
                "第一个场景正例：开发包允许 Test 组的离线 key");
        }

        /// <summary>
        /// PlayerBuild.CheckFirstScene 的已知限制：离线只校验 Boot 的 _offlineFirstSceneKey（Scene/TargetPractice），
        /// 不读 StartupSceneProvider。正式加载界面与离线验证产品已移除，构建检查限制保持不变。
        /// </summary>
        static void OfflineGameKitFirstSceneLimitExamples()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            string boot = File.ReadAllText(PlayerBuild.BootScenePath);
            bool offline = PlayerBuild.CheckFirstSceneText(boot, development: true, offline: true, settings,
                out string offlineKey, out string offlineProblem);
            Check(offline && offlineKey == "Scene/TargetPractice" && offlineProblem == null,
                $"已知限制正例：PlayerBuild.CheckFirstScene 离线只读 _offlineFirstSceneKey（实际 {offlineKey}），不读 StartupSceneProvider");
            string playerBuildSource = File.ReadAllText(Path.Combine(ProjectRoot, "Assets/Scripts/Editor/Build/PlayerBuild.cs"));
            Check(!playerBuildSource.Contains("StartupSceneProvider"),
                "已知限制：PlayerBuild 构建前检查未接入 StartupSceneProvider（不改构建工具）");
            Check(!boot.Contains("Scene/Level01Full"),
                "Boot.unity 不写 Scene/Level01Full（离线验证产品首场景由运行时 StartupSceneProvider 提供）");
            Check(!File.Exists(Path.Combine(ProjectRoot,
                      "Assets/Scripts/Gameplay/GameKit/Presentation/GameKitLoadingCatalog.cs")) &&
                  !File.Exists(Path.Combine(ProjectRoot,
                      "Assets/Prefabs/GameKit/GameKitLoadingInterface.prefab")),
                "补偿检查：正式加载界面映射与预制体不存在，构建检查限制不变");
        }

        /// <summary>
        /// BuildCheckContext 的事实来源（plan §4.2）：产品用 BuildPlan、旧入口用 TargetFacts，两者互斥；
        /// ProductId 只从产品计划派生；editor-all 是合成 profile，不能冒充产品计划。不写 PlayerSettings。
        /// </summary>
        static void ContextFactsExamples()
        {
            var product = new BuildPlan
            {
                PlanKind = BuildPlan.ProductKind,
                Product = new BuildPlanProduct
                {
                    Id = "a2-context-fixture",
                    Platform = nameof(BuildTarget.StandaloneWindows64),
                    Distribution = nameof(AssetConventions.DistributionMode.Standalone),
                    ScriptingBackend = "Mono",
                    Update = "None",
                },
            };
            var context = FixtureContext(BuildCheckEntry.Build, null);
            context.BuildPlan = product;
            Check(context.ProductId == "a2-context-fixture",
                $"上下文事实：ProductId 从产品计划派生（{context.ProductId}）");
            Check(context.Facts != null && context.Facts.FromProduct &&
                  context.Facts.Target == BuildTarget.StandaloneWindows64 &&
                  context.Facts.Distribution == AssetConventions.DistributionMode.Standalone &&
                  context.Facts.Update == "None",
                "上下文事实：BuildPlan 派生 target/distribution/backend/update");

            var legacy = FixtureContext(BuildCheckEntry.Release, null);
            legacy.TargetFacts = BuildTargetFacts.FromActive(BuildTarget.StandaloneWindows64);
            BuildPlan onlineWindows = ProductDefaults.OnlinePlanFor(BuildTarget.StandaloneWindows64);
            Check(legacy.ProductId == null && legacy.Facts != null && legacy.Facts.FromProduct &&
                  legacy.Facts.Distribution.ToString() == onlineWindows.Product.Distribution &&
                  legacy.Facts.Update == onlineWindows.Product.Update,
                $"上下文事实：没有产品计划时按在线产品 {onlineWindows.Product.Id} 解析" +
                $"（{legacy.Facts?.Distribution}/{legacy.Facts?.Update}），不从上下文造 ProductId");

            bool unknownRejected = false;
            string unknownProblem = null;
            try { BuildTargetFacts.FromActive(BuildTarget.iOS); }
            catch (InvalidOperationException e) { unknownRejected = true; unknownProblem = e.Message; }
            Check(unknownRejected && unknownProblem != null && unknownProblem.Contains("没有对应的在线产品"),
                $"上下文事实负例：未知平台没有在线产品，fail-closed（{unknownProblem}）");

            bool planThenFacts = false;
            try { context.TargetFacts = BuildTargetFacts.FromActive(BuildTarget.StandaloneWindows64); }
            catch (InvalidOperationException) { planThenFacts = true; }
            Check(planThenFacts, "上下文反例：已有 BuildPlan 时再填 TargetFacts 要拒绝");

            bool factsThenPlan = false;
            try { legacy.BuildPlan = product; }
            catch (InvalidOperationException) { factsThenPlan = true; }
            Check(factsThenPlan, "上下文反例：已有 TargetFacts 时再填 BuildPlan 要拒绝");

            bool editorAllRejected = false;
            try
            {
                FixtureContext(BuildCheckEntry.Build, null).BuildPlan = new BuildPlan
                {
                    PlanKind = BuildPlan.EditorAllKind,
                    Product = null,
                };
            }
            catch (InvalidOperationException) { editorAllRejected = true; }
            Check(editorAllRejected, "上下文反例：editor-all 合成计划不能当产品计划注入");

            Check(!BuildPlanScope.TryParseTarget("1", out _) &&
                  !BuildPlanScope.TryParseTarget("StandaloneWindow", out _) &&
                  BuildPlanScope.TryParseTarget("StandaloneWindows64", out _),
                "入口解析：BuildTarget 只接受精确枚举名（数字/拼写错误拒绝、StandaloneWindows64 接受）");
            Check(!BuildPlanScope.TryParseDistribution("1", out _) &&
                  BuildPlanScope.TryParseDistribution(nameof(AssetConventions.DistributionMode.Mobile), out _),
                "入口解析：Distribution 只接受精确枚举名（数字拒绝、Mobile 接受）");
        }

        /// <summary>
        /// A-4 消费者正反例：产品计划驱动的分发/热更报告读 BuildPlan（Groups/HotOrder/Update），不读旧静态名单/平台级分发设置。
        /// 正例用计划里的分组；反例把计划里的分组换成一个不存在的，检查必须报 BuildPlan.Groups（而不是旧名单的问题）。
        /// </summary>
        static void PlanConsumerExamples()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var table = BuildCheckDefinitions.Table;
            var distributionSpec = table.Specs.First(s => s.Id == "preflight.distribution");
            var heatSpec = table.Specs.First(s => s.Id == "release.heat-code-info");

            var product = new BuildPlan
            {
                PlanKind = BuildPlan.ProductKind,
                Product = new BuildPlanProduct
                {
                    Id = "a4-consumer-fixture",
                    Platform = nameof(BuildTarget.StandaloneWindows64),
                    Distribution = nameof(AssetConventions.DistributionMode.Web),
                    ScriptingBackend = "Mono",
                    Update = "None",
                },
                Groups = new BuildPlanGroups
                {
                    Local = new List<string> { "Boot", "Code" },
                    Resident = new List<string> { "Common" },
                    OnDemand = new List<string>(),
                },
                HotUpdate = new BuildPlanHotUpdate
                {
                    HotOrder = new List<BuildPlanHotEntry>
                    {
                        new BuildPlanHotEntry { Name = "A4.Hot", DevOnly = false },
                        new BuildPlanHotEntry { Name = "A4.Dev.Hot", DevOnly = true },
                    },
                    Mode = "None",
                },
            };

            var context = new BuildCheckContext(BuildCheckEntry.Preflight, "a4.consumer",
                BuildTarget.StandaloneWindows64, false, false, false)
            {
                Settings = settings,
            };
            context.BuildPlan = product;
            BuildCheckOutcome positive = distributionSpec.Run(context);
            Check(positive.Ok,
                $"A-4 消费者：产品计划的分组通过分发检查，不读旧名单{(positive.Ok ? "" : "：" + positive.Problem)}");

            product.Groups.Local = new List<string> { "Boot", "A4_MissingGroup" };
            BuildCheckOutcome missing = distributionSpec.Run(context);
            Check(!missing.Ok && missing.Problem != null && missing.Problem.Contains("BuildPlan.Groups"),
                $"A-4 消费者反例：计划里的分组不存在要报 BuildPlan.Groups（{missing.Problem}）");

            var heatContext = new BuildCheckContext(BuildCheckEntry.Release, "a4.consumer",
                BuildTarget.StandaloneWindows64, false, false, false)
            {
                Settings = settings,
            };
            heatContext.BuildPlan = product;
            BuildCheckOutcome heat = heatSpec.Run(heatContext);
            Check(heat.Ok && heat.Line != null && heat.Line.Contains("update=None") &&
                  heat.Line.Contains("A4.Hot") && !heat.Line.Contains("A4.Dev.Hot"),
                $"A-4 消费者：热更信息读计划 hotOrder/update，DevOnly 不进正式包行（{heat.Line}）");
        }

        // ---- 生产表：67 行冻结矩阵（本类的 FrozenRows 是权威；期望值不由生产表生成；系统设置、Key 和分组校验、
        //      依赖分析信息行、资源完备矩阵行都按检查表登记。
        //      baseline/matrix.md 是 2026-11-01 的 57 行历史抽取，不再抄录） ----

        const BuildCheckEffects ExternalAndLibrary = BuildCheckEffects.RunsExternalTool | BuildCheckEffects.WritesLibraryFiles;
        const BuildCheckEffects ConsoleAndLibrary = BuildCheckEffects.ClearsConsole | BuildCheckEffects.WritesLibraryFiles;
        const BuildCheckEffects LibraryOnly = BuildCheckEffects.WritesLibraryFiles;
        const BuildCheckPackages ReleasePackages = BuildCheckPackages.ReleaseLocal | BuildCheckPackages.Release;

        sealed class FrozenRow
        {
            public BuildCheckEntry Entry;
            public string Id;
            public string Name;
            public string Label;
            public int Order;
            public BuildCheckRole Role;
            public BuildCheckPackages Packages;
            public BuildCheckTargets Targets;
            public bool OnlyIf;
            public BuildCheckEffects Effects;
            public BuildCheckRunScope RunScope;
            public BuildCheckExceptionPolicy ExceptionPolicy;

            public string Key => $"{Entry}/{Id}@{Order}";
        }

        static FrozenRow Row(BuildCheckEntry entry, string id, string name, string label, int order, BuildCheckRole role,
            BuildCheckPackages packages, BuildCheckTargets targets, bool onlyIf, BuildCheckEffects effects,
            BuildCheckRunScope runScope = BuildCheckRunScope.InsideRun,
            BuildCheckExceptionPolicy? exceptionPolicy = null) =>
            new FrozenRow
            {
                Entry = entry,
                Id = id,
                Name = name,
                Label = label,
                Order = order,
                Role = role,
                Packages = packages,
                Targets = targets,
                OnlyIf = onlyIf,
                Effects = effects,
                RunScope = runScope,
                ExceptionPolicy = exceptionPolicy ?? (entry == BuildCheckEntry.Release && runScope == BuildCheckRunScope.InsideRun
                    ? BuildCheckExceptionPolicy.CatchAsFailure
                    : BuildCheckExceptionPolicy.Propagate),
            };

        static readonly FrozenRow[] FrozenRows =
        {
            // Build：17 个 binding（3 Precondition + 14 Check）
            Row(BuildCheckEntry.Build, "build.play", "先退出 Play", null, 10, BuildCheckRole.Precondition,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "build.platform", "当前平台", null, 20, BuildCheckRole.Precondition,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "build.webgl-template", "WebGL 模板", null, 30, BuildCheckRole.Precondition,
                BuildCheckPackages.None, BuildCheckTargets.WebGL, false, ReadOnly),
            Row(BuildCheckEntry.Build, "scenes.build-settings", "包里的场景（Build Settings）", null, 40,
                BuildCheckRole.Check, BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "scenes.first", "第一个场景", null, 50, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "scenes.cameras", "场景相机", null, 60, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Build, "screen.orientation", "屏幕方向", null, 70, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "rules.code", "代码规矩", null, 80, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "rules.quality", "画质规矩", null, 90, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "preflight.key-validation", "Key 和分组校验", null, 95, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Build, "content.sign-config", "签名配置（SIGN-CONFIG）", null, 96, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "content.sign-key", "签名密钥（SIGN-KEY）", null, 97, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "content.sign-code", "代码签名（SIGN-CODE）", null, 98, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "android.sdk-java", "SDK 的 Java 代码", null, 100, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.Android, false, ExternalAndLibrary),
            Row(BuildCheckEntry.Build, "scripts.compile-twice", "脚本（正式包/开发包各编译一次）", null, 110,
                BuildCheckRole.Check, ReleasePackages, BuildCheckTargets.None, false, LibraryOnly),
            Row(BuildCheckEntry.Build, "release.server-url", "正式包的游戏服务器地址", null, 120, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Build, "release.sdk-url", "正式包的 SDK 服务器地址", null, 130, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),

            // Preflight：23 个 binding（4 Precondition + 2 Prepare + 16 Check + 1 Cleanup）
            Row(BuildCheckEntry.Preflight, "preflight.settings", "Addressables 设置", null, 10,
                BuildCheckRole.Precondition, BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "build.play", "先退出 Play", null, 20, BuildCheckRole.Precondition,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.version", "PlayerBuildVersion 与版本号一致", null, 30,
                BuildCheckRole.Precondition, BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.unsaved-scenes", "场景已保存", null, 40,
                BuildCheckRole.Precondition, BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.recover-leftovers", "挪回上次中断留下的补丁分组", null, 50,
                BuildCheckRole.Prepare, BuildCheckPackages.None, BuildCheckTargets.None, false, ModifiesProject),
            Row(BuildCheckEntry.Preflight, "preflight.atlas-organize", "整理图集清单", null, 60,
                BuildCheckRole.Prepare, BuildCheckPackages.None, BuildCheckTargets.None, false, ModifiesProject,
                exceptionPolicy: BuildCheckExceptionPolicy.CatchToAbort),
            Row(BuildCheckEntry.Preflight, "preflight.key-validation", "Key 和分组校验", null, 70,
                BuildCheckRole.Check, BuildCheckPackages.None, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Preflight, "preflight.distribution", "分发方式", null, 80, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.app-update", "版本要求（强更检查）", null, 90,
                BuildCheckRole.Check, BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.tables", "表格规矩", null, 100, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ExternalAndLibrary),
            Row(BuildCheckEntry.Preflight, "preflight.protocol", "协议规矩", null, 110, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ExternalAndLibrary),
            Row(BuildCheckEntry.Preflight, "preflight.protocol-version", "协议版本（变了要加 VERSION）", null, 120,
                BuildCheckRole.Check, BuildCheckPackages.None, BuildCheckTargets.None, true, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.cdn-placeholder", "CDN 地址不是占位", null, 130,
                BuildCheckRole.Check, BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.tmp-settings", "TMP 设置", null, 140, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.ui-text", "界面文字规矩", null, 150, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Preflight, "preflight.ui-layout", "界面适配规矩", null, 160, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Preflight, "preflight.audio", "声音规矩", null, 170, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Preflight, "preflight.3d-assets", "3D 资源规矩", null, 175, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.input", "输入规矩", null, 180, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.ui-assets", "界面资源规矩", null, 190, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Preflight, "preflight.duplicates", "重复打包", null, 200, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, ConsoleAndLibrary),
            Row(BuildCheckEntry.Preflight, "preflight.resource-matrix", "资源完备矩阵", null, 205, BuildCheckRole.Check,
                BuildCheckPackages.None, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Preflight, "preflight.clear-font", "清掉字体里 Editor 生成的字形", null, 210,
                BuildCheckRole.Cleanup, BuildCheckPackages.None, BuildCheckTargets.None, false, FontAndProject),

            // Release：27 个 binding（24 Check + 3 Info，其中热更代码是 OutsideRun）
            Row(BuildCheckEntry.Release, "scenes.build-settings", "包里的场景（Build Settings）", "包里的场景", 10,
                BuildCheckRole.Check, BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "scenes.first", "第一个场景", "第一个场景", 20, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "release.system-settings", "系统设置", "系统设置", 25, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "scenes.cameras", "场景相机", "场景相机", 30, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Release, "screen.orientation", "屏幕方向", "屏幕方向", 40, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "rules.code", "代码规矩", "代码规矩", 50, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "rules.quality", "画质规矩", "画质", 60, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "preflight.app-update", "版本要求（强更检查）", "版本要求（强更检查）", 70,
                BuildCheckRole.Check, BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "release.heat-code-info", "热更代码（信息行）", "热更代码", 75,
                BuildCheckRole.Info, BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly,
                runScope: BuildCheckRunScope.OutsideRun),
            Row(BuildCheckEntry.Release, "preflight.tables", "表格规矩", "表格", 80, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ExternalAndLibrary),
            Row(BuildCheckEntry.Release, "preflight.protocol", "协议规矩", "协议", 90, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ExternalAndLibrary),
            Row(BuildCheckEntry.Release, "preflight.protocol-version", "协议版本（变了要加 VERSION）", "协议版本", 100,
                BuildCheckRole.Check, BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "preflight.atlas-organize", "整理图集清单", "图集清单", 110,
                BuildCheckRole.Check, BuildCheckPackages.Release, BuildCheckTargets.None, false, ModifiesProject),
            Row(BuildCheckEntry.Release, "preflight.key-validation", "Key 和分组校验", "Key 和分组校验", 120,
                BuildCheckRole.Check, BuildCheckPackages.Release, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Release, "preflight.tmp-settings", "TMP 设置", "TMP 设置", 130, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "preflight.ui-text", "界面文字规矩", "界面文字", 140, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Release, "preflight.ui-layout", "界面适配规矩", "屏幕适配", 150, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Release, "preflight.audio", "声音规矩", "声音", 160, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Release, "preflight.3d-assets", "3D 资源规矩", "3D 资源", 165, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "preflight.input", "输入规矩", "输入", 170, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "preflight.ui-assets", "界面资源规矩", "界面资源", 180, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "preflight.duplicates", "重复打包", "重复打包", 190, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ConsoleAndLibrary),
            Row(BuildCheckEntry.Release, "preflight.resource-matrix", "资源完备矩阵", "资源完备矩阵", 195,
                BuildCheckRole.Check, BuildCheckPackages.Release, BuildCheckTargets.None, false, OpensScenes),
            Row(BuildCheckEntry.Release, "scripts.compile-twice", "脚本（正式包/开发包各编译一次）", "脚本", 200,
                BuildCheckRole.Check, BuildCheckPackages.Release, BuildCheckTargets.None, false, LibraryOnly),
            Row(BuildCheckEntry.Release, "release.addressables-info", "Addressables（信息行）", "Addressables", 210,
                BuildCheckRole.Info, BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "preflight.distribution", "分发方式", "分发方式", 220, BuildCheckRole.Check,
                BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
            Row(BuildCheckEntry.Release, "release.dependencies-info", "依赖分析（信息行）", "依赖分析", 230,
                BuildCheckRole.Info, BuildCheckPackages.Release, BuildCheckTargets.None, false, ReadOnly),
        };

        /// <summary>冻结矩阵的权威计数：spec 按 ID 去重，行按 binding 计；供其它检查测试对账。</summary>
        internal static int FrozenSpecCount => FrozenRows.Select(row => row.Id).Distinct().Count();
        internal static int FrozenRowCount => FrozenRows.Length;

        static void FrozenProductionMatrix()
        {
            Check(FrozenRows.Length == 67, $"冻结矩阵：67 行（{FrozenRows.Length}）");
            Check(FrozenRows.Select(r => r.Id).Distinct().Count() == 42,
                $"冻结矩阵：42 个不同 spec（{FrozenRows.Select(r => r.Id).Distinct().Count()}）");

            var entries = new[] { BuildCheckEntry.Build, BuildCheckEntry.Preflight, BuildCheckEntry.Release };
            foreach (var entry in entries)
            {
                var rows = FrozenRows.Where(r => r.Entry == entry).ToList();
                int count = entry == BuildCheckEntry.Build ? 17 : entry == BuildCheckEntry.Preflight ? 23 : 27;
                int precondition = entry == BuildCheckEntry.Build ? 3 : entry == BuildCheckEntry.Preflight ? 4 : 0;
                int check = entry == BuildCheckEntry.Build ? 14 : entry == BuildCheckEntry.Preflight ? 16 : 24;
                int prepare = entry == BuildCheckEntry.Preflight ? 2 : 0;
                int cleanup = entry == BuildCheckEntry.Preflight ? 1 : 0;
                int info = entry == BuildCheckEntry.Release ? 3 : 0;
                Check(rows.Count == count &&
                      rows.Count(r => r.Role == BuildCheckRole.Precondition) == precondition &&
                      rows.Count(r => r.Role == BuildCheckRole.Check) == check &&
                      rows.Count(r => r.Role == BuildCheckRole.Prepare) == prepare &&
                      rows.Count(r => r.Role == BuildCheckRole.Cleanup) == cleanup &&
                      rows.Count(r => r.Role == BuildCheckRole.Info) == info,
                    $"冻结矩阵：{entry} = {rows.Count} 项（P {precondition}/Check {check}/Prepare {prepare}/Cleanup {cleanup}/Info {info}），" +
                    $"实际 P {rows.Count(r => r.Role == BuildCheckRole.Precondition)}/Check {rows.Count(r => r.Role == BuildCheckRole.Check)}" +
                    $"/Prepare {rows.Count(r => r.Role == BuildCheckRole.Prepare)}/Cleanup {rows.Count(r => r.Role == BuildCheckRole.Cleanup)}" +
                    $"/Info {rows.Count(r => r.Role == BuildCheckRole.Info)}");
            }

            var table = BuildCheckDefinitions.Table;
            foreach (var row in FrozenRows)
            {
                var spec = table.Specs.FirstOrDefault(s => s.Id == row.Id);
                var binding = spec?.Bindings.FirstOrDefault(b => b.Entry == row.Entry && b.Order == row.Order);
                var differences = new List<string>();
                if (spec == null)
                {
                    differences.Add("生产表没有这个 spec");
                }
                else
                {
                    if (spec.Name != row.Name) differences.Add($"name「{spec.Name}」应为「{row.Name}」");
                    if (spec.Effects != row.Effects) differences.Add($"effects {spec.Effects} 应为 {row.Effects}");
                    if (binding == null) differences.Add($"生产表没有 {row.Entry} order {row.Order} 的 binding");
                }
                if (binding != null)
                {
                    if (binding.Role != row.Role) differences.Add($"role {binding.Role} 应为 {row.Role}");
                    if (binding.Label != row.Label) differences.Add($"label「{binding.Label}」应为「{row.Label}」");
                    if (binding.Packages != row.Packages) differences.Add($"packages {binding.Packages} 应为 {row.Packages}");
                    if (binding.Targets != row.Targets) differences.Add($"targets {binding.Targets} 应为 {row.Targets}");
                    if (binding.OnlyIfCheckProtocolVersion != row.OnlyIf)
                        differences.Add($"onlyIf {binding.OnlyIfCheckProtocolVersion} 应为 {row.OnlyIf}");
                    if (binding.RunScope != row.RunScope) differences.Add($"runScope {binding.RunScope} 应为 {row.RunScope}");
                    if (binding.ExceptionPolicy != row.ExceptionPolicy)
                        differences.Add($"异常策略 {binding.ExceptionPolicy} 应为 {row.ExceptionPolicy}");
                }
                Check(differences.Count == 0,
                    $"冻结矩阵：{row.Key} 与生产表一致" + (differences.Count == 0 ? "" : "：" + string.Join("；", differences)));
            }

            foreach (var entry in entries)
                Check(MatrixKeyDiff(table).All(d => !d.StartsWith(entry + " ", StringComparison.Ordinal)),
                    $"冻结矩阵：{entry} 的 binding 集合正好一致（{FrozenRows.Count(r => r.Entry == entry)} 项）" +
                    Describe(MatrixKeyDiff(table).Where(d => d.StartsWith(entry + " ", StringComparison.Ordinal)).ToList()));
        }

        /// <summary>生产表和冻结矩阵按入口比较 binding 键（ID@order）：返回“缺/多”清单。</summary>
        static List<string> MatrixKeyDiff(BuildCheckTable table)
        {
            var differences = new List<string>();
            foreach (var entry in new[] { BuildCheckEntry.Build, BuildCheckEntry.Preflight, BuildCheckEntry.Release })
            {
                var expected = FrozenRows.Where(r => r.Entry == entry).Select(r => r.Id + "@" + r.Order).ToList();
                var actual = table.Specs
                    .SelectMany(s => s.Bindings.Where(b => b.Entry == entry).Select(b => s.Id + "@" + b.Order))
                    .ToList();
                foreach (var key in expected.Except(actual)) differences.Add($"{entry} 缺 {key}");
                foreach (var key in actual.Except(expected)) differences.Add($"{entry} 多 {key}");
            }
            return differences;
        }

        static void FrozenTruthTable()
        {
            var table = BuildCheckDefinitions.Table;
            var packages = new[]
            {
                BuildCheckPackage.Development, BuildCheckPackage.ReleaseLocal, BuildCheckPackage.Release,
            };
            var targets = new[]
            {
                BuildCheckTargets.Android, BuildCheckTargets.WebGL, BuildCheckTargets.Windows,
            };

            foreach (var row in FrozenRows)
            {
                var spec = table.Specs.FirstOrDefault(s => s.Id == row.Id);
                var binding = spec?.Bindings.FirstOrDefault(b => b.Entry == row.Entry && b.Order == row.Order);
                if (binding == null)
                {
                    Check(false, $"真值表：{row.Key} 找不到 binding");
                    continue;
                }
                int wrong = 0;
                string first = null;
                foreach (var package in packages)
                foreach (var target in targets)
                {
                    bool expected = Applies(row, package, target);
                    bool actual = table.Matches(binding, ContextFor(package, target, row.Entry, true));
                    if (expected == actual) continue;
                    wrong++;
                    if (first == null)
                        first = $"{package}/{target} 期望 {(expected ? "是" : "否")} 实际 {(actual ? "是" : "否")}";
                }
                Check(wrong == 0, $"真值表：{row.Key} 3 包型 × 3 平台全对" +
                                 (wrong == 0 ? "" : $"（{wrong} 个不符：{first}）"));
            }

            foreach (var entry in new[] { BuildCheckEntry.Build, BuildCheckEntry.Preflight, BuildCheckEntry.Release })
            {
                int wrong = 0;
                string first = null;
                foreach (var package in packages)
                foreach (var target in targets)
                {
                    var expected = FrozenRows
                        .Where(r => r.Entry == entry && Applies(r, package, target))
                        .OrderBy(r => r.Order)
                        .Select(r => r.Id + "@" + r.Order)
                        .ToList();
                    var actual = table.BindingsFor(ContextFor(package, target, entry, true))
                        .Select(b => b.Spec.Id + "@" + b.Order)
                        .ToList();
                    if (expected.SequenceEqual(actual)) continue;
                    wrong++;
                    if (first == null) first = $"{package}/{target}";
                }
                Check(wrong == 0, $"真值表：{entry} 的 9 个包型/平台组合按 order 执行且集合一致" +
                                 (wrong == 0 ? "" : $"（{wrong} 个组合不符，首个 {first}）"));
            }

            var gated = FrozenRows.Where(r => r.OnlyIf).ToList();
            Check(gated.Count == 1 && gated[0].Id == BuildCheckTable.ProtocolVersionSpecId &&
                  gated[0].Entry == BuildCheckEntry.Preflight,
                $"真值表：只有 Preflight 的协议版本受开关控制（{string.Join("、", gated.Select(r => r.Key))}）");
            if (gated.Count == 1)
            {
                var row = gated[0];
                var binding = table.Specs.First(s => s.Id == row.Id)
                    .Bindings.First(b => b.Entry == row.Entry && b.Order == row.Order);
                int matched = 0;
                foreach (var package in packages)
                foreach (var target in targets)
                    if (table.Matches(binding, ContextFor(package, target, row.Entry, false))) matched++;
                Check(matched == 0, $"真值表：协议开关关闭时 {row.Key} 的 9 个组合都不执行（{matched} 个仍匹配）");
            }
        }

        static bool Applies(FrozenRow row, BuildCheckPackage package, BuildCheckTargets target)
        {
            if (row.Packages != BuildCheckPackages.None && (row.Packages & (BuildCheckPackages)package) == 0) return false;
            if (row.Targets != BuildCheckTargets.None && (row.Targets & target) == 0) return false;
            return true;
        }

        static void MatrixMutationDetectsChanges()
        {
            var table = BuildCheckDefinitions.Table;

            var withoutReleaseCode = new BuildCheckTable(table.Specs.Select(s => s.Id == "rules.code"
                ? Rebind(s, s.Bindings.Where(b => b.Entry != BuildCheckEntry.Release).Select(b => Copy(b)).ToArray())
                : s));
            Check(MatrixKeyDiff(withoutReleaseCode).Any(d => d.Contains("Release 缺 rules.code@50")),
                "矩阵变异：删掉 rules.code 的 Release binding 会被发现" + Describe(MatrixKeyDiff(withoutReleaseCode)));

            var withExtra = new BuildCheckTable(table.Specs.Select(s => s.Id == "rules.code"
                ? Rebind(s, s.Bindings.Select(b => Copy(b)).Concat(new[]
                    {
                        Bind(BuildCheckEntry.Release, 999, BuildCheckRole.Check, label: "多出来的一行"),
                    }).ToArray())
                : s));
            Check(MatrixKeyDiff(withExtra).Any(d => d.Contains("Release 多 rules.code@999")),
                "矩阵变异：加一条 binding 会被发现" + Describe(MatrixKeyDiff(withExtra)));

            var withMovedOrder = new BuildCheckTable(table.Specs.Select(s => s.Id == "rules.code"
                ? Rebind(s, s.Bindings.Select(b => Copy(b, order: b.Entry == BuildCheckEntry.Release ? 51 : (int?)null)).ToArray())
                : s));
            var moved = MatrixKeyDiff(withMovedOrder);
            Check(moved.Any(d => d.Contains("Release 缺 rules.code@50")) &&
                  moved.Any(d => d.Contains("Release 多 rules.code@51")),
                "矩阵变异：改 order 会被发现" + Describe(moved));
        }

        /// <summary>
        /// preflight.resource-matrix 的复合判定。夹具走真实 ResourceMatrixCore.Build 和
        /// ResourcePathManifestCore.Validate，不用生产表反推期望；红/报告状态、空/丢组/丢文件 guard 和清单漂移各一组。
        /// </summary>
        static void ResourceMatrixCheckOutcome()
        {
            var table = BuildCheckDefinitions.Table;
            var spec = table.Specs.FirstOrDefault(s => s.Id == "preflight.resource-matrix");
            Check(spec != null, "资源矩阵入口：preflight.resource-matrix 在 BuildCheckDefinitions.Table 里");
            if (spec == null) return;

            Check(spec.Effects == OpensScenes, $"资源矩阵入口：effects 是 OpensScenes（{spec.Effects}）");
            Check(spec.Bindings.Length == 2 && spec.Bindings.All(b => b.Role == BuildCheckRole.Check),
                $"资源矩阵入口：只有两条 Check binding（{spec.Bindings.Length}）");
            Check(!spec.Bindings.Any(b => b.Entry == BuildCheckEntry.Build),
                "资源矩阵入口：不进 Build 入口");
            var preflight = spec.Bindings.FirstOrDefault(b => b.Entry == BuildCheckEntry.Preflight);
            Check(preflight != null && preflight.Order == 205,
                $"资源矩阵入口：Preflight order 205（{preflight?.Order}）");
            Check(preflight != null && preflight.Packages == BuildCheckPackages.None &&
                  preflight.ExceptionPolicy == BuildCheckExceptionPolicy.Propagate,
                "资源矩阵入口：Preflight 无包型限制、异常照常抛出（只读检查）");
            var release = spec.Bindings.FirstOrDefault(b => b.Entry == BuildCheckEntry.Release);
            Check(release != null && release.Order == 195 && release.Label == "资源完备矩阵",
                $"资源矩阵入口：Release order 195、标签「资源完备矩阵」（{release?.Order}/{release?.Label}）");
            Check(release != null && release.Packages == BuildCheckPackages.Release &&
                  release.ExceptionPolicy == BuildCheckExceptionPolicy.CatchAsFailure &&
                  release.ReleaseLine != null,
                "资源矩阵入口：Release 只跑正式包、异常转失败行、有 ReleaseLine");
            if (release?.ReleaseLine != null)
            {
                string line = release.ReleaseLine(BuildCheckOutcome.Failure("夹具失败"));
                Check(line.StartsWith("资源完备矩阵：", StringComparison.Ordinal) && line.Contains("夹具失败"),
                    $"资源矩阵入口：Release 失败行带标签和原因（{line}）");
            }
            Check(table.Specs.All(s => s.Id != "preflight.resource-matrix-full"),
                "资源矩阵入口：full 检查没有 spec/binding（只在菜单）");

            MatrixInput baseInput = MatrixInputFixture();
            MatrixReport baseReport = ResourceMatrixCore.Build(baseInput);
            Check(baseReport.Pass, "资源矩阵判定：基础夹具矩阵 PASS" + MatrixProblems(baseReport));
            var baseResult = ResourceMatrixPreflightCheck.Evaluate(baseReport, null);
            Check(baseResult.Pass && baseResult.ManifestApplicable && baseResult.Summary.Contains("清单 PASS"),
                $"资源矩阵判定：矩阵 PASS + 无清单问题 → PASS（{baseResult.Summary}）");

            MatrixInput reportedInput = MatrixInputFixture();
            reportedInput.Unresolved.Add(new MatrixUnresolvedInput
            {
                Guid = "fedcba9876543210fedcba9876543210",
                AssetContext = true,
                ReferencedBy = { "Assets/Content/Ok.mat" },
            });
            reportedInput.Registry.Entries.Add(new MatrixRegistryEntry
            {
                Guid = "fedcba9876543210fedcba9876543210",
                Kind = "asset",
                Bucket = "known-gap",
                Owner = "4c-a",
                Trigger = "expected-gap",
                Reason = "夹具里的已知缺口",
            });
            reportedInput.ContentRoots[0].Files.Add(new MatrixContentFileInput
            {
                Root = "Assets/Content",
                Path = "Assets/Content/Unused.mat",
                RelativePath = "Unused.mat",
                InImportList = true,
                Reachable = false,
            });
            reportedInput.Coverage.ContentFiles = 2;
            MatrixReport reportedReport = ResourceMatrixCore.Build(reportedInput);
            Check(reportedReport.Pass && reportedReport.Count(MatrixPrimaryState.KnownMissing) == 1 &&
                  reportedReport.Count(MatrixPrimaryState.PresentUnreferenced) == 1,
                "资源矩阵判定：known-missing / present-unreferenced 只报告，矩阵仍 PASS" + MatrixProblems(reportedReport));
            Check(ResourceMatrixPreflightCheck.Evaluate(reportedReport,
                    new List<ResourcePathManifestCore.ManifestProblem>()).Pass,
                "资源矩阵判定：报告状态不拦构建（清单 PASS）");

            CheckMatrixRed("红主状态 orphan", input => input.Entries[0].Resolves = false);
            CheckMatrixRed("红主状态 ungrouped", input =>
            {
                input.ContentRoots[0].Files.Add(new MatrixContentFileInput
                {
                    Root = "Assets/Content",
                    Path = "Assets/Content/Loose.mat",
                    RelativePath = "Loose.mat",
                    InImportList = false,
                });
                input.Coverage.ContentFiles = 2;
            });
            CheckMatrixRed("红主状态 unknown-missing", input =>
            {
                input.Unresolved.Add(new MatrixUnresolvedInput
                {
                    Guid = "fedcba9876543210fedcba9876543210",
                    AssetContext = true,
                });
                input.Coverage.UnresolvedGuids = 1;
            });
            CheckMatrixRed("红发现 default-material", input => input.Findings.Add(new MatrixFindingInput
            {
                Kind = MatrixFindingKind.DefaultMaterial,
                Red = true,
                Status = "fail",
                Summary = "夹具里的默认材质",
                Items = { "Assets/Scenes/Main.unity：Cube" },
            }));
            CheckMatrixRed("红发现 expected-drift", input =>
            {
                input.Expected.Present = true;
                input.Expected.GroupCount = 1;
                input.Expected.TotalEntries = 2;
                input.Expected.Groups.Add(new MatrixExpectedGroup { Name = "Main", Entries = 2 });
                input.Expected.LiveEntries["Main"] = 1;
            });
            CheckMatrixRed("校验器 ui-assets", input => input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "ui-assets",
                Status = "fail",
                Detail = "夹具校验器失败",
            }));

            CheckMatrixProblem(ResourceMatrixCore.Build(new MatrixInput()), "EMPTY-INPUT",
                "资源矩阵 guard：空输入不能当作通过");

            MatrixInput lostGroupInput = MatrixInputFixture();
            lostGroupInput.Coverage.Groups = 2;
            CheckMatrixProblem(ResourceMatrixCore.Build(lostGroupInput), "COVERAGE-groups",
                "资源矩阵 guard：声明的分组数比实际多（丢组）要红");

            MatrixInput lostFileInput = MatrixInputFixture();
            lostFileInput.Coverage.ContentFiles = 2;
            CheckMatrixProblem(ResourceMatrixCore.Build(lostFileInput), "COVERAGE-content-files",
                "资源矩阵 guard：声明的文件数比实际多（丢文件）要红");

            var manifestProblem = new ResourcePathManifestCore.ManifestProblem
            {
                Code = ResourcePathManifestCore.CodeKeys,
                Message = "夹具清单 keys 漂移",
            };
            var manifestFail = ResourceMatrixPreflightCheck.Evaluate(baseReport,
                new List<ResourcePathManifestCore.ManifestProblem> { manifestProblem });
            Check(!manifestFail.Pass && manifestFail.ManifestApplicable &&
                  manifestFail.Problem.Contains(ResourcePathManifestCore.CodeKeys),
                "资源矩阵判定：清单问题让复合检查 FAIL 并带 EXPD 前缀" +
                (manifestFail.Pass ? "" : $"（{manifestFail.Problem}）"));

            var noSnapshot = ResourceMatrixPreflightCheck.ValidateManifest(null);
            Check(noSnapshot.Count == 1 && noSnapshot[0].Code == ResourcePathManifestCore.CodeManifest,
                "资源矩阵清单：没有 live 快照按 EXPD-MANIFEST 失败");

            var noGroups = ResourceMatrixPreflightCheck.ValidateManifest(new ResourcePathManifestCore.LiveSnapshot());
            Check(noGroups.Count == 0,
                "资源矩阵清单：没有任何 Addressables 分组时 N/A（不读清单文件）");

            var snapshot = new ResourcePathManifestCore.LiveSnapshot
            {
                Groups = { new ResourcePathManifestCore.GroupView { Name = "Main" } },
            };
            var missingManifest = ResourcePathManifestCore.Validate(null, snapshot);
            Check(missingManifest.Count == 1 && missingManifest[0].Code == ResourcePathManifestCore.CodeManifest &&
                  missingManifest[0].Message.Contains("先运行生成菜单"),
                "资源矩阵清单：真实 Validate 对缺清单给 EXPD-MANIFEST");
            var missingResult = ResourceMatrixPreflightCheck.Evaluate(baseReport, missingManifest);
            Check(!missingResult.Pass && missingResult.Problem.Contains(ResourcePathManifestCore.CodeManifest),
                "资源矩阵判定：真实缺清单问题让复合检查 FAIL");

            MatrixReport noGroupReport = ResourceMatrixCore.Build(ContentOnlyMatrixInput());
            var noGroupResult = ResourceMatrixPreflightCheck.Evaluate(noGroupReport,
                new List<ResourcePathManifestCore.ManifestProblem>());
            Check(noGroupReport.Pass && noGroupResult.Pass && !noGroupResult.ManifestApplicable &&
                  noGroupResult.Summary.Contains("清单 N/A"),
                "资源矩阵判定：无分组时矩阵 PASS 且清单 N/A 不拦" +
                (noGroupResult.Pass ? "" : $"（{noGroupResult.Problem}）"));

            var tool = JunoFrameworkTools.Get("check.resource-matrix");
            Check(tool.Kind == JunoFrameworkTools.Kind.ReadOnly && !tool.NeedsConfirm && tool.Action != null &&
                  tool.Action.Method.DeclaringType == typeof(ResourceMatrixScanner) &&
                  tool.Action.Method.Name == nameof(ResourceMatrixScanner.CheckMenu),
                "资源矩阵工具：只读、不确认，菜单包装是 ResourceMatrixScanner.CheckMenu");
            Check(tool.Result != null && tool.Result.Contains("preflight.resource-matrix") &&
                  tool.Stops != null && tool.Stops.Contains("EXPD-"),
                "资源矩阵工具：说明里写明自动入口共用同一复合检查，清单漂移按 EXPD-* 红");

            var full = JunoFrameworkTools.Get("check.resource-matrix-full");
            Check(full.Kind == JunoFrameworkTools.Kind.Slow && full.NeedsConfirm &&
                  full.Changes != null && full.Changes.Contains("Library") &&
                  full.Stops != null && full.Stops.Contains("不进 preflight/Release"),
                "资源矩阵工具：full 是会写 Library 的慢工具，说明不进自动入口");
            Check(full.Description != null && full.Description.Contains("OpensScenes|WritesLibraryFiles"),
                "资源矩阵工具：full 的 effects 记在工具说明里（OpensScenes|WritesLibraryFiles）");
            Check(BuildCheckToolMap.MenuOnly.Any(item => item.ToolId == "check.resource-matrix-full" &&
                  item.Reason.Contains("OpensScenes|WritesLibraryFiles")),
                "资源矩阵工具：full 的 effects 也记在 MenuOnly 原因里");
            Check(BuildCheckToolMap.MenuOnly.Any(item => item.ToolId == "check.resource-paths" &&
                  item.Reason.Contains("preflight.resource-matrix")),
                "资源矩阵工具：check.resource-paths 的 MenuOnly 原因指向复合检查");
        }

        /// <summary>合成的最小可过矩阵：1 个分组/条目、1 个可达内容文件、注册表现存、报告类发现。</summary>
        static MatrixInput MatrixInputFixture() => new MatrixInput
        {
            Groups =
            {
                new MatrixGroupInput
                {
                    Name = "Main",
                    EntryCount = 1,
                    HasBundledSchema = true,
                    HasContentUpdateSchema = true,
                },
            },
            Entries =
            {
                new MatrixEntryInput
                {
                    Group = "Main",
                    Guid = "0123456789abcdef0123456789abcdef",
                    Address = "ok",
                    AssetPath = "Assets/Content/Ok.mat",
                    Resolves = true,
                },
            },
            ContentRoots =
            {
                new MatrixContentRootInput
                {
                    Root = "Assets/Content",
                    Present = true,
                    Files =
                    {
                        new MatrixContentFileInput
                        {
                            Root = "Assets/Content",
                            Path = "Assets/Content/Ok.mat",
                            RelativePath = "Ok.mat",
                            InImportList = true,
                            Reachable = true,
                            Sources = { "Assets/Scenes/Main.unity" },
                        },
                    },
                },
            },
            Registry = new MatrixRegistryInput { Present = true },
            Findings =
            {
                new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.ImportError, Red = false, Status = "not-run", Summary = "未跑导入检查",
                },
                new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.BudgetWarning, Red = false, Status = "report", Summary = "无预算告警",
                },
                new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DuplicateCandidate, Red = false, Status = "report",
                    Summary = "无重复候选",
                },
            },
            Validators =
            {
                new MatrixValidatorIssue { Name = "matrix-fixture", Status = "pass", Detail = "合成夹具" },
            },
            Coverage = new MatrixCoverageInput { Groups = 1, RawEntries = 1, ContentFiles = 1 },
        };

        /// <summary>零 Addressables 分组、只有内容根的矩阵：清单段按 N/A 处理。</summary>
        static MatrixInput ContentOnlyMatrixInput() => new MatrixInput
        {
            ContentRoots =
            {
                new MatrixContentRootInput
                {
                    Root = "Assets/Content",
                    Present = true,
                    Files =
                    {
                        new MatrixContentFileInput
                        {
                            Root = "Assets/Content",
                            Path = "Assets/Content/Ok.mat",
                            RelativePath = "Ok.mat",
                            InImportList = true,
                            Reachable = true,
                        },
                    },
                },
            },
            Registry = new MatrixRegistryInput { Present = true },
            Coverage = new MatrixCoverageInput { ContentFiles = 1 },
        };

        static void CheckMatrixRed(string expected, Action<MatrixInput> mutate)
        {
            MatrixInput input = MatrixInputFixture();
            mutate(input);
            MatrixReport report = ResourceMatrixCore.Build(input);
            var result = ResourceMatrixPreflightCheck.Evaluate(report,
                new List<ResourcePathManifestCore.ManifestProblem>());
            Check(!report.Pass && !result.Pass && result.Problem.Contains(expected),
                $"资源矩阵判定：{expected} 让检查 FAIL" + (result.Pass ? "" : $"（{result.Problem}）"));
        }

        static void CheckMatrixProblem(MatrixReport report, string code, string message)
        {
            var result = ResourceMatrixPreflightCheck.Evaluate(report,
                new List<ResourcePathManifestCore.ManifestProblem>());
            Check(!report.Pass && !result.Pass && result.Problem.Contains(code),
                message + (result.Pass ? "" : $"（{result.Problem}）"));
        }

        static string MatrixProblems(MatrixReport report) =>
            report.Problems.Count == 0 ? "" : "（" + string.Join("；", report.Problems) + "）";

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS: {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: {message}");
            }
        }
    }
}
