using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 一次产品构建的 BuildPlan 作用域（构建计划的单所有者表）。
    /// - 持有当前产品计划，构建期间 <see cref="Current"/> 不为空；拒绝并发进入；
    /// - 唯一负责把产品/模块/测试/能力宏写进 PlayerSettings（构建前快照、Dispose 还原并核对）；
    ///   JUNOFRAMEWORK_OFFLINE 不写进 PlayerSettings，只由 PlayerBuild 通过 BuildPlayerOptions.extraScriptingDefines 给这次 Player 构建；
    /// - 按计划 NativePluginInventory 应用/还原模块原生插件的 PluginImporter（原生插件导入设置的单所有者）：
    ///   与本次构建平台匹配的插件按所属模块启用状态设 compatible + include delegate，AppUpdate 关闭时 WebGL jslib 不进包；
    ///   compatible 用 SaveAndReimport 落盘（BuildPlayer 读的是导入设置），Dispose 把 delegate 置回默认 true、compatible 回原值
    ///   并核对 .meta 与构建前快照一致。Unity 2022.3 的 <c>SetIncludeInBuildDelegate(null)</c> 会留下 null 项，之后
    ///   <c>ShouldIncludeInBuild()</c> 抛 NRE 并返回 false（§11 dry run，`TestOutput/3b-b/07/`），所以“清除”用返回 true 的静态
    ///   delegate 等效实现（无 delegate 时原生默认就是 true）。game-native 的库仍由 AndroidBackKeyBuild
    ///   这个已知第二所有者管理，本类跳过，留待后续统一处理；
    /// - 提供 <see cref="DistributionFor"/>/<see cref="TryCurrentPlan"/>：产品构建取计划，非产品工具按当前平台的在线产品解析（ProductDefaults，fail-closed）；
    /// - 提供热更名单：产品构建取计划的 hotOrder（按开发包/正式包过 DevOnly），没有产品计划时回退 AssetConventions.HotAssemblies。
    /// 其它全局状态各有自己的所有者：development/HybridCLR 归 CodeBuild.Session，frameTimingStats/activeProfile 归 PlayerBuild，
    /// 安卓 backend/ARM64/APK 归 ProductBuildRunner，分组和 ContentDistribution 归 AddressablesBuild/ContentDistribution。
    /// </summary>
    public sealed class BuildPlanScope : IDisposable
    {
        public const string OfflineDefine = "JUNOFRAMEWORK_OFFLINE";
        public const string UpdateNone = "None";
        public const string UpdateResources = "Resources";
        public const string UpdateCodeAndResources = "CodeAndResources";
        /// <summary>development 只允许 developmentProducts 列表里的 full 产品；这是唯一执行点的规则 ID。</summary>
        public const string DevFullOnlyRuleId = "BUILD-DEV-FULL-ONLY";
        /// <summary>game-native 的 Android 库另由 AndroidBackKeyBuild 在 BuildPlayer 预处理时设 include delegate；本类不处理，留待后续统一。</summary>
        const string DeferredPluginOwner = "game-native";
        const string ProductPrefix = "JUNOFRAMEWORK_PRODUCT_";
        const string ModulePrefix = "JUNOFRAMEWORK_MODULE_";
        const string TestProfilePrefix = "JUNOFRAMEWORK_TEST_PROFILE_";
        const string TestCapabilityPrefix = "JUNOFRAMEWORK_TEST_CAP_";

        static BuildPlanScope _current;

        /// <summary>当前正在执行的产品构建；没有产品构建时为 null（旧入口兼容路径）。</summary>
        public static BuildPlanScope Current => _current;

        /// <summary>
        /// 最近一次 <see cref="Enter(BuildPlan,bool,bool,string,out string)"/> 失败时调用方应上报的特定规则 ID
        /// （如 <see cref="DevFullOnlyRuleId"/>）；普通失败或进入成功为 null，调用方回退 BUILD-SCOPE。
        /// </summary>
        public static string FailureRuleId { get; private set; }

        public BuildPlan Plan { get; }
        public BuildTarget Target { get; }
        public bool Development { get; }
        public bool LocalTest { get; }
        public string OutputOverride { get; }
        public AssetConventions.DistributionMode Distribution { get; }

        /// <summary>
        /// Dispose 还原 PlayerSettings 宏/原生插件失败的原因；null 表示没改过或已核对一致
        /// （G6-S17，由 runner 汇总成 BUILD-RESTORE）。
        /// </summary>
        public string RestoreProblem { get; private set; }

        /// <summary>JUNOFRAMEWORK_OFFLINE 是否给这次 Player 构建（只走 extraScriptingDefines）。</summary>
        public bool OfflineGameplay => Plan.Product.OfflineGameplay;

        /// <summary>Addressables 的离线口径：update=None（没有远程 catalog/补丁），不取 OfflineGameplay。</summary>
        public bool AddressablesOffline => Plan.Product.Update == UpdateNone;

        /// <summary>
        /// 这次产品构建的分组唯一来源：local / resident / onDemand。Addressables 只处理这些分组，
        /// 计划外的分组在构建期间临时排除；旧入口没有计划时才回退 AssetConventions 的静态名单。
        /// </summary>
        public BuildPlanGroups Groups => Plan.Groups;

        /// <summary>
        /// 这次产品构建是否允许代码热更：只看构建计划的 update。
        /// CodeAndResources = 允许；Resources/None = 只资源（或完全离线），代码随包，即使平台后端是 IL2CPP 也不能生成 Code 热更内容。
        /// </summary>
        public bool CodeHotUpdate => Plan.Product.Update == UpdateCodeAndResources;

        public string ProductId => Plan.Product.Id;
        public string Update => Plan.Product.Update;
        public string TestProfile => Plan.Product.TestProfile;

        readonly NamedBuildTarget _namedTarget;
        readonly string _previousDefines;
        readonly List<PluginSettings> _plugins = new List<PluginSettings>();
        bool _definesChanged;
        bool _disposed;

        BuildPlanScope(BuildPlan plan, BuildTarget target, bool development, bool localTest, string outputOverride,
            AssetConventions.DistributionMode distribution)
        {
            Plan = plan;
            Target = target;
            Development = development;
            LocalTest = localTest;
            OutputOverride = outputOverride;
            Distribution = distribution;
            _namedTarget = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
            _previousDefines = PlayerSettings.GetScriptingDefineSymbols(_namedTarget) ?? "";
        }

        /// <summary>
        /// 进入产品构建作用域。并发/计划不是产品/平台或分发不合法时返回 null，原因在 problem，不修改任何全局状态。
        /// </summary>
        public static BuildPlanScope Enter(BuildPlan plan, bool development, bool localTest, string outputOverride,
            out string problem) =>
            Enter(plan, development, localTest, outputOverride, out problem, out _);

        /// <summary>
        /// 进入产品构建作用域（带规则 ID）。development 只允许 JSON <c>developmentProducts</c> 列表里的 full 产品：
        /// 不在列表里时 fail-closed，返回 null、ruleId = <see cref="DevFullOnlyRuleId"/>，且不改任何全局状态。
        /// 其它失败的 ruleId 为 null，调用方回退 BUILD-SCOPE。
        /// </summary>
        public static BuildPlanScope Enter(BuildPlan plan, bool development, bool localTest, string outputOverride,
            out string problem, out string ruleId)
        {
            problem = null;
            ruleId = null;
            FailureRuleId = null;
            if (_current != null)
            {
                problem = $"已有产品构建在执行（{_current.ProductId}），不能同时再开始一个。";
                return null;
            }
            if (plan == null || !plan.IsProduct || plan.Product == null)
            {
                problem = "BuildPlanScope 只接受产品 BuildPlan（editor-all 是合成 profile，不能当产品出包）。";
                return null;
            }
            if (development && !IsDevelopmentAllowed(plan))
            {
                ruleId = DevFullOnlyRuleId;
                FailureRuleId = ruleId;
                problem = $"产品 {plan.Product.Id} 不在 developmentProducts 列表里；-development 只允许列表中的 full 产品。" +
                          "把产品加进 ProjectSettings/JunoFrameworkModules.json 的 developmentProducts，或改用 release（-localTest true）。";
                return null;
            }
            if (!TryParseTarget(plan.Product.Platform, out BuildTarget target))
            {
                problem = $"产品 {plan.Product.Id} 的 platform \"{plan.Product.Platform}\" 不是有效的 BuildTarget。";
                return null;
            }
            if (!TryParseDistribution(plan.Product.Distribution, out AssetConventions.DistributionMode distribution))
            {
                problem = $"产品 {plan.Product.Id} 的 distribution \"{plan.Product.Distribution}\" 不是 Web/Mobile/Standalone。";
                return null;
            }

            var scope = new BuildPlanScope(plan, target, development, localTest, outputOverride, distribution);
            try
            {
                scope.ApplyDefines();
                scope.ApplyPlugins();
            }
            catch (Exception e)
            {
                scope.RestorePlugins();
                scope.RestoreDefines();
                problem = $"准备构建设置失败：{e.Message}";
                if (scope.RestoreProblem != null)
                    problem += $"；回滚也失败：{scope.RestoreProblem}";
                return null;
            }
            _current = scope;
            Debug.Log($"[Build] BuildPlanScope 进入：product={scope.ProductId} platform={scope.Target} " +
                      $"distribution={scope.Distribution} update={scope.Update} offlineGameplay={scope.OfflineGameplay} " +
                      $"testProfile={scope.TestProfile}；本次 PlayerSettings 宏：{scope.AppliedDefinesForLog()}");
            return scope;
        }

        /// <summary>
        /// 非产品工具（远程完整构建/热更构建/preflight/正式包内容检查等）的计划来源：有产品构建时用当前 scope 的计划；
        /// 没有时按当前平台的在线产品解析（<see cref="ProductDefaults"/>，fail-closed）。
        /// 返回 false 时 problem 是可操作原因，调用方必须中止，不能继续用旧的平台级分发。
        /// </summary>
        public static bool TryCurrentPlan(BuildTarget target, out BuildPlan plan, out string problem)
        {
            if (_current != null)
            {
                plan = _current.Plan;
                problem = null;
                return true;
            }
            return ProductDefaults.TryOnlinePlanFor(target, out plan, out problem);
        }

        /// <summary>产品构建的分发方式；没有产品构建时按当前平台的在线产品解析（ProductDefaults，fail-closed）。</summary>
        public static AssetConventions.DistributionMode DistributionFor(BuildTarget target) =>
            _current != null ? _current.Distribution : ProductDefaults.OnlineDistributionFor(target);

        /// <summary>
        /// 本次构建的热更程序集：产品构建直接按 BuildPlan.HotUpdate.HotOrder 的显式顺序过滤 DevOnly，
        /// 这份顺序同时驱动 HybridCLR 名单、CodeBuild 编译和 CodeSmokeTest.AssemblyOrder；
        /// 没有产品计划（旧入口兼容）时才回退 AssetConventions.HotAssemblies（A-4/B 删除）。
        /// </summary>
        internal static List<string> HotAssembliesForBuild(bool development)
        {
            var scope = _current;
            if (scope == null) return ExistingHotOrder(development);
            return scope.Plan.HotUpdate.HotOrder
                .Where(entry => development || !entry.DevOnly)
                .Select(entry => entry.Name)
                .ToList();
        }

        /// <summary>旧入口兼容名单：没有 BuildPlan 时按 AssetConventions.HotAssemblies（A-4/B 删除）。</summary>
        static List<string> ExistingHotOrder(bool development) =>
            AssetConventions.HotAssemblies
                .Where(assembly => development || !assembly.DevOnly)
                .Select(assembly => assembly.Name)
                .ToList();

        /// <summary>把产品宏合并进 PlayerSettings：保留与产品无关的既有宏，替换所有 PRODUCTQ_* 产品/模块/测试宏。</summary>
        void ApplyDefines()
        {
            var merged = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string define in Split(_previousDefines))
                if (!IsGeneratedDefine(define)) merged.Add(define);

            foreach (string define in Plan.Defines ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(define)) continue;
                // JUNOFRAMEWORK_OFFLINE 只给这次 BuildPlayer，不写进 PlayerSettings（Editor 保持联网编译）。
                if (define == OfflineDefine) continue;
                merged.Add(define);
            }

            string desired = string.Join(";", merged);
            if (desired == _previousDefines) return;
            // 先记"改过"再写。Set 成功但读回不一致、或 Set 中途抛异常时，Enter 的 catch 才会去还原；
            // 原来置在核对之后，读回失败直接抛出却没有 Restore，产品宏就留在 PlayerSettings 里了。
            _definesChanged = true;
            DefineFailureForTest?.Invoke(0);
            PlayerSettings.SetScriptingDefineSymbols(_namedTarget, desired);
            DefineFailureForTest?.Invoke(1);
            string read = PlayerSettings.GetScriptingDefineSymbols(_namedTarget) ?? "";
            if (read != desired)
                throw new InvalidOperationException($"PlayerSettings 宏写回后读到的不是写入值（期望 {desired}，实际 {read}）。");
        }

        /// <summary>测试用：写宏前（0）/写后读回前（1）抛异常；正常构建为 null。</summary>
        internal static Action<int> DefineFailureForTest;

        /// <summary>测试用：Dispose 还原宏时抛异常（G6-S17 失败注入）；正常构建为 null。</summary>
        internal static Action RestoreFailureForTest;

        void RestoreDefines()
        {
            if (!_definesChanged) return;
            _definesChanged = false;
            try
            {
                RestoreFailureForTest?.Invoke();
                PlayerSettings.SetScriptingDefineSymbols(_namedTarget, _previousDefines);
                string read = PlayerSettings.GetScriptingDefineSymbols(_namedTarget) ?? "";
                if (read != _previousDefines)
                {
                    AppendRestoreProblem($"PlayerSettings 宏应为 \"{_previousDefines}\"，实际 \"{read}\"");
                    Debug.LogError($"[Build] BuildPlanScope 状态还原失败：PlayerSettings 宏应为 \"{_previousDefines}\"，实际 \"{read}\"。");
                }
                else
                {
                    // 只写回内存不够：ProjectSettings.asset 里序列化的还是出包时的产品宏，
                    // 下次启动 Unity 会把它们当基线（E-11 状态一致性）。
                    AssetDatabase.SaveAssets();
                    Debug.Log($"[Build] BuildPlanScope 状态还原：product={ProductId} 的 PlayerSettings 宏已恢复并落盘。");
                }
            }
            catch (Exception e)
            {
                AppendRestoreProblem($"恢复 PlayerSettings 宏时出错：{e.Message}");
                Debug.LogError($"[Build] BuildPlanScope 状态还原失败：恢复 PlayerSettings 宏时出错：{e.Message}");
            }
        }

        /// <summary>把一次还原失败追加进 <see cref="RestoreProblem"/>（宏和插件都可能失败，不能互相覆盖）。</summary>
        void AppendRestoreProblem(string message)
        {
            RestoreProblem = string.IsNullOrEmpty(RestoreProblem) ? message : $"{RestoreProblem}；{message}";
        }

        /// <summary>
        /// 按 plan 的 NativePluginInventory 应用 PluginImporter（原生插件导入设置的单所有者，BuildPlayer 之前）：
        /// - 只处理 platforms 含本次构建平台的插件，其它平台的 importer 一概不碰；
        /// - 同一 path 被多个模块声明时按“任一模块启用”算启用；
        /// - 启用 → compatible=true + include delegate=true；未启用 → compatible=false + delegate=false；
        /// - game-native 的库有已知第二所有者 AndroidBackKeyBuild，G3 跳过（B2 合并）；
        /// - compatible 变化用 <see cref="AssetImporter.SaveAndReimport"/> 落盘（BuildPlayer 读导入设置；该方法会换掉
        ///   importer 实例，之后必须重新 GetAtPath），delegate 只在内存里，由 <see cref="RestorePlugins"/> 置回默认 true。
        /// </summary>
        void ApplyPlugins()
        {
            var inventory = Plan.NativePluginInventory ?? new List<BuildPlanNativePluginInventory>();
            var targets = new Dictionary<string, PluginTarget>(StringComparer.Ordinal);
            foreach (BuildPlanNativePluginInventory entry in inventory)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Path)) continue;
                if (entry.Platforms == null ||
                    !entry.Platforms.Any(platform => string.Equals(platform, Target.ToString(), StringComparison.Ordinal)))
                    continue;
                string path = entry.Path.Replace('\\', '/');
                if (!targets.TryGetValue(path, out PluginTarget target))
                {
                    target = new PluginTarget { Path = path };
                    targets.Add(path, target);
                }
                target.Enabled |= entry.Enabled;
                if (!target.Owners.Contains(entry.Owner)) target.Owners.Add(entry.Owner);
            }
            if (targets.Count == 0)
            {
                Debug.Log($"[Build] PluginImporter：inventory {inventory.Count} 条，没有属于 {Target} 的模块插件。");
                return;
            }
            foreach (PluginTarget target in targets.Values.OrderBy(value => value.Path, StringComparer.Ordinal))
            {
                if (target.Owners.Contains(DeferredPluginOwner))
                {
                    Debug.Log($"[Build] PluginImporter：{target.Path} 属于 {DeferredPluginOwner}，" +
                              "由 AndroidBackKeyBuild 第二所有者管理，G3 不应用（B2 合并）。");
                    continue;
                }
                var importer = AssetImporter.GetAtPath(target.Path) as PluginImporter;
                if (importer == null)
                {
                    string message = $"计划里的原生插件 {target.Path}（owner={string.Join(",", target.Owners)}）找不到 PluginImporter。";
                    if (target.Enabled) throw new InvalidOperationException(message);
                    Debug.LogWarning($"[Build] PluginImporter：{message}未启用，跳过。");
                    continue;
                }
                var settings = new PluginSettings
                {
                    Path = target.Path,
                    MetaPath = BuildPaths.Resolve(target.Path + ".meta"),
                    OriginalCompatible = importer.GetCompatibleWithPlatform(Target),
                };
                if (File.Exists(settings.MetaPath))
                    settings.MetaBefore = File.ReadAllBytes(settings.MetaPath);
                settings.CompatibleChanged = settings.OriginalCompatible != target.Enabled;
                _plugins.Add(settings);
                bool include = target.Enabled;
                importer.SetIncludeInBuildDelegate(_ => include);
                if (settings.CompatibleChanged)
                {
                    importer.SetCompatibleWithPlatform(Target, include);
                    importer.SaveAndReimport();
                    importer = AssetImporter.GetAtPath(target.Path) as PluginImporter;
                    if (importer == null)
                        throw new InvalidOperationException($"原生插件 {target.Path} 落盘后找不到 PluginImporter。");
                }
                bool compatible = importer.GetCompatibleWithPlatform(Target);
                bool shouldInclude = importer.ShouldIncludeInBuild();
                if (compatible != include || shouldInclude != include)
                    throw new InvalidOperationException(
                        $"原生插件 {target.Path} 应用后状态不符：{Target} compatible 应为 {include} 实际 {compatible}；" +
                        $"include 应为 {include} 实际 {shouldInclude}。");
                Debug.Log($"[Build] PluginImporter：{target.Path}（owner={string.Join(",", target.Owners)}，" +
                          $"{Target} compatible {settings.OriginalCompatible}→{compatible}，include delegate={shouldInclude}，" +
                          $"meta={(settings.CompatibleChanged ? "已落盘" : "未变")}）");
            }
        }

        /// <summary>测试用：Dispose 还原原生插件设置时抛异常（失败注入）；正常构建为 null。</summary>
        internal static Action PluginRestoreFailureForTest;

        /// <summary>
        /// 还原 <see cref="ApplyPlugins"/> 改过的 PluginImporter：delegate 置回默认 true、compatible 回快照值并用
        /// <see cref="AssetImporter.SaveAndReimport"/> 落盘，再逐个核对 compatible、include 与 .meta 字节快照。
        /// Unity 2022.3 的 <c>SetIncludeInBuildDelegate(null)</c> 会留下 null 项，之后 <c>ShouldIncludeInBuild()</c> 抛 NRE
        /// 并返回 false，所以用 <see cref="IncludeByDefault"/> 等效“清除”（无 delegate 时原生默认 true，§11 dry run）。
        /// 失败汇总进 <see cref="RestoreProblem"/>，由 runner 变成 BUILD-RESTORE。游戏原生库（game-native）从未应用，不在还原范围。
        /// </summary>
        void RestorePlugins()
        {
            if (_plugins.Count == 0) return;
            var errors = new List<string>();
            foreach (PluginSettings settings in _plugins)
            {
                try
                {
                    var importer = AssetImporter.GetAtPath(settings.Path) as PluginImporter;
                    if (importer == null)
                    {
                        errors.Add($"{settings.Path} 找不到 PluginImporter");
                        continue;
                    }
                    importer.SetIncludeInBuildDelegate(IncludeByDefault);
                    if (settings.CompatibleChanged)
                    {
                        importer.SetCompatibleWithPlatform(Target, settings.OriginalCompatible);
                        importer.SaveAndReimport();
                        importer = AssetImporter.GetAtPath(settings.Path) as PluginImporter;
                        if (importer == null)
                        {
                            errors.Add($"{settings.Path} 还原落盘后找不到 PluginImporter");
                            continue;
                        }
                    }
                    bool compatible = importer.GetCompatibleWithPlatform(Target);
                    bool shouldInclude = importer.ShouldIncludeInBuild();
                    if (compatible != settings.OriginalCompatible)
                        errors.Add($"{settings.Path} 的 {Target} compatible 应为 {settings.OriginalCompatible}，实际 {compatible}");
                    if (!shouldInclude)
                        errors.Add($"{settings.Path} 的 include delegate 应恢复默认 true，实际 ShouldIncludeInBuild=false");
                }
                catch (Exception e)
                {
                    errors.Add($"{settings.Path}：恢复插件设置出错：{e.Message}");
                }
            }
            try
            {
                PluginRestoreFailureForTest?.Invoke();
            }
            catch (Exception e)
            {
                errors.Add($"（测试注入）还原原生插件失败：{e.Message}");
            }
            foreach (PluginSettings settings in _plugins)
                EnsurePluginMetaRestored(settings, errors);
            int count = _plugins.Count;
            _plugins.Clear();
            if (errors.Count > 0)
            {
                string problem = $"原生插件：{string.Join("；", errors)}";
                AppendRestoreProblem(problem);
                Debug.LogError($"[Build] BuildPlanScope 状态还原失败：{problem}");
            }
            else
            {
                Debug.Log($"[Build] PluginImporter 状态还原：{count} 个原生插件 delegate 回默认 true、compatible 回原值、.meta 与构建前快照一致。");
            }
        }

        /// <summary>
        /// “清除” include delegate 的等效实现：Unity 2022.3 的 <c>SetIncludeInBuildDelegate(null)</c> 只把静态表里该路径的值
        /// 改成 null，之后 <c>ShouldIncludeInBuild()</c> 调这个 null delegate 会抛 NRE 并当作不包含；表里没有该路径时原生默认
        /// 返回 true。因此用一个静态、无捕获、恒返回 true 的 delegate 恢复默认行为（域重新加载后静态表自身会清空）。
        /// </summary>
        static bool IncludeByDefault(string path) => true;

        /// <summary>核对 .meta 与构建前快照；不一致时按快照字节回写并重新导入，仍不一致才记问题。</summary>
        static void EnsurePluginMetaRestored(PluginSettings settings, List<string> errors)
        {
            if (settings.MetaBefore == null) return;
            try
            {
                if (File.Exists(settings.MetaPath) &&
                    File.ReadAllBytes(settings.MetaPath).SequenceEqual(settings.MetaBefore))
                    return;
                File.WriteAllBytes(settings.MetaPath, settings.MetaBefore);
                AssetDatabase.ImportAsset(settings.Path, ImportAssetOptions.ForceUpdate);
                if (File.Exists(settings.MetaPath) &&
                    File.ReadAllBytes(settings.MetaPath).SequenceEqual(settings.MetaBefore))
                {
                    Debug.LogWarning($"[Build] PluginImporter：{settings.Path} 的 .meta 与快照不一致，已按构建前字节恢复。");
                    return;
                }
                errors.Add($"{settings.Path} 的 .meta 未能恢复成构建前内容：{settings.MetaPath}");
            }
            catch (Exception e)
            {
                errors.Add($"{settings.Path} 恢复 .meta 出错：{e.Message}");
            }
        }

        /// <summary>一次构建要门控的一个插件（inventory 同 path 合并后）。</summary>
        sealed class PluginTarget
        {
            public string Path;
            public readonly List<string> Owners = new List<string>();
            public bool Enabled;
        }

        /// <summary>一个插件的还原快照：原 compatible 值与构建前 .meta 字节。</summary>
        sealed class PluginSettings
        {
            public string Path;
            public string MetaPath;
            public byte[] MetaBefore;
            public bool OriginalCompatible;
            public bool CompatibleChanged;
        }

        string AppliedDefinesForLog()
        {
            string read = PlayerSettings.GetScriptingDefineSymbols(_namedTarget) ?? "";
            return read.Length == 0 ? "（空）" : read;
        }

        static bool IsGeneratedDefine(string define) =>
            define == OfflineDefine ||
            define.StartsWith(ProductPrefix, StringComparison.Ordinal) ||
            define.StartsWith(ModulePrefix, StringComparison.Ordinal) ||
            define.StartsWith(TestProfilePrefix, StringComparison.Ordinal) ||
            define.StartsWith(TestCapabilityPrefix, StringComparison.Ordinal);

        static IEnumerable<string> Split(string defines) =>
            (defines ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim())
                .Where(value => value.Length > 0);

        /// <summary>development 白名单：列表缺字段/为 null 时按空列表 fail-closed；不按模块数量推断 full。</summary>
        static bool IsDevelopmentAllowed(BuildPlan plan) =>
            plan.DevelopmentProducts != null && plan.DevelopmentProducts.Contains(plan.Product.Id);

        /// <summary>严格解析产品平台（只接受枚举名，不接受数字别名；和 Resolver 的 platform 写入口径一致）。</summary>
        public static bool TryParseTarget(string value, out BuildTarget target)
        {
            target = default;
            return !string.IsNullOrWhiteSpace(value) &&
                   Enum.TryParse(value, out target) &&
                   Enum.IsDefined(typeof(BuildTarget), target) &&
                   target.ToString() == value;
        }

        /// <summary>严格解析分发方式（只接受 Web/Mobile/Standalone，不接受数字/组合值）。</summary>
        public static bool TryParseDistribution(string value, out AssetConventions.DistributionMode distribution)
        {
            distribution = default;
            return !string.IsNullOrWhiteSpace(value) &&
                   Enum.TryParse(value, out distribution) &&
                   Enum.IsDefined(typeof(AssetConventions.DistributionMode), distribution) &&
                   distribution.ToString() == value;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // 插件先还原：它只影响这次构建的打包集合；宏后还原（宏失败也不会漏掉插件）。
            RestorePlugins();
            RestoreDefines();
            if (_current == this) _current = null;
        }
    }
}
