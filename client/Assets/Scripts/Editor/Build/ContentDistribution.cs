using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using DistributionMode = JunoFramework.EditorTools.AssetConventions.DistributionMode;

namespace JunoFramework.EditorTools
{

    /// <summary>
    /// 构建时按当前平台的分发方式，临时把每个分组设成进安装包或放远程，构建完改回。
    /// 来历：第 13 项。每个分组按它所在的层（BuildPlan.Groups 的 local/resident/onDemand）和方式决定进包还是远程，
    /// 进包的用 Local.BuildPath / Local.LoadPath、发版后不可改（Cannot Change Post Release），远程的用 Remote 路径、可以热更；其他设置不动。
    /// 没有产品构建（远程完整构建/热更构建等非产品工具）时按当前平台的在线产品解析计划和分组（ProductDefaults，fail-closed）。
    /// 项目里的分组始终是基准设置（启动层进包、其余远程，和网页式一样），校验器第 9 条照旧检查基准，所以构建中途崩溃没还原会被拦下
    /// （"分组套用本地远程模板"能恢复）。完整构建和热更构建都用它（AddressablesBuild），热更时的方式要和发版时一样：存档按方式分开。
    /// </summary>
    public static class ContentDistribution
    {
        /// <summary>
        /// 每个分组这次进不进包（没有打包设置的分组，比如 Built In Data，不在里面）。
        /// 产品构建只取 BuildPlan.Groups；没有产品构建（非产品工具）时按当前平台在线产品的计划分组（ProductDefaults，fail-closed）。
        /// </summary>
        public static List<(AddressableAssetGroup Group, bool InPackage)> Plan(AddressableAssetSettings settings, DistributionMode mode) =>
            Plan(settings, mode, CurrentPlanGroups());

        /// <summary>带显式分组来源的 Plan：产品路径传 BuildPlan.Groups，非产品路径传解析出的在线产品计划分组。</summary>
        internal static List<(AddressableAssetGroup Group, bool InPackage)> Plan(AddressableAssetSettings settings,
            DistributionMode mode, BuildPlanGroups groups)
        {
            if (groups == null)
                throw new InvalidOperationException("没有构建计划分组：非产品路径也要先解析当前平台的在线产品（ProductDefaults）。");

            var layers = LayerMap(groups);
            return settings.groups
                .Where(g => g != null && g.GetSchema<BundledAssetGroupSchema>() != null && layers.ContainsKey(g.Name))
                .Select(g => (g, AssetConventions.IsInPackage(layers[g.Name], mode)))
                .ToList();
        }

