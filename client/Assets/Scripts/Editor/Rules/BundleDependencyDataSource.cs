using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets.Build.Layout;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// bundle 级数据源：读构建后的 BuildLayout，报告真实 bundle 边界上的主机、bundle 环和重复信息。
    /// 文件缺失、坏、空、旧或平台不符时回退组级近似，并明确标注原因，绝不把旧/坏 layout 冒充真实结果（plan §4.3/§4.7）。
    /// 解析只读 BuildLayout 对象，不移动资源、不改分组；合成夹具可通过 internal ScanLayout 直接注入内存对象。
    /// </summary>
    public sealed class BundleDependencyDataSource : IDependencyDataSource
    {
        public const string Tag = "[AddressablesDeps]";

        /// <summary>BuiltInBundles 没有对应的 Addressables 分组，报告里用这个伪组名。</summary>
        public const string BuiltInPseudoGroup = "BuiltInBundles";

        /// <summary>带时间戳的 BuildLayout 目录（Addressables 1.22.3 BuildLayoutGenerationTask 写这里）。</summary>
        public const string BuildReportsFolder = "Library/com.unity.addressables/BuildReports";

        /// <summary>legacy layout 路径；只在没有带时间戳文件时作便利回退。</summary>
        public const string LegacyLayoutPath = "Library/com.unity.addressables/buildlayout.json";

        /// <summary>BuildStart 序列化到 layout 只有秒级精度；比较构建开始时间时留 2 秒容差。</summary>
        public const double BuildStartToleranceSeconds = 2.0;

        const string Source = "构建产物（BuildLayout）";
        const string UnknownGroup = "（未知分组）";
        const string UnknownBundle = "（未命名 bundle）";

        static readonly string SharedPrefix =
            AssetConventions.GroupPrefixes.First(name => name == "Shared") + "_";

        /// <summary>接口入口：按请求里的构建开始时间做有效期检查；没有时间时只校验文件内容/平台，不误判“旧”。</summary>
        public DependencyScanResult Scan(AddressableAssetSettings settings, DependencyScanRequest request) =>
            ScanDetails(settings, request?.BuildStartedAt, null, null, false).Result;

        /// <summary>
        /// 完整扫描：选最新 layout → Open/ReadFull → 有效性检查 → 遍历 bundle → 回退组级（失败时）。
        /// layoutPath 显式传入时只读这个文件（夹具/证据用）；budget 为 null 时读 ContentBudgetConfig.Load()。
        /// buildStartedAt 由调用方（Probe/构建后自动扫描）传入时才检查“layout 是否旧于本次构建”。
        /// </summary>
        public BundleDependencyScanDetails ScanDetails(AddressableAssetSettings settings, DateTime? buildStartedAt = null,
            string layoutPath = null, ContentBudgetConfig budget = null, bool includeAll = false)
        {
            var total = Stopwatch.StartNew();
            string selected;
            bool legacy = false;
            string selectionProblem = null;
            if (string.IsNullOrEmpty(layoutPath))
            {
                selected = FindLatestLayout(out legacy, out selectionProblem);
            }
            else
            {
                selected = layoutPath;
                legacy = string.Equals(Path.GetFileName(selected), "buildlayout.json", StringComparison.OrdinalIgnoreCase);
                if (!File.Exists(selected)) selectionProblem = $"没有找到 BuildLayout 文件：{selected}。";
            }

            if (string.IsNullOrEmpty(selected))
            {
                total.Stop();
                var missing = Fallback(settings, null, BundleLayoutStatus.Missing,
                    selectionProblem ?? $"找不到 {BuildReportsFolder}/buildlayout_*.json，也没有 legacy buildlayout.json。",
                    includeAll, legacy);
                missing.Result.DurationSeconds = total.Elapsed.TotalSeconds;
                return missing;
            }

            var details = new BundleDependencyScanDetails
            {
                LayoutPath = selected,
                UsedLegacyLayout = legacy,
                LayoutProblem = selectionProblem,
            };
            BuildLayout layout = null;
            try
            {
                details.LayoutLastWriteTime = File.Exists(selected) ? File.GetLastWriteTimeUtc(selected) : DateTime.MinValue;
                // 只打开文件头，正文由下面唯一一次 ReadFull() 读取；文件句柄统一在 finally 关闭（异常路径也不留锁）。
                layout = BuildLayout.Open(selected, true, false);
                if (layout == null)
                {
                    total.Stop();
                    var missing = Fallback(settings, selected, BundleLayoutStatus.Missing,
                        $"BuildLayout.Open 返回空（文件不存在或路径无效）：{selected}。", includeAll, legacy);
                    missing.Result.DurationSeconds = total.Elapsed.TotalSeconds;
                    missing.LayoutLastWriteTime = details.LayoutLastWriteTime;
                    return missing;
                }

                bool bodyRead;
                try
                {
                    bodyRead = layout.ReadFull();
                }
                catch (Exception exception)
                {
                    bodyRead = false;
                    Debug.LogError($"{Tag} 读 BuildLayout 失败 {selected}：{exception.Message}");
                }
                if (!bodyRead)
                {
                    total.Stop();
                    var bad = Fallback(settings, selected, BundleLayoutStatus.Unreadable,
                        $"BuildLayout.ReadFull() 返回 false（JSON 损坏或截断）：{selected}。", includeAll, legacy);
                    bad.Result.DurationSeconds = total.Elapsed.TotalSeconds;
                    bad.LayoutLastWriteTime = details.LayoutLastWriteTime;
                    return bad;
                }

                details.LayoutBuildStart = SafeBuildStart(layout);
                details.LayoutBuildTarget = layout.BuildTarget.ToString();
                var scanned = ScanLayout(settings, layout, selected, buildStartedAt, budget, includeAll,
                    applyPlanFilter: true);
                scanned.LayoutPath = selected;
                scanned.UsedLegacyLayout = legacy;
                scanned.LayoutLastWriteTime = details.LayoutLastWriteTime;
                scanned.LayoutBuildStart = details.LayoutBuildStart;
                scanned.LayoutBuildTarget = details.LayoutBuildTarget;
                if (selectionProblem != null && scanned.LayoutProblem == null)
                    scanned.LayoutProblem = selectionProblem;
                total.Stop();
                scanned.Result.DurationSeconds = total.Elapsed.TotalSeconds;
                return scanned;
            }
            catch (Exception exception)
            {
                Debug.LogError($"{Tag} bundle 级扫描失败，回退组级：{exception}");
                total.Stop();
                var failed = Fallback(settings, selected, BundleLayoutStatus.Unreadable,
                    $"扫描 BuildLayout 时抛异常：{exception.Message}。", includeAll, legacy);
                failed.Result.DurationSeconds = total.Elapsed.TotalSeconds;
                failed.LayoutLastWriteTime = details.LayoutLastWriteTime;
                return failed;
            }
            finally
            {
                layout?.Close();
            }
        }

        /// <summary>
        /// 直接扫描一个已打开的 BuildLayout（合成夹具/已有对象）。函数只读对象，不负责 Close。
        /// applyPlanFilter=false 供合成夹具跳过当前产品计划的分组名单（真实扫描保持 true）。
        /// </summary>
        internal BundleDependencyScanDetails ScanLayout(AddressableAssetSettings settings, BuildLayout layout,
            string layoutPath = "<synthetic>", DateTime? buildStartedAt = null, ContentBudgetConfig budget = null,
            bool includeAll = false, bool applyPlanFilter = true)
        {
            var stopwatch = Stopwatch.StartNew();
            if (!ValidateLayout(layout, buildStartedAt, out BundleLayoutStatus status, out string problem))
            {
                stopwatch.Stop();
                var fallback = Fallback(settings, layoutPath, status, problem, includeAll, legacy: false);
                fallback.Result.DurationSeconds = stopwatch.Elapsed.TotalSeconds;
                fallback.LayoutBuildStart = SafeBuildStart(layout);
                fallback.LayoutBuildTarget = layout?.BuildTarget.ToString() ?? "（无 layout）";
                // 有 BuildStart 才能比较新旧；缺 BuildStart 时状态是 UnknownBuildStart，记录“没检查成”。
                fallback.StalenessChecked = buildStartedAt.HasValue && status != BundleLayoutStatus.UnknownBuildStart;
                return fallback;
            }

            var details = new BundleDependencyScanDetails
            {
                LayoutPath = layoutPath,
                LayoutBuildStart = SafeBuildStart(layout),
                LayoutBuildTarget = layout.BuildTarget.ToString(),
                LayoutStatus = BundleLayoutStatus.Valid,
                StalenessChecked = buildStartedAt.HasValue,
            };

            var result = new DependencyScanResult
            {
                Source = DataSourceKind.BuildLayout,
                BuildTarget = layout.BuildTarget.ToString(),
                LayoutPath = layoutPath,
                GeneratedAt = DateTime.Now,
            };

            var bundleEntries = new List<BundleEntry>();
            var bundleByRef = new Dictionary<BuildLayout.Bundle, BundleEntry>();
            var groupByGuid = new Dictionary<string, string>(StringComparer.Ordinal);
            var groupModes = new SortedDictionary<string, GroupBundleMode>(StringComparer.Ordinal);
            var implicitRecords = new List<ImplicitRecord>();
            var explicitByRef = new Dictionary<BuildLayout.ExplicitAsset, ExplicitRecord>();
            var fileToBundle = new Dictionary<BuildLayout.File, BundleEntry>();
            var guidToPath = new Dictionary<string, string>(StringComparer.Ordinal);

            AddGroups(layout, bundleEntries, bundleByRef, groupByGuid, groupModes, fileToBundle,
                explicitByRef, implicitRecords, guidToPath, details);
            AddBuiltInBundles(layout, bundleEntries, bundleByRef, fileToBundle, explicitByRef, implicitRecords,
                guidToPath, details);

            result.GroupModes = groupModes;
            result.AllHosts = BuildAllHosts(implicitRecords, explicitByRef, bundleByRef, details);
            var findings = new List<DependencyFinding>();
            var exclusions = new List<DependencyExclusion>();
            AddScatterFindings(result.AllHosts, findings, exclusions, includeAll, applyPlanFilter);
            AddBundleEdges(bundleEntries, bundleByRef, result, findings, details);
            AddDuplicationFindings(layout, fileToBundle, bundleByRef, guidToPath, findings);
            findings.Sort(DependencyResolver.CompareFindings);
            result.Findings = findings.ToArray();
            details.DuplicatedAssetCount = layout.DuplicatedAssets?.Count ?? 0;
            details.DuplicatedObjectCount = layout.DuplicatedAssets == null
                ? 0
                : layout.DuplicatedAssets.Where(item => item?.DuplicatedObjects != null)
                    .Sum(item => item.DuplicatedObjects.Count);
            FillBudget(details, bundleEntries, budget);
            details.Result = result;
            details.Exclusions = exclusions.OrderBy(item => item.AssetPath, StringComparer.Ordinal).ToArray();
            details.BundleEdgeCount = result.BundleEdges.Length;
            details.BundleCycleCount = result.CycleBundles.Length;
            details.PotentialScatterCount = findings.Count(item => item.Kind == DependencyFindingKind.PotentialScatter);
            details.BundleDuplicationInfoCount = findings.Count(item => item.Kind == DependencyFindingKind.BundleDuplicationInfo);
            details.HostCount = result.AllHosts.Count;
            stopwatch.Stop();
            result.DurationSeconds = stopwatch.Elapsed.TotalSeconds;
            return details;
        }

        /// <summary>有效性检查：ReadFull 已由调用方检查；这里检查 BuildError、Groups/Bundles、平台、BuildStart（plan §4.3）。</summary>
        internal static bool ValidateLayout(BuildLayout layout, DateTime? buildStartedAt,
            out BundleLayoutStatus status, out string problem)
        {
            status = BundleLayoutStatus.Valid;
            problem = null;
            if (layout == null)
            {
                status = BundleLayoutStatus.Unreadable;
                problem = "BuildLayout 为空。";
                return false;
            }
            if (!string.IsNullOrEmpty(layout.BuildError))
            {
                status = BundleLayoutStatus.BuildError;
                problem = $"BuildLayout 记录构建失败：{layout.BuildError}";
                return false;
            }
            int groupCount = layout.Groups?.Count ?? 0;
            int bundleCount = CountBundles(layout);
            if (groupCount == 0 || bundleCount == 0)
            {
                status = BundleLayoutStatus.Empty;
                problem = $"BuildLayout 是空的（Groups={groupCount}，Bundles={bundleCount}）。";
                return false;
            }
            if (layout.BuildTarget != EditorUserBuildSettings.activeBuildTarget)
            {
                status = BundleLayoutStatus.PlatformMismatch;
                problem = $"BuildLayout 的平台是 {layout.BuildTarget}，当前活动平台是 {EditorUserBuildSettings.activeBuildTarget}。";
                return false;
            }
            DateTime start = SafeBuildStart(layout);
            if (start == DateTime.MinValue)
            {
                status = BundleLayoutStatus.UnknownBuildStart;
                problem = "BuildLayout 没有可解析的 BuildStart，不能证明它是这次构建的产物。";
                return false;
            }
            if (buildStartedAt.HasValue &&
                start < buildStartedAt.Value.AddSeconds(-BuildStartToleranceSeconds))
            {
                status = BundleLayoutStatus.Stale;
                problem = $"BuildLayout 的 BuildStart={start:O} 早于本次构建开始 {buildStartedAt.Value:O}（容差 {BuildStartToleranceSeconds:F0} 秒）。";
                return false;
            }
            return true;
        }

        static int CountBundles(BuildLayout layout) =>
            (layout.Groups?.Where(group => group != null).Sum(group => group.Bundles?.Count ?? 0) ?? 0) +
            (layout.BuiltInBundles?.Count ?? 0);

        static DateTime SafeBuildStart(BuildLayout layout)
        {
            if (layout == null) return DateTime.MinValue;
            try
            {
                return layout.BuildStart;
            }
            catch (Exception)
            {
                return DateTime.MinValue;
            }
        }

        void AddGroups(BuildLayout layout, List<BundleEntry> bundleEntries,
            Dictionary<BuildLayout.Bundle, BundleEntry> bundleByRef, Dictionary<string, string> groupByGuid,
            SortedDictionary<string, GroupBundleMode> groupModes, Dictionary<BuildLayout.File, BundleEntry> fileToBundle,
            Dictionary<BuildLayout.ExplicitAsset, ExplicitRecord> explicitByRef, List<ImplicitRecord> implicitRecords,
            Dictionary<string, string> guidToPath, BundleDependencyScanDetails details)
        {
            var groups = new List<BuildLayout.Group>();
            if (layout.Groups != null)
                groups.AddRange(layout.Groups.Where(group => group != null));
            if (layout.DefaultGroup != null && !groups.Any(group => ReferenceEquals(group, layout.DefaultGroup)))
                groups.Add(layout.DefaultGroup);

            details.GroupCount = groups.Count;
            int groupBundleCount = 0;
            int explicitCount = 0;
            int implicitCount = 0;
            foreach (BuildLayout.Group group in groups.OrderBy(NameOfGroup, StringComparer.Ordinal))
            {
                string groupName = NameOfGroup(group);
                if (!string.IsNullOrEmpty(group.Guid) && !groupByGuid.ContainsKey(group.Guid))
                    groupByGuid.Add(group.Guid, groupName);
                groupModes[groupName] = ToGroupMode(group.PackingMode);
                if (group.Bundles == null) continue;
                foreach (BuildLayout.Bundle bundle in group.Bundles.OrderBy(NameOfBundle, StringComparer.Ordinal))
                {
                    if (bundle == null) continue;
                    groupBundleCount++;
                    var entry = new BundleEntry(bundle, groupName, builtIn: false);
                    bundleEntries.Add(entry);
                    if (!bundleByRef.ContainsKey(bundle)) bundleByRef.Add(bundle, entry);
                    IndexBundleFiles(entry, fileToBundle, explicitByRef, implicitRecords, guidToPath,
                        ref explicitCount, ref implicitCount);
                }
            }
            details.GroupBundleCount = groupBundleCount;
            details.ExplicitAssetCount = explicitCount;
            details.ImplicitAssetCount = implicitCount;
        }

        void AddBuiltInBundles(BuildLayout layout, List<BundleEntry> bundleEntries,
            Dictionary<BuildLayout.Bundle, BundleEntry> bundleByRef, Dictionary<BuildLayout.File, BundleEntry> fileToBundle,
            Dictionary<BuildLayout.ExplicitAsset, ExplicitRecord> explicitByRef, List<ImplicitRecord> implicitRecords,
            Dictionary<string, string> guidToPath, BundleDependencyScanDetails details)
        {
            int explicitCount = 0;
            int implicitCount = 0;
            if (layout.BuiltInBundles != null)
            {
                foreach (BuildLayout.Bundle bundle in layout.BuiltInBundles.OrderBy(NameOfBundle, StringComparer.Ordinal))
                {
                    if (bundle == null) continue;
                    var entry = new BundleEntry(bundle, BuiltInPseudoGroup, builtIn: true);
                    bundleEntries.Add(entry);
                    // BuiltInBundles 是伪组，但真实 layout 里 bundle.Group 可能指向 DefaultGroup；报告统一按伪组标。
                    bundleByRef[bundle] = entry;
                    IndexBundleFiles(entry, fileToBundle, explicitByRef, implicitRecords, guidToPath,
                        ref explicitCount, ref implicitCount);
                }
            }
            details.BuiltInBundleCount = layout.BuiltInBundles?.Count ?? 0;
            details.BuiltInExplicitAssetCount = explicitCount;
            details.BuiltInImplicitAssetCount = implicitCount;
            details.BundleCount = details.GroupBundleCount + details.BuiltInBundleCount;
        }

        static void IndexBundleFiles(BundleEntry entry, Dictionary<BuildLayout.File, BundleEntry> fileToBundle,
            Dictionary<BuildLayout.ExplicitAsset, ExplicitRecord> explicitByRef, List<ImplicitRecord> implicitRecords,
            Dictionary<string, string> guidToPath, ref int explicitCount, ref int implicitCount)
        {
            if (entry.Bundle.Files == null) return;
            foreach (BuildLayout.File file in entry.Bundle.Files)
            {
                if (file == null) continue;
                fileToBundle[file] = entry;
                if (file.Assets != null)
                {
                    foreach (BuildLayout.ExplicitAsset asset in file.Assets)
                    {
                        if (asset == null) continue;
                        explicitCount++;
                        var record = new ExplicitRecord(asset, entry);
                        if (!explicitByRef.ContainsKey(asset)) explicitByRef.Add(asset, record);
                        if (!string.IsNullOrEmpty(asset.Guid) && !string.IsNullOrEmpty(asset.AssetPath) &&
                            !guidToPath.ContainsKey(asset.Guid))
                            guidToPath.Add(asset.Guid, asset.AssetPath);
                    }
                }
                if (file.OtherAssets != null)
                {
                    foreach (BuildLayout.DataFromOtherAsset asset in file.OtherAssets)
                    {
                        if (asset == null) continue;
                        implicitCount++;
                        implicitRecords.Add(new ImplicitRecord(asset, entry));
                        if (!string.IsNullOrEmpty(asset.AssetGuid) && !string.IsNullOrEmpty(asset.AssetPath) &&
                            !guidToPath.ContainsKey(asset.AssetGuid))
                            guidToPath.Add(asset.AssetGuid, asset.AssetPath);
                    }
                }
            }
        }

        /// <summary>
        /// 主机算法（plan §4.3）：优先 DataFromOtherAsset.ReferencingAssets 的显式资产地址；找不到用所在 bundle 的显式资产地址；
        /// 仍找不到记 bundle 本身并保留路径。AllHosts 保留所有主机（含 Test/Shared），散落筛选另做。
        /// 直接引用者本身没有 AddressableName 时，用 ExplicitAsset.InternalReferencedExplicitAssets/ExternallyReferencedAssets
        /// 反向爬到有地址的显式主机；爬不到才退回该资产自身的路径，避免把依赖资产当成 Addressables 入口。
        /// </summary>
        IReadOnlyDictionary<string, DependencyHost[]> BuildAllHosts(List<ImplicitRecord> implicitRecords,
            Dictionary<BuildLayout.ExplicitAsset, ExplicitRecord> explicitByRef,
            Dictionary<BuildLayout.Bundle, BundleEntry> bundleByRef, BundleDependencyScanDetails details)
        {
            Dictionary<BuildLayout.ExplicitAsset, List<BuildLayout.ExplicitAsset>> explicitReferrers =
                BuildExplicitReferrerMap(explicitByRef);
            var grouped = new SortedDictionary<string, Dictionary<string, DependencyHost>>(StringComparer.Ordinal);
            foreach (ImplicitRecord record in implicitRecords.OrderBy(item => item.Data.AssetPath, StringComparer.Ordinal))
            {
                string path = record.Data.AssetPath;
                if (string.IsNullOrEmpty(path))
                {
                    details.SkippedImplicitAssetCount++;
                    continue;
                }

                List<DependencyHost> hosts = new List<DependencyHost>();
                var referencing = record.Data.ReferencingAssets;
                if (referencing != null && referencing.Count > 0)
                {
                    details.HostFromReferencingAssetsCount++;
                    foreach (BuildLayout.ExplicitAsset asset in referencing)
                    {
                        foreach (BuildLayout.ExplicitAsset hostAsset in
                                 ResolveHostAssets(asset, explicitReferrers, details))
                            hosts.Add(HostOf(hostAsset, explicitByRef, bundleByRef));
                    }
                }
                else
                {
                    var bundleExplicit = ExplicitOfBundle(record.Bundle);
                    if (bundleExplicit.Count > 0)
                    {
                        details.HostFromBundleExplicitFallbackCount++;
                        hosts.AddRange(bundleExplicit);
                    }
                    else
                    {
                        details.HostFromBundleOnlyCount++;
                        hosts.Add(new DependencyHost(record.Bundle.GroupName, NameOfBundle(record.Bundle.Bundle),
                            NameOfBundle(record.Bundle.Bundle)));
                    }
                }

                if (!grouped.TryGetValue(path, out Dictionary<string, DependencyHost> target))
                    grouped.Add(path, target = new Dictionary<string, DependencyHost>(StringComparer.Ordinal));
                foreach (DependencyHost host in hosts)
                {
                    if (host == null) continue;
                    string key = host.Group + "\n" + host.EntryAddress + "\n" + host.Bundle;
                    if (!target.ContainsKey(key)) target.Add(key, host);
                }
            }
            details.HostCount = grouped.Count;
            var result = new SortedDictionary<string, DependencyHost[]>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Dictionary<string, DependencyHost>> pair in grouped)
                result.Add(pair.Key, pair.Value.Values
                    .OrderBy(host => host.Group, StringComparer.Ordinal)
                    .ThenBy(host => host.EntryAddress, StringComparer.Ordinal)
                    .ThenBy(host => host.Bundle, StringComparer.Ordinal)
                    .ToArray());
            return result;
        }

        /// <summary>
        /// 显式资产反向引用表：A 的 InternalReferencedExplicitAssets/ExternallyReferencedAssets 里出现 B，
        /// 记“A 引用 B”，用于从隐式数据的直接引用者向上找有 Addressable 地址的主机。
        /// </summary>
        static Dictionary<BuildLayout.ExplicitAsset, List<BuildLayout.ExplicitAsset>> BuildExplicitReferrerMap(
            Dictionary<BuildLayout.ExplicitAsset, ExplicitRecord> explicitByRef)
        {
            var result = new Dictionary<BuildLayout.ExplicitAsset, List<BuildLayout.ExplicitAsset>>();
            foreach (ExplicitRecord record in explicitByRef.Values.OrderBy(
                         item => item.Asset.AssetPath, StringComparer.Ordinal))
            {
                if (record.Asset == null) continue;
                AddExplicitReferrers(result, record.Asset, record.Asset.InternalReferencedExplicitAssets);
                AddExplicitReferrers(result, record.Asset, record.Asset.ExternallyReferencedAssets);
            }
            return result;
        }

        static void AddExplicitReferrers(Dictionary<BuildLayout.ExplicitAsset, List<BuildLayout.ExplicitAsset>> map,
            BuildLayout.ExplicitAsset referrer, List<BuildLayout.ExplicitAsset> referenced)
        {
            if (referenced == null) return;
            foreach (BuildLayout.ExplicitAsset target in referenced)
            {
                if (target == null || ReferenceEquals(target, referrer)) continue;
                if (!map.TryGetValue(target, out List<BuildLayout.ExplicitAsset> list))
                    map.Add(target, list = new List<BuildLayout.ExplicitAsset>());
                if (!list.Contains(referrer)) list.Add(referrer);
            }
        }

        /// <summary>优先直接显式资产地址；没有地址时沿显式引用图向上找有地址的主机，找不到保留自身路径。</summary>
        static List<BuildLayout.ExplicitAsset> ResolveHostAssets(BuildLayout.ExplicitAsset asset,
            Dictionary<BuildLayout.ExplicitAsset, List<BuildLayout.ExplicitAsset>> explicitReferrers,
            BundleDependencyScanDetails details)
        {
            var result = new List<BuildLayout.ExplicitAsset>();
            if (asset == null) return result;
            if (!string.IsNullOrEmpty(asset.AddressableName))
            {
                result.Add(asset);
                return result;
            }

            var visited = new HashSet<BuildLayout.ExplicitAsset> { asset };
            var pending = new Queue<BuildLayout.ExplicitAsset>();
            pending.Enqueue(asset);
            while (pending.Count > 0)
            {
                BuildLayout.ExplicitAsset current = pending.Dequeue();
                if (!ReferenceEquals(current, asset) && !string.IsNullOrEmpty(current.AddressableName))
                {
                    if (!result.Contains(current)) result.Add(current);
                    continue;
                }
                if (!explicitReferrers.TryGetValue(current, out List<BuildLayout.ExplicitAsset> parents)) continue;
                foreach (BuildLayout.ExplicitAsset parent in parents)
                    if (parent != null && visited.Add(parent)) pending.Enqueue(parent);
            }

            if (result.Count > 0)
            {
                details.HostFromExplicitReferrerChainCount++;
                return result.OrderBy(AddressOf, StringComparer.Ordinal)
                    .ThenBy(item => NameOfBundle(item.Bundle), StringComparer.Ordinal)
                    .ToList();
            }
            result.Add(asset);
            return result;
        }

        static DependencyHost HostOf(BuildLayout.ExplicitAsset asset,
            Dictionary<BuildLayout.ExplicitAsset, ExplicitRecord> explicitByRef,
            Dictionary<BuildLayout.Bundle, BundleEntry> bundleByRef)
        {
            if (explicitByRef.TryGetValue(asset, out ExplicitRecord record))
                return new DependencyHost(record.Bundle.GroupName, AddressOf(asset), record.Bundle.Bundle.Name);
            string groupName = UnknownGroup;
            string bundleName = asset?.Bundle != null ? NameOfBundle(asset.Bundle) : null;
            if (asset?.Bundle != null && bundleByRef.TryGetValue(asset.Bundle, out BundleEntry entry))
                groupName = entry.GroupName;
            return new DependencyHost(groupName, AddressOf(asset), bundleName);
        }

        static List<DependencyHost> ExplicitOfBundle(BundleEntry entry)
        {
            var hosts = new List<DependencyHost>();
            if (entry.Bundle.Files == null) return hosts;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (BuildLayout.File file in entry.Bundle.Files)
            {
                if (file?.Assets == null) continue;
                foreach (BuildLayout.ExplicitAsset asset in file.Assets)
                {
                    if (asset == null) continue;
                    string address = AddressOf(asset);
                    string key = address + "\n" + entry.Bundle.Name + "\n" + entry.Bundle.Group.Name;
                    if (!seen.Add(key)) continue;
                    hosts.Add(new DependencyHost(entry.GroupName, address, NameOfBundle(entry.Bundle)));
                }
            }
            return hosts;
        }

        /// <summary>潜在散落：同一隐式依赖被两个以上不同 bundle 的生产主机引用；Test/Shared/Common 等只进 AllHosts，不算主机。</summary>
        void AddScatterFindings(IReadOnlyDictionary<string, DependencyHost[]> allHosts, List<DependencyFinding> findings,
            List<DependencyExclusion> exclusions, bool includeAll, bool applyPlanFilter)
        {
            HashSet<string> wanted = null;
            if (applyPlanFilter)
            {
                BuildPlanGroups planGroups = AssetConventions.ActivePlan?.Groups;
                if (planGroups != null)
                    wanted = new HashSet<string>(ContentDistribution.PlanGroupNames(planGroups), StringComparer.Ordinal);
            }

            foreach (KeyValuePair<string, DependencyHost[]> pair in allHosts)
            {
                DependencyHost[] productionHosts = pair.Value
                    .Where(host => IsProductionHostGroup(host.Group, wanted))
                    .ToArray();
                int distinctBundles = productionHosts
                    .Select(host => host.Group + "\n" + (string.IsNullOrEmpty(host.Bundle) ? host.EntryAddress : host.Bundle))
                    .Distinct(StringComparer.Ordinal)
                    .Count();
                if (distinctBundles < 2) continue;

                string reason = includeAll ? null : DependencyResolver.FilterReason(pair.Key);
                if (reason != null)
                {
                    exclusions.Add(new DependencyExclusion
                    {
                        AssetPath = pair.Key,
                        Reason = reason,
                        Hosts = productionHosts,
                    });
                    continue;
                }

                findings.Add(new DependencyFinding
                {
                    Kind = DependencyFindingKind.PotentialScatter,
                    AssetPath = pair.Key,
                    Hosts = productionHosts
                        .OrderBy(host => host.Group, StringComparer.Ordinal)
                        .ThenBy(host => host.EntryAddress, StringComparer.Ordinal)
                        .ThenBy(host => host.Bundle, StringComparer.Ordinal)
                        .ToArray(),
                    SuggestedGroup = DependencyResolver.SuggestGroup(pair.Key, productionHosts, AssetConventions.LayerOf),
                    DataSource = Source,
                });
            }
        }

        /// <summary>与 GroupDependencyDataSource.IsScanGroup 同一口径的组名版：生产组、计划内、非 Test/BuiltIn/Default/Code/Patch_/本地/Shared/Common。</summary>
        static bool IsProductionHostGroup(string groupName, HashSet<string> wanted)
        {
            if (string.IsNullOrEmpty(groupName) || groupName == BuiltInPseudoGroup) return false;
            if (groupName == AssetConventions.BuiltInGroup || groupName == AssetConventions.TestGroup ||
                groupName == AssetConventions.DefaultGroup || groupName == AssetConventions.CodeGroup) return false;
            if (groupName.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal)) return false;
            if (AssetConventions.IsLocalGroup(groupName)) return false;
            if (groupName == AssetConventions.CommonGroup) return false;
            if (groupName.StartsWith(SharedPrefix, StringComparison.Ordinal)) return false;
            if (wanted != null && !wanted.Contains(groupName)) return false;
            return true;
        }

        /// <summary>
        /// bundle 边：BundleDependencies 是正向，DependentBundles 是反向；两边都收并去重。
        /// 再遍历每个显式资产的 InternalReferencedExplicitAssets/ExternallyReferencedAssets 补边（正常布局下是前者的子集，
        /// 但非根 explicit 资产或 hand-built 夹具可能只有显式引用字段）；环按 bundle 对象做 SCC。
        /// </summary>
        static void AddBundleEdges(List<BundleEntry> bundleEntries,
            Dictionary<BuildLayout.Bundle, BundleEntry> bundleByRef, DependencyScanResult result,
            List<DependencyFinding> findings, BundleDependencyScanDetails details)
        {
            var adjacency = new Dictionary<BuildLayout.Bundle, HashSet<BuildLayout.Bundle>>();
            var edgeNames = new SortedSet<(string From, string To)>(Comparer<(string From, string To)>.Create(
                (left, right) =>
                {
                    int from = string.CompareOrdinal(left.From, right.From);
                    return from != 0 ? from : string.CompareOrdinal(left.To, right.To);
                }));
            var groupEdges = new SortedSet<(string From, string To)>(Comparer<(string From, string To)>.Create(
                (left, right) =>
                {
                    int from = string.CompareOrdinal(left.From, right.From);
                    return from != 0 ? from : string.CompareOrdinal(left.To, right.To);
                }));

            void AddEdge(BuildLayout.Bundle from, BuildLayout.Bundle to)
            {
                if (from == null || to == null || ReferenceEquals(from, to)) return;
                if (!adjacency.TryGetValue(from, out HashSet<BuildLayout.Bundle> targets))
                    adjacency.Add(from, targets = new HashSet<BuildLayout.Bundle>());
                targets.Add(to);
                if (!adjacency.ContainsKey(to)) adjacency.Add(to, new HashSet<BuildLayout.Bundle>());
                edgeNames.Add((NameOfBundle(from), NameOfBundle(to)));
                string fromGroup = GroupOf(from, bundleByRef);
                string toGroup = GroupOf(to, bundleByRef);
                if (fromGroup != toGroup && fromGroup != UnknownGroup && toGroup != UnknownGroup &&
                    fromGroup != BuiltInPseudoGroup && toGroup != BuiltInPseudoGroup)
                    groupEdges.Add((fromGroup, toGroup));
            }

            foreach (BundleEntry entry in bundleEntries)
            {
                BuildLayout.Bundle bundle = entry.Bundle;
                if (bundle.BundleDependencies != null)
                {
                    foreach (BuildLayout.Bundle.BundleDependency dependency in bundle.BundleDependencies)
                        AddEdge(bundle, dependency?.DependencyBundle);
                }
                if (bundle.DependentBundles != null)
                {
                    foreach (BuildLayout.Bundle dependent in bundle.DependentBundles)
                        AddEdge(dependent, bundle);
                }
                if (bundle.Files == null) continue;
                foreach (BuildLayout.File file in bundle.Files)
                {
                    if (file?.Assets == null) continue;
                    foreach (BuildLayout.ExplicitAsset asset in file.Assets)
                    {
                        if (asset == null) continue;
                        if (asset.ExternallyReferencedAssets != null)
                        {
                            foreach (BuildLayout.ExplicitAsset referenced in asset.ExternallyReferencedAssets)
                            {
                                if (referenced == null) continue;
                                details.ExplicitExternalReferenceCount++;
                                AddEdge(bundle, referenced.Bundle);
                            }
                        }
                        if (asset.InternalReferencedExplicitAssets != null)
                        {
                            foreach (BuildLayout.ExplicitAsset referenced in asset.InternalReferencedExplicitAssets)
                            {
                                if (referenced == null) continue;
                                details.ExplicitInternalReferenceCount++;
                                // 正常同 bundle；数据异常时若跨 bundle，也按真实引用补边。
                                AddEdge(bundle, referenced.Bundle);
                            }
                        }
                    }
                }
            }

            result.BundleEdges = edgeNames.ToArray();
            result.GroupEdges = groupEdges.ToArray();
            List<List<BuildLayout.Bundle>> components = StrongComponents(adjacency);
            var cycleBundles = new SortedSet<string>(StringComparer.Ordinal);
            var cycleGroups = new SortedSet<string>(StringComparer.Ordinal);
            foreach (List<BuildLayout.Bundle> component in components.Where(value => value.Count > 1)
                         .OrderBy(value => value.Select(NameOfBundle).OrderBy(name => name, StringComparer.Ordinal).First(),
                             StringComparer.Ordinal))
            {
                foreach (BuildLayout.Bundle bundle in component)
                {
                    cycleBundles.Add(NameOfBundle(bundle));
                    string group = GroupOf(bundle, bundleByRef);
                    if (group != UnknownGroup && group != BuiltInPseudoGroup) cycleGroups.Add(group);
                }
                string chain = CycleChain(component, adjacency);
                findings.Add(new DependencyFinding
                {
                    Kind = DependencyFindingKind.BundleCycle,
                    AssetPath = chain,
                    Hosts = component.Select(bundle => new DependencyHost(GroupOf(bundle, bundleByRef),
                            NameOfBundle(bundle), NameOfBundle(bundle)))
                        .OrderBy(host => host.Group, StringComparer.Ordinal)
                        .ThenBy(host => host.EntryAddress, StringComparer.Ordinal)
                        .ToArray(),
                    SuggestedGroup = "",
                    DataSource = Source,
                });
            }
            result.CycleBundles = cycleBundles.ToArray();
            result.CycleGroups = cycleGroups.ToArray();
        }

        static string GroupOf(BuildLayout.Bundle bundle, Dictionary<BuildLayout.Bundle, BundleEntry> bundleByRef) =>
            bundle != null && bundleByRef.TryGetValue(bundle, out BundleEntry entry) ? entry.GroupName : UnknownGroup;

        /// <summary>Tarjan 强连通分量；bundle 对象引用作节点，避免同名 bundle 合并。</summary>
        static List<List<BuildLayout.Bundle>> StrongComponents(Dictionary<BuildLayout.Bundle, HashSet<BuildLayout.Bundle>> adjacency)
        {
            var index = new Dictionary<BuildLayout.Bundle, int>();
            var low = new Dictionary<BuildLayout.Bundle, int>();
            var stack = new Stack<BuildLayout.Bundle>();
            var onStack = new HashSet<BuildLayout.Bundle>();
            var components = new List<List<BuildLayout.Bundle>>();
            int nextIndex = 0;

            void Visit(BuildLayout.Bundle node)
            {
                index[node] = low[node] = nextIndex++;
                stack.Push(node);
                onStack.Add(node);
                if (adjacency.TryGetValue(node, out HashSet<BuildLayout.Bundle> targets))
                {
                    foreach (BuildLayout.Bundle target in targets)
                    {
                        if (!index.ContainsKey(target))
                        {
                            Visit(target);
                            low[node] = Math.Min(low[node], low[target]);
                        }
                        else if (onStack.Contains(target))
                        {
                            low[node] = Math.Min(low[node], index[target]);
                        }
                    }
                }
                if (low[node] != index[node]) return;
                var component = new List<BuildLayout.Bundle>();
                BuildLayout.Bundle member;
                do
                {
                    member = stack.Pop();
                    onStack.Remove(member);
                    component.Add(member);
                } while (member != node);
                components.Add(component);
            }

            foreach (BuildLayout.Bundle node in adjacency.Keys.OrderBy(NameOfBundle, StringComparer.Ordinal))
                if (!index.ContainsKey(node)) Visit(node);
            return components;
        }

        static string CycleChain(List<BuildLayout.Bundle> component,
            Dictionary<BuildLayout.Bundle, HashSet<BuildLayout.Bundle>> adjacency)
        {
            var members = new HashSet<BuildLayout.Bundle>(component);
            var path = new List<BuildLayout.Bundle>();
            var onPath = new HashSet<BuildLayout.Bundle>();
            var start = component.OrderBy(NameOfBundle, StringComparer.Ordinal).First();
            List<BuildLayout.Bundle> found = null;

            bool Walk(BuildLayout.Bundle node)
            {
                if (onPath.Contains(node))
                {
                    int begin = path.IndexOf(node);
                    found = path.Skip(begin).Concat(new[] { node }).ToList();
                    return true;
                }
                if (path.Count > component.Count + 1) return false;
                path.Add(node);
                onPath.Add(node);
                if (adjacency.TryGetValue(node, out HashSet<BuildLayout.Bundle> targets))
                {
                    foreach (BuildLayout.Bundle target in targets.Where(members.Contains)
                                 .OrderBy(NameOfBundle, StringComparer.Ordinal))
                        if (Walk(target)) return true;
                }
                path.RemoveAt(path.Count - 1);
                onPath.Remove(node);
                return false;
            }

            Walk(start);
            if (found == null || found.Count == 0)
                found = component.OrderBy(NameOfBundle, StringComparer.Ordinal).ToList();
            return string.Join(" → ", found.Select(NameOfBundle));
        }

        /// <summary>
        /// DuplicatedAssets 是 bundle 级“同一资源/对象出现在多个 bundle”的证据，单独报 BundleDuplicationInfo，
        /// 不等于 BundleDuplicateCheck 的确认重复；建议列指向 check.duplicates，不新增“确认重复”finding（plan §4.3）。
        /// </summary>
        static void AddDuplicationFindings(BuildLayout layout, Dictionary<BuildLayout.File, BundleEntry> fileToBundle,
            Dictionary<BuildLayout.Bundle, BundleEntry> bundleByRef, Dictionary<string, string> guidToPath,
            List<DependencyFinding> findings)
        {
            if (layout.DuplicatedAssets == null) return;
            foreach (BuildLayout.AssetDuplicationData duplicated in layout.DuplicatedAssets)
            {
                if (duplicated == null) continue;
                string path = null;
                if (!string.IsNullOrEmpty(duplicated.AssetGuid))
                    guidToPath.TryGetValue(duplicated.AssetGuid, out path);
                if (string.IsNullOrEmpty(path))
                    path = string.IsNullOrEmpty(duplicated.AssetGuid) ? "（没有 GUID）" : "guid:" + duplicated.AssetGuid;

                var hosts = new Dictionary<string, DependencyHost>(StringComparer.Ordinal);
                if (duplicated.DuplicatedObjects != null)
                {
                    foreach (BuildLayout.ObjectDuplicationData item in duplicated.DuplicatedObjects)
                    {
                        if (item?.IncludedInBundleFiles == null) continue;
                        foreach (BuildLayout.File file in item.IncludedInBundleFiles)
                        {
                            if (file == null) continue;
                            if (!fileToBundle.TryGetValue(file, out BundleEntry entry) &&
                                file.Bundle != null)
                                bundleByRef.TryGetValue(file.Bundle, out entry);
                            if (entry == null) continue;
                            string bundleName = NameOfBundle(entry.Bundle);
                            var host = new DependencyHost(entry.GroupName, bundleName, bundleName);
                            string key = host.Group + "\n" + bundleName;
                            if (!hosts.ContainsKey(key)) hosts.Add(key, host);
                        }
                    }
                }

                findings.Add(new DependencyFinding
                {
                    Kind = DependencyFindingKind.BundleDuplicationInfo,
                    AssetPath = path,
                    Hosts = hosts.Values
                        .OrderBy(host => host.Group, StringComparer.Ordinal)
                        .ThenBy(host => host.EntryAddress, StringComparer.Ordinal)
                        .ToArray(),
                    SuggestedGroup = "check.duplicates",
                    DataSource = Source,
                });
            }
        }

        /// <summary>预算摘要复用 ContentBudgetConfig.Load() 的口径；bundle 字节取 BuildLayout.Bundle.FileSize，不另写 JSON 解析。</summary>
        static void FillBudget(BundleDependencyScanDetails details, List<BundleEntry> bundleEntries,
            ContentBudgetConfig budget)
        {
            budget ??= ContentBudgetConfig.Load();
            details.BudgetStatus = budget.Status;
            details.BudgetWarnBytes = budget.WarnBytes;
            details.BudgetDescription = budget.Describe();
            details.BudgetProblem = budget.Problem;
            details.BudgetPatchPrefixNote =
                "Patch_ 开头的补丁组由代码排除；预算只盯 groupPrefixes 里的源组，" +
                "补丁集看 patch_manifest.json，不在预算里另算。";

            var warnings = new List<BundleBudgetWarning>();
            long watchedBytes = 0;
            int watched = 0;
            foreach (BundleEntry entry in bundleEntries
                         .OrderBy(item => item.GroupName, StringComparer.Ordinal)
                         .ThenBy(item => NameOfBundle(item.Bundle), StringComparer.Ordinal))
            {
                if (!budget.IsWatchedGroup(entry.GroupName)) continue;
                watched++;
                long bytes = entry.Bundle.FileSize > long.MaxValue ? long.MaxValue : (long)entry.Bundle.FileSize;
                watchedBytes += bytes;
                if (budget.ShouldWarn(entry.GroupName, bytes))
                {
                    warnings.Add(new BundleBudgetWarning
                    {
                        Group = entry.GroupName,
                        Bundle = NameOfBundle(entry.Bundle),
                        Bytes = bytes,
                    });
                }
            }
            details.BudgetWatchedBundleCount = watched;
            details.BudgetWatchedBytes = watchedBytes;
            details.BudgetWarnings = warnings;
            details.BudgetSummary =
                $"阈值 {budget.WarnBytes} B；监视 bundle {watched} 个共 {watchedBytes} B；超阈值 {warnings.Count} 个；" +
                $"配置{budget.Status}";
        }

        BundleDependencyScanDetails Fallback(AddressableAssetSettings settings, string layoutPath,
            BundleLayoutStatus status, string reason, bool includeAll, bool legacy)
        {
            DependencyScanDetails groupDetails = new GroupDependencyDataSource().ScanDetails(settings, includeAll);
            groupDetails.Result.FallbackReason = reason;
            groupDetails.Result.LayoutPath = layoutPath;
            Debug.LogWarning($"{Tag} {reason} 已回退组级近似；不会把这次 layout 当真实 bundle 边界。");
            return new BundleDependencyScanDetails
            {
                Result = groupDetails.Result,
                LayoutStatus = status,
                LayoutProblem = reason,
                LayoutPath = layoutPath,
                UsedLegacyLayout = legacy,
                FellBackToGroupLevel = true,
                FallbackReason = reason,
                FallbackGroupDetails = groupDetails,
                Exclusions = groupDetails.Exclusions,
                BudgetSummary = "（回退组级，没有 bundle 级预算）",
            };
        }

        static string FindLatestLayout(out bool legacy, out string problem)
        {
            legacy = false;
            problem = null;
            if (Directory.Exists(BuildReportsFolder))
            {
                string[] files = Directory.GetFiles(BuildReportsFolder, "buildlayout_*.json")
                    .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                    .ThenByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
                    .ToArray();
                if (files.Length > 0) return files[0];
            }
            if (File.Exists(LegacyLayoutPath))
            {
                legacy = true;
                problem = $"没有带时间戳的 {BuildReportsFolder}/buildlayout_*.json，使用 legacy {LegacyLayoutPath}（只作便利，不作为唯一来源）。";
                return LegacyLayoutPath;
            }
            problem = $"找不到 {BuildReportsFolder}/buildlayout_*.json，也没有 legacy {LegacyLayoutPath}。";
            return null;
        }

        static string NameOfGroup(BuildLayout.Group group) =>
            group == null || string.IsNullOrEmpty(group.Name) ? UnknownGroup : group.Name;

        static string NameOfBundle(BuildLayout.Bundle bundle)
        {
            if (bundle == null) return UnknownBundle;
            if (!string.IsNullOrEmpty(bundle.Name)) return bundle.Name;
            if (!string.IsNullOrEmpty(bundle.InternalName)) return bundle.InternalName;
            return UnknownBundle;
        }

        static string AddressOf(BuildLayout.ExplicitAsset asset)
        {
            if (asset == null) return "";
            return string.IsNullOrEmpty(asset.AddressableName) ? asset.AssetPath : asset.AddressableName;
        }

        static GroupBundleMode ToGroupMode(string packingMode)
        {
            switch (packingMode)
            {
                case "PackTogether": return GroupBundleMode.PackTogether;
                case "PackSeparately": return GroupBundleMode.PackSeparately;
                case "PackTogetherByLabel": return GroupBundleMode.PackTogetherByLabel;
                default: return GroupBundleMode.Unknown;
            }
        }

        sealed class BundleEntry
        {
            public readonly BuildLayout.Bundle Bundle;
            public readonly string GroupName;
            public readonly bool BuiltIn;

            public BundleEntry(BuildLayout.Bundle bundle, string groupName, bool builtIn)
            {
                Bundle = bundle;
                GroupName = groupName;
                BuiltIn = builtIn;
            }
        }

        sealed class ExplicitRecord
        {
            public readonly BuildLayout.ExplicitAsset Asset;
            public readonly BundleEntry Bundle;

            public ExplicitRecord(BuildLayout.ExplicitAsset asset, BundleEntry bundle)
            {
                Asset = asset;
                Bundle = bundle;
            }
        }

        sealed class ImplicitRecord
        {
            public readonly BuildLayout.DataFromOtherAsset Data;
            public readonly BundleEntry Bundle;

            public ImplicitRecord(BuildLayout.DataFromOtherAsset data, BundleEntry bundle)
            {
                Data = data;
                Bundle = bundle;
            }
        }
    }

    /// <summary>BuildLayout 有效性结果；只有 Valid 才会产出 bundle 级报告，其余都回退组级并标注原因。</summary>
    public enum BundleLayoutStatus
    {
        Valid,
        Missing,
        Unreadable,
        Empty,
        BuildError,
        PlatformMismatch,
        Stale,
        UnknownBuildStart,
    }

    /// <summary>超预算的一个 bundle（只警告，不阻断；配置和阈值来自 ContentBudgetConfig）。</summary>
    public sealed class BundleBudgetWarning
    {
        public string Group;
        public string Bundle;
        public long Bytes;
    }

    /// <summary>
    /// bundle 级扫描的完整输出：报告、BuildLayout 有效性/计数、主机来源计数、bundle 边/环、预算摘要和回退信息。
    /// 证据日志和菜单都从这里取数，不再各算一份。
    /// </summary>
    public sealed class BundleDependencyScanDetails
    {
        public DependencyScanResult Result;
        public BundleLayoutStatus LayoutStatus;
        public string LayoutProblem;
        public string LayoutPath;
        public DateTime LayoutLastWriteTime;
        public DateTime LayoutBuildStart;
        public string LayoutBuildTarget;
        public bool UsedLegacyLayout;
        public bool StalenessChecked;

        public int GroupCount;
        public int GroupBundleCount;
        public int BuiltInBundleCount;
        public int BundleCount;
        public int ExplicitAssetCount;
        public int ImplicitAssetCount;
        public int BuiltInExplicitAssetCount;
        public int BuiltInImplicitAssetCount;
        public int DuplicatedAssetCount;
        public int DuplicatedObjectCount;
        public int HostCount;
        public int SkippedImplicitAssetCount;
        public int HostFromReferencingAssetsCount;
        public int HostFromBundleExplicitFallbackCount;
        public int HostFromBundleOnlyCount;
        public int HostFromExplicitReferrerChainCount;
        public int ExplicitExternalReferenceCount;
        public int ExplicitInternalReferenceCount;
        public int BundleEdgeCount;
        public int BundleCycleCount;
        public int PotentialScatterCount;
        public int BundleDuplicationInfoCount;

        public bool FellBackToGroupLevel;
        public string FallbackReason;
        public DependencyScanDetails FallbackGroupDetails;
        public IReadOnlyList<DependencyExclusion> Exclusions = Array.Empty<DependencyExclusion>();

        public ContentBudgetStatus BudgetStatus;
        public long BudgetWarnBytes;
        public string BudgetDescription;
        public string BudgetProblem;
        public string BudgetSummary;
        public string BudgetPatchPrefixNote;
        public int BudgetWatchedBundleCount;
        public long BudgetWatchedBytes;
        public IReadOnlyList<BundleBudgetWarning> BudgetWarnings = Array.Empty<BundleBudgetWarning>();
    }

    /// <summary>
    /// bundle 级报告文本（中文、固定排序）：状态/平台/计数/重复/预算，失败时先写回退原因。
    /// 与组级 DependencyReportText 分开，Info 行可以直接复用摘要。
    /// </summary>
    public static class BundleDependencyReportText
    {
        public static string Summary(BundleDependencyScanDetails details)
        {
            if (details == null) return "（空报告）";
            if (details.FellBackToGroupLevel)
                return $"组级近似（构建前；已回退：{details.FallbackReason}）；回退原因状态={details.LayoutStatus}";
            DependencyScanResult result = details.Result;
            var builder = new StringBuilder();
            builder.Append("BuildLayout（构建后）").Append("；");
            builder.Append($"BuildTarget={result?.BuildTarget}；");
            builder.Append($"分组={details.GroupCount}；bundle={details.BundleCount}（组内 {details.GroupBundleCount} + builtin {details.BuiltInBundleCount}）；");
            builder.Append($"显式资产={details.ExplicitAssetCount}；隐式资产={details.ImplicitAssetCount}；");
            builder.Append($"builtin 显式/隐式={details.BuiltInExplicitAssetCount}/{details.BuiltInImplicitAssetCount}；");
            builder.Append($"重复资源={details.DuplicatedAssetCount}（对象 {details.DuplicatedObjectCount}）；");
            builder.Append($"bundle 边={details.BundleEdgeCount}；bundle 环={details.BundleCycleCount}；");
            builder.Append($"数据源=BuildLayout");
            if (!string.IsNullOrEmpty(details.BudgetSummary)) builder.Append($";预算：{details.BudgetSummary}");
            return builder.ToString();
        }

        public static string Full(BundleDependencyScanDetails details)
        {
            if (details == null) return "（空报告）";
            var builder = new StringBuilder();
            builder.AppendLine(Summary(details));
            if (details.FellBackToGroupLevel)
                return builder.ToString().TrimEnd();
            if (details.Result?.Findings != null)
            {
                foreach (DependencyFinding finding in details.Result.Findings)
                    builder.AppendLine("  " + DependencyReportText.Describe(finding));
            }
            if (details.Exclusions != null && details.Exclusions.Count > 0)
            {
                builder.AppendLine($"  排除清单（{details.Exclusions.Count} 条，默认不报）：");
                foreach (DependencyExclusion exclusion in details.Exclusions)
                    builder.AppendLine("    " + DependencyReportText.Describe(exclusion));
            }
            return builder.ToString().TrimEnd();
        }
    }
}
