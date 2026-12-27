using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 补丁热更：热更构建时把改过的进包资源临时挪进补丁分组，打成远程的补丁包。
    /// docs/modules/assets-and-hot-update.md "资源热更"。热更构建时（已按分发方式切换好分组）：
    /// - Gather：找出进包分组（Cannot Change Post Release）里和发版时相比变了的资源，连同和它们有引用关系、必须一起换的进包资源
    ///   （Addressables 的 GatherModifiedEntriesWithDependencies：包里还引用旧副本的资源也要换）。不参与这次构建的分组（Production 下的 Test 组）不算。
    ///   收集时按自身/依赖 hash 过滤：自身没变、只是依赖 hash 变了的条目（key/value 都算）跳过；自身和依赖都没变时，
    ///   key 保守保留（同组场景可能被一起标），value 跳过。跳过的不挪进补丁分组，打日志说明。
    ///   同组整包：不含任何场景条目的 PackTogether 进包分组里只要有一个 cached 空/自身 hash 变的条目，整组所有条目
    ///   （含文件夹子条目）都进补丁，让旧的在包 bundle 离开场景依赖桶；PackSeparately/PackTogetherByLabel/Code/Boot/
    ///   IncludeInBuild=false/含场景的组不整组。整包原因写“同组有自身变条目，整包补丁”。
    /// - Apply：按原分组临时挪进补丁分组 Patch_&lt;原分组名&gt;（Remote 模板、可热更），热更构建把它们打成远程的补丁包；Dispose 时挪回原分组、
    ///   删掉补丁分组、清掉 Addressables 的"热更受限"标记，再逐字节核对原分组文件（不一样就写回挪之前的内容）。
    /// - RecoverLeftovers：构建中途崩溃留下的补丁分组，构建前检查时自动挪回、删掉。
    /// 每次都和发版存档比，补丁是累计的（发版以来的全部改动）；某个分组没再改，它的补丁包名不变，玩家不用重新下载。
    /// </summary>
    public static class ContentPatch
    {
        public sealed class Item
        {
            public AddressableAssetEntry Entry;
            public AddressableAssetGroup SourceGroup;

            /// <summary>为什么进补丁：自己变了、依赖变了、发版存档里没有、同组场景被一起标，或同组整包（同组有自身变条目）。</summary>
            public string Reason;
        }

        /// <summary>补丁判定所需的条目状态。Gather 从内容状态和 AssetDatabase 算；CheckTest 用合成值。</summary>
        internal readonly struct EntryState
        {
            public readonly CachedAssetState Cached;
            public readonly Hash128 CurrentHash;
            public readonly bool SameGroupScene;
            public readonly bool DependencyChanged;

            public EntryState(CachedAssetState cached, Hash128 currentHash, bool sameGroupScene, bool dependencyChanged)
            {
                Cached = cached;
                CurrentHash = currentHash;
                SameGroupScene = sameGroupScene;
                DependencyChanged = dependencyChanged;
            }
        }

        /// <summary>一个条目只判一次的补丁结果：是否保留、key/value 角色、状态、保留原因。</summary>
        internal sealed class PatchDecision
        {
            public AddressableAssetEntry Entry;
            public bool IsKey;
            public bool Keep;
            public EntryState State;
            public string Reason;
        }

        /// <summary>测试用：Normal 执行同组整包；Ignore 时 FindWholeGroups 返回空（等价旧的“只带 map 条目”行为）。正常构建为 Normal。</summary>
        internal enum WholeGroupModeForTest
        {
            Normal,
            Ignore,
        }

        /// <summary>测试用的同组整包开关，只由 CheckTest/证据入口临时设置；正常构建保持 Normal。</summary>
        internal static WholeGroupModeForTest WholeGroupForTest = WholeGroupModeForTest.Normal;

        /// <summary>同组整包的触发条件（纯函数）：发版存档里没有，或条目自身 asset hash 变了。</summary>
        internal static bool IsWholeGroupTrigger(CachedAssetState cached, Hash128 currentHash) =>
            cached == null || cached.asset.hash != currentHash;

        /// <summary>
        /// 同组整包的边界（纯函数）：只对 PackTogether、参与本次构建（IncludeInBuild）、不含任何场景条目的组生效；
        /// Code/Boot 启动层（本地组）显式排除，PackSeparately/PackTogetherByLabel 与混合场景组不整组。
        /// 不按 ContentUpdateGroupSchema.StaticContent 区分：它描述本次分发方式，不是内容/代码边界。
        /// </summary>
        internal static bool IsWholeGroupEligible(string groupName, bool includeInBuild,
            BundledAssetGroupSchema.BundlePackingMode bundleMode, bool containsScene)
        {
            if (string.IsNullOrEmpty(groupName)) return false;
            if (AssetConventions.IsLocalGroup(groupName)) return false; // 当前就是 Code/Boot（代码补丁走 CodeBuild 独立路径）
            if (!includeInBuild) return false;
            if (bundleMode != BundledAssetGroupSchema.BundlePackingMode.PackTogether) return false;
            return !containsScene;
        }

        /// <summary>同组整包的边界：按组的 schema 和组内条目（含文件夹子条目）判定；组本身不参与构建或含场景时返回 false。</summary>
        internal static bool IsWholeGroupEligible(AddressableAssetGroup group)
        {
            if (group == null) return false;
            BundledAssetGroupSchema schema = group.GetSchema<BundledAssetGroupSchema>();
            if (schema == null) return false;
            return IsWholeGroupEligible(group.Name, schema.IncludeInBuild, schema.BundleMode, GroupContainsScene(group));
        }

        /// <summary>
        /// 找出要整包的组：modified map（key∪value）里至少一个条目满足 IsWholeGroupTrigger，且组满足整包边界。
        /// WholeGroupForTest=Ignore 时返回空（等价旧行为），用于组级红例。
        /// </summary>
        internal static HashSet<AddressableAssetGroup> FindWholeGroups(
            IEnumerable<(AddressableAssetEntry Entry, CachedAssetState Cached, Hash128 CurrentHash)> modifiedUnion)
        {
            var wholeGroups = new HashSet<AddressableAssetGroup>();
            if (WholeGroupForTest == WholeGroupModeForTest.Ignore) return wholeGroups;
            if (modifiedUnion == null) return wholeGroups;

            // 同一个组只需要算一次边界（含场景检查会展开组内条目）。
            var eligibleByGroup = new Dictionary<AddressableAssetGroup, bool>();
            foreach (var item in modifiedUnion)
            {
                AddressableAssetEntry entry = item.Entry;
                if (entry == null || !IsWholeGroupTrigger(item.Cached, item.CurrentHash)) continue;
                AddressableAssetGroup group = entry.parentGroup;
                if (group == null || wholeGroups.Contains(group)) continue;
                if (!eligibleByGroup.TryGetValue(group, out bool eligible))
                    eligibleByGroup[group] = eligible = IsWholeGroupEligible(group);
                if (eligible) wholeGroups.Add(group);
            }
            return wholeGroups;
        }

        /// <summary>整包组的所有条目（直接条目 + 文件夹子条目，用 GatherAllAssets 展开），跨组去重。</summary>
        internal static List<AddressableAssetEntry> ExpandWholeGroupEntries(IEnumerable<AddressableAssetGroup> wholeGroups)
        {
            var result = new List<AddressableAssetEntry>();
            var seen = new HashSet<AddressableAssetEntry>();
            if (wholeGroups == null) return result;
            var assets = new List<AddressableAssetEntry>();
            foreach (AddressableAssetGroup group in wholeGroups)
            {
                if (group == null) continue;
                assets.Clear();
                group.GatherAllAssets(assets, includeSelf: true, recurseAll: true, includeSubObjects: false);
                foreach (AddressableAssetEntry entry in assets)
                    if (entry != null && seen.Add(entry)) result.Add(entry);
            }
            return result;
        }

        static bool GroupContainsScene(AddressableAssetGroup group)
        {
            foreach (AddressableAssetEntry entry in ExpandWholeGroupEntries(new[] { group }))
                if (entry != null && entry.IsScene) return true;
            return false;
        }

        /// <summary>
        /// 组装补丁判定（纯函数，Gather 和 CheckTest 共用）：modified map 的 key/value 按角色判一次（key 优先），
        /// 整包组的全部条目即使不在 map 里也保留；每个条目只判一次，跳过的 key 不会被 value 角色加回来。
        /// </summary>
        internal static List<PatchDecision> DecidePatchEntries(
            IEnumerable<AddressableAssetEntry> keys,
            IEnumerable<AddressableAssetEntry> values,
            IEnumerable<AddressableAssetEntry> wholeGroupEntries,
            Func<AddressableAssetEntry, EntryState> stateOf)
        {
            var wholeSet = new HashSet<AddressableAssetEntry>();
            if (wholeGroupEntries != null)
                foreach (AddressableAssetEntry entry in wholeGroupEntries)
                    if (entry != null) wholeSet.Add(entry);

            var stateByEntry = new Dictionary<AddressableAssetEntry, EntryState>();
            EntryState State(AddressableAssetEntry entry)
            {
                if (!stateByEntry.TryGetValue(entry, out EntryState state))
                    stateByEntry[entry] = state = stateOf(entry);
                return state;
            }

            var keyList = keys == null
                ? new List<AddressableAssetEntry>()
                : keys.Where(entry => entry != null).ToList();
            var baseDecisions = DecideRoleUnion(keyList, values ?? Array.Empty<AddressableAssetEntry>(), (entry, isKey) =>
            {
                EntryState state = State(entry);
                return ShouldPatch(state.Cached, state.CurrentHash, state.DependencyChanged, state.SameGroupScene, isKey,
                    wholeSet.Contains(entry));
            });

            var decisions = new List<PatchDecision>(baseDecisions.Count + wholeSet.Count);
            foreach (var decision in baseDecisions)
            {
                EntryState state = State(decision.Value);
                decisions.Add(new PatchDecision
                {
                    Entry = decision.Value,
                    IsKey = decision.IsKey,
                    Keep = decision.Keep,
                    State = state,
                    Reason = ChangeReason(state.Cached, state.CurrentHash, state.SameGroupScene, wholeSet.Contains(decision.Value)),
                });
            }

            var decided = new HashSet<AddressableAssetEntry>(baseDecisions.Select(d => d.Value));
            foreach (AddressableAssetEntry entry in wholeSet
                         .OrderBy(e => e.parentGroup != null ? e.parentGroup.Name : "", StringComparer.Ordinal)
                         .ThenBy(e => e.address, StringComparer.Ordinal))
            {
                if (!decided.Add(entry)) continue;
                EntryState state = State(entry);
                decisions.Add(new PatchDecision
                {
                    Entry = entry,
                    IsKey = false,
                    Keep = ShouldPatch(state.Cached, state.CurrentHash, state.DependencyChanged, state.SameGroupScene,
                        isKey: false, wholeGroup: true),
                    State = state,
                    Reason = ChangeReason(state.Cached, state.CurrentHash, state.SameGroupScene, wholeGroup: true),
                });
            }
            return decisions;
        }

        /// <summary>要进补丁的资源，按原分组、地址排序。archive 读不了时返回 null。</summary>
        public static List<Item> Gather(AddressableAssetSettings settings, string archive)
        {
            AddressablesContentState cacheData = ContentUpdateScript.LoadContentState(archive);
            if (cacheData == null) return null;
            var cachedByGuid = new Dictionary<string, CachedAssetState>(StringComparer.OrdinalIgnoreCase);
            foreach (var cached in cacheData.cachedInfos)
                if (cached != null) cachedByGuid[cached.asset.guid.ToString()] = cached;

            var map = ContentUpdateScript.GatherModifiedEntriesWithDependencies(settings, archive);

            // 同一个依赖会被很多条目引用（一个场景有几百个依赖），当前依赖 hash 按路径缓存。
            var dependencyHashByPath = new Dictionary<string, Hash128>(StringComparer.Ordinal);
            EntryState State(AddressableAssetEntry entry)
            {
                cachedByGuid.TryGetValue(entry.guid, out CachedAssetState cached);
                BundledAssetGroupSchema bundleSchema = entry.parentGroup?.GetSchema<BundledAssetGroupSchema>();
                bool sameGroupScene = entry.IsScene && bundleSchema != null &&
                    bundleSchema.BundleMode != BundledAssetGroupSchema.BundlePackingMode.PackSeparately;
                bool dependencyChanged = false;
                if (cached?.dependencies != null)
                {
                    foreach (var dependency in cached.dependencies)
                    {
                        // 依赖资源被删掉、或读不到当前 hash，都按“变了”处理（和 Addressables 重算缓存状态的口径一致）。
                        string path = AssetDatabase.GUIDToAssetPath(dependency.guid.ToString());
                        if (string.IsNullOrEmpty(path))
                        {
                            dependencyChanged = true;
                            break;
                        }
                        if (!dependencyHashByPath.TryGetValue(path, out Hash128 current))
                        {
                            current = AssetDatabase.GetAssetDependencyHash(path);
                            dependencyHashByPath[path] = current;
                        }
                        if (!current.isValid || current != dependency.hash)
                        {
                            dependencyChanged = true;
                            break;
                        }
                    }
                }
                return new EntryState(cached, AssetDatabase.GetAssetDependencyHash(entry.AssetPath), sameGroupScene, dependencyChanged);
            }

            var states = new Dictionary<AddressableAssetEntry, EntryState>();
            foreach (var entry in map.Keys.Concat(map.Values.SelectMany(v => v)))
                if (entry != null && !states.ContainsKey(entry))
                    states[entry] = State(entry);

            // 整包组：modified map（key∪value）里至少一个条目 cached 空/自身 hash 变，且组满足边界。
            // 整组条目单独算 state（不在 map 里的也要有 cached/current/dependency）。
            var modifiedUnion = states.Select(pair => (Entry: pair.Key, pair.Value.Cached, pair.Value.CurrentHash)).ToList();
            HashSet<AddressableAssetGroup> wholeGroups = FindWholeGroups(modifiedUnion);
            List<AddressableAssetEntry> wholeEntries = ExpandWholeGroupEntries(wholeGroups);
            foreach (AddressableAssetEntry entry in wholeEntries)
                if (!states.ContainsKey(entry))
                    states[entry] = State(entry);

            if (wholeGroups.Count > 0)
            {
                Dictionary<string, long> cachedBundleSizes = CachedBundleSizes(cacheData);
                var lines = wholeGroups.OrderBy(g => g.Name, StringComparer.Ordinal).Select(group =>
                {
                    var groupEntries = wholeEntries.Where(e => e.parentGroup == group).ToList();
                    long cachedBytes = -1;
                    foreach (AddressableAssetEntry entry in groupEntries)
                    {
                        if (!states.TryGetValue(entry, out EntryState state) || state.Cached?.bundleFileId == null) continue;
                        if (cachedBundleSizes.TryGetValue(state.Cached.bundleFileId, out long size))
                        {
                            cachedBytes = size;
                            break;
                        }
                    }
                    return WholeGroupLogLine(group.Name, groupEntries.Count, cachedBytes);
                });
                Debug.Log($"[Build] 补丁：同组整包 {wholeGroups.Count} 个分组（组内有 cached 空/自身 hash 变的条目，整组进补丁）：\n- " +
                          string.Join("\n- ", lines));
            }

            // map 的 key 是 Addressables 标出来的修改条目（含同组被标的场景），value 是依赖它们/被它们引用的条目；
            // 同一个条目可能两边都有：只按 key 角色判定一次，被跳过的 key 不会被 value 角色加回来。
            // 整包组内的非 map 条目也在这里补成决策（保留、原因写同组整包）。
            var decisions = DecidePatchEntries(map.Keys, map.Values.SelectMany(v => v), wholeEntries, entry => states[entry]);

            var items = new Dictionary<AddressableAssetEntry, Item>();
            var skipped = new List<(AddressableAssetEntry Entry, AddressableAssetGroup Group, string Reason)>();
            foreach (PatchDecision decision in decisions)
            {
                if (decision.Keep)
                {
                    items[decision.Entry] = new Item
                    {
                        Entry = decision.Entry,
                        SourceGroup = decision.Entry.parentGroup,
                        Reason = decision.Reason,
                    };
                }
                else
                {
                    // 不参与这次构建的分组（Test 组、产品计划外分组）本来就不会进补丁，不列进跳过日志。
                    AddressableAssetGroup group = decision.Entry.parentGroup;
                    if (group != null && group.GetSchema<BundledAssetGroupSchema>()?.IncludeInBuild == true)
                        skipped.Add((decision.Entry, group,
                            SkipReason(decision.State.DependencyChanged, decision.State.SameGroupScene, decision.IsKey)));
                }
            }
            string skipLog = SkipLogBlock(skipped);
            if (skipLog != null) Debug.Log(skipLog);

            ClearRestrictionFlags(settings);
            return items.Values
                .Where(i => i.SourceGroup != null && i.SourceGroup.GetSchema<BundledAssetGroupSchema>()?.IncludeInBuild == true)
                .OrderBy(i => i.SourceGroup.Name, StringComparer.Ordinal).ThenBy(i => i.Entry.address, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// 补丁条目的原因，优先级 cached 空 &gt; 自身变 &gt; 同组整包 &gt; 依赖变（只用于仍被跳过的非整包条目）。
        /// Addressables 的修改 map 把“自身未变、依赖变”的条目也当 key；不能一律写“自己变了”。
        /// PackTogether/PackTogetherByLabel 组里某个场景变了时，AddAllDependentScenesFromModifiedEntries
        /// 会把同组场景也标进来；这些场景自身和依赖都可能没变，原因写“依赖变了或同组场景被一起标”。
        /// </summary>
        internal static string ChangeReason(CachedAssetState cached, Hash128 currentAssetHash, bool sameGroupScene = false, bool wholeGroup = false)
        {
            if (cached == null) return "发版存档里没有";
            if (cached.asset.hash != currentAssetHash) return "自己变了";
            if (wholeGroup) return "同组有自身变条目，整包补丁";
            return sameGroupScene ? "依赖变了或同组场景被一起标" : "依赖变了";
        }

        /// <summary>测试用：Normal 按规则过滤；AlwaysPatch 复现旧行为（全部保留），AlwaysSkip 演示误跳（全部跳过）。正常构建为 Normal。</summary>
        internal enum PatchFilterModeForTest
        {
            Normal,
            AlwaysPatch,
            AlwaysSkip,
        }

        /// <summary>测试用的过滤模式，只由 CheckTest/证据入口临时设置；正常构建保持 Normal。</summary>
        internal static PatchFilterModeForTest FilterModeForTest = PatchFilterModeForTest.Normal;

        /// <summary>
        /// 补丁过滤（纯函数）：发版存档里没有、或自身 hash 变了的条目保留；组被标记整包时组内条目也保留（在依赖跳过之前）；
        /// 自身没变但依赖 hash 变了的跳过（key/value 都适用）；自身和依赖 hash 都没变时，key 保守保留（同组场景可能被一起标），
        /// value 跳过（含同组被标的场景型和被引用的普通资源型）。sameGroupScene 只区分“同组被一起标”的跳过原因，
        /// value 的跳过也适用于非同组条目。AlwaysPatch/AlwaysSkip 仍在最前面，用于复现旧行为/误跳。
        /// </summary>
        internal static bool ShouldPatch(CachedAssetState cached, Hash128 currentHash, bool dependencyChanged, bool sameGroupScene, bool isKey, bool wholeGroup = false)
        {
            if (FilterModeForTest == PatchFilterModeForTest.AlwaysPatch) return true;
            if (FilterModeForTest == PatchFilterModeForTest.AlwaysSkip) return false;
            if (cached == null) return true;
            if (cached.asset.hash != currentHash) return true;
            if (wholeGroup) return true;
            if (dependencyChanged) return false;
            // 自身和依赖都没变：key 保守保留（同组被标的 key 也走这里），value 无论是否同组都跳过。
            return isKey;
        }

        /// <summary>
        /// 补丁收集的角色并集：modified map 的 key 和 value 可能包含同一个条目。
        /// 每个条目只判定一次；key 角色优先，key 判定跳过时不会被 value 角色加回来。
        /// </summary>
        internal static List<(T Value, bool IsKey, bool Keep)> DecideRoleUnion<T>(
            IEnumerable<T> keys, IEnumerable<T> values, Func<T, bool, bool> shouldPatch)
        {
            var keyList = keys.ToList();
            var decided = new HashSet<T>(keyList);
            var result = new List<(T Value, bool IsKey, bool Keep)>(keyList.Count);
            foreach (var key in keyList)
                result.Add((key, true, shouldPatch(key, true)));
            foreach (var value in values)
            {
                if (value == null || !decided.Add(value)) continue;
                result.Add((value, false, shouldPatch(value, false)));
            }
            return result;
        }

        /// <summary>跳过日志的原因：依赖 hash 变了，或自身和依赖都没变（同组被标 / 普通 value），带 key/value 角色。</summary>
        internal static string SkipReason(bool dependencyChanged, bool sameGroupScene, bool isKey)
        {
            string why = dependencyChanged
                ? "依赖 hash 变了"
                : sameGroupScene ? "自身和依赖 hash 都没变、同组场景被一起标" : "自身和依赖 hash 都没变";
            return $"{why}（{(isKey ? "key" : "value")} 跳过）";
        }

        /// <summary>跳过日志的一行：组 / address：原因。</summary>
        internal static string SkipLogLine(AddressableAssetGroup group, AddressableAssetEntry entry, string reason) =>
            $"{(group != null ? group.Name : "（无分组）")} / {entry.address}：{reason}";

        /// <summary>跳过日志整块：N 条 + 按组/address 排序的每行；没有要跳过的返回 null。</summary>
        internal static string SkipLogBlock(IEnumerable<(AddressableAssetEntry Entry, AddressableAssetGroup Group, string Reason)> skipped)
        {
            if (skipped == null) return null;
            var entries = skipped.Where(s => s.Entry != null).ToList();
            if (entries.Count == 0) return null;
            return $"[Build] 补丁：跳过 {entries.Count} 个条目（自身 hash 未变，不打进补丁）：\n- " + string.Join("\n- ",
                entries.OrderBy(s => s.Group != null ? s.Group.Name : "", StringComparer.Ordinal)
                    .ThenBy(s => s.Entry.address, StringComparer.Ordinal)
                    .Select(s => SkipLogLine(s.Group, s.Entry, s.Reason)));
        }

        /// <summary>整包日志的一行：组名、整组条目数、发版缓存包大小（取不到时写“大小未知”）。</summary>
        internal static string WholeGroupLogLine(string groupName, int entryCount, long cachedBundleBytes) =>
            $"{groupName}：{entryCount} 个条目，发版缓存包 {(cachedBundleBytes >= 0 ? cachedBundleBytes.ToString("N0") + " B" : "大小未知")}";

        /// <summary>发版存档里的 bundle 大小（catalog 数据里的 BundleSize），按 bundleFileId 查。</summary>
        static Dictionary<string, long> CachedBundleSizes(AddressablesContentState cacheData)
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (cacheData?.cachedBundles == null) return sizes;
            foreach (CachedBundleState bundle in cacheData.cachedBundles)
                if (bundle != null && !string.IsNullOrEmpty(bundle.bundleFileId) &&
                    bundle.data is AssetBundleRequestOptions options)
                    sizes[bundle.bundleFileId] = options.BundleSize;
            return sizes;
        }

        /// <summary>补丁分组的名字：Patch_ + 原分组名。</summary>
        public static string PatchGroupName(string sourceGroup) => AssetConventions.PatchGroupPrefix + sourceGroup;

        /// <summary>
        /// 补丁分组的 GUID：由原分组的 GUID 算出来，每次热更都一样。资源包的内部 ID 按分组 GUID 算（Internal Bundle Id Mode =
        /// Group Guid Project Id Hash），补丁分组每次新建、GUID 随机的话，内容没变的补丁包名也会变，玩家每次热更都要重下全部补丁（实测过）。
        /// </summary>
        public static string PatchGroupGuid(AddressableAssetGroup source)
        {
            using var md5 = MD5.Create();
            var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes("JunoFramework.Patch/" + source.Guid));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>分组 GUID 的字段（Addressables 只在 internal 的 Initialize 里设）。找不到时（Addressables 升级改了）补丁构建中止，不悄悄生成会变的包名。</summary>
        static readonly FieldInfo GroupGuidField = typeof(AddressableAssetGroup).GetField("m_GUID", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>最近一次还原时，存盘后和挪之前不一样、只好写回原内容的分组文件数。正常应该是 0（正反例检查它）。</summary>
        public static int LastRewrittenFiles { get; private set; }

        /// <summary>测试用：第 index 个分组挪完以后抛异常，模拟 MoveEntries 在中途失败（正常构建为 null）。</summary>
        internal static Action<int> MoveFailureForTest;

        /// <summary>按原分组把 items 临时挪进补丁分组，Dispose 时还原。出错时已经挪了的先还原再抛出。</summary>
        public static IDisposable Apply(AddressableAssetSettings settings, IReadOnlyList<Item> items)
        {
            var template = settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>().FirstOrDefault(t => t != null && t.Name == AssetConventions.RemoteTemplate)
                           ?? throw new InvalidOperationException($"找不到 {AssetConventions.RemoteTemplate} 组模板，先执行 {JunoFrameworkTools.MenuApplyRemoteSettings}");
            var sources = items.Select(i => i.SourceGroup).Distinct().ToList();
            var files = new Dictionary<string, byte[]>();
            foreach (var group in sources)
            {
                string path = AssetDatabase.GetAssetPath(group);
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) files[path] = File.ReadAllBytes(path);
            }

            var moves = new List<(AddressableAssetGroup Source, AddressableAssetGroup Patch, List<AddressableAssetEntry> Entries)>();

            // 逐步还原：某一步失败也继续做后面的（先把资源挪回去，再删分组、存盘、写回文件），
            // 并且不让还原时的异常盖掉构建中途的原始异常（最后按 suppressErrors 决定要不要再抛）。
            void Restore(bool suppressErrors)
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
                        Debug.LogError($"[Build] 补丁：还原时{what}失败：{e.Message}");
                        first ??= e;
                    }
                }

                for (int i = moves.Count - 1; i >= 0; i--)
                {
                    var (source, patch, entries) = moves[i];
                    // 只挪还在补丁分组里的：MoveEntries 可能只挪了一部分（挪到一半抛异常），
                    // 也可能用户在这次构建前手动挪过。全量重挪会把已经在原分组的条目再挪一遍。
                    var moved = entries.Where(e => e != null && e.parentGroup == patch).ToList();
                    Step($"把 {moved.Count} 个资源挪回 {source.Name}", () =>
                    {
                        if (moved.Count > 0) settings.MoveEntries(moved, source, false, false);
                    });
                    Step($"删掉补丁分组 {patch.Name}", () => settings.RemoveGroup(patch));
                }
                Step("清掉热更受限标记", () => ClearRestrictionFlags(settings));
                foreach (var group in sources)
                {
                    var target = group;
                    Step($"保存分组 {target.Name}", () =>
                    {
                        EditorUtility.SetDirty(target);
                        AssetDatabase.SaveAssetIfDirty(target);
                    });
                }
                Step("保存 Addressables 设置", () =>
                {
                    EditorUtility.SetDirty(settings);
                    AssetDatabase.SaveAssetIfDirty(settings);
                });

                var rewritten = new List<string>();
                foreach (var pair in files)
                {
                    Step($"写回分组文件 {pair.Key}", () =>
                    {
                        if (File.Exists(pair.Key) && File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)) return;
                        File.WriteAllBytes(pair.Key, pair.Value);
                        AssetDatabase.ImportAsset(pair.Key, ImportAssetOptions.ForceUpdate);
                        rewritten.Add(pair.Key);
                    });
                }
                LastRewrittenFiles = rewritten.Count;
                if (rewritten.Count > 0)
                    Debug.LogWarning($"[Build] 补丁：还原后这些分组文件和挪之前不一样，已写回挪之前的内容：{string.Join("、", rewritten)}");
                else
                    Debug.Log($"[Build] 补丁：{moves.Count} 个补丁分组已删掉，资源挪回了原分组（分组文件和挪之前一致）。");

                // 正常 Dispose 时还原失败要报出来（原行为）；正在处理构建中途的异常时只记日志，不覆盖原始异常。
                if (!suppressErrors && first != null) throw first;
            }

            try
            {
                foreach (var bySource in items.GroupBy(i => i.SourceGroup))
                {
                    var patch = settings.CreateGroup(PatchGroupName(bySource.Key.Name), false, false, false, template.SchemaObjects);
                    var entries = bySource.Select(i => i.Entry).ToList();
                    // 先记下条目再挪：MoveEntries 挪到一半抛异常时，还原要拿得到这个分组里全部条目。
                    moves.Add((bySource.Key, patch, entries));
                    if (GroupGuidField == null || GroupGuidField.FieldType != typeof(string))
                        throw new InvalidOperationException("找不到 Addressables 分组的 GUID 字段 m_GUID（Addressables 升级了？），补丁包名会每次都变，先改 ContentPatch.PatchGroupGuid 的做法");
                    GroupGuidField.SetValue(patch, PatchGroupGuid(bySource.Key));
                    EditorUtility.SetDirty(patch);
                    patch.GetSchema<BundledAssetGroupSchema>().IncludeInBuild = true;
                    patch.GetSchema<ContentUpdateGroupSchema>().StaticContent = false;
                    settings.MoveEntries(entries, patch, false, false);
                    MoveFailureForTest?.Invoke(moves.Count - 1);
                }
            }
            catch
            {
                Restore(suppressErrors: true);
                throw;
            }

            Debug.Log($"[Build] 补丁：{items.Count} 个资源临时挪进 {moves.Count} 个补丁分组（{string.Join("、", moves.Select(m => $"{m.Patch.Name} {m.Entries.Count} 个"))}），构建完挪回");
            return new Restorer(() => Restore(suppressErrors: false));
        }

        /// <summary>
        /// 构建中途崩溃留下的补丁分组：把资源挪回原分组（Patch_ 后面的名字），删掉补丁分组。返回说明，没有要恢复的返回 null。
        /// 原分组找不到时不动它，返回的说明里写明（校验器会因为分组名不合规拦下构建）。
        /// </summary>
        public static string RecoverLeftovers(AddressableAssetSettings settings)
        {
            var leftovers = settings.groups.Where(g => g != null && g.Name.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal)).ToList();
            if (leftovers.Count == 0) return null;
            var lines = new List<string>();
            foreach (var patch in leftovers)
            {
                var source = settings.FindGroup(patch.Name.Substring(AssetConventions.PatchGroupPrefix.Length));
                if (source == null)
                {
                    lines.Add($"{patch.Name}：找不到原分组，没动它，要手动把里面的资源挪回去再删掉这个分组");
                    continue;
                }
                var entries = patch.entries.ToList();
                if (entries.Count > 0) settings.MoveEntries(entries, source, false, false);
                settings.RemoveGroup(patch);
                lines.Add($"{patch.Name}：{entries.Count} 个资源挪回 {source.Name}");
                EditorUtility.SetDirty(source);
            }
            ClearRestrictionFlags(settings);
            AssetDatabase.SaveAssets();
            return "上次构建中途中断留下的补丁分组已恢复：" + string.Join("；", lines);
        }

        /// <summary>
        /// 清掉 Addressables 找改动时写的"热更受限"标记。资源上的标记会存进分组文件（git 里的噪音），分组上的会让 Groups 窗口一直显示警告。
        /// 分组那个的 setter 是 internal，用 Addressables 自己的 ClearContentUpdateNotifications 清（找不到这个方法时只清资源上的）。
        /// </summary>
        static void ClearRestrictionFlags(AddressableAssetSettings settings)
        {
            var clear = typeof(ContentUpdateScript).GetMethod("ClearContentUpdateNotifications", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            foreach (var group in settings.groups)
            {
                if (group == null) continue;
                if (clear != null) clear.Invoke(null, new object[] { group });
                foreach (var entry in group.entries)
                    if (entry.FlaggedDuringContentUpdateRestriction) entry.FlaggedDuringContentUpdateRestriction = false;
            }
        }

        sealed class Restorer : IDisposable
        {
            Action _action;
            public Restorer(Action action) => _action = action;

            public void Dispose()
            {
                _action?.Invoke();
                _action = null;
            }
        }
    }
}