        /// <summary>产品计划里的分组名（local + resident + onDemand），去重后的顺序合集；旧入口返回空。</summary>
        internal static List<string> PlanGroupNames(BuildPlanGroups groups)
        {
            var result = new List<string>();
            if (groups == null) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in (groups.Local ?? new List<string>())
                         .Concat(groups.Resident ?? new List<string>())
                         .Concat(groups.OnDemand ?? new List<string>()))
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name)) result.Add(name);
            return result;
        }

        /// <summary>plan 分组名 → 层。重复、空名只留第一次，Check 会另外报错。</summary>
        static Dictionary<string, AssetConventions.ContentLayer> LayerMap(BuildPlanGroups groups)
        {
            var layers = new Dictionary<string, AssetConventions.ContentLayer>(StringComparer.Ordinal);
            void Add(IEnumerable<string> names, AssetConventions.ContentLayer layer)
            {
                foreach (string name in names ?? new List<string>())
                    if (!string.IsNullOrWhiteSpace(name) && !layers.ContainsKey(name)) layers[name] = layer;
            }
            Add(groups.Local, AssetConventions.ContentLayer.Boot);
            Add(groups.Resident, AssetConventions.ContentLayer.Resident);
            Add(groups.OnDemand, AssetConventions.ContentLayer.OnDemand);
            return layers;
        }

        /// <summary>计划内分组之外、仍在 Addressables 设置里且会参与构建（有打包设置）的分组；构建时临时排除并记录。</summary>
        internal static List<string> OutsidePlan(AddressableAssetSettings settings, BuildPlanGroups groups)
        {
            if (settings == null || groups == null) return new List<string>();
            var wanted = new HashSet<string>(PlanGroupNames(groups), StringComparer.Ordinal);
            return settings.groups
                .Where(g => g != null && g.GetSchema<BundledAssetGroupSchema>() != null && !wanted.Contains(g.Name))
                .Select(g => g.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>一行说明：方式、进包的分组、远程的分组；产品路径还列出被计划排除的分组。</summary>
        public static string Describe(AddressableAssetSettings settings, DistributionMode mode) =>
            Describe(settings, mode, CurrentPlanGroups());

        internal static string Describe(AddressableAssetSettings settings, DistributionMode mode, BuildPlanGroups groups)
        {
            var plan = Plan(settings, mode, groups);
            string Names(bool inPackage)
            {
                var names = plan.Where(p => p.InPackage == inPackage).Select(p => p.Group.Name).ToList();
                return names.Count > 0 ? string.Join("、", names) : "无";
            }
            string line = $"{AssetConventions.DistributionName(mode)}；进包：{Names(true)}；远程：{Names(false)}";
            if (groups == null) return line;
            var outside = OutsidePlan(settings, groups);
            return outside.Count == 0
                ? line + "；计划外分组：无"
                : line + $"；计划外分组（本次构建排除）：{string.Join("、", outside)}";
        }

        /// <summary>
        /// 构建前的检查：分组都在、每个分组都有热更设置（ContentUpdateGroupSchema）。
        /// 没有产品构建时按当前平台的在线产品解析分发和分组（ProductDefaults，fail-closed）。
        /// </summary>
        public static bool Check(AddressableAssetSettings settings, BuildTarget target, out string problem)
        {
            if (!BuildPlanScope.TryCurrentPlan(target, out BuildPlan plan, out problem)) return false;
            if (!BuildPlanScope.TryParseDistribution(plan.Product.Distribution, out DistributionMode mode))
            {
                problem = $"产品 {plan.Product.Id} 的 distribution \"{plan.Product.Distribution}\" 不是 Web/Mobile/Standalone。";
                return false;
            }
            return Check(settings, target, mode, plan.Groups, out problem);
        }

        /// <summary>
        /// 带显式分发方式的检查：产品构建的分发来自 BuildPlan；分组取该目标的当前/在线产品计划。
        /// </summary>
        public static bool Check(AddressableAssetSettings settings, BuildTarget target,
            DistributionMode mode, out string problem)
        {
            if (!BuildPlanScope.TryCurrentPlan(target, out BuildPlan plan, out problem)) return false;
            return Check(settings, target, mode, plan.Groups, out problem);
        }

        internal static bool Check(AddressableAssetSettings settings, BuildTarget target,
            DistributionMode mode, BuildPlanGroups groups, out string problem)
        {
            problem = null;
            if (settings == null)
            {
                problem = "找不到 Addressables 设置。";
                return false;
            }
            if (groups == null)
            {
                problem = "没有构建计划分组：非产品路径也要先解析当前平台的在线产品（ProductDefaults）。";
                return false;
            }

            var duplicates = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in (groups.Local ?? new List<string>()).Concat(groups.Resident ?? new List<string>())
                         .Concat(groups.OnDemand ?? new List<string>()))
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!seen.Add(name)) duplicates.Add(name);
            }
            var wanted = PlanGroupNames(groups);
            if (duplicates.Count > 0)
            {
                problem = $"产品计划里同一个分组被声明了多次：{string.Join("、", duplicates.Distinct())}。" +
                          "local/resident/onDemand 每个分组只能出现一次（检查 JunoFrameworkModules.json 的模块分组声明）。";
                return false;
            }
            if (wanted.Count == 0)
            {
                problem = "产品计划里没有任何 Addressables 分组（local/resident/onDemand 都是空的）。";
                return false;
            }

            var missing = wanted.Where(name => settings.FindGroup(name) == null).ToList();
            if (missing.Count > 0)
            {
                problem = $"构建计划（BuildPlan.Groups）里的分组不在 Addressables 设置里：{string.Join("、", missing)}。" +
                          "检查 JunoFrameworkModules.json 的模块分组声明和 Addressables 分组名";
                return false;
            }
            var noBundleSchema = wanted.Where(name => settings.FindGroup(name)?.GetSchema<BundledAssetGroupSchema>() == null).ToList();
            if (noBundleSchema.Count > 0)
            {
                problem = $"这些分组没有打包设置（BundledAssetGroupSchema），不能按分发方式切换：{string.Join("、", noBundleSchema)}。";
                return false;
            }
            var noUpdateSchema = Plan(settings, DistributionMode.Web, groups)
                .Where(p => p.Group.GetSchema<ContentUpdateGroupSchema>() == null).Select(p => p.Group.Name).ToList();
            if (noUpdateSchema.Count > 0)
            {
                problem = $"这些分组没有 Content Update 设置（ContentUpdateGroupSchema），切换不了发版后可不可改：{string.Join("、", noUpdateSchema)}。用\"分组套用本地远程模板\"修正";
                return false;
            }
            return true;
        }

        /// <summary>
        /// 当前构建计划的分组：产品构建用 scope 的计划；没有产品构建（非产品工具）时按当前平台在线产品解析
        /// （ProductDefaults，fail-closed：未知平台/解析失败抛可操作异常）。
        /// </summary>
        static BuildPlanGroups CurrentPlanGroups() =>
            BuildPlanScope.Current?.Plan?.Groups ?? ProductDefaults.OnlinePlanFor(EditorUserBuildSettings.activeBuildTarget).Groups;


        /// <summary>
        /// 按方式临时切换分组，Dispose 时还原：内存里的值改回去、存盘，再逐字节核对这次改过的分组设置文件，和切换前不一样就写回切换前的内容
        /// （构建过程中 Addressables 可能把临时值存了盘）。和项目设置一样的分组不动；网页式下什么都不改。
        /// 先调 Check 确认能切换。
        /// </summary>
        public static IDisposable Apply(AddressableAssetSettings settings, DistributionMode mode)
        {
            string localBuild = VariableId(settings, AssetConventions.LocalBuildPath);
            string localLoad = VariableId(settings, AssetConventions.LocalLoadPath);
            string remoteBuild = VariableId(settings, AssetConventions.RemoteBuildPath);
            string remoteLoad = VariableId(settings, AssetConventions.RemoteLoadPath);

            var restores = new List<Action>();
            var schemas = new List<ScriptableObject>();
            var files = new Dictionary<string, byte[]>();
            var switched = new List<string>();
            int setStep = 0; // 测试注入用：跨分组连续计数，第 4 次是第二个分组的 LoadPath

            // 反向还原已切换的分组；每步 try/catch，避免还原时的异常盖掉原始异常。
            // suppressErrors：正在处理构建中途的异常时只记日志，不改抛原始异常。
            void RestoreNow(bool suppressErrors)
            {
                Exception first = null;
                void Step(string what, Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"[Build] 分发方式：还原时{what}失败：{e.Message}");
                        first ??= e;
                    }
                }

                for (int i = restores.Count - 1; i >= 0; i--) Step("分组设置", restores[i]);
                foreach (var schema in schemas)
                {
                    var target = schema;
                    Step($"保存分组设置 {target.name}", () =>
                    {
                        EditorUtility.SetDirty(target);
                        AssetDatabase.SaveAssetIfDirty(target);
                    });
                }
                var rewritten = new List<string>();
                foreach (var pair in files)
                {
                    Step($"写回分组设置文件 {pair.Key}", () =>
                    {
                        if (File.Exists(pair.Key) && File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)) return;
                        File.WriteAllBytes(pair.Key, pair.Value);
                        AssetDatabase.ImportAsset(pair.Key, ImportAssetOptions.ForceUpdate);
                        rewritten.Add(pair.Key);
                    });
                }
                LastRewrittenFiles = rewritten.Count;
                if (rewritten.Count > 0)
                    Debug.LogWarning($"[Build] 分发方式：还原后这些分组设置文件和构建前不一样，已写回构建前的内容：{string.Join("、", rewritten)}");
                else if (switched.Count > 0)
                    Debug.Log($"[Build] 分发方式：已还原 {switched.Count} 个分组的设置（文件和构建前一致）。");

                if (!suppressErrors && first != null) throw first;
            }

            try
            {
                foreach (var (group, inPackage) in Plan(settings, mode))
                {
                    var bundled = group.GetSchema<BundledAssetGroupSchema>();
                    var update = group.GetSchema<ContentUpdateGroupSchema>();
                    string buildId = inPackage ? localBuild : remoteBuild;
                    string loadId = inPackage ? localLoad : remoteLoad;
                    if (bundled.BuildPath.Id == buildId && bundled.LoadPath.Id == loadId && update.StaticContent == inPackage) continue;

                    foreach (ScriptableObject schema in new ScriptableObject[] { bundled, update })
                    {
                        string path = AssetDatabase.GetAssetPath(schema);
                        if (!string.IsNullOrEmpty(path) && File.Exists(path)) files[path] = File.ReadAllBytes(path);
                        schemas.Add(schema);
                    }
                    string oldBuild = bundled.BuildPath.Id, oldLoad = bundled.LoadPath.Id;
                    bool oldStatic = update.StaticContent;
                    // 先记还原动作再改值：改到一半抛异常时，这个分组也已经能还原。
                    restores.Add(() =>
                    {
                        bundled.BuildPath.SetVariableById(settings, oldBuild);
                        bundled.LoadPath.SetVariableById(settings, oldLoad);
                        update.StaticContent = oldStatic;
                    });
                    SetFailureForTest?.Invoke(setStep++);
                    bundled.BuildPath.SetVariableById(settings, buildId);
                    SetFailureForTest?.Invoke(setStep++);
                    bundled.LoadPath.SetVariableById(settings, loadId);
                    SetFailureForTest?.Invoke(setStep++);
                    update.StaticContent = inPackage;
                    switched.Add($"{group.Name}→{(inPackage ? "进包" : "远程")}");
                }
            }
            catch
            {
                RestoreNow(suppressErrors: true);
                throw;
            }

            Debug.Log($"[Build] 分发方式：{Describe(settings, mode)}" +
                      (switched.Count > 0 ? $"。临时切换 {switched.Count} 个分组（{string.Join("、", switched)}），构建完还原" : "。分组设置和项目里一样，不用切换"));
            return new Restore(() => RestoreNow(suppressErrors: false));
        }

        /// <summary>最近一次还原时，存盘后和切换前不一样、只好写回原内容的文件数。正常应该是 0（正反例检查它）。</summary>
        public static int LastRewrittenFiles { get; private set; }

        /// <summary>测试用：第 step 次设置分组（每组的 BuildPath / LoadPath / StaticContent 各算一次）前抛异常（正常构建为 null）。</summary>
        internal static Action<int> SetFailureForTest;

        static string VariableId(AddressableAssetSettings settings, string variableName) =>
            settings.profileSettings.GetProfileDataByName(variableName)?.Id ?? throw new InvalidOperationException($"profile 里没有变量 {variableName}");

        sealed class Restore : IDisposable
        {
            Action _action;
            public Restore(Action action) => _action = action;

            public void Dispose()
            {
                _action?.Invoke();
                _action = null;
            }
        }
    }
}
