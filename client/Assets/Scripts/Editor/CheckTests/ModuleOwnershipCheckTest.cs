using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 模块归属检查的正反例（plan §4.2；G3 只查 AppUpdate，G4 起加 Ads，加 Login，加 Net）。
    /// 配置了 probeAssemblies 的模块（game-app-update、game-ads、game-login、game-net）必须有自己 asmdef、asmdef 的
    /// defineConstraints 含模块宏、autoReferenced:false、程序集只属于一个模块；模块源码目录里不能有指向核心/别的程序集的
    /// asmref（一旦有，模块源码会被并进 Game/Game.Hot/Core，DLL 名不变但类型抓不到）。
    /// 例外：Game/Net/Transport/ 的 asmref 是 game-net-transport 的原生传输入口（3a 起就在 Game 程序集），不是模块源码。
    /// 框架 dev/tests-framework 用 UNITY_EDITOR || DEVELOPMENT_BUILD，仍豁免。
    /// 反例全部在内存里改 asmdef/asmref 列表（不碰磁盘）；另验证探针清单 Enabled 随产品变化、审计 expected/规则 ID。
    /// 结果看 [ModuleOwnershipCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// </summary>
    public static class ModuleOwnershipCheckTest
    {
        const string Tag = "[ModuleOwnershipCheckTest]";
        static int _pass, _fail;

        /// <summary>豁免：dev/tests-framework 用开发宏；其余可选模块（含拆出的 game-net）都要求归属。</summary>
        static readonly HashSet<string> ExemptModuleIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "dev", "tests-framework",
        };

        /// <summary>game-net 目录里唯一允许并进核心程序集的 asmref：WebGL 原生传输（game-net-transport，3a 起就在 Game）。</summary>
        const string GameNetTransportFolder = "Assets/Scripts/Game/Net/Transport/";

        static readonly Regex DefineTokenSplit = new Regex(@"[^A-Za-z0-9_]+", RegexOptions.Compiled);

        /// <summary>检查用的模块视图（internal：OwnershipProblems 是 internal，参数类型不能更私有）。</summary>
        internal sealed class OwnershipModule
        {
            public string Id = "";
            public List<string> Assemblies = new List<string>();
            public List<string> ProbeAssemblies = new List<string>();
        }

        public static void Run()
        {
            _pass = _fail = 0;
            var loadProblems = new List<string>();
            List<OwnershipModule> modules = LoadOwnershipModules(loadProblems);
            Check(loadProblems.Count == 0, "模块配置读得出来" + (loadProblems.Count == 0 ? "" : "：" + Join(loadProblems)));

            List<OwnershipModule> enforced = EnforcedModules(modules);
            Check(enforced.Any(module => module.Id == "game-app-update"),
                "G3 归属检查覆盖 game-app-update（配置了 probeAssemblies）");
            Check(enforced.Any(module => module.Id == "game-ads"),
                "G4 归属检查覆盖 game-ads（配置了 probeAssemblies）");
            Check(enforced.Any(module => module.Id == "game-login"),
                "归属检查覆盖 game-login（配置了 probeAssemblies）");
            Check(enforced.Any(module => module.Id == "game-net"),
                "归属检查覆盖 game-net（配置了 probeAssemblies）");
            Check(enforced.All(module => !ExemptModuleIds.Contains(module.Id)),
                "豁免模块（dev/tests-framework）不在归属检查范围");

            List<CodeRules.AsmdefInfo> asmdefs = CodeRules.ReadAsmdefs();
            List<CodeRules.AsmrefInfo> asmrefs = CodeRules.ReadAsmrefs();

            RealProject(enforced, modules, asmdefs, asmrefs);
            NegativeAsmrefBackToHot(enforced, modules, asmdefs, asmrefs);
            NegativeMissingModuleMacro(enforced, modules, asmdefs, asmrefs);
            NegativeAutoReferenced(enforced, modules, asmdefs, asmrefs);
            NegativeDuplicateOwner(enforced, modules, asmdefs, asmrefs);
            NegativeAdsAsmrefBackToHot(enforced, modules, asmdefs, asmrefs);
            NegativeAdsMissingModuleMacro(enforced, modules, asmdefs, asmrefs);
            NegativeLoginAsmrefBackToHot(enforced, modules, asmdefs, asmrefs);
            NegativeLoginMissingModuleMacro(enforced, modules, asmdefs, asmrefs);
            NegativeLoginAutoReferenced(enforced, modules, asmdefs, asmrefs);
            NegativeNetAsmrefBackToHot(enforced, modules, asmdefs, asmrefs);
            NegativeNetMissingModuleMacro(enforced, modules, asmdefs, asmrefs);
            NegativeNetAutoReferenced(enforced, modules, asmdefs, asmrefs);
            ExemptModulesNotEnforced(modules);
            ResolverProbeEnabledState();
            AuditRulesInMemory();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // ---- 真实工程 ----

        static void RealProject(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<string> problems = OwnershipProblems(enforced, modules, asmdefs, asmrefs);
            Check(problems.Count == 0, "真实工程归属检查通过（可选模块 asmdef 门控 + 无核心 asmref）" +
                                      (problems.Count == 0 ? "" : "：" + Join(problems)));
            foreach (OwnershipModule module in enforced)
            {
                foreach (string assembly in module.Assemblies)
                {
                    CodeRules.AsmdefInfo asmdef = asmdefs.FirstOrDefault(item => item.Name == assembly);
                    Check(asmdef != null && !asmdef.AutoReferenced &&
                          asmdef.DefineConstraints.Any(constraint =>
                              HasDefine(constraint, ModuleResolver.ModuleMacro(module.Id))),
                        $"{module.Id}：{assembly}.asmdef 有模块宏 {ModuleResolver.ModuleMacro(module.Id)} 且 autoReferenced=false");
                }
            }
        }

        // ---- 反例（只在内存里改列表）----

        static void NegativeAsmrefBackToHot(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            string folder = FolderOf(asmdefs, "JunoFramework.Game.AppUpdate");
            if (folder == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.AppUpdate 的 asmdef 目录");
                return;
            }
            var withBadRef = new List<CodeRules.AsmrefInfo>(asmrefs)
            {
                new CodeRules.AsmrefInfo
                {
                    Path = folder + "Negative/GameHot.asmref",
                    Reference = "JunoFramework.Game.Hot",
                },
            };
            List<string> problems = OwnershipProblems(enforced, modules, asmdefs, withBadRef);
            Check(problems.Any(problem => problem.Contains("JunoFramework.Game.Hot")),
                "反例：AppUpdate 目录里的 asmref 指回 Game.Hot 必须红");
        }

        static void NegativeMissingModuleMacro(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<CodeRules.AsmdefInfo> changed = CloneAsmdefs(asmdefs);
            CodeRules.AsmdefInfo app = changed.FirstOrDefault(item => item.Name == "JunoFramework.Game.AppUpdate");
            if (app == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.AppUpdate.asmdef");
                return;
            }
            app.DefineConstraints = new[] { "UNITY_EDITOR" };
            List<string> problems = OwnershipProblems(enforced, modules, changed, asmrefs);
            Check(problems.Any(problem => problem.Contains(ModuleResolver.ModuleMacro("game-app-update"))),
                "反例：asmdef 少了模块宏必须红");
        }

        static void NegativeAutoReferenced(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<CodeRules.AsmdefInfo> changed = CloneAsmdefs(asmdefs);
            CodeRules.AsmdefInfo app = changed.FirstOrDefault(item => item.Name == "JunoFramework.Game.AppUpdate");
            if (app == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.AppUpdate.asmdef");
                return;
            }
            app.AutoReferenced = true;
            List<string> problems = OwnershipProblems(enforced, modules, changed, asmrefs);
            Check(problems.Any(problem => problem.Contains("autoReferenced")),
                "反例：可选模块 autoReferenced=true 必须红");
        }

        static void NegativeDuplicateOwner(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            var withDuplicate = new List<OwnershipModule>(modules)
            {
                new OwnershipModule
                {
                    Id = "game-extra",
                    Assemblies = new List<string> { "JunoFramework.Game.AppUpdate" },
                },
            };
            List<string> problems = OwnershipProblems(enforced, withDuplicate, asmdefs, asmrefs);
            Check(problems.Any(problem => problem.Contains("同时被模块")),
                "反例：同一个程序集被两个模块声明必须红");
        }

        static void NegativeAdsAsmrefBackToHot(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            string folder = FolderOf(asmdefs, "JunoFramework.Game.Ads");
            if (folder == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Ads 的 asmdef 目录");
                return;
            }
            var withBadRef = new List<CodeRules.AsmrefInfo>(asmrefs)
            {
                new CodeRules.AsmrefInfo
                {
                    Path = folder + "Negative/GameHot.asmref",
                    Reference = "JunoFramework.Game.Hot",
                },
            };
            List<string> problems = OwnershipProblems(enforced, modules, asmdefs, withBadRef);
            Check(problems.Any(problem => problem.Contains("JunoFramework.Game.Hot")),
                "反例：Ads 目录里的 asmref 指回 Game.Hot 必须红");
        }

        static void NegativeAdsMissingModuleMacro(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<CodeRules.AsmdefInfo> changed = CloneAsmdefs(asmdefs);
            CodeRules.AsmdefInfo ads = changed.FirstOrDefault(item => item.Name == "JunoFramework.Game.Ads");
            if (ads == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Ads.asmdef");
                return;
            }
            ads.DefineConstraints = new[] { "UNITY_EDITOR" };
            List<string> problems = OwnershipProblems(enforced, modules, changed, asmrefs);
            Check(problems.Any(problem => problem.Contains(ModuleResolver.ModuleMacro("game-ads"))),
                "反例：Ads asmdef 少了模块宏必须红");
        }

        static void NegativeLoginAsmrefBackToHot(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            string folder = FolderOf(asmdefs, "JunoFramework.Game.Login");
            if (folder == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Login 的 asmdef 目录");
                return;
            }
            var withBadRef = new List<CodeRules.AsmrefInfo>(asmrefs)
            {
                new CodeRules.AsmrefInfo
                {
                    Path = folder + "Negative/GameHot.asmref",
                    Reference = "JunoFramework.Game.Hot",
                },
            };
            List<string> problems = OwnershipProblems(enforced, modules, asmdefs, withBadRef);
            Check(problems.Any(problem => problem.Contains("JunoFramework.Game.Hot")),
                "反例：Login 目录里的 asmref 指回 Game.Hot 必须红");
        }

        static void NegativeLoginMissingModuleMacro(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<CodeRules.AsmdefInfo> changed = CloneAsmdefs(asmdefs);
            CodeRules.AsmdefInfo login = changed.FirstOrDefault(item => item.Name == "JunoFramework.Game.Login");
            if (login == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Login.asmdef");
                return;
            }
            login.DefineConstraints = new[] { "UNITY_EDITOR" };
            List<string> problems = OwnershipProblems(enforced, modules, changed, asmrefs);
            Check(problems.Any(problem => problem.Contains(ModuleResolver.ModuleMacro("game-login"))),
                "反例：Login asmdef 少了模块宏必须红");
        }

        static void NegativeLoginAutoReferenced(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<CodeRules.AsmdefInfo> changed = CloneAsmdefs(asmdefs);
            CodeRules.AsmdefInfo login = changed.FirstOrDefault(item => item.Name == "JunoFramework.Game.Login");
            if (login == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Login.asmdef");
                return;
            }
            login.AutoReferenced = true;
            List<string> problems = OwnershipProblems(enforced, modules, changed, asmrefs);
            Check(problems.Any(problem => problem.Contains("autoReferenced")),
                "反例：Login asmdef autoReferenced=true 必须红");
        }

        static void NegativeNetAsmrefBackToHot(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            string folder = FolderOf(asmdefs, "JunoFramework.Game.Net");
            if (folder == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Net 的 asmdef 目录");
                return;
            }
            var withBadRef = new List<CodeRules.AsmrefInfo>(asmrefs)
            {
                new CodeRules.AsmrefInfo
                {
                    Path = folder + "Negative/GameHot.asmref",
                    Reference = "JunoFramework.Game.Hot",
                },
            };
            List<string> problems = OwnershipProblems(enforced, modules, asmdefs, withBadRef);
            Check(problems.Any(problem => problem.Contains("JunoFramework.Game.Hot")),
                "反例：Net 目录里的 asmref 指回 Game.Hot 必须红（Transport/ 之外）");
        }

        static void NegativeNetMissingModuleMacro(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<CodeRules.AsmdefInfo> changed = CloneAsmdefs(asmdefs);
            CodeRules.AsmdefInfo net = changed.FirstOrDefault(item => item.Name == "JunoFramework.Game.Net");
            if (net == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Net.asmdef");
                return;
            }
            net.DefineConstraints = new[] { "UNITY_EDITOR" };
            List<string> problems = OwnershipProblems(enforced, modules, changed, asmrefs);
            Check(problems.Any(problem => problem.Contains(ModuleResolver.ModuleMacro("game-net"))),
                "反例：Net asmdef 少了模块宏必须红");
        }

        static void NegativeNetAutoReferenced(List<OwnershipModule> enforced, List<OwnershipModule> modules,
            List<CodeRules.AsmdefInfo> asmdefs, List<CodeRules.AsmrefInfo> asmrefs)
        {
            List<CodeRules.AsmdefInfo> changed = CloneAsmdefs(asmdefs);
            CodeRules.AsmdefInfo net = changed.FirstOrDefault(item => item.Name == "JunoFramework.Game.Net");
            if (net == null)
            {
                Check(false, "反例：找不到 JunoFramework.Game.Net.asmdef");
                return;
            }
            net.AutoReferenced = true;
            List<string> problems = OwnershipProblems(enforced, modules, changed, asmrefs);
            Check(problems.Any(problem => problem.Contains("autoReferenced")),
                "反例：Net asmdef autoReferenced=true 必须红");
        }

        static void ExemptModulesNotEnforced(List<OwnershipModule> modules)
        {
            // 即使豁免模块以后配了 probeAssemblies，也不查它；从 ExemptModuleIds 里删掉才进入检查。
            var withDev = new List<OwnershipModule>(modules)
            {
                new OwnershipModule
                {
                    Id = "dev",
                    Assemblies = new List<string> { "JunoFramework.Does.Not.Exist" },
                    ProbeAssemblies = new List<string> { "JunoFramework.Does.Not.Exist" },
                },
            };
            Check(EnforcedModules(withDev).All(module => module.Id != "dev"),
                "豁免：dev 即使配了 probeAssemblies 也不进归属检查（用开发宏）");
        }

        // ---- 探针清单 Enabled ----

        static void ResolverProbeEnabledState()
        {
            Check(new BuildPlan().ToJson().Contains("\"probe\""), "BuildPlan JSON 带 probe 字段");

            ResolutionResult editorAll = ModuleResolver.ResolveEditorAll();
            Check(editorAll.Ok && editorAll.Plan != null, "editor-all 解析成功");
            BuildPlanProbeModule editorProbe = editorAll.Plan?.Probe?.FirstOrDefault(probe => probe.Id == "game-app-update");
            Check(editorProbe != null && editorProbe.Enabled,
                "editor-all 的 AppUpdate 探针 Enabled=true（探针存在且带清单）");
            Check(editorProbe != null && editorProbe.Assemblies.Contains("JunoFramework.Game.AppUpdate") &&
                  editorProbe.Types.Count > 0,
                "editor-all 探针清单带 assemblies/types（来自模块 JSON，不手写）");

            ResolutionResult offline = ModuleResolver.ResolveProduct("offline-windows");
            Check(offline.Ok && offline.Plan != null, "offline-windows 解析成功");
            BuildPlanProbeModule offlineProbe = offline.Plan?.Probe?.FirstOrDefault(probe => probe.Id == "game-app-update");
            Check(offlineProbe != null && !offlineProbe.Enabled,
                "offline-windows 的 AppUpdate 探针 Enabled=false（关闭模块也要检查类型缺席）");

            ResolutionResult online = ModuleResolver.ResolveProduct("online-windows");
            Check(online.Ok && online.Plan != null, "online-windows 解析成功");
            BuildPlanProbeModule onlineProbe = online.Plan?.Probe?.FirstOrDefault(probe => probe.Id == "game-app-update");
            Check(onlineProbe != null && onlineProbe.Enabled,
                "online-windows 的 AppUpdate 探针 Enabled=true");
        }

        // ---- 审计规则（纯数据）----

        static void AuditRulesInMemory()
        {
            var plan = new BuildPlan
            {
                PlanKind = BuildPlan.ProductKind,
                Product = new BuildPlanProduct
                {
                    Id = "check-test",
                    Platform = "StandaloneWindows64",
                    ScriptingBackend = "Mono",
                },
                Assemblies = new BuildPlanAssemblies
                {
                    Compile = new List<string> { "JunoFramework.Core.Diagnostics", "JunoFramework.Game" },
                    Optional = new List<string> { "JunoFramework.Tests.Framework" },
                },
                HotUpdate = new BuildPlanHotUpdate
                {
                    HotOrder = new List<BuildPlanHotEntry>
                    {
                        new BuildPlanHotEntry { Name = "JunoFramework.Game.Hot", DevOnly = false },
                        new BuildPlanHotEntry { Name = "JunoFramework.Dev.Hot", DevOnly = true },
                    },
                },
                Tests = new BuildPlanTests { Profile = JunoFrameworkModuleCatalog.TestProfileFrameworkOnly },
            };

            List<string> release = BuildArtifactAudit.ExpectedAssemblies(plan, false);
            Check(release.Contains("JunoFramework.Game.Hot") && release.Contains("JunoFramework.Protocol") &&
                  !release.Contains("JunoFramework.Dev.Hot") && !release.Contains("JunoFramework.Tests.Framework"),
                "审计 expected：release 含 hot + Protocol，不含 devOnly/Optional");

            List<string> development = BuildArtifactAudit.ExpectedAssemblies(plan, true);
            Check(development.Contains("JunoFramework.Tests.Framework") && development.Contains("JunoFramework.Dev.Hot"),
                "审计 expected：development 加 Optional 和 devOnly hot");

            var expected = new List<string> { "JunoFramework.Game", "JunoFramework.Game.Hot" };
            var evilActual = new List<string> { "JunoFramework.Game", "JunoFramework.Game.Hot", "JunoFramework.Core.Evil" };
            List<BuildArtifactAudit.AuditIssue> unexpected =
                BuildArtifactAudit.CompareManagedAssemblies(expected, evilActual, "managed-dir", "check-test");
            Check(unexpected.Count == 1 && unexpected[0].RuleId == "BUILD-ARTIFACT-UNEXPECTED" &&
                  unexpected[0].Message.Contains("JunoFramework.Core.Evil"),
                "注入 JunoFramework.Core.Evil.dll 必须 UNEXPECTED");

            List<BuildArtifactAudit.AuditIssue> missing =
                BuildArtifactAudit.CompareManagedAssemblies(expected, new[] { "JunoFramework.Game" }, "managed-dir",
                    "check-test");
            Check(missing.Count == 1 && missing[0].RuleId == "BUILD-ARTIFACT-MISSING" &&
                  missing[0].Message.Contains("JunoFramework.Game.Hot"),
                "缺 JunoFramework.Game.Hot 必须 MISSING");

            Check(BuildArtifactAudit.CompareManagedAssemblies(expected, expected, "managed-dir", "check-test").Count == 0,
                "expected/actual 一致时 0 issue");
        }

        // ---- 纯规则 ----

        /// <summary>
        /// 归属规则（纯函数，正反例直接测）：enforced 是这次要检查的模块，allModules 用来数“程序集属于几个模块”。
        /// 返回所有问题；空列表表示通过。
        /// </summary>
        internal static List<string> OwnershipProblems(IEnumerable<OwnershipModule> enforced,
            IEnumerable<OwnershipModule> allModules, List<CodeRules.AsmdefInfo> asmdefs,
            List<CodeRules.AsmrefInfo> asmrefs)
        {
            var problems = new List<string>();
            List<OwnershipModule> all = allModules.ToList();
            var ownersByAssembly = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (OwnershipModule module in all)
            {
                foreach (string assembly in module.Assemblies)
                {
                    if (string.IsNullOrWhiteSpace(assembly)) continue;
                    if (!ownersByAssembly.TryGetValue(assembly, out List<string> owners))
                    {
                        owners = new List<string>();
                        ownersByAssembly[assembly] = owners;
                    }
                    if (!owners.Contains(module.Id)) owners.Add(module.Id);
                }
            }

            foreach (OwnershipModule module in enforced)
            {
                string macro = ModuleResolver.ModuleMacro(module.Id);
                if (module.Assemblies.Count == 0)
                {
                    problems.Add($"模块 {module.Id} 配了 probeAssemblies，但没有声明 assemblies。");
                    continue;
                }
                foreach (string assembly in module.Assemblies)
                {
                    if (ownersByAssembly.TryGetValue(assembly, out List<string> owners) && owners.Count > 1)
                        problems.Add($"程序集 {assembly} 同时被模块 {string.Join(" / ", owners)} 声明；每个程序集只能属于一个模块。");
                    foreach (string probeAssembly in module.ProbeAssemblies)
                    {
                        if (!module.Assemblies.Contains(probeAssembly))
                            problems.Add($"模块 {module.Id} 的 probeAssemblies 里的 {probeAssembly} 不在 assemblies 声明里。");
                    }

                    List<CodeRules.AsmdefInfo> matches = asmdefs.Where(asmdef => asmdef.Name == assembly).ToList();
                    if (matches.Count == 0)
                    {
                        problems.Add($"找不到 {assembly} 的 asmdef；模块 {module.Id} 的源码必须由它自己的程序集覆盖。");
                        continue;
                    }
                    if (matches.Count > 1)
                        problems.Add($"程序集名 {assembly} 有多个 asmdef：{Join(matches.Select(match => match.Path))}。");
                    foreach (CodeRules.AsmdefInfo asmdef in matches)
                    {
                        if (!asmdef.DefineConstraints.Any(constraint => HasDefine(constraint, macro)))
                            problems.Add($"{asmdef.Path} 的 defineConstraints 没有模块宏 {macro}；模块关闭时它仍会被编译。");
                        if (asmdef.AutoReferenced)
                            problems.Add($"{asmdef.Path} 的 autoReferenced=true；可选模块必须 false，不能自动被所有程序集引用。");
                        string folder = asmdef.Folder;
                        foreach (CodeRules.AsmrefInfo asmref in asmrefs.Where(item =>
                                     item.Path.StartsWith(folder, StringComparison.Ordinal)))
                        {
                            if (asmref.Reference == assembly) continue;
                            // game-net 的 Transport/ 是 WebGL 原生传输（game-net-transport）：3a 起并进 Game，
                            // 不是网络模块源码；只放过这一处，Net 目录别处的 asmref 仍然红。
                            if (module.Id == "game-net" && asmref.Reference == "JunoFramework.Game" &&
                                asmref.Path.StartsWith(GameNetTransportFolder, StringComparison.Ordinal)) continue;
                            string scope = IsCoreAssembly(asmref.Reference) ? "核心" : "其它";
                            problems.Add($"{asmref.Path} 把模块 {module.Id} 目录并进{scope}程序集 {asmref.Reference}；" +
                                         $"模块目录必须由 {assembly} 覆盖。");
                        }
                    }
                }
            }
            return problems;
        }

        static bool IsCoreAssembly(string name) =>
            name == "JunoFramework.Game" || name == "JunoFramework.Game.Hot" || name == "JunoFramework.Game.Contracts" ||
            (!string.IsNullOrEmpty(name) && name.StartsWith("JunoFramework.Core.", StringComparison.Ordinal));

        /// <summary>defineConstraints 里的一个字符串可能是 "A || B" / "A &amp;&amp; B"；按标识符拆开找宏。</summary>
        static bool HasDefine(string constraint, string define) =>
            !string.IsNullOrEmpty(constraint) && DefineTokenSplit.Split(constraint).Contains(define);

        // ---- 配置读取 ----

        /// <summary>框架模块 + 游戏 JSON 的模块条目（只取归属检查要的 id/assemblies/probeAssemblies）。</summary>
        static List<OwnershipModule> LoadOwnershipModules(List<string> problems)
        {
            var modules = new List<OwnershipModule>();
            foreach (ModuleDefinition module in JunoFrameworkModuleCatalog.CreateFrameworkModules())
            {
                modules.Add(new OwnershipModule
                {
                    Id = module.Id,
                    Assemblies = new List<string>(module.Assemblies),
                });
            }

            var report = new ResolutionReport();
            if (!JunoFrameworkModulesConfig.TryLoad(JunoFrameworkModuleCatalog.ModulesPath, report, out JunoFrameworkModulesConfig.ModulesFile file))
            {
                problems.AddRange(report.Errors.Select(issue => issue.Message));
                return modules;
            }
            foreach (JunoFrameworkModulesConfig.ModuleConfig config in file.Modules ?? new List<JunoFrameworkModulesConfig.ModuleConfig>())
            {
                if (config == null || string.IsNullOrWhiteSpace(config.Id)) continue;
                OwnershipModule module = modules.FirstOrDefault(item => item.Id == config.Id);
                if (module == null)
                {
                    module = new OwnershipModule { Id = config.Id };
                    modules.Add(module);
                }
                if (config.Assemblies != null) module.Assemblies = new List<string>(config.Assemblies);
                module.ProbeAssemblies = config.ProbeAssemblies != null
                    ? new List<string>(config.ProbeAssemblies)
                    : new List<string>();
            }
            return modules;
        }

        static List<OwnershipModule> EnforcedModules(IEnumerable<OwnershipModule> modules) =>
            modules.Where(module => module.ProbeAssemblies.Count > 0 && !ExemptModuleIds.Contains(module.Id)).ToList();

        static List<CodeRules.AsmdefInfo> CloneAsmdefs(IEnumerable<CodeRules.AsmdefInfo> asmdefs) =>
            asmdefs.Select(asmdef => asmdef.Clone()).ToList();

        static string FolderOf(IEnumerable<CodeRules.AsmdefInfo> asmdefs, string name) =>
            asmdefs.FirstOrDefault(asmdef => asmdef.Name == name)?.Folder;

        // ---- 测试框架 ----

        static void Check(bool condition, string what)
        {
            if (condition)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {what}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL {what}");
            }
        }

        static string Join(IEnumerable<string> values)
        {
            List<string> list = values?.ToList() ?? new List<string>();
            return list.Count == 0 ? "（无）" : string.Join("；", list);
        }
    }
}
