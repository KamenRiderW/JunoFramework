using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.U2D;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 图集整理：按正式内容实际用到的界面图，自动填好每个图集的清单和打包设置。
    /// 图集清单自动整理（docs/modules/ui-system.md）：按正式内容实际用到的界面图（AssetConventions.IsAtlasSprite）填各图集的清单，
    /// 开发时不用管清单。完整构建、热更构建前自动跑（AddressablesBuild，出包也经过这里），正式包内容检查也先跑；
    /// 菜单 JunoFramework/资源/预览图集整理（只看不改）（只列出会怎么改，不动文件）、JunoFramework/资源/整理图集清单（执行）。
    /// 规则按分组（Addressables 按分组打包，分组就是一起下载、一起加载的单位；按场景的 Preload_ label 分的话，
    /// 一个分组的界面会依赖另一个分组的包）：
    /// - 两个以上分组用的图 → 公共图集（Common 分组）；只有一个分组用的 → 这个分组的图集（没有就新建：AssetConventions.AtlasPathFor / AtlasKeyFor）；
    ///   只有 Common 分组自己用的 → 公共图集。随包内容（Build Settings 里的场景）用到的图不因它进图集（随包内容不能依赖远程图集，检查会拦下）。
    /// - 没人用的图从清单里去掉；清单只放单张图，按路径排序（文件夹条目换成单张图）。Atlases/ 下没有图的分组图集删掉（连同 Addressables 条目），
    ///   公共图集没有图也保留；Atlases/ 以外的图集只去掉 Assets/Textures/UI/ 下的东西，别的不动。
    /// - 图集的 Addressables 条目：在自己的分组、key 按规则、不打 label。原来的图集换了名字的（比如第 7 项的 UI_Common）改名过去，GUID 不变。
    /// - Atlases/ 下每个图集的打包、贴图设置和各平台格式（AssetConventions.AtlasFormats）、图集里每张图的导入设置（不压缩，ApplySpriteSourceSettings）、
    ///   Large/ 下每张大图的各平台格式都改成规定的。
    /// 计算（CountUsage、MakePlan）不碰 Unity 资源，正反例见 UiAtlasOrganizerCheckTest。整理之后由 UiAssetRules 检查。
    /// </summary>
    public static class UiAtlasOrganizer
    {
        const string Tag = "[UiAtlasOrganizer]";

        /// <summary>一个现有的图集。Group 为 null 表示不是 Addressable；Packables 是清单里的资源路径（图、文件夹；丢失的引用不在里面）。</summary>
        public readonly struct AtlasState
        {
            public readonly string Path;
            public readonly string Group;
            public readonly string Address;
            public readonly bool HasLabels;
            public readonly string[] Packables;

            /// <summary>清单里有丢失的引用（图被删了）：要重写清单。</summary>
            public readonly bool HasMissing;

            public AtlasState(string path, string group, string address, bool hasLabels, string[] packables, bool hasMissing = false)
            {
                Path = path;
                Group = group;
                Address = address;
                HasLabels = hasLabels;
                Packables = packables;
                HasMissing = hasMissing;
            }
        }

        /// <summary>对一个图集要做的事。</summary>
        public sealed class AtlasChange
        {
            /// <summary>整理后的路径（删除时是要删的路径）。</summary>
            public string Path;

            /// <summary>不为 null：从这个路径改名过来（保留 GUID）。</summary>
            public string MoveFrom;

            public bool Create;
            public bool Delete;

            /// <summary>Addressables 条目要改（分组、key 不对，或者打了 label）。</summary>
            public bool FixEntry;

            /// <summary>清单有丢失的引用，要重写。</summary>
            public bool Rewrite;

            /// <summary>Atlases/ 下由整理工具管的图集（整份重写清单）；false 是别处的图集（只去掉界面图）。</summary>
            public bool Managed;

            public string Group;
            public string Address;

            /// <summary>整理后的清单（Managed 时）。</summary>
            public readonly List<string> Sprites = new List<string>();

            public readonly List<string> Add = new List<string>();
            public readonly List<string> Remove = new List<string>();

            public bool HasChanges => Create || Delete || FixEntry || Rewrite || MoveFrom != null || Add.Count > 0 || Remove.Count > 0;
        }

        public sealed class Plan
        {
            public readonly List<AtlasChange> Atlases = new List<AtlasChange>();

            /// <summary>整理不了、要人处理的情况（检查会拦下）。</summary>
            public readonly List<string> Notes = new List<string>();

            public bool HasChanges => Atlases.Any(a => a.HasChanges);

            /// <summary>说明这份计划。applied：已经按它改完了（整理后的日志写"改了"，预览、检查写"要改"）。</summary>
            public string Describe(bool applied = false)
            {
                var sb = new StringBuilder();
                var changed = Atlases.Where(a => a.HasChanges).ToList();
                if (changed.Count == 0)
                    sb.Append($"图集清单已经是整理好的（{Atlases.Count(a => !a.Delete)} 个图集）");
                else
                    sb.Append($"图集清单{(applied ? "改了" : "要改")} {changed.Count} 个图集：");
                foreach (var a in changed)
                {
                    string name = Path.GetFileName(a.Path);
                    sb.Append("\n- ");
                    if (a.Delete)
                    {
                        sb.Append($"删除 {a.Path}（没有要放的图了）");
                        continue;
                    }
                    sb.Append(a.Create ? $"新建 {a.Path}（{a.Group}，{a.Address}）" : a.Managed ? $"{name}（{a.Group}，{a.Address}）" : $"{a.Path}（不在 {AssetConventions.UiAtlasFolder} 下）");
                    var parts = new List<string>();
                    if (a.MoveFrom != null) parts.Add($"从 {Path.GetFileName(a.MoveFrom)} 改名过来");
                    if (a.FixEntry) parts.Add("改 Addressables 条目（分组、key、去掉 label）");
                    if (a.Rewrite) parts.Add("去掉丢失的引用");
                    if (a.Add.Count > 0) parts.Add("加入 " + string.Join("、", a.Add.Select(ShortName)));
                    if (a.Remove.Count > 0) parts.Add("去掉 " + string.Join("、", a.Remove.Select(ShortName)));
                    if (parts.Count > 0) sb.Append("：" + string.Join("；", parts));
                }
                foreach (var note in Notes) sb.Append("\n- 注意：" + note);
                return sb.ToString();
            }
        }

        static string ShortName(string path) => AssetDatabase.IsValidFolder(path) || !Path.HasExtension(path)
            ? path + "（文件夹）"
            : Path.GetFileNameWithoutExtension(path);

        static bool IsManaged(string atlasPath) => atlasPath.StartsWith(AssetConventions.UiAtlasFolder);

        /// <summary>用到的界面图 → 用它的分组（null = 随包内容）。图集本身对图的引用、入口自己引用自己不算。</summary>
        public static Dictionary<string, HashSet<string>> CountUsage(IEnumerable<UiAssetRules.ContentRoot> roots)
        {
            var usage = new Dictionary<string, HashSet<string>>();
            foreach (var root in roots)
            {
                if (AssetConventions.IsAtlasFile(root.Path)) continue;
                foreach (var dep in root.Dependencies)
                {
                    if (dep == root.Path || !AssetConventions.IsAtlasSprite(dep)) continue;
                    if (!usage.TryGetValue(dep, out var groups)) usage[dep] = groups = new HashSet<string>();
                    groups.Add(root.Group);
                }
            }
            return usage;
        }

        /// <summary>按用到的图（CountUsage）和现有的图集算出要怎么改。</summary>
        public static Plan MakePlan(IReadOnlyDictionary<string, HashSet<string>> usage, IEnumerable<AtlasState> existing)
        {
            var plan = new Plan();
            var desired = new Dictionary<string, SortedSet<string>> { [AssetConventions.CommonGroup] = new SortedSet<string>(StringComparer.Ordinal) };
            foreach (var pair in usage.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!AssetConventions.IsAtlasSprite(pair.Key)) continue;
                var remote = pair.Value.Where(g => g != null).OrderBy(g => g, StringComparer.Ordinal).ToList();
                if (pair.Value.Contains(null))
                    plan.Notes.Add($"随包的内容用了 {pair.Key}：随包内容不能用图集里的图（图集是远程资源），界面资源检查会拦下");
                if (remote.Count == 0) continue;
                if (remote.Count > 1 && remote.Contains(AssetConventions.LoadingGroup))
                    plan.Notes.Add($"远程 Loading 表现（{AssetConventions.LoadingGroup}）和 {string.Join("、", remote.Where(g => g != AssetConventions.LoadingGroup))} 共用 {pair.Key}：" +
                                   "它按规则进公共图集，但 Loading 表现不能依赖公共图集，界面资源检查会拦下；Loading 表现要用自己的一份（复制这张图）");
                string target = remote.Count == 1 ? remote[0] : AssetConventions.CommonGroup;
                if (!desired.TryGetValue(target, out var set)) desired[target] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add(pair.Key);
            }

            var states = existing.OrderBy(s => s.Path, StringComparer.Ordinal).ToList();
            var claimed = new HashSet<string>();
            var groups = desired.Keys.OrderBy(g => g == AssetConventions.CommonGroup ? 0 : 1).ThenBy(g => g, StringComparer.Ordinal);
            foreach (string group in groups)
            {
                var sprites = desired[group];
                if (group != AssetConventions.CommonGroup && sprites.Count == 0) continue;
                var change = new AtlasChange
                {
                    Path = AssetConventions.AtlasPathFor(group),
                    Group = group,
                    Address = AssetConventions.AtlasKeyFor(group),
                    Managed = true,
                };
                change.Sprites.AddRange(sprites);

                // 先找这个路径上的图集；没有就把原来给这个分组用的图集（同一个 key，或者在这个分组里）改名过来，保留 GUID；都没有才新建。
                int index = states.FindIndex(s => s.Path == change.Path && !claimed.Contains(s.Path));
                if (index < 0)
                {
                    index = states.FindIndex(s => !claimed.Contains(s.Path) && IsManaged(s.Path) && s.Address == change.Address);
                    if (index < 0) index = states.FindIndex(s => !claimed.Contains(s.Path) && IsManaged(s.Path) && s.Group == group);
                    if (index >= 0) change.MoveFrom = states[index].Path;
                }

                string[] current;
                if (index >= 0)
                {
                    var state = states[index];
                    claimed.Add(state.Path);
                    current = state.Packables;
                    change.FixEntry = state.Group != group || state.Address != change.Address || state.HasLabels;
                    change.Rewrite = state.HasMissing;
                }
                else
                {
                    change.Create = true;
                    current = Array.Empty<string>();
                }
                change.Add.AddRange(sprites.Where(s => !current.Contains(s)));
                change.Remove.AddRange(current.Where(p => !sprites.Contains(p)).OrderBy(p => p, StringComparer.Ordinal));
                plan.Atlases.Add(change);
            }

            foreach (var state in states.Where(s => !claimed.Contains(s.Path)))
            {
                var change = new AtlasChange { Path = state.Path, Group = state.Group, Address = state.Address, Managed = IsManaged(state.Path) };
                if (change.Managed)
                    change.Delete = true;
                else
                    change.Remove.AddRange(state.Packables.Where(p => p.StartsWith(AssetConventions.UiTexturesFolder)).OrderBy(p => p, StringComparer.Ordinal));
                plan.Atlases.Add(change);
            }
            return plan;
        }

        // ---- 在项目上执行 ----

        internal static void PreviewMenu()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError($"{Tag} 预览没跑：没有 Addressables 设置。");
                return;
            }
            Debug.Log($"{Tag} 预览（没有改文件）：{PlanProject(settings).Describe()}");
        }

        internal static void OrganizeMenu()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError($"{Tag} 先退出 Play 再整理图集。");
                return;
            }
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError($"{Tag} 整理没跑：没有 Addressables 设置。");
                return;
            }
            Debug.Log($"{Tag} {Organize(settings)}");
        }

        public static Plan PlanProject(AddressableAssetSettings settings)
        {
            if (settings == null) throw new InvalidOperationException($"{Tag} 没有 Addressables 设置，算不了图集整理计划");
            var roots = UiAssetRules.CollectRoots(settings, out _, out _);
            return MakePlan(CountUsage(roots), ReadAtlases(settings));
        }

        static List<AtlasState> ReadAtlases(AddressableAssetSettings settings)
        {
            var result = new List<AtlasState>();
            foreach (var path in AssetDatabase.FindAssets("t:SpriteAtlas").Select(AssetDatabase.GUIDToAssetPath).Distinct())
            {
                var atlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(path);
                if (atlas == null) continue;
                var entry = settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(path));
                var packables = atlas.GetPackables();
                var paths = packables.Where(p => p != null).Select(AssetDatabase.GetAssetPath).Where(p => !string.IsNullOrEmpty(p)).ToArray();
                result.Add(new AtlasState(path, entry?.parentGroup?.Name, entry?.address, entry != null && entry.labels.Count > 0, paths,
                    paths.Length != packables.Length));
            }
            return result;
        }

        /// <summary>
        /// 整理：先做完整的只读前置检查，全部通过才按 MakePlan 改图集清单和 Addressables 条目，
        /// 再把 Atlases/ 下的图集、Large/ 下的大图的设置改成规定的。中途失败按做过的反向操作回滚，
        /// 异常里写明已改哪些内容、怎么还原（自动还原不了的文件改动写 git 还原命令）。
        /// 返回改了什么（给构建日志用）。出错抛异常（构建前检查据此中止）。
        /// </summary>
        public static string Organize(AddressableAssetSettings settings)
        {
            if (settings == null)
                throw new InvalidOperationException($"{Tag} 没有 Addressables 设置，没法整理图集（先执行菜单 远程内容/分组套用本地远程模板）");
            var plan = PlanProject(settings);
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return OrganizeCore(plan, new RealAtlasOps(settings), new UiAtlasOrganizeGuard.RealUiAtlasGuardIo(root), root);
        }

        /// <summary>
        /// 整理图集 + 越界改写守卫（整理前记工作区状态/备份 dirty 基线，整理后对比减计划白名单；发现计划外改动只红字报出并留清单，不中止、不改计划外文件）。
        /// 正反例用假的 IAtlasOps / IUiAtlasGuardIo 注入，不碰项目资源；无计划外改写时返回的报告与旧工具逐字相同。
        /// </summary>
        internal static string OrganizeCore(Plan plan, IAtlasOps ops, UiAtlasOrganizeGuard.IUiAtlasGuardIo io, string root, string utcStamp = null)
        {
            var session = UiAtlasOrganizeGuard.Begin(root, plan, ops, io, utcStamp);
            string report;
            try
            {
                report = ApplyPlan(plan, ops);
            }
            catch
            {
                try
                {
                    UiAtlasOrganizeGuard.End(session);
                }
                catch (Exception endError)
                {
                    io.LogWarning($"{Tag} 图集整理越界改写守卫检查失败（不掩盖整理原错误）：{endError.Message}");
                    UiAtlasOrganizeGuard.Cleanup(session);
                }
                throw;
            }
            try
            {
                var ended = UiAtlasOrganizeGuard.End(session);
                return report + (ended?.ReportSuffix ?? "");
            }
            catch (Exception endError)
            {
                io.LogWarning($"{Tag} 图集整理越界改写守卫检查失败（整理结果照常返回）：{endError.Message}");
                UiAtlasOrganizeGuard.Cleanup(session);
                return report;
            }
        }

        /// <summary>按计划整理（前置检查 + 执行 + 回滚）。正反例用假的 IAtlasOps 注入失败，不碰项目的资源。</summary>
        internal static string ApplyPlan(Plan plan, IAtlasOps ops)
        {
            string preflight = Preflight(plan, ops);
            if (preflight != null)
                throw new InvalidOperationException($"{Tag} 整理图集前检查没通过，没有改任何东西：{preflight}");

            var journal = new List<JournalEntry>();
            var settingChanges = new List<string>();
            try
            {
                ApplySprites(plan, ops, journal);

                foreach (var change in plan.Atlases.Where(c => c.MoveFrom != null))
                {
                    string error = ops.Move(change.MoveFrom, change.Path);
                    if (!string.IsNullOrEmpty(error))
                        throw new InvalidOperationException($"图集 {change.MoveFrom} 改名成 {change.Path} 失败：{error}");
                    journal.Add(new JournalEntry
                    {
                        What = $"图集改名 {change.MoveFrom} → {change.Path}",
                        Undo = () =>
                        {
                            string back = ops.Move(change.Path, change.MoveFrom);
                            if (!string.IsNullOrEmpty(back)) throw new InvalidOperationException(back);
                        },
                    });
                }

                foreach (var change in plan.Atlases.Where(c => !c.Delete && (c.Create || c.Rewrite || c.Add.Count > 0 || c.Remove.Count > 0)))
                {
                    if (change.Create)
                    {
                        // 先记流水账再写：WritePackables 中途失败可能已经生成了半个图集，回滚时删掉。
                        journal.Add(new JournalEntry
                        {
                            What = $"新建图集 {change.Path}",
                            Undo = () =>
                            {
                                if (!ops.Exists(change.Path)) return;
                                if (!ops.Delete(change.Path)) throw new InvalidOperationException($"删不掉刚新建的 {change.Path}");
                            },
                        });
                        ops.WritePackables(change);
                    }
                    else
                    {
                        // 先记下原来的清单：写失败以后按它还原。
                        string[] before = ops.ReadPackables(change.Path);
                        ops.WritePackables(change);
                        journal.Add(new JournalEntry
                        {
                            What = $"改了图集清单 {change.Path}",
                            Undo = () => ops.RestorePackables(change.Path, before),
                        });
                    }
                }

                foreach (var change in plan.Atlases.Where(c => c.Managed && !c.Delete && (c.Create || c.FixEntry)))
                {
                    string before = ops.ReadEntry(change.Path);
                    ops.WriteEntry(change);
                    journal.Add(new JournalEntry
                    {
                        What = $"改了 Addressables 条目 {change.Path}（{change.Group}，{change.Address}）",
                        Undo = () => ops.RestoreEntry(change.Path, before),
                    });
                }

                // 删除放最后：删掉的文件没法自动还原（提示用 git），前面的步骤都成功了才动它。
                foreach (var change in plan.Atlases.Where(c => c.Delete))
                {
                    // 先从 Addressables 去掉条目再删文件。条目改动先进流水账：文件删不掉时能把条目放回。
                    string before = ops.ReadEntry(change.Path);
                    if (!ops.RemoveEntry(change.Path))
                        throw new InvalidOperationException($"从 Addressables 去掉 {change.Path} 失败");
                    JournalEntry removedEntry = null;
                    if (before != null)
                    {
                        removedEntry = new JournalEntry
                        {
                            What = $"从 Addressables 去掉条目 {change.Path}",
                            Undo = () => ops.RestoreEntry(change.Path, before),
                        };
                        journal.Add(removedEntry);
                    }
                    if (!ops.Delete(change.Path))
                        throw new InvalidOperationException($"删除图集 {change.Path} 失败（Addressables 条目会放回）");
                    // 文件已经删掉：条目不用也不能再“还原”回去；只留一条人工用 git 拿回文件的说明。
                    if (removedEntry != null) journal.Remove(removedEntry);
                    journal.Add(new JournalEntry
                    {
                        What = $"删除图集 {change.Path}",
                        ManualUndo = $"文件已经删掉：用 git checkout -- {change.Path} {change.Path}.meta 拿回来（恢复后条目要重新整理一次）",
                    });
                }

                // 设置是一处一处改的：先记进流水账，改到一半失败时能说清哪些已经动过（还原靠 .meta 的 git 记录）。
                var settingsEntry = new JournalEntry
                {
                    What = "按规定改图集/大图的设置（图集打包贴图、各平台格式）",
                    ManualUndo = "这些设置记在 .meta 里：git checkout -- 这些 .meta，或者重新整理一次",
                };
                journal.Add(settingsEntry);
                foreach (string path in ops.FindAtlases(AssetConventions.UiAtlasFolder))
                    if (ops.ApplyAtlasSettings(path, ops.EntryGroup(path))) settingChanges.Add(Path.GetFileName(path));
                foreach (string path in ops.FindLargeImages(AssetConventions.UiLargeFolder))
                    if (ops.ApplyLargeImageSettings(path)) settingChanges.Add(Path.GetFileName(path));
                if (settingChanges.Count == 0) journal.Remove(settingsEntry);
                else settingsEntry.What = $"按规定改了设置：{string.Join("、", settingChanges)}";
                ops.Save();
            }
            catch (Exception e)
            {
                string changed = journal.Count == 0 ? "（没有改动）" : "\n- " + string.Join("\n- ", journal.Select(j => j.What));
                string restore = Rollback(journal, ops);
                throw new InvalidOperationException(
                    $"{Tag} 整理图集中途失败：{e.Message}\n已改的内容：{changed}\n还原：\n- {restore}", e);
            }

            string report = plan.Describe(applied: true);
            if (settingChanges.Count > 0) report += $"\n- 按规定改了设置：{string.Join("、", settingChanges)}";
            return report;
        }

        /// <summary>先把图集里的图改成不压缩（一起导入一次，免得图集按压缩过的碎图打一遍）；改了哪些记进流水账。</summary>
        static void ApplySprites(Plan plan, IAtlasOps ops, List<JournalEntry> journal)
        {
            var sprites = plan.Atlases.Where(c => c.Managed && !c.Delete).SelectMany(c => c.Sprites)
                .Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
            if (sprites.Count == 0) return;
            var changed = new List<string>();
            ops.BeginAssetEditing();
            try
            {
                foreach (string sprite in sprites)
                    if (ops.ApplySpriteSettings(sprite)) changed.Add(sprite);
            }
            finally
            {
                try
                {
                    ops.EndAssetEditing();
                }
                finally
                {
                    // 批次中途抛异常时已经改过的图也要进流水账，才能在失败提示里说清、给人还原依据。
                    AddSpriteJournal(journal, changed);
                }
            }
        }

        static void AddSpriteJournal(List<JournalEntry> journal, List<string> changed)
        {
            if (changed.Count == 0) return;
            journal.Add(new JournalEntry
            {
                What = $"改了 {changed.Count} 张图的导入设置（不压缩、去掉平台覆盖）：{string.Join("、", changed.Select(Path.GetFileName))}",
                ManualUndo = "设置记在图的 .meta 里：git checkout -- " + string.Join(" ", changed.Select(p => p + ".meta")),
            });
        }

        /// <summary>前置检查（只读）：要改的图集、图、分组都存在，图集读得出来。任何一条不满足都不改东西。</summary>
        static string Preflight(Plan plan, IAtlasOps ops)
        {
            var problems = new List<string>();
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in plan.Atlases)
            {
                if (!targets.Add(change.Path)) problems.Add($"两个改动指向同一个路径 {change.Path}");
                if (change.MoveFrom != null)
                {
                    if (!ops.Exists(change.MoveFrom)) problems.Add($"要改名的图集 {change.MoveFrom} 不存在");
                    if (ops.Exists(change.Path)) problems.Add($"{change.Path} 已经有了，不能再从 {change.MoveFrom} 改名过来");
                }
                if (change.Delete && !ops.Exists(change.Path)) problems.Add($"要删除的图集 {change.Path} 不存在");
                if (!change.Managed && !change.Delete && !ops.Exists(change.Path)) problems.Add($"图集 {change.Path} 不存在");
                if (change.Managed && !change.Delete && (change.Create || change.Rewrite || change.Add.Count > 0 || change.Remove.Count > 0))
                    foreach (string sprite in change.Sprites)
                        if (!ops.Exists(sprite)) problems.Add($"{change.Path} 要加的 {sprite} 不存在");
                if (!change.Create && !change.Rewrite)
                    foreach (string packable in change.Remove)
                        if (!ops.Exists(packable)) problems.Add($"{change.Path} 要移除的 {packable} 不存在");
                if (!change.Managed && change.Remove.Count > 0 && ops.ReadPackables(change.Path) == null)
                    problems.Add($"读不出图集 {change.Path}（项目用 Sprite Atlas V2）");
                if (!change.Managed && !change.Delete && !ops.CanReadAtlas(change.Path))
                    problems.Add($"{change.Path} 不是 Sprite Atlas V2（项目用 V2，见 docs/modules/ui-system.md）");
                if (!change.Delete && (change.Create || change.FixEntry))
                {
                    if (!ops.HasGroup(change.Group)) problems.Add($"找不到分组 {change.Group}（给图集 {change.Path}）");
                    if (!change.Create && !ops.Exists(change.Path)) problems.Add($"图集 {change.Path} 不存在，改不了 Addressables 条目");
                }
            }
            foreach (string path in ops.FindAtlases(AssetConventions.UiAtlasFolder))
                if (!ops.CanReadAtlas(path)) problems.Add($"{path} 不是 Sprite Atlas V2（项目用 V2，见 docs/modules/ui-system.md）");
            foreach (string path in ops.FindLargeImages(AssetConventions.UiLargeFolder))
                if (!ops.CanReadTexture(path)) problems.Add($"读不出大图 {path}");
            return problems.Count == 0 ? null : string.Join("；", problems);
        }

        /// <summary>按流水账倒着做反向操作；返回做了什么、哪些要手工还原。</summary>
        static string Rollback(List<JournalEntry> journal, IAtlasOps ops)
        {
            if (journal.Count == 0) return "没有改动需要还原。";
            var lines = new List<string>();
            for (int i = journal.Count - 1; i >= 0; i--)
            {
                var entry = journal[i];
                if (entry.Undo == null)
                {
                    lines.Add($"{entry.What}：{entry.ManualUndo}");
                    continue;
                }
                try
                {
                    entry.Undo();
                    lines.Add($"已还原：{entry.What}");
                }
                catch (Exception e)
                {
                    lines.Add($"没能还原：{entry.What}（{e.Message}）" + (entry.ManualUndo == null ? "" : "；" + entry.ManualUndo));
                }
            }
            return string.Join("\n- ", lines);
        }

        sealed class JournalEntry
        {
            public string What;
            public Action Undo;
            public string ManualUndo;
        }

        /// <summary>整理时真正动资源、Addressables 的操作。正反例换成内存里的假实现，测前置检查和回滚，不碰项目。</summary>
        internal interface IAtlasOps
        {
            bool Exists(string path);
            string[] ReadPackables(string path);
            void WritePackables(AtlasChange change);
            void RestorePackables(string path, string[] packables);
            string Move(string from, string to);
            bool HasGroup(string group);
            string ReadEntry(string path);
            void WriteEntry(AtlasChange change);
            void RestoreEntry(string path, string state);
            bool RemoveEntry(string path);
            bool Delete(string path);
            void BeginAssetEditing();
            void EndAssetEditing();
            bool ApplySpriteSettings(string path);
            string[] FindAtlases(string folder);
            string[] FindLargeImages(string folder);
            string EntryGroup(string path);
            string GroupAssetPath(string group);
            string SettingsAssetPath();
            bool CanReadAtlas(string path);
            bool CanReadTexture(string path);
            bool ApplyAtlasSettings(string path, string group);
            bool ApplyLargeImageSettings(string path);
            void Save();
        }

        sealed class RealAtlasOps : IAtlasOps
        {
            readonly AddressableAssetSettings _settings;

            public RealAtlasOps(AddressableAssetSettings settings) => _settings = settings;

            public bool Exists(string path) => AssetDatabase.LoadMainAssetAtPath(path) != null || AssetDatabase.IsValidFolder(path);

            public string[] ReadPackables(string path)
            {
                var atlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(path);
                if (atlas == null) return null;
                return atlas.GetPackables().Where(p => p != null).Select(AssetDatabase.GetAssetPath)
                    .Where(p => !string.IsNullOrEmpty(p)).ToArray();
            }

            public void WritePackables(AtlasChange change) => WritePackablesInternal(change);

            public void RestorePackables(string path, string[] packables)
            {
                var asset = SpriteAtlasAsset.Load(path) ?? new SpriteAtlasAsset();
                var atlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(path);
                var current = atlas != null ? atlas.GetPackables().Where(p => p != null).ToArray() : new Object[0];
                if (current.Length > 0) asset.Remove(current);
                var objects = (packables ?? new string[0]).Select(LoadPackable).ToArray();
                if (objects.Length > 0) asset.Add(objects);
                SpriteAtlasAsset.Save(asset, path);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            }

            public string Move(string from, string to) => AssetDatabase.MoveAsset(from, to);

            public bool HasGroup(string group) => _settings.FindGroup(group) != null;

            public string ReadEntry(string path) => EntryStateOf(_settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(path)));

            public void WriteEntry(AtlasChange change) => SetEntry(_settings, change);

            public void RestoreEntry(string path, string state) => RestoreEntryInternal(_settings, path, state);

            public bool RemoveEntry(string path)
            {
                string guid = AssetDatabase.AssetPathToGUID(path);
                return string.IsNullOrEmpty(guid) || _settings.FindAssetEntry(guid) == null || _settings.RemoveAssetEntry(guid);
            }

            public bool Delete(string path) => AssetDatabase.DeleteAsset(path);

            public void BeginAssetEditing() => AssetDatabase.StartAssetEditing();

            public void EndAssetEditing() => AssetDatabase.StopAssetEditing();

            public bool ApplySpriteSettings(string path) => ApplySpriteSourceSettings(path);

            public string[] FindAtlases(string folder) => AssetDatabase.IsValidFolder(folder.TrimEnd('/'))
                ? AssetDatabase.FindAssets("t:SpriteAtlas", new[] { folder.TrimEnd('/') })
                    .Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();

            public string[] FindLargeImages(string folder) => AssetDatabase.IsValidFolder(folder.TrimEnd('/'))
                ? AssetDatabase.FindAssets("t:Texture2D", new[] { folder.TrimEnd('/') }).Select(AssetDatabase.GUIDToAssetPath)
                    .Where(AssetConventions.IsTextureFile).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();

            public string EntryGroup(string path) => _settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(path))?.parentGroup?.Name;

            public string GroupAssetPath(string group)
            {
                var found = string.IsNullOrEmpty(group) ? null : _settings.FindGroup(group);
                return found == null ? null : AssetDatabase.GetAssetPath(found);
            }

            public string SettingsAssetPath() => AssetDatabase.GetAssetPath(_settings);

            public bool CanReadAtlas(string path) => AssetImporter.GetAtPath(path) is SpriteAtlasImporter;

            public bool CanReadTexture(string path) => AssetImporter.GetAtPath(path) is TextureImporter;

            public bool ApplyAtlasSettings(string path, string group) => UiAtlasOrganizer.ApplyAtlasSettings(path, group);

            public bool ApplyLargeImageSettings(string path) => UiAtlasOrganizer.ApplyLargeImageSettings(path);

            public void Save() => AssetDatabase.SaveAssets();
        }

        static string EntryStateOf(AddressableAssetEntry entry) =>
            entry == null ? null : $"{entry.parentGroup.Name}|{entry.address}|{string.Join(",", entry.labels.OrderBy(l => l, StringComparer.Ordinal))}";

        /// <summary>把条目还原成记录的样子：state 为 null 表示原来不在 Addressables（去掉条目）。</summary>
        static void RestoreEntryInternal(AddressableAssetSettings settings, string path, string state)
        {
            string guid = AssetDatabase.AssetPathToGUID(path);
            if (string.IsNullOrEmpty(guid)) return;
            var existing = settings.FindAssetEntry(guid);
            if (state == null)
            {
                if (existing != null) settings.RemoveAssetEntry(guid);
                return;
            }
            var parts = state.Split('|');
            var group = settings.FindGroup(parts[0]);
            if (group == null) throw new InvalidOperationException($"还原 Addressables 条目：找不到分组 {parts[0]}");
            var labels = parts.Length > 2 ? parts[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries) : new string[0];
            var entry = settings.CreateOrMoveEntry(guid, group, false, false);
            if (entry == null) throw new InvalidOperationException("还原 Addressables 条目：CreateOrMoveEntry 失败");
            if (parts.Length > 1 && !string.IsNullOrEmpty(parts[1])) entry.SetAddress(parts[1], false);
            foreach (var label in entry.labels.ToList())
                if (!labels.Contains(label)) entry.SetLabel(label, false, false, false);
            foreach (var label in labels) entry.SetLabel(label, true, false, false);
            settings.SetDirty(AddressableAssetSettings.ModificationEvent.EntryModified, entry, true, true);
        }

        /// <summary>写清单。Atlases/ 下的图集整份重写（按路径排序）；别处的图集只去掉要去掉的，别的（变体设置等）不动。设置在 .meta 里，不受影响。</summary>
        static void WritePackablesInternal(AtlasChange change)
        {
            SpriteAtlasAsset asset;
            if (change.Managed)
            {
                asset = new SpriteAtlasAsset();
                asset.Add(change.Sprites.Select(LoadPackable).ToArray());
            }
            else
            {
                asset = SpriteAtlasAsset.Load(change.Path);
                if (asset == null) throw new InvalidOperationException($"读不出图集 {change.Path}（项目用 Sprite Atlas V2，见 docs/modules/ui-system.md）");
                asset.Remove(change.Remove.Select(LoadPackable).ToArray());
            }
            if (change.Create)
            {
                string folder = Path.GetDirectoryName(change.Path)?.Replace('\\', '/');
                if (!string.IsNullOrEmpty(folder) && !AssetDatabase.IsValidFolder(folder)) Directory.CreateDirectory(folder);
            }
            SpriteAtlasAsset.Save(asset, change.Path);
            AssetDatabase.ImportAsset(change.Path, ImportAssetOptions.ForceUpdate);
        }

        static Object LoadPackable(string path)
        {
            var obj = AssetDatabase.LoadMainAssetAtPath(path);
            if (obj == null) throw new InvalidOperationException($"读不出 {path}");
            return obj;
        }

        static void SetEntry(AddressableAssetSettings settings, AtlasChange change)
        {
            var group = settings.FindGroup(change.Group);
            if (group == null) throw new InvalidOperationException($"找不到分组 {change.Group}（给图集 {change.Path}）");
            string guid = AssetDatabase.AssetPathToGUID(change.Path);
            if (string.IsNullOrEmpty(guid)) throw new InvalidOperationException($"图集 {change.Path} 还没导入");
            var entry = settings.CreateOrMoveEntry(guid, group, false, false);
            if (entry == null) throw new InvalidOperationException($"建不出图集 {change.Path} 的 Addressables 条目");
            entry.SetAddress(change.Address, false);
            foreach (var label in entry.labels.ToList()) entry.SetLabel(label, false, false, false);
            settings.SetDirty(AddressableAssetSettings.ModificationEvent.EntryModified, entry, true, true);
        }

        /// <summary>
        /// 把一个图集（Sprite Atlas V2）的设置改成规定的：打包（不旋转、不紧密打包、间距 4）、贴图（不可读、不生成 mipmap、sRGB、双线性）、
        /// Include in Build、各平台格式按 AssetConventions.AtlasFormats（最大尺寸按分组的上限）。改了返回 true。
        /// </summary>
        public static bool ApplyAtlasSettings(string atlasPath, string group)
        {
            if (!(AssetImporter.GetAtPath(atlasPath) is SpriteAtlasImporter importer))
                throw new InvalidOperationException($"{atlasPath} 不是 Sprite Atlas V2（项目用 V2，见 docs/modules/ui-system.md）");
            int max = AssetConventions.AtlasMaxSizeFor(group);
            bool changed = false;

            var packing = importer.packingSettings;
            if (packing.enableRotation || packing.enableTightPacking || packing.padding != 4 || packing.blockOffset != 1 || !packing.enableAlphaDilation)
            {
                packing.enableRotation = false;
                packing.enableTightPacking = false;
                packing.padding = 4;
                packing.blockOffset = 1;
                packing.enableAlphaDilation = true;
                importer.packingSettings = packing;
                changed = true;
            }

            var texture = importer.textureSettings;
            if (texture.readable || texture.generateMipMaps || !texture.sRGB || texture.filterMode != FilterMode.Bilinear || texture.anisoLevel != 0)
            {
                texture.readable = false;
                texture.generateMipMaps = false;
                texture.sRGB = true;
                texture.filterMode = FilterMode.Bilinear;
                texture.anisoLevel = 0;
                importer.textureSettings = texture;
                changed = true;
            }

            if (!importer.includeInBuild)
            {
                importer.includeInBuild = true;
                changed = true;
            }

            var defaults = importer.GetPlatformSettings("DefaultTexturePlatform");
            if (defaults.maxTextureSize != max)
            {
                defaults.maxTextureSize = max;
                importer.SetPlatformSettings(defaults);
                changed = true;
            }

            foreach (var expected in AssetConventions.AtlasFormats)
            {
                var s = importer.GetPlatformSettings(expected.Platform);
                if (s.overridden && s.format == expected.Format && s.compressionQuality == expected.Quality && s.maxTextureSize == max) continue;
                SetFormat(s, expected, max);
                importer.SetPlatformSettings(s);
                changed = true;
            }
            if (changed) importer.SaveAndReimport();
            return changed;
        }

        /// <summary>
        /// 图集里的图导入成不压缩，各平台不单独设置（第 9 项实测）：打图集用的是碎图导入后的像素，碎图压缩过的话图集里就是压缩后的像素，
        /// 图集再按自己的格式压一次，等于压了两遍（Unity 会报 "Source Texture ... is using compressed format"）。碎图不单独进包，不压缩不占下载和内存。
        /// 改了返回 true。
        /// </summary>
        public static bool ApplySpriteSourceSettings(string path)
        {
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer)) return false;
            bool changed = false;
            if (importer.textureCompression != TextureImporterCompression.Uncompressed)
            {
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                changed = true;
            }
            foreach (var platform in AssetConventions.AtlasFormats.Select(f => f.Platform))
            {
                var s = importer.GetPlatformTextureSettings(platform);
                if (!s.overridden) continue;
                s.overridden = false;
                importer.SetPlatformTextureSettings(s);
                changed = true;
            }
            if (changed) importer.SaveAndReimport();
            return changed;
        }

        /// <summary>图集里的图是不是按 ApplySpriteSourceSettings 导入的（不压缩、各平台不单独设置）。</summary>
        public static bool HasUncompressedSource(string path)
        {
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer)) return true;
            return importer.textureCompression == TextureImporterCompression.Uncompressed
                   && AssetConventions.AtlasFormats.All(f => !importer.GetPlatformTextureSettings(f.Platform).overridden);
        }

        /// <summary>把一张大图（Large/）各平台的格式改成 AssetConventions.AtlasFormats（最大 AtlasMaxSize）。改了返回 true。</summary>
        public static bool ApplyLargeImageSettings(string path)
        {
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer)) return false;
            bool changed = false;
            foreach (var expected in AssetConventions.AtlasFormats)
            {
                var s = importer.GetPlatformTextureSettings(expected.Platform);
                if (s.overridden && s.format == expected.Format && s.compressionQuality == expected.Quality && s.maxTextureSize == AssetConventions.AtlasMaxSize) continue;
                SetFormat(s, expected, AssetConventions.AtlasMaxSize);
                importer.SetPlatformTextureSettings(s);
                changed = true;
            }
            if (changed) importer.SaveAndReimport();
            return changed;
        }

        static void SetFormat(TextureImporterPlatformSettings s, AssetConventions.AtlasFormat expected, int max)
        {
            s.overridden = true;
            s.format = expected.Format;
            s.compressionQuality = expected.Quality;
            s.maxTextureSize = max;
            s.textureCompression = TextureImporterCompression.Compressed;
            s.crunchedCompression = expected.Format == TextureImporterFormat.DXT5Crunched || expected.Format == TextureImporterFormat.ETC2_RGBA8Crunched;
        }
    }
}
