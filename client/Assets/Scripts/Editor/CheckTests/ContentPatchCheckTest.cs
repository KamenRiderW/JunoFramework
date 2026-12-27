using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：补丁包的临时分组建了能原样还原，出错、构建中途崩溃以后也挪得回去。
    /// 还验补丁过滤真值表（自身/依赖 hash、key/value 角色）、跳过日志的一行格式，以及同组整包
    /// （触发条件、边界、全组条目展开、原因优先级、WholeGroupForTest=Ignore 旧行为）和多条目 Apply。
    /// 查的是补丁热更的 ContentPatch、ReleaseInfo。菜单 JunoFramework/自检工具/正反例：补丁热更，结果看 [ContentPatchCheckTest] 日志
    /// （最后一行是 PASS / FAIL 数）。在项目真实的分组上临时建补丁分组、挪资源再还原（包括出错时、模拟崩溃后的自动恢复），
    /// 检查还原后的分组和文件都和之前一样、没有留下补丁分组；发版信息在 Temp/ 下读写。不留改动。
    /// </summary>
    public static class ContentPatchCheckTest
    {
        const string Tag = "[ContentPatchCheckTest]";
        static int _pass, _fail;

        // 挑两个不同分组里的框架资源（只拷走框架的工程里也有）：常驻层 Config 分组里的文本表、Common 分组里的样式表。
        const string TextTableKey = "Config/Table/Text/TbText";
        const string TextStylesKey = "UI/TextStyles";

        public static void Run()
        {
            _pass = _fail = 0;
            ReasonCases();
            FilterCases();
            RoleUnionCases();
            WholeGroupTriggerCases();
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            WholeGroupBoundaryCases(settings);
            WholeGroupFindCases(settings);
            WholeGroupExpansionCases(settings);
            WholeGroupDecisionCases(settings);

            Check(ContentPatch.PatchGroupName(AssetConventions.ConfigGroup) == "Patch_" + AssetConventions.ConfigGroup, "补丁分组的名字是 Patch_ + 原分组名");
            var anyGroup = settings.FindGroup(AssetConventions.ConfigGroup);
            Check(anyGroup != null && ContentPatch.PatchGroupGuid(anyGroup) == ContentPatch.PatchGroupGuid(anyGroup) && ContentPatch.PatchGroupGuid(anyGroup) != anyGroup.Guid
                  && ContentPatch.PatchGroupGuid(anyGroup) != ContentPatch.PatchGroupGuid(settings.FindGroup("Common")),
                "补丁分组的 GUID：同一个原分组每次一样，和原分组、别的补丁分组都不同");
            Check(!settings.groups.Any(IsPatchGroup) && ContentPatch.RecoverLeftovers(settings) == null, "项目里没有留下补丁分组，没有要恢复的");
            Check(!AssetConventions.IsValidGroupName("Patch_" + AssetConventions.ConfigGroup), "Patch_ 开头的名字不是合规的分组名（留下来会被校验器拦下）");

            var textTable = Find(settings, TextTableKey);
            var textStyles = Find(settings, TextStylesKey);
            if (textTable == null || textStyles == null)
            {
                Check(false, $"找不到测试用的资源 {TextTableKey} / {TextStylesKey}");
                Finish();
                return;
            }

            SkipLogCases(textTable, textStyles);
            var items = new List<ContentPatch.Item>
            {
                new ContentPatch.Item { Entry = textTable, SourceGroup = textTable.parentGroup, Reason = "测试" },
                new ContentPatch.Item { Entry = textStyles, SourceGroup = textStyles.parentGroup, Reason = "测试" },
            };
            MoveAndRestore(settings, items, fail: false);
            MoveAndRestore(settings, items, fail: true);
            MidApplyFailure(settings, items);
            MoveAndRestoreWholeGroup(settings);
            MidApplyWholeGroupFailure(settings);
            RecoverAfterCrash(settings, textTable);
            ReleaseInfoCases();

            Finish();
        }

        static void MoveAndRestore(AddressableAssetSettings settings, List<ContentPatch.Item> items, bool fail)
        {
            string what = fail ? "（挪进去以后出错）" : "";
            var sources = items.ToDictionary(i => i.Entry, i => i.SourceGroup);
            var groupFiles = sources.Values.Distinct().Select(AssetDatabase.GetAssetPath).ToDictionary(p => p, File.ReadAllBytes);
            int groupCount = settings.groups.Count;
            string remoteBuild = settings.profileSettings.GetProfileDataByName(AssetConventions.RemoteBuildPath).Id;
            string remoteLoad = settings.profileSettings.GetProfileDataByName(AssetConventions.RemoteLoadPath).Id;

            try
            {
                using (ContentPatch.Apply(settings, items))
                {
                    var patches = settings.groups.Where(IsPatchGroup).ToList();
                    Check(patches.Count == sources.Values.Distinct().Count(), $"{what}每个原分组一个补丁分组（{string.Join("、", patches.Select(g => g.Name))}）");
                    bool moved = items.All(i => i.Entry.parentGroup != null && i.Entry.parentGroup.Name == ContentPatch.PatchGroupName(i.SourceGroup.Name));
                    Check(moved, $"{what}资源挪进了自己原分组的补丁分组");
                    bool remote = patches.All(g =>
                    {
                        var b = g.GetSchema<BundledAssetGroupSchema>();
                        var u = g.GetSchema<ContentUpdateGroupSchema>();
                        return b != null && u != null && b.BuildPath.Id == remoteBuild && b.LoadPath.Id == remoteLoad && !u.StaticContent && b.IncludeInBuild
                               && b.BundleNaming == BundledAssetGroupSchema.BundleNamingStyle.AppendHash && b.BundleMode == BundledAssetGroupSchema.BundlePackingMode.PackTogether;
                    });
                    Check(remote, $"{what}补丁分组是远程、可热更、参与构建、文件名带 hash、Pack Together（Remote 模板）");
                    Check(patches.All(g => g.Guid == ContentPatch.PatchGroupGuid(sources.Values.First(src => ContentPatch.PatchGroupName(src.Name) == g.Name))),
                        $"{what}补丁分组的 GUID 由原分组算出来、每次一样（包名只随内容变）");
                    if (fail) throw new InvalidOperationException("模拟构建出错");
                }
            }
            catch (InvalidOperationException e) when (fail && e.Message == "模拟构建出错")
            {
            }

            Check(items.All(i => i.Entry.parentGroup == sources[i.Entry]), $"{what}还原后资源回到原分组");
            Check(!settings.groups.Any(IsPatchGroup) && settings.groups.Count == groupCount && !LeftoverPatchFiles().Any(),
                $"{what}补丁分组和它的文件都删掉了{(LeftoverPatchFiles().Any() ? "；留下的：" + string.Join("、", LeftoverPatchFiles()) : "")}");
            var changed = groupFiles.Where(f => !File.ReadAllBytes(f.Key).SequenceEqual(f.Value)).Select(f => f.Key).ToList();
            Check(changed.Count == 0 && ContentPatch.LastRewrittenFiles == 0,
                $"{what}原分组文件和挪之前逐字节一致、不用写回（写回了 {ContentPatch.LastRewrittenFiles} 个{(changed.Count > 0 ? "；不一致的：" + string.Join("、", changed) : "")}）");
            Check(settings.groups.Where(g => g != null).SelectMany(g => g.entries).All(e => !e.FlaggedDuringContentUpdateRestriction), $"{what}没有留下\"热更受限\"标记");
        }

        /// <summary>
        /// 第二个分组挪资源时出错：第一个分组已经挪完、第二个刚挪完还没记下来。
        /// 还原必须把两个分组的资源都挪回原分组、删掉补丁分组，而且抛出的是注入的原始异常，不能被还原时的异常盖掉。
        /// </summary>
        static void MidApplyFailure(AddressableAssetSettings settings, List<ContentPatch.Item> items)
        {
            var sources = items.ToDictionary(i => i.Entry, i => i.SourceGroup);
            var groupFiles = sources.Values.Distinct().Select(AssetDatabase.GetAssetPath).ToDictionary(p => p, File.ReadAllBytes);
            int groupCount = settings.groups.Count;
            int movedAtFailure = -1, patchesAtFailure = -1;
            ContentPatch.MoveFailureForTest = index =>
            {
                if (index != 1) return;
                movedAtFailure = items.Count(i => i.Entry.parentGroup != null &&
                                                  i.Entry.parentGroup.Name.StartsWith(AssetConventions.PatchGroupPrefix, System.StringComparison.Ordinal));
                patchesAtFailure = settings.groups.Count(IsPatchGroup);
                throw new InvalidOperationException("模拟第二次挪资源时出错");
            };
            bool originalSeen = false;
            bool restoredByCode = false;
            int patchesByCode = -1, rewrittenByCode = -1;
            try
            {
                using (ContentPatch.Apply(settings, items))
                {
                }
            }
            catch (InvalidOperationException e) when (e.Message == "模拟第二次挪资源时出错")
            {
                originalSeen = true;
                restoredByCode = items.All(i => i.Entry.parentGroup == sources[i.Entry]);
                patchesByCode = settings.groups.Count(IsPatchGroup);
                rewrittenByCode = ContentPatch.LastRewrittenFiles;
            }
            finally
            {
                ContentPatch.MoveFailureForTest = null;
                // 万一还原没做完（旧代码反例），把测试用的资源放回原分组，别把项目留在坏状态。
                foreach (var pair in sources)
                {
                    if (pair.Key.parentGroup == pair.Value) continue;
                    try { settings.MoveEntries(new List<AddressableAssetEntry> { pair.Key }, pair.Value, false, false); }
                    catch (Exception e) { Debug.LogError($"{Tag} 测试收尾时挪回 {pair.Key.address} 失败：{e.Message}"); }
                }
                AssetDatabase.SaveAssets();
            }

            Check(movedAtFailure == items.Count && patchesAtFailure == sources.Values.Distinct().Count(),
                $"注入时两个分组的资源都已挪进补丁分组（{movedAtFailure}/{items.Count} 个资源、{patchesAtFailure} 个分组）");
            Check(originalSeen, "抛出的是注入的原始异常，没有被还原时的异常盖掉");
            Check(restoredByCode, $"中途失败时 ContentPatch 自己把资源全部挪回原分组（实际 {(restoredByCode ? "是" : "否")}；否的时候上面有测试收尾挪回的日志）");
            Check(patchesByCode == 0, $"中途失败时 ContentPatch 自己删掉了补丁分组（实际留下 {patchesByCode} 个）");
            Check(!settings.groups.Any(IsPatchGroup) && settings.groups.Count == groupCount && !LeftoverPatchFiles().Any(),
                "中途失败后补丁分组和它的文件都没有留下");
            var changed = groupFiles.Where(f => !File.ReadAllBytes(f.Key).SequenceEqual(f.Value)).Select(f => f.Key).ToList();
            Check(changed.Count == 0 && rewrittenByCode == 0,
                $"中途失败后原分组文件和挪之前逐字节一致、不用写回（ContentPatch 写回了 {rewrittenByCode} 个{(changed.Count > 0 ? "；不一致的：" + string.Join("、", changed) : "")}）");
        }

        /// <summary>模拟热更构建中途崩溃：补丁分组和挪进去的资源留在项目里。构建前的 RecoverLeftovers 要把它们挪回去。</summary>
        static void RecoverAfterCrash(AddressableAssetSettings settings, AddressableAssetEntry entry)
        {
            var source = entry.parentGroup;
            byte[] before = File.ReadAllBytes(AssetDatabase.GetAssetPath(source));
            var template = settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>().First(t => t != null && t.Name == AssetConventions.RemoteTemplate);
            string patchName = ContentPatch.PatchGroupName(source.Name);
            var patch = settings.CreateGroup(patchName, false, false, false, template.SchemaObjects);
            settings.MoveEntries(new List<AddressableAssetEntry> { entry }, patch, false, false);
            AssetDatabase.SaveAssets();

            string report = ContentPatch.RecoverLeftovers(settings);
            Check(report != null && report.Contains(patchName), $"崩溃留下的补丁分组被发现并说明：{report}");
            Check(entry.parentGroup == source && !settings.groups.Any(IsPatchGroup) && !LeftoverPatchFiles().Any(), "资源挪回原分组，补丁分组删掉了");
            Check(File.ReadAllBytes(AssetDatabase.GetAssetPath(source)).SequenceEqual(before), "原分组文件和崩溃前一致");
        }

        static void ReleaseInfoCases()
        {
            var boot = ReleaseInfo.BootSceneHashes();
            Check(boot.ContainsKey(AssetConventions.BootScenePath) && boot.Count > 1, $"Boot 场景和它引用的资源都有 hash（{boot.Count} 个）");
            Check(boot.Keys.All(p => !p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)), "脚本不算（代码改动本来就只能发新版本）");
            Check(ReleaseInfo.Changes(boot, ReleaseInfo.BootSceneHashes()).Count == 0, "没改东西时算两次结果一样");

            var edited = new Dictionary<string, string>(boot) { [AssetConventions.BootScenePath] = "0" };
            var added = new Dictionary<string, string>(boot) { ["Assets/Old.mat"] = "0" };
            var removed = new Dictionary<string, string>(boot);
            removed.Remove(AssetConventions.BootScenePath);
            Check(ReleaseInfo.Changes(edited, boot).SequenceEqual(new[] { $"{AssetConventions.BootScenePath}（变了）" }), "发版后变了的被报出来");
            Check(ReleaseInfo.Changes(added, boot).SequenceEqual(new[] { "Assets/Old.mat（不再引用）" }), "发版时引用、现在不引用的被报出来");
            Check(ReleaseInfo.Changes(removed, boot).SequenceEqual(new[] { $"{AssetConventions.BootScenePath}（新引用的）" }), "发版后新引用的被报出来");

            string dir = "Temp/JunoFramework/ContentPatchCheckTest";
            Directory.CreateDirectory(dir);
            string archive = $"{dir}/{AssetConventions.ContentStateFileName}";
            ReleaseInfo.Write(archive, 12345);
            bool read = ReleaseInfo.TryRead(archive, out long packaged, out var bootRead);
            Check(read && packaged == 12345 && ReleaseInfo.Changes(bootRead, boot).Count == 0 && ReleaseInfo.PathFor(archive) == $"{dir}/{AssetConventions.ReleaseInfoFileName}",
                "发版信息写在存档旁边，读回来一样");
            bool protocolRead = ReleaseInfo.TryReadProtocol(archive, out uint protocolVersion, out var protocolFiles);
            Check(protocolRead && protocolVersion == ProtocolRules.CurrentVersion() && protocolFiles.Count > 0 && ProtocolRules.Changes(protocolFiles, ProtocolRules.SourceFileHashes()).Count == 0,
                $"发版信息里记了协议版本（{protocolVersion}）和每个 .proto 的 hash（{(protocolFiles != null ? protocolFiles.Count : 0)} 个），读回来一样");
            File.WriteAllText(ReleaseInfo.PathFor(archive), "{\"packagedBytes\":1,\"bootScene\":[],\"tablesRecorded\":true,\"tables\":[]}\n");
            Check(ReleaseInfo.TryRead(archive, out _, out _) && !ReleaseInfo.TryReadProtocol(archive, out _, out _), "旧版发版信息（没记协议）读得出来，协议那一项读不到");

            // 没有发版信息（旧存档，降级）和发版信息坏了（中止）不能混为一谈。
            File.Delete(ReleaseInfo.PathFor(archive));
            Check(ReleaseInfo.TryRead(archive, out _, out _, out string missingProblem) == ReleaseInfo.ReadResult.Missing && missingProblem == null,
                "没有发版信息时结果是 Missing（旧存档可以降级），不算坏");
            File.WriteAllText(ReleaseInfo.PathFor(archive), "{\"packagedBytes\":123,\"bootScene\":[{\"path\":\"Assets/Boot.unity\",\"ha");
            var corrupt = ReleaseInfo.TryRead(archive, out long corruptBytes, out var corruptBoot, out string corruptProblem);
            Check(corrupt == ReleaseInfo.ReadResult.Corrupt && corruptBytes == 0 && corruptBoot == null && !string.IsNullOrEmpty(corruptProblem),
                $"发版信息截断（JSON 坏了）时结果是 Corrupt、带原因：{corruptProblem}");
            Check(!ReleaseInfo.TryRead(archive, out _, out _), "旧签名把损坏也算读不到（兼容旧调用点）");
            Check(!ReleaseInfo.TryReadTables(archive, out _) && !ReleaseInfo.TryReadProtocol(archive, out _, out _), "发版信息坏了时表格、协议那两项读不到，不抛异常");
            File.WriteAllText(ReleaseInfo.PathFor(archive), " \n");
            Check(ReleaseInfo.TryRead(archive, out _, out _, out _) == ReleaseInfo.ReadResult.Corrupt, "发版信息是空内容时结果是 Corrupt");

            // 原子写：替换已有的发版信息后读得出来，不会留下 .tmp。
            ReleaseInfo.Write(archive, 23456);
            var afterWrite = ReleaseInfo.TryRead(archive, out packaged, out _, out string writeProblem);
            Check(afterWrite == ReleaseInfo.ReadResult.Ok && packaged == 23456 && writeProblem == null && !File.Exists(ReleaseInfo.PathFor(archive) + ".tmp"),
                "再写一次发版信息是原子替换，读回来是新值，没有留下 .tmp");
            Directory.CreateDirectory(ReleaseInfo.PathFor(archive) + ".dir");
            File.Delete(ReleaseInfo.PathFor(archive));
            Directory.Move(ReleaseInfo.PathFor(archive) + ".dir", ReleaseInfo.PathFor(archive));
            bool writeFailed = false;
            try
            {
                ReleaseInfo.Write(archive, 1);
            }
            catch (Exception)
            {
                writeFailed = true;
            }
            Check(writeFailed && !File.Exists(ReleaseInfo.PathFor(archive) + ".tmp") && Directory.Exists(ReleaseInfo.PathFor(archive)),
                "写发版信息失败时删掉临时文件，不留下 .tmp");
            Directory.Delete(ReleaseInfo.PathFor(archive));
            File.Delete(ReleaseInfo.PathFor(archive));
        }

        /// <summary>纯函数：补丁原因不能把“依赖变了”写成“自己变了”（早期报告的误导来源）。</summary>
        static void ReasonCases()
        {
            var cached = new CachedAssetState { asset = new AssetState { hash = new Hash128(1, 2, 3, 4) } };
            Check(ContentPatch.ChangeReason(null, default) == "发版存档里没有", "发版存档里没有的条目原因");
            Check(ContentPatch.ChangeReason(cached, new Hash128(1, 2, 3, 4)) == "依赖变了", "资源 hash 没变时原因只说依赖变了");
            Check(ContentPatch.ChangeReason(cached, new Hash128(1, 2, 3, 4), sameGroupScene: true) == "依赖变了或同组场景被一起标",
                "PackTogether/PackTogetherByLabel 组里的同组场景不冒充依赖变化");
            Check(ContentPatch.ChangeReason(cached, new Hash128(5, 6, 7, 8)) == "自己变了", "资源 hash 变了时原因说自己变了");
        }

        /// <summary>纯函数：过滤真值表。cached 空/自身变保留；自身未变+依赖变跳过；自身+依赖都没变时 key 保守、value 跳过。</summary>
        static void FilterCases()
        {
            var unchanged = new Hash128(1, 2, 3, 4);
            var changed = new Hash128(5, 6, 7, 8);
            var cached = new CachedAssetState { asset = new AssetState { hash = unchanged } };

            Check(ContentPatch.ShouldPatch(null, unchanged, dependencyChanged: false, sameGroupScene: false, isKey: false),
                "发版存档里没有的条目保留（value 角色）");
            Check(ContentPatch.ShouldPatch(null, unchanged, dependencyChanged: true, sameGroupScene: true, isKey: true),
                "发版存档里没有的条目优先保留（即使依赖 hash 也变了）");
            Check(ContentPatch.ShouldPatch(cached, changed, dependencyChanged: true, sameGroupScene: true, isKey: false),
                "自己 hash 变了的条目保留（自己的变化优先于依赖/同组）");
            Check(!ContentPatch.ShouldPatch(cached, unchanged, dependencyChanged: true, sameGroupScene: false, isKey: true),
                "自身未变、依赖 hash 变了：key 跳过");
            Check(!ContentPatch.ShouldPatch(cached, unchanged, dependencyChanged: true, sameGroupScene: true, isKey: false),
                "自身未变、依赖 hash 变了：value 跳过");
            Check(ContentPatch.ShouldPatch(cached, unchanged, dependencyChanged: false, sameGroupScene: true, isKey: true),
                "自身+依赖都没变、同组场景被一起标：key 保守保留");
            Check(!ContentPatch.ShouldPatch(cached, unchanged, dependencyChanged: false, sameGroupScene: true, isKey: false),
                "自身+依赖都没变、同组场景被一起标：value 跳过（Level01/02 型反向依赖）");
            Check(!ContentPatch.ShouldPatch(cached, unchanged, dependencyChanged: false, sameGroupScene: false, isKey: false),
                "自身+依赖都没变、非 sameGroup：value 跳过（LightingData 型被引用资源）");
            Check(ContentPatch.ShouldPatch(cached, unchanged, dependencyChanged: false, sameGroupScene: false, isKey: true),
                "自身+依赖都没变、非 sameGroup：key 保守保留");
        }

        /// <summary>纯函数：key+value 并集的角色判定——key 优先、每个条目只判一次、被跳过的 key 不会被 value 复活。</summary>
        static void RoleUnionCases()
        {
            var noRevive = ContentPatch.DecideRoleUnion(
                new[] { "key-skip" }, new[] { "key-skip" },
                (address, isKey) => !isKey); // key 跳过；value 角色本来会保留
            Check(noRevive.Count == 1 && noRevive[0].IsKey && !noRevive[0].Keep,
                "被跳过的 key 作为 value 不会复活");

            var valueDoesNotDropKey = ContentPatch.DecideRoleUnion(
                new[] { "key-keep" }, new[] { "key-keep" },
                (address, isKey) => isKey); // key 保留；value 角色本来会跳过
            Check(valueDoesNotDropKey.Count == 1 && valueDoesNotDropKey[0].IsKey && valueDoesNotDropKey[0].Keep,
                "value 角色跳过不会带走 key");

            var once = ContentPatch.DecideRoleUnion(
                new[] { "k" }, new[] { "k", "v", "v" },
                (address, isKey) => true);
            Check(once.Count == 2 && once.Count(d => d.Value == "k") == 1 && once.Count(d => d.Value == "v") == 1,
                "key+value 并集里每个条目只判定一次（重复的 key/value 不重复收集）");
        }

        /// <summary>跳过日志的一行/整块必须有 N、组、address 和原因（Gather 用同一个格式化函数）。</summary>
        static void SkipLogCases(AddressableAssetEntry entry, AddressableAssetEntry other)
        {
            string dependencyLine = ContentPatch.SkipLogLine(entry.parentGroup, entry,
                ContentPatch.SkipReason(dependencyChanged: true, sameGroupScene: false, isKey: true));
            Check(dependencyLine.Contains(entry.parentGroup.Name) && dependencyLine.Contains(entry.address) && dependencyLine.Contains("依赖 hash 变了"),
                $"跳过日志的一行带组、address、原因：{dependencyLine}");

            string sameGroupLine = ContentPatch.SkipLogLine(entry.parentGroup, entry,
                ContentPatch.SkipReason(dependencyChanged: false, sameGroupScene: true, isKey: false));
            Check(sameGroupLine.Contains("同组场景被一起标") && sameGroupLine.Contains("value 跳过"),
                $"同组被标的 value 跳过原因：{sameGroupLine}");

            var skipped = new List<(AddressableAssetEntry Entry, AddressableAssetGroup Group, string Reason)>
            {
                (other, other.parentGroup, ContentPatch.SkipReason(dependencyChanged: true, sameGroupScene: false, isKey: false)),
                (entry, entry.parentGroup, ContentPatch.SkipReason(dependencyChanged: false, sameGroupScene: false, isKey: true)),
                (entry, entry.parentGroup, ContentPatch.SkipReason(dependencyChanged: true, sameGroupScene: false, isKey: true)),
            };
            string block = ContentPatch.SkipLogBlock(skipped);
            Check(block != null && block.Split('\n').Length == 4 && block.Contains("跳过 3 个条目"),
                "跳过日志整块写明 N 条并逐条列出");
            Check(block != null && block.Contains(entry.parentGroup.Name + " / " + entry.address) &&
                  block.Contains(other.parentGroup.Name + " / " + other.address),
                "跳过日志整块每条都带组和 address");
            int entryAt = block != null ? block.IndexOf(entry.parentGroup.Name + " / " + entry.address, StringComparison.Ordinal) : -1;
            int otherAt = block != null ? block.IndexOf(other.parentGroup.Name + " / " + other.address, StringComparison.Ordinal) : -1;
            int groupOrder = string.CompareOrdinal(entry.parentGroup.Name, other.parentGroup.Name);
            bool entryFirst = groupOrder < 0 || (groupOrder == 0 && string.CompareOrdinal(entry.address, other.address) < 0);
            Check(entryAt >= 0 && otherAt >= 0 && (entryFirst ? entryAt < otherAt : otherAt < entryAt),
                "跳过日志整块按组名、address 排序");
            Check(ContentPatch.SkipLogBlock(new List<(AddressableAssetEntry Entry, AddressableAssetGroup Group, string Reason)>()) == null,
                "没有要跳过的条目时不输出跳过日志");
        }

        /// <summary>纯函数：同组整包的触发条件——cached 空/自身 hash 变。</summary>
        static void WholeGroupTriggerCases()
        {
            var unchanged = new Hash128(1, 2, 3, 4);
            var changed = new Hash128(5, 6, 7, 8);
            var cached = new CachedAssetState { asset = new AssetState { hash = unchanged } };

            Check(ContentPatch.IsWholeGroupTrigger(null, unchanged), "整包触发：发版存档里没有");
            Check(ContentPatch.IsWholeGroupTrigger(cached, changed), "整包触发：自身 hash 变了");
            Check(!ContentPatch.IsWholeGroupTrigger(cached, unchanged), "整包不触发：自身 hash 未变");
        }

        /// <summary>整包边界：只对不含场景、参与构建的 PackTogether 组生效；Code/Boot/ByLabel/PackSeparately 排除。</summary>
        static void WholeGroupBoundaryCases(AddressableAssetSettings settings)
        {
            AddressableAssetGroup whole = WholeGroupFixture(settings);
            Check(whole != null, "找到整包边界测试用的非场景 PackTogether 小组");
            if (whole == null) return;
            BundledAssetGroupSchema schema = whole.GetSchema<BundledAssetGroupSchema>();
            Check(ContentPatch.IsWholeGroupEligible(whole), $"{whole.Name} 满足整包边界（非场景、PackTogether、参与构建）");
            Check(!ContentPatch.IsWholeGroupEligible(whole.Name, schema.IncludeInBuild,
                    BundledAssetGroupSchema.BundlePackingMode.PackTogetherByLabel, containsScene: false),
                "PackTogetherByLabel 不整组");
            Check(!ContentPatch.IsWholeGroupEligible(whole.Name, includeInBuild: false, schema.BundleMode, containsScene: false),
                "IncludeInBuild=false 的组不整组");
            Check(!ContentPatch.IsWholeGroupEligible(whole.Name, schema.IncludeInBuild,
                    BundledAssetGroupSchema.BundlePackingMode.PackTogether, containsScene: true),
                "含场景的组不整组");
            Check(!ContentPatch.IsWholeGroupEligible(AssetConventions.CodeGroup, includeInBuild: true,
                    BundledAssetGroupSchema.BundlePackingMode.PackTogether, containsScene: false),
                "Code 组不整组");
            Check(!ContentPatch.IsWholeGroupEligible("Boot", includeInBuild: true,
                    BundledAssetGroupSchema.BundlePackingMode.PackTogether, containsScene: false),
                "Boot 组不整组");

            AddressableAssetGroup test = settings.FindGroup(AssetConventions.TestGroup);
            if (test != null)
                Check(!ContentPatch.IsWholeGroupEligible(test), "Test 组（PackSeparately）不整组");
            AddressableAssetGroup code = settings.FindGroup(AssetConventions.CodeGroup);
            if (code != null)
                Check(!ContentPatch.IsWholeGroupEligible(code), "真实 Code 组不整组");
            AddressableAssetGroup boot = settings.FindGroup("Boot");
            if (boot != null)
                Check(!ContentPatch.IsWholeGroupEligible(boot), "真实 Boot 组不整组");
            AddressableAssetGroup sceneGroup = settings.groups.FirstOrDefault(g => g != null &&
                g.entries.Any(e => e != null && e.IsScene) &&
                g.GetSchema<BundledAssetGroupSchema>()?.BundleMode == BundledAssetGroupSchema.BundlePackingMode.PackTogether)
                ?? settings.groups.FirstOrDefault(g => g != null && g.entries.Any(e => e != null && e.IsScene));
            if (sceneGroup != null)
                Check(!ContentPatch.IsWholeGroupEligible(sceneGroup), $"场景组 {sceneGroup.Name} 不整组（含场景）");
        }

        /// <summary>FindWholeGroups：触发、混合场景组、纯场景组、PackSeparately、IncludeInBuild、Ignore 旧行为。</summary>
        static void WholeGroupFindCases(AddressableAssetSettings settings)
        {
            AddressableAssetGroup whole = WholeGroupFixture(settings);
            if (whole == null) return;
            AddressableAssetEntry entry = whole.entries.FirstOrDefault(e => e != null);
            if (entry == null) return;
            var unchanged = new Hash128(1, 2, 3, 4);
            var changed = new Hash128(5, 6, 7, 8);
            var cached = new CachedAssetState { asset = new AssetState { hash = unchanged } };

            HashSet<AddressableAssetGroup> groups = ContentPatch.FindWholeGroups(
                new[] { (Entry: entry, Cached: cached, CurrentHash: changed) });
            Check(groups.SetEquals(new[] { whole }), $"{whole.Name} 有自身变条目时整组标记");

            groups = ContentPatch.FindWholeGroups(
                new[] { (Entry: entry, Cached: cached, CurrentHash: unchanged) });
            Check(groups.Count == 0, "自身 hash 未变（没有 cached 空）的条目不整组");

            groups = ContentPatch.FindWholeGroups(
                new[] { (Entry: entry, Cached: (CachedAssetState)null, CurrentHash: changed) });
            Check(groups.Contains(whole), "cached 空（新增条目）也触发整组");

            AddressableAssetGroup mixed = settings.groups.FirstOrDefault(g => g != null &&
                g.GetSchema<BundledAssetGroupSchema>()?.BundleMode == BundledAssetGroupSchema.BundlePackingMode.PackTogether &&
                g.entries.Any(e => e != null && e.IsScene) && g.entries.Any(e => e != null && !e.IsScene));
            if (mixed != null)
            {
                AddressableAssetEntry atlas = mixed.entries.First(e => e != null && !e.IsScene);
                groups = ContentPatch.FindWholeGroups(
                    new[] { (Entry: atlas, Cached: cached, CurrentHash: changed) });
                Check(groups.Count == 0 && !groups.Contains(mixed), $"混合场景组 {mixed.Name} 的非场景条目变了也不整组");
            }

            AddressableAssetGroup pureScene = settings.groups.FirstOrDefault(g => g != null && g.entries.Count > 0 &&
                g.entries.All(e => e != null && e.IsScene));
            if (pureScene != null)
            {
                AddressableAssetEntry scene = pureScene.entries.First(e => e != null);
                groups = ContentPatch.FindWholeGroups(
                    new[] { (Entry: scene, Cached: cached, CurrentHash: changed) });
                Check(groups.Count == 0, $"纯场景组 {pureScene.Name} 自身变了也不整组（场景按原规则只带自己）");
            }

            AddressableAssetGroup test = settings.FindGroup(AssetConventions.TestGroup);
            if (test != null && test.entries.Count > 0)
            {
                groups = ContentPatch.FindWholeGroups(
                    new[] { (Entry: test.entries.First(), Cached: cached, CurrentHash: changed) });
                Check(groups.Count == 0, "Test 组（PackSeparately）有自身变条目也不整组");
            }

            BundledAssetGroupSchema schema = whole.GetSchema<BundledAssetGroupSchema>();
            bool includeInBuild = schema.IncludeInBuild;
            try
            {
                schema.IncludeInBuild = false;
                groups = ContentPatch.FindWholeGroups(
                    new[] { (Entry: entry, Cached: cached, CurrentHash: changed) });
                Check(groups.Count == 0, "IncludeInBuild=false（Test/计划外）的组不整组");
            }
            finally
            {
                schema.IncludeInBuild = includeInBuild;
            }

            BundledAssetGroupSchema.BundlePackingMode bundleMode = schema.BundleMode;
            try
            {
                schema.BundleMode = BundledAssetGroupSchema.BundlePackingMode.PackTogetherByLabel;
                groups = ContentPatch.FindWholeGroups(
                    new[] { (Entry: entry, Cached: cached, CurrentHash: changed) });
                Check(groups.Count == 0, "PackTogetherByLabel 组有自身变条目也不整组");
            }
            finally
            {
                schema.BundleMode = bundleMode;
            }

            ContentPatch.WholeGroupModeForTest previous = ContentPatch.WholeGroupForTest;
            try
            {
                ContentPatch.WholeGroupForTest = ContentPatch.WholeGroupModeForTest.Ignore;
                groups = ContentPatch.FindWholeGroups(
                    new[] { (Entry: entry, Cached: cached, CurrentHash: changed) });
                Check(groups.Count == 0, "WholeGroupForTest=Ignore 时 FindWholeGroups 返回空（旧行为）");
            }
            finally
            {
                ContentPatch.WholeGroupForTest = previous;
            }
        }

        /// <summary>ExpandWholeGroupEntries：全组条目（含文件夹子条目）、去重、真实小组条目数。</summary>
        static void WholeGroupExpansionCases(AddressableAssetSettings settings)
        {
            AddressableAssetGroup whole = WholeGroupFixture(settings);
            if (whole == null) return;
            List<AddressableAssetEntry> expanded = ContentPatch.ExpandWholeGroupEntries(new[] { whole });
            int directCount = whole.entries.Count(e => e != null);
            Check(expanded.Count >= directCount && expanded.All(e => e != null && e.parentGroup == whole),
                $"{whole.Name} 整组展开 {expanded.Count} 条（直接条目 {directCount}，含文件夹子条目）");
            Check(expanded.Count == expanded.Distinct().Count(), "整组展开条目没有重复");
            if (whole.Name == "Shared_GameKitAnim")
                Check(expanded.Count == 91, $"Shared_GameKitAnim 整组 91 条（实际 {expanded.Count}）");
            AddressableAssetGroup character = settings.FindGroup("Shared_GameKitChar");
            if (character == null)
            {
                Check(true, "Shared_GameKitChar 不存在（副本没有游戏内容组），跳过 Char 组结构断言");
            }
            else
            {
                Check(true, "Shared_GameKitChar 存在（真实 Char 组结构断言的前置）");
                Check(ContentPatch.IsWholeGroupEligible(character),
                    "Shared_GameKitChar 满足整包条件（真实 Char 组结构断言的前置）");
                List<AddressableAssetEntry> charExpanded = ContentPatch.ExpandWholeGroupEntries(new[] { character });
                int charDirect = character.entries.Count(e => e != null);
                Check(charExpanded.All(e => e != null && e.parentGroup == character),
                    "Shared_GameKitChar 整组展开的条目都属于该组");
                Check(charExpanded.Count == charExpanded.Distinct().Count(), "Shared_GameKitChar 整组展开条目没有重复");
                Check(charExpanded.Count >= charDirect,
                    $"Shared_GameKitChar 整组展开 {charExpanded.Count} 条不少于直接条目 {charDirect}");
                bool charHasFolder = character.entries.Any(e =>
                    e != null && e.AssetPath != null && AssetDatabase.IsValidFolder(e.AssetPath));
                if (!charHasFolder)
                    Check(charExpanded.Count == charDirect,
                        $"Shared_GameKitChar 没有文件夹条目时展开数 {charExpanded.Count} 等于直接条目数 {charDirect}");
            }
            Check(ContentPatch.ExpandWholeGroupEntries(new[] { whole, whole }).Count == expanded.Count,
                "同一个整包分组重复传入时只收集一次");

            TempExactCountCase(settings);
            TempFolderExpansionCase(settings);
        }

        /// <summary>合成小组精确条数：临时分组里只放 2 个显式条目，展开数必须正好是 2；结束后条目归还原组、删掉临时分组。</summary>
        static void TempExactCountCase(AddressableAssetSettings settings)
        {
            AddressableAssetGroup source = ApplyGroupFixture(settings);
            List<AddressableAssetEntry> picked = source == null
                ? new List<AddressableAssetEntry>()
                : source.entries.Where(e => e != null && e.AssetPath != null &&
                                            !AssetDatabase.IsValidFolder(e.AssetPath)).Take(2).ToList();
            if (picked.Count < 2)
            {
                Check(true, "合成小组计数用例不适用（没有 2–6 条且含 2 个非文件夹条目的合格小组）");
                return;
            }
            AddressableAssetGroupTemplate template = settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>()
                .FirstOrDefault(t => t != null && t.Name == AssetConventions.RemoteTemplate);
            if (template == null)
            {
                Check(false, "找不到 Remote 组模板，没法建合成小组计数用例");
                return;
            }
            string tempGroupName = "Temp_WholeGroupCountTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            AddressableAssetGroup temp = null;
            var restore = picked.Select(e => (Guid: e.guid, Group: source, Address: e.address)).ToList();
            try
            {
                temp = settings.CreateGroup(tempGroupName, false, false, false, template.SchemaObjects);
                foreach (var item in restore)
                {
                    AddressableAssetEntry entry = settings.CreateOrMoveEntry(item.Guid, temp, false, false);
                    if (entry != null) entry.SetAddress(item.Address, false);
                }
                List<AddressableAssetEntry> expanded = ContentPatch.ExpandWholeGroupEntries(new[] { temp });
                Check(expanded.Count == 2, $"合成小组（2 个显式条目）整组展开正好 2 条（实际 {expanded.Count}）");
                Check(expanded.All(e => e != null && e.parentGroup == temp), "合成小组展开的条目都属于该组");
                Check(expanded.Count == expanded.Distinct().Count(), "合成小组展开条目没有重复");
            }
            finally
            {
                foreach (var item in restore)
                {
                    AddressableAssetEntry entry = settings.CreateOrMoveEntry(item.Guid, item.Group, false, false);
                    if (entry != null) entry.SetAddress(item.Address, false);
                }
                if (temp != null) settings.RemoveGroup(temp);
                var leftovers = Directory.GetFiles("Assets/AddressableAssetsData/AssetGroups", tempGroupName + "*", SearchOption.AllDirectories);
                Check(leftovers.Length == 0, "临时计数测试分组和它的文件都已删掉" +
                    (leftovers.Length > 0 ? "；留下：" + string.Join("、", leftovers) : ""));
            }
        }

        /// <summary>用临时分组 + 真实文件夹验证文件夹条目展开成子条目；结束后删掉临时分组。</summary>
        static void TempFolderExpansionCase(AddressableAssetSettings settings)
        {
            // Animations/GameKit 的项目 controller 现在是 Shared_GameKitAnim 的显式条目，文件夹展开会按规则跳过已地址化的资源；
            // 改用仍有未地址化 prefab 的目录，继续验证“文件夹条目展开成子条目”。
            const string folderPath = "Assets/Prefabs/GameKit";
            string tempGroupName = "Temp_WholeGroupFolderTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string guid = AssetDatabase.AssetPathToGUID(folderPath);
            if (string.IsNullOrEmpty(guid) || !AssetDatabase.IsValidFolder(folderPath))
            {
                Check(true, $"文件夹展开用例不适用（{folderPath} 不存在；框架副本没有这个目录）");
                return;
            }
            AddressableAssetGroupTemplate template = settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>()
                .FirstOrDefault(t => t != null && t.Name == AssetConventions.RemoteTemplate);
            if (template == null)
            {
                Check(false, "找不到 Remote 组模板，没法建文件夹展开用例的临时分组");
                return;
            }
            AddressableAssetGroup temp = null;
            try
            {
                temp = settings.CreateGroup(tempGroupName, false, false, false, template.SchemaObjects);
                AddressableAssetEntry folderEntry = settings.CreateOrMoveEntry(guid, temp, false, false);
                Check(folderEntry != null, "临时分组里加进一个文件夹条目");
                List<AddressableAssetEntry> expanded = ContentPatch.ExpandWholeGroupEntries(new[] { temp });
                Check(expanded.Count > 0 && expanded.All(e => e != folderEntry),
                    "文件夹条目展开成子条目（结果里不含文件夹本身）");
                Check(expanded.Any(e => e.AssetPath != null && e.AssetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)),
                    "文件夹子条目包含目录里的资源");
            }
            finally
            {
                if (temp != null) settings.RemoveGroup(temp);
                var leftovers = Directory.GetFiles("Assets/AddressableAssetsData/AssetGroups", tempGroupName + "*", SearchOption.AllDirectories);
                Check(leftovers.Length == 0, "临时文件夹测试分组和它的文件都已删掉" +
                    (leftovers.Length > 0 ? "；留下：" + string.Join("、", leftovers) : ""));
            }
        }

        /// <summary>组级决策：整组保留、非 map 条目原因、混合场景组、依赖变跳过、全组新条目、key/value 重复、空 map。</summary>
        static void WholeGroupDecisionCases(AddressableAssetSettings settings)
        {
            AddressableAssetGroup whole = WholeGroupFixture(settings);
            if (whole == null) return;
            List<AddressableAssetEntry> expanded = ContentPatch.ExpandWholeGroupEntries(new[] { whole });
            if (expanded.Count < 2)
            {
                Check(false, $"{whole.Name} 至少要有 2 个条目才能验证整组保留");
                return;
            }
            AddressableAssetEntry entry = expanded[0];
            AddressableAssetEntry other = expanded[1];
            var unchanged = new Hash128(1, 2, 3, 4);
            var changed = new Hash128(5, 6, 7, 8);
            var cached = new CachedAssetState { asset = new AssetState { hash = unchanged } };
            ContentPatch.EntryState Unchanged(AddressableAssetEntry e) =>
                new ContentPatch.EntryState(cached, unchanged, sameGroupScene: false, dependencyChanged: false);

            HashSet<AddressableAssetGroup> wholeGroups = ContentPatch.FindWholeGroups(
                new[] { (Entry: entry, Cached: cached, CurrentHash: changed) });
            List<ContentPatch.PatchDecision> decisions = ContentPatch.DecidePatchEntries(
                new[] { entry }, Array.Empty<AddressableAssetEntry>(), ContentPatch.ExpandWholeGroupEntries(wholeGroups),
                e => e == entry ? new ContentPatch.EntryState(cached, changed, false, false) : Unchanged(e));
            Check(decisions.Count == expanded.Count, $"{whole.Name} 整包：组内 {expanded.Count} 个条目都参与判定");
            Check(decisions.All(d => d.Keep), "整包：组内全部条目保留（含不在 modified map 里的）");
            ContentPatch.PatchDecision own = decisions.FirstOrDefault(d => d.Entry == entry);
            Check(own != null && own.IsKey && own.Keep && own.Reason == "自己变了", "整包触发条目按 key 判一次，原因自己变了");
            ContentPatch.PatchDecision untouched = decisions.FirstOrDefault(d => d.Entry == other);
            Check(untouched != null && untouched.Reason == "同组有自身变条目，整包补丁", "整包内未变条目原因：同组有自身变条目，整包补丁");

            // 复现 G6 的 controller 场景：clip 自身变 + 依赖变的 controller。整包打开时 controller 也保留；
            // WholeGroupForTest=Ignore 时 controller 会按“依赖变”被跳过（红例）。
            AddressableAssetEntry controller = expanded.FirstOrDefault(e => e.address == "Char/Animator/Ellen") ?? other;
            wholeGroups = ContentPatch.FindWholeGroups(new[]
            {
                (Entry: entry, Cached: cached, CurrentHash: changed),
                (Entry: controller, Cached: cached, CurrentHash: unchanged),
            });
            decisions = ContentPatch.DecidePatchEntries(new[] { entry, controller }, Array.Empty<AddressableAssetEntry>(),
                ContentPatch.ExpandWholeGroupEntries(wholeGroups),
                e => e == entry
                    ? new ContentPatch.EntryState(cached, changed, false, false)
                    : e == controller
                        ? new ContentPatch.EntryState(cached, unchanged, false, dependencyChanged: true)
                        : Unchanged(e));
            ContentPatch.PatchDecision controllerDecision = decisions.FirstOrDefault(d => d.Entry == controller);
            Check(wholeGroups.Contains(whole) && controllerDecision != null && controllerDecision.Keep,
                "整包组里依赖变的条目（如 controller）也被整包保留，不会被依赖跳过");

            ContentPatch.PatchDecision dependencyOnly = ContentPatch.DecidePatchEntries(
                new[] { entry }, Array.Empty<AddressableAssetEntry>(), Array.Empty<AddressableAssetEntry>(),
                e => new ContentPatch.EntryState(cached, unchanged, false, dependencyChanged: true))[0];
            Check(dependencyOnly.IsKey && !dependencyOnly.Keep, "只有依赖变的条目（key）仍跳过");
            Check(ContentPatch.SkipReason(dependencyOnly.State.DependencyChanged, dependencyOnly.State.SameGroupScene, dependencyOnly.IsKey)
                    .Contains("依赖 hash 变了"),
                "只有依赖变的条目跳过原因");
            Check(ContentPatch.FindWholeGroups(
                    new[] { (Entry: entry, Cached: cached, CurrentHash: unchanged) }).Count == 0,
                "只有依赖变（自身 hash 未变）的组不整组");

            AddressableAssetGroup mixed = settings.groups.FirstOrDefault(g => g != null &&
                g.GetSchema<BundledAssetGroupSchema>()?.BundleMode == BundledAssetGroupSchema.BundlePackingMode.PackTogether &&
                g.entries.Any(e => e != null && e.IsScene) && g.entries.Any(e => e != null && !e.IsScene));
            if (mixed != null)
            {
                AddressableAssetEntry atlas = mixed.entries.First(e => e != null && !e.IsScene);
                wholeGroups = ContentPatch.FindWholeGroups(
                    new[] { (Entry: atlas, Cached: cached, CurrentHash: changed) });
                decisions = ContentPatch.DecidePatchEntries(
                    new[] { atlas }, Array.Empty<AddressableAssetEntry>(), ContentPatch.ExpandWholeGroupEntries(wholeGroups),
                    e => new ContentPatch.EntryState(cached, changed, false, false));
                Check(wholeGroups.Count == 0 && decisions.Count == 1 && decisions[0].Keep && decisions[0].Reason == "自己变了",
                    $"混合场景组 {mixed.Name} 里非场景条目自身变仍按原规则保留");
                Check(!decisions.Any(d => d.Entry.IsScene), "混合场景组的场景没有被强制带进补丁");
            }

            wholeGroups = ContentPatch.FindWholeGroups(
                new[] { (Entry: entry, Cached: (CachedAssetState)null, CurrentHash: changed) });
            decisions = ContentPatch.DecidePatchEntries(
                new[] { entry }, Array.Empty<AddressableAssetEntry>(), ContentPatch.ExpandWholeGroupEntries(wholeGroups),
                e => new ContentPatch.EntryState(null, changed, false, false));
            Check(decisions.Count == expanded.Count && decisions.All(d => d.Keep), "整组都是新条目（cached 空）时全组保留");
            Check(decisions.All(d => d.Reason == "发版存档里没有"), "整组新条目原因：发版存档里没有");

            decisions = ContentPatch.DecidePatchEntries(
                new[] { entry }, new[] { entry, other }, expanded,
                e => e == entry ? new ContentPatch.EntryState(cached, changed, false, false) : Unchanged(e));
            Check(decisions.Count(d => d.Entry == entry) == 1 && decisions.First(d => d.Entry == entry).IsKey,
                "同一地址 key/value 重复：只判一次、key 优先");
            Check(decisions.Count(d => d.Entry == other) == 1 && decisions.Count == expanded.Count,
                "整包 + key/value 并集里每个条目只出现一次");

            decisions = ContentPatch.DecidePatchEntries(
                new[] { entry }, new[] { entry }, Array.Empty<AddressableAssetEntry>(),
                e => new ContentPatch.EntryState(cached, unchanged, false, dependencyChanged: true));
            Check(decisions.Count == 1 && decisions[0].IsKey && !decisions[0].Keep,
                "整包外被跳过的 key 不会被 value 角色加回来");

            Check(ContentPatch.FindWholeGroups(
                    Array.Empty<(AddressableAssetEntry Entry, CachedAssetState Cached, Hash128 CurrentHash)>()).Count == 0,
                "空 map：没有整包分组");
            Check(ContentPatch.DecidePatchEntries(
                    Array.Empty<AddressableAssetEntry>(), Array.Empty<AddressableAssetEntry>(), Array.Empty<AddressableAssetEntry>(),
                    Unchanged).Count == 0,
                "空 map：没有补丁条目（AddressablesBuild 因此不调用 Apply）");

            Check(ContentPatch.ChangeReason(null, changed, wholeGroup: true) == "发版存档里没有",
                "原因优先级：cached 空最高（整包内也一样）");
            Check(ContentPatch.ChangeReason(cached, changed, wholeGroup: true) == "自己变了",
                "原因优先级：自身变高于整包");
            Check(ContentPatch.ChangeReason(cached, unchanged, wholeGroup: true) == "同组有自身变条目，整包补丁",
                "原因优先级：整包高于依赖变");
            Check(ContentPatch.ChangeReason(cached, unchanged, wholeGroup: false) == "依赖变了",
                "非整包条目原因仍是依赖变了");

            Check(ContentPatch.WholeGroupLogLine("Shared_GameKitAnim", 89, 42327161).Contains("Shared_GameKitAnim")
                  && ContentPatch.WholeGroupLogLine("Shared_GameKitAnim", 89, 42327161).Contains("89 个条目")
                  && ContentPatch.WholeGroupLogLine("Shared_GameKitAnim", 89, 42327161).Contains("42,327,161 B"),
                "整包日志一行含组名、条目数、发版缓存包大小");
            // 整包日志只测一行格式；用合成的小组名/条目数/字节，不绑定真实分组的内容条数或实测包大小
            // （真实 Char 内容条数会随分组调整变化，精确条数由上面的合成小组 fixture 验）。
            Check(ContentPatch.WholeGroupLogLine("SyntheticGroup", 7, 1234567).Contains("SyntheticGroup")
                  && ContentPatch.WholeGroupLogLine("SyntheticGroup", 7, 1234567).Contains("7 个条目")
                  && ContentPatch.WholeGroupLogLine("SyntheticGroup", 7, 1234567).Contains("1,234,567 B"),
                "整包日志一行含组名、条目数、包大小（合成数字，只测格式）");
            Check(ContentPatch.WholeGroupLogLine("SomeGroup", 1, -1).Contains("大小未知"),
                "整包日志取不到缓存包大小时写“大小未知”");
        }

        /// <summary>找到整包测试用的真实小组：优先 Shared_GameKitAnim，框架副本用 Common/其它合格小组。</summary>
        static AddressableAssetGroup WholeGroupFixture(AddressableAssetSettings settings)
        {
            if (settings == null) return null;
            AddressableAssetGroup anim = settings.FindGroup("Shared_GameKitAnim");
            if (anim != null && ContentPatch.IsWholeGroupEligible(anim)) return anim;
            AddressableAssetGroup common = settings.FindGroup("Common");
            if (common != null && ContentPatch.IsWholeGroupEligible(common)) return common;
            return settings.groups.FirstOrDefault(g => g != null && g.entries.Count > 0 && ContentPatch.IsWholeGroupEligible(g));
        }

        /// <summary>Apply 多条目整组：全部搬进 Patch 组、源组为空；还原后逐字节一致、LastRewrittenFiles=0。</summary>
        static void MoveAndRestoreWholeGroup(AddressableAssetSettings settings)
        {
            AddressableAssetGroup group = ApplyGroupFixture(settings);
            if (group == null)
            {
                Check(false, "找不到 2–5 个条目的测试分组，没法验证多条目 Apply");
                return;
            }
            List<ContentPatch.Item> items = ItemsForGroup(group);
            string path = AssetDatabase.GetAssetPath(group);
            byte[] before = File.ReadAllBytes(path);
            int sourceCount = group.entries.Count;
            int groupCount = settings.groups.Count;

            using (ContentPatch.Apply(settings, items))
            {
                Check(group.entries.Count == 0, $"{group.Name} 的 {sourceCount} 个条目全部搬进补丁分组（源组为空）");
                var patches = settings.groups.Where(IsPatchGroup).ToList();
                Check(patches.Count == 1 && patches[0].entries.Count == sourceCount,
                    $"一个补丁分组包含整组的 {sourceCount} 个条目");
                Check(items.All(i => i.Entry.parentGroup == patches[0]), "整组条目都在补丁分组里");
            }

            Check(items.All(i => i.Entry.parentGroup == group) && group.entries.Count == sourceCount,
                "还原后整组条目回到原分组");
            Check(!settings.groups.Any(IsPatchGroup) && settings.groups.Count == groupCount && !LeftoverPatchFiles().Any(),
                "整组还原后补丁分组和它的文件都删掉了");
            Check(File.ReadAllBytes(path).SequenceEqual(before) && ContentPatch.LastRewrittenFiles == 0,
                $"整组还原后原分组文件逐字节一致、不用写回（写回了 {ContentPatch.LastRewrittenFiles} 个）");
        }

        /// <summary>多条目整组搬完后 MoveFailureForTest 抛异常：同样全部还原、不留补丁分组。</summary>
        static void MidApplyWholeGroupFailure(AddressableAssetSettings settings)
        {
            AddressableAssetGroup group = ApplyGroupFixture(settings);
            if (group == null) return;
            List<ContentPatch.Item> items = ItemsForGroup(group);
            string path = AssetDatabase.GetAssetPath(group);
            byte[] before = File.ReadAllBytes(path);
            int sourceCount = group.entries.Count;
            int groupCount = settings.groups.Count;
            int patchesAtFailure = -1;
            ContentPatch.MoveFailureForTest = index =>
            {
                if (index != 0) return;
                patchesAtFailure = settings.groups.Count(IsPatchGroup);
                throw new InvalidOperationException("模拟整组搬完后出错");
            };
            bool originalSeen = false;
            bool restoredByCode = false;
            int rewrittenByCode = -1;
            try
            {
                using (ContentPatch.Apply(settings, items))
                {
                }
            }
            catch (InvalidOperationException e) when (e.Message == "模拟整组搬完后出错")
            {
                originalSeen = true;
                restoredByCode = items.All(i => i.Entry.parentGroup == group) && group.entries.Count == sourceCount;
                rewrittenByCode = ContentPatch.LastRewrittenFiles;
            }
            finally
            {
                ContentPatch.MoveFailureForTest = null;
                // 万一还原没做完（旧代码反例），把整组资源放回原分组，别把项目留在坏状态。
                foreach (ContentPatch.Item item in items)
                {
                    if (item.Entry.parentGroup == group) continue;
                    try { settings.MoveEntries(new List<AddressableAssetEntry> { item.Entry }, group, false, false); }
                    catch (Exception e) { Debug.LogError($"{Tag} 测试收尾时挪回 {item.Entry.address} 失败：{e.Message}"); }
                }
                AssetDatabase.SaveAssets();
            }

            Check(patchesAtFailure == 1, "整组搬完后注入失败时补丁分组已经建好");
            Check(originalSeen, "多条目整组中途失败：抛出的是注入的原始异常");
            Check(restoredByCode, $"多条目整组中途失败：ContentPatch 自己把 {sourceCount} 个条目全部挪回原分组");
            Check(!settings.groups.Any(IsPatchGroup) && settings.groups.Count == groupCount && !LeftoverPatchFiles().Any(),
                "多条目整组中途失败后没有留下补丁分组和文件");
            Check(File.ReadAllBytes(path).SequenceEqual(before) && rewrittenByCode == 0,
                $"多条目整组中途失败后原分组文件逐字节一致、不用写回（写回了 {rewrittenByCode} 个）");
        }

        static AddressableAssetGroup ApplyGroupFixture(AddressableAssetSettings settings)
        {
            if (settings == null) return null;
            // 先找项目里 2–3 个条目的小组（整包 Apply 会把源组搬空）；框架副本没有时退回 UI_Common/Common。
            foreach (string name in new[] { "Scene_Level01Slice", "Scene_Login" })
            {
                AddressableAssetGroup group = settings.FindGroup(name);
                if (group != null && group.entries.Count >= 2 && group.entries.Count <= 3) return group;
            }
            foreach (string name in new[] { "UI_Common", "Common", "UI", "Shared_Shaders" })
            {
                AddressableAssetGroup group = settings.FindGroup(name);
                if (group != null && group.entries.Count >= 2 && group.entries.Count <= 6) return group;
            }
            return settings.groups.FirstOrDefault(g => g != null && g.entries.Count >= 2 && g.entries.Count <= 6 &&
                                                       g.GetSchema<BundledAssetGroupSchema>() != null);
        }

        static List<ContentPatch.Item> ItemsForGroup(AddressableAssetGroup group) =>
            group.entries.Where(e => e != null).Select(e => new ContentPatch.Item
            {
                Entry = e,
                SourceGroup = group,
                Reason = "测试整组",
            }).ToList();

        static bool IsPatchGroup(AddressableAssetGroup g) => g != null && g.Name.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal);

        static IEnumerable<string> LeftoverPatchFiles()
        {
            // 分组文件和它的 Schemas 子文件夹里的设置文件
            return Directory.GetFiles("Assets/AddressableAssetsData/AssetGroups", AssetConventions.PatchGroupPrefix + "*", SearchOption.AllDirectories)
                .Select(p => p.Replace('\\', '/'));
        }

        static AddressableAssetEntry Find(AddressableAssetSettings settings, string address) =>
            settings.groups.Where(g => g != null).SelectMany(g => g.entries).FirstOrDefault(e => e.address == address);

        static void Finish()
        {
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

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
