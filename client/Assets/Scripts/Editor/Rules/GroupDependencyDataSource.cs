using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 组级 provider：从 AssetDatabase/BuildPlan 收集 roots、boundary、直接依赖和分组打包方式（plan §4.2）。
    /// BFS/判定都在 <see cref="DependencyResolver"/>。扫描范围是当前 BuildPlan/产品计划里 Include in Build 的分组，
    /// 排除 Test/Built In Data/Default Local Group/Code/Boot/Patch_/计划外组；不写死游戏组名。
    /// Shared_*/Common 只作环图的节点入口，不算主机（plan §4.2）。
    /// 依赖收集贴近构建真实边界：丢弃缺失脚本组件上的序列化引用；场景/预制体实例化的 prefab 资产本身
    /// 只作穿透边（内容仍展开），避免把构建不会各带一份的资产报成散落。
    /// </summary>
    public sealed class GroupDependencyDataSource : IDependencyDataSource
    {
        public const string Tag = "[AddressablesDeps]";

        /// <summary>数据源接口；组级扫描目前总是重新收集（自动扫描缓存由调用方按批处理）。</summary>
        public DependencyScanResult Scan(AddressableAssetSettings settings, DependencyScanRequest request) =>
            ScanDetails(settings, includeAll: false).Result;

        /// <summary>
        /// 完整扫描，带排除清单和计数。includeAll=true 时跳过默认过滤（--all 调试菜单用），不生成排除。
        /// 失败只记日志、返回空报告，不打断调用方（plan §4.7）。
        /// </summary>
        public DependencyScanDetails ScanDetails(AddressableAssetSettings settings, bool includeAll = false)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new DependencyScanResult
            {
                Source = DataSourceKind.GroupApproximation,
                BuildTarget = EditorUserBuildSettings.activeBuildTarget.ToString(),
                GeneratedAt = DateTime.Now,
                LayoutPath = null,
            };
            var exclusions = new List<DependencyExclusion>();
            int groupCount = 0, entryCount = 0, dependencyCount = 0, expandedCount = 0;
            int removedMissingScriptEdges = 0, passThroughEdges = 0;
            try
            {
                if (settings == null)
                {
                    Debug.LogWarning($"{Tag} 找不到 Addressables 设置，返回空报告。");
                    return new DependencyScanDetails { Result = result };
                }

                BuildPlanGroups planGroups = AssetConventions.ActivePlan?.Groups;
                HashSet<string> wanted = planGroups != null
                    ? new HashSet<string>(ContentDistribution.PlanGroupNames(planGroups), StringComparer.Ordinal)
                    : null;

                var scanGroups = new List<AddressableAssetGroup>();
                var modes = new SortedDictionary<string, GroupBundleMode>(StringComparer.Ordinal);
                foreach (AddressableAssetGroup group in settings.groups)
                {
                    if (!IsScanGroup(group, wanted)) continue;
                    scanGroups.Add(group);
                    modes[group.Name] = ToGroupBundleMode(group.GetSchema<BundledAssetGroupSchema>());
                }
                groupCount = scanGroups.Count;

                // boundary 是所有可解析 Addressable 条目（含 Test/计划外/Shared）：BFS 到这里停下，不把它算作散落候选。
                var boundary = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (AddressableAssetGroup group in settings.groups)
                {
                    if (group == null) continue;
                    foreach (AddressableAssetEntry entry in group.entries)
                    {
                        if (entry == null || string.IsNullOrEmpty(entry.AssetPath)) continue;
                        if (!boundary.ContainsKey(entry.AssetPath)) boundary.Add(entry.AssetPath, group.Name);
                    }
                }

                // 生产条目按分组拆两路：主机根只来自非 Shared_*/Common 的扫描组；
                // 其余分组（Shared_*/Common/Test/BuiltIn/Default/Code/计划外等）只作为环图节点提供组边，不算主机。
                var productionRoots = BuildRoots(scanGroups);
                entryCount = productionRoots.Count;
                var hostGroupNames = new HashSet<string>(scanGroups
                    .Select(group => group.Name)
                    .Where(name => !IsSharedGroup(name) &&
                        !string.Equals(name, AssetConventions.CommonGroup, StringComparison.Ordinal)),
                    StringComparer.Ordinal);
                var hostRoots = productionRoots.Where(root => hostGroupNames.Contains(root.Group)).ToList();
                var nodeRoots = BuildRoots(settings.groups
                    .Where(group => group != null && !hostGroupNames.Contains(group.Name)));

                Dictionary<string, string[]> dependencies = CollectDependencies(hostRoots.Concat(nodeRoots), boundary,
                    out Dictionary<string, HashSet<string>> passThrough, out removedMissingScriptEdges);
                expandedCount = dependencies.Count;
                passThroughEdges = passThrough.Sum(pair => pair.Value.Count);

                DependencyResolution resolution = new DependencyResolver().Resolve(new DependencyScanInput
                {
                    Dependencies = dependencies,
                    Roots = hostRoots,
                    NodeRoots = nodeRoots,
                    PassThroughDependencies = passThrough,
                    Boundary = boundary,
                    GroupModes = modes,
                    LayerOf = AssetConventions.LayerOf,
                    IncludeAll = includeAll,
                });

                result.Findings = resolution.Findings;
                result.AllHosts = resolution.AllHosts;
                result.GroupEdges = resolution.GroupEdges;
                result.CycleGroups = resolution.CycleGroups;
                result.GroupModes = modes;
                dependencyCount = resolution.AllHosts.Count;
                exclusions.AddRange(resolution.Exclusions);
            }
            catch (Exception exception)
            {
                Debug.LogError($"{Tag} 组级依赖扫描失败：{exception.Message}");
                result.Findings = Array.Empty<DependencyFinding>();
                result.AllHosts = new Dictionary<string, DependencyHost[]>();
                result.GroupEdges = Array.Empty<(string, string)>();
                result.CycleGroups = Array.Empty<string>();
            }
            finally
            {
                stopwatch.Stop();
                result.DurationSeconds = stopwatch.Elapsed.TotalSeconds;
            }

            return new DependencyScanDetails
            {
                Result = result,
                Exclusions = exclusions,
                GroupCount = groupCount,
                EntryCount = entryCount,
                NonAddressableDependencyCount = dependencyCount,
                ExpandedAssetCount = expandedCount,
                RemovedMissingScriptDependencyEdgeCount = removedMissingScriptEdges,
                PassThroughDependencyEdgeCount = passThroughEdges,
            };
        }

        /// <summary>Shared 前缀读 AssetConventions，不在代码里写死组名。</summary>
        static readonly string SharedGroupPrefix =
            AssetConventions.GroupPrefixes.First(name => name == "Shared") + "_";

        static bool IsSharedGroup(string groupName) =>
            !string.IsNullOrEmpty(groupName) &&
            groupName.StartsWith(SharedGroupPrefix, StringComparison.Ordinal);

        /// <summary>把分组条目转成记录级根：跳过空路径和文件夹条目，按分组名/地址固定排序。</summary>
        static List<DependencyRoot> BuildRoots(IEnumerable<AddressableAssetGroup> groups)
        {
            var roots = new List<DependencyRoot>();
            foreach (AddressableAssetGroup group in groups.Where(value => value != null)
                .OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                foreach (AddressableAssetEntry entry in group.entries.OrderBy(value => value.address, StringComparer.Ordinal))
                {
                    if (entry == null || string.IsNullOrEmpty(entry.AssetPath)) continue;
                    if (AssetDatabase.IsValidFolder(entry.AssetPath)) continue;
                    roots.Add(new DependencyRoot
                    {
                        AssetPath = entry.AssetPath,
                        Group = group.Name,
                        EntryAddress = string.IsNullOrEmpty(entry.address) ? entry.AssetPath : entry.address,
                    });
                }
            }
            return roots;
        }

        /// <summary>扫描范围：计划内、参与构建、且不是 Test/BuiltIn/Default/Code/Boot/Patch_ 的分组（plan §4.2）。</summary>
        static bool IsScanGroup(AddressableAssetGroup group, HashSet<string> wanted)
        {
            if (group == null) return false;
            string name = group.Name;
            if (name == AssetConventions.BuiltInGroup || name == AssetConventions.TestGroup ||
                name == AssetConventions.DefaultGroup || name == AssetConventions.CodeGroup) return false;
            if (name.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal)) return false;
            if (AssetConventions.IsLocalGroup(name)) return false;
            if (wanted != null && !wanted.Contains(name)) return false;
            BundledAssetGroupSchema schema = group.GetSchema<BundledAssetGroupSchema>();
            return schema != null && schema.IncludeInBuild;
        }

        static GroupBundleMode ToGroupBundleMode(BundledAssetGroupSchema schema)
        {
            if (schema == null) return GroupBundleMode.Unknown;
            switch (schema.BundleMode)
            {
                case BundledAssetGroupSchema.BundlePackingMode.PackTogether: return GroupBundleMode.PackTogether;
                case BundledAssetGroupSchema.BundlePackingMode.PackSeparately: return GroupBundleMode.PackSeparately;
                case BundledAssetGroupSchema.BundlePackingMode.PackTogetherByLabel: return GroupBundleMode.PackTogetherByLabel;
                default: return GroupBundleMode.Unknown;
            }
        }

        /// <summary>
        /// 从所有生产根出发收集直接依赖：根一定展开；非 Addressable 依赖递归展开到遇到 Addressable 边界为止。
        /// 直接依赖先按构建真实边界过滤（只丢掉缺失脚本引用）；场景/预制体实例化的 prefab 边同时记入
        /// <paramref name="passThrough"/>，解析器只展开其内容、不把 prefab 资产本身算主机。
        /// 根缺失/被删时 AssetDatabase 返回空，跳过并继续（plan §4.7）。
        /// </summary>
        static Dictionary<string, string[]> CollectDependencies(IEnumerable<DependencyRoot> roots,
            IReadOnlyDictionary<string, string> boundary,
            out Dictionary<string, HashSet<string>> passThrough,
            out int removedDependencyEdges)
        {
            passThrough = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            removedDependencyEdges = 0;
            var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var rootPaths = new HashSet<string>(roots.Select(root => root.AssetPath), StringComparer.Ordinal);
            var queued = new HashSet<string>(rootPaths, StringComparer.Ordinal);
            var pending = new Queue<string>();
            var missingScriptCache = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (string path in rootPaths.OrderBy(value => value, StringComparer.Ordinal)) pending.Enqueue(path);
            while (pending.Count > 0)
            {
                string path = pending.Dequeue();
                if (result.ContainsKey(path)) continue;
                if (!rootPaths.Contains(path) && boundary.ContainsKey(path)) continue;

                int removedForPath;
                HashSet<string> instancePrefabs;
                string[] direct = ResolveDependencies(path, missingScriptCache, out removedForPath, out instancePrefabs);
                removedDependencyEdges += removedForPath;
                result[path] = direct;

                if (instancePrefabs.Count > 0) passThrough[path] = instancePrefabs;

                foreach (string dependency in direct)
                {
                    if (string.IsNullOrEmpty(dependency) || dependency == path) continue;
                    if (boundary.ContainsKey(dependency)) continue;
                    if (result.ContainsKey(dependency)) continue;
                    if (queued.Add(dependency)) pending.Enqueue(dependency);
                }
            }
            return result;
        }

        /// <summary>可能包含缺失脚本组件或 PrefabInstance 的 YAML 资产类型；其它类型没有组件级脚本引用。</summary>
        static readonly HashSet<string> YamlAssetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".prefab",
            ".unity",
            ".asset",
            ".controller",
            ".playable",
        };

        /// <summary>
        /// 构建真实直接依赖：GetDependencies(path,false) 会跟随缺失脚本组件上的序列化引用，但 player/Addressables
        /// 构建会剥掉这些组件；GetDependencies(path,true) 的递归集合不包含它们。为了避免对每个资产都做昂贵的
        /// 递归查询，先只扫描 YAML 里的 m_Script GUID：只有确实含无法解析的脚本时，才用递归集合过滤直接边。
        /// 同一遍扫描顺便收集 PrefabInstance 的 m_SourcePrefab GUID，供实例 prefab 穿透判定复用。
        /// 递归查询失败时保守地保留全部直接依赖，避免漏报真实共享。
        /// </summary>
        static string[] ResolveDependencies(string path, Dictionary<string, bool> missingScriptCache,
            out int removedDependencyEdges, out HashSet<string> instancePrefabs)
        {
            removedDependencyEdges = 0;
            instancePrefabs = new HashSet<string>(StringComparer.Ordinal);
            string[] direct;
            try
            {
                direct = AssetDatabase.GetDependencies(path, false) ?? Array.Empty<string>();
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"{Tag} 读依赖失败，跳过 {path}：{exception.Message}");
                return Array.Empty<string>();
            }
            if (direct.Length == 0) return direct;

            string extension = Path.GetExtension(path) ?? "";
            if (!YamlAssetExtensions.Contains(extension)) return direct;

            var scriptGuids = new HashSet<string>(StringComparer.Ordinal);
            var sourcePrefabGuids = new HashSet<string>(StringComparer.Ordinal);
            ScanYamlReferences(path, scriptGuids, sourcePrefabGuids);

            string[] resolved = direct;
            if (HasMissingScript(scriptGuids, missingScriptCache))
            {
                try
                {
                    string[] recursive = AssetDatabase.GetDependencies(path, true) ?? Array.Empty<string>();
                    resolved = KeepResolvedDependencies(direct, recursive);
                    removedDependencyEdges = direct.Length - resolved.Length;
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"{Tag} 读递归依赖失败，保留直接依赖 {path}：{exception.Message}");
                }
            }

            if (sourcePrefabGuids.Count > 0 &&
                (extension.Equals(".prefab", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".unity", StringComparison.OrdinalIgnoreCase)))
            {
                instancePrefabs = MapInstancePrefabs(sourcePrefabGuids, resolved);
            }
            return resolved;
        }

        /// <summary>脚本 GUID 是否都能解析；结果按 GUID 缓存，避免同一脚本在多个资产里重复查 AssetDatabase。</summary>
        static bool HasMissingScript(HashSet<string> scriptGuids, Dictionary<string, bool> cache)
        {
            foreach (string guid in scriptGuids)
            {
                if (string.IsNullOrEmpty(guid)) continue;
                if (!cache.TryGetValue(guid, out bool exists))
                {
                    exists = !string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(guid));
                    cache.Add(guid, exists);
                }
                if (!exists) return true;
            }
            return false;
        }

        /// <summary>把 m_SourcePrefab GUID 映射回直接依赖里的 prefab 路径；只保留直接依赖，避免把别的引用误当实例。</summary>
        static HashSet<string> MapInstancePrefabs(HashSet<string> sourcePrefabGuids, IReadOnlyList<string> dependencies)
        {
            var instancePrefabs = new HashSet<string>(StringComparer.Ordinal);
            var prefabByGuid = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string dependency in dependencies)
            {
                if (!dependency.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                string guid = AssetDatabase.AssetPathToGUID(dependency);
                if (!string.IsNullOrEmpty(guid) && !prefabByGuid.ContainsKey(guid))
                    prefabByGuid.Add(guid, dependency);
            }
            if (prefabByGuid.Count == 0) return instancePrefabs;
            foreach (string guid in sourcePrefabGuids)
            {
                if (prefabByGuid.TryGetValue(guid, out string prefabPath))
                    instancePrefabs.Add(prefabPath);
            }
            return instancePrefabs;
        }

        /// <summary>
        /// 纯过滤规则：只保留同时出现在递归集合里的直接依赖。独立成 internal 便于 CheckTest 用正反例直接验证，
        /// 不需要在测试里造缺失脚本资产。
        /// </summary>
        internal static string[] KeepResolvedDependencies(string[] direct, IEnumerable<string> recursive)
        {
            if (direct == null || direct.Length == 0) return Array.Empty<string>();
            if (recursive == null) return direct;
            var available = new HashSet<string>(recursive, StringComparer.Ordinal);
            if (available.Count == 0) return direct;
            return direct
                .Where(dependency => !string.IsNullOrEmpty(dependency) && available.Contains(dependency))
                .ToArray();
        }

        /// <summary>
        /// 单遍扫描 YAML，收集 m_Script 和 m_SourcePrefab 的 GUID。字节级顺序读比逐行 Split 快；
        /// 512 字节重叠覆盖跨缓冲区的行。二进制资产（不以 %YAML 开头）直接跳过，避免误匹配。
        /// </summary>
        static void ScanYamlReferences(string path, HashSet<string> scriptGuids, HashSet<string> sourcePrefabGuids)
        {
            const int BufferSize = 1 << 20;
            const int CarrySize = 512;
            byte[] buffer = new byte[BufferSize + CarrySize];
            int carry = 0;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    BufferSize, FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = stream.Read(buffer, carry, BufferSize)) > 0)
                    {
                        int total = carry + read;
                        if (carry == 0 && !StartsWithYamlHeader(buffer, total)) return;
                        ScanYamlChunk(buffer, total, scriptGuids, sourcePrefabGuids);
                        carry = Math.Min(CarrySize, total);
                        Array.Copy(buffer, total - carry, buffer, 0, carry);
                    }
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"{Tag} 读 YAML 引用失败，跳过缺失脚本/实例检测 {path}：{exception.Message}");
            }
        }

        static bool StartsWithYamlHeader(byte[] buffer, int length)
        {
            const string Header = "%YAML";
            int offset = length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
            if (length - offset < Header.Length) return true;
            for (int i = 0; i < Header.Length; i++)
            {
                if (buffer[offset + i] != (byte)Header[i]) return false;
            }
            return true;
        }

        static void ScanYamlChunk(byte[] buffer, int length, HashSet<string> scriptGuids,
            HashSet<string> sourcePrefabGuids)
        {
            for (int index = 0; index + 9 <= length; index++)
            {
                if (buffer[index] != (byte)'m' || buffer[index + 1] != (byte)'_') continue;
                bool isScript = MatchesAscii(buffer, index, length, "m_Script:");
                bool isSource = !isScript && MatchesAscii(buffer, index, length, "m_SourcePrefab:");
                if (!isScript && !isSource) continue;

                string guid = ReadGuidWithinLine(buffer, index + (isScript ? 9 : 15), length);
                if (string.IsNullOrEmpty(guid)) continue;
                if (isScript) scriptGuids.Add(guid);
                else sourcePrefabGuids.Add(guid);
            }
        }

        static string ReadGuidWithinLine(byte[] buffer, int start, int length)
        {
            int limit = Math.Min(length, start + 200);
            for (int index = start; index + 5 <= limit; index++)
            {
                if (buffer[index] == (byte)'\n' || buffer[index] == (byte)'\r') return null;
                if (buffer[index] != (byte)'g' || buffer[index + 1] != (byte)'u' ||
                    buffer[index + 2] != (byte)'i' || buffer[index + 3] != (byte)'d' ||
                    buffer[index + 4] != (byte)':') continue;

                int guidStart = index + 5;
                while (guidStart < limit && (buffer[guidStart] == (byte)' ' || buffer[guidStart] == (byte)'\t'))
                    guidStart++;
                int guidEnd = guidStart;
                while (guidEnd < limit && IsHex(buffer[guidEnd])) guidEnd++;
                return guidEnd - guidStart == 32 ? Encoding.ASCII.GetString(buffer, guidStart, 32) : null;
            }
            return null;
        }

        static bool IsHex(byte value) =>
            (value >= (byte)'0' && value <= (byte)'9') ||
            (value >= (byte)'a' && value <= (byte)'f') ||
            (value >= (byte)'A' && value <= (byte)'F');

        static bool MatchesAscii(byte[] buffer, int start, int length, string token)
        {
            if (start + token.Length > length) return false;
            for (int i = 0; i < token.Length; i++)
            {
                if (buffer[start + i] != (byte)token[i]) return false;
            }
            return true;
        }
    }
}
