using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：用内存里的例子看图集整理分得对不对，第一例看整个项目的图集是不是已经整理好。
    /// 查的是图集清单的自动整理 UiAtlasOrganizer；菜单 JunoFramework/自检工具/正反例：图集整理，结果看 [UiAtlasOrganizerCheckTest] 日志
    /// （最后一行是 PASS / FAIL 数）。第一例看整个项目的图集清单是不是已经整理好（只算、不改文件）；其余都是内存里的数据，不产生文件。
    /// </summary>
    public static class UiAtlasOrganizerCheckTest
    {
        const string Tag = "[UiAtlasOrganizerCheckTest]";
        static int _pass, _fail;

        // 例子都是内存里的合成路径（不读文件），名字和具体美术无关
        const string A = "Assets/Textures/UI/Buttons/ButtonSynthetic.png";
        const string B = "Assets/Textures/UI/Icons/IconSynthetic.png";
        const string Large = "Assets/Textures/UI/Large/LargeSynthetic.png";
        const string ButtonsFolder = "Assets/Textures/UI/Buttons";
        const string OldCommonPath = "Assets/Textures/UI/Atlases/OldCommon.spriteatlasv2";
        const string GameAtlasPath = "Assets/Textures/Game/Game.spriteatlasv2";
        const string Hero = "Assets/Textures/Game/Hero.png";

        static string CommonPath => AssetConventions.CommonAtlasPath;
        static string MainPath => AssetConventions.AtlasPathFor("Scene_Main");

        public static void Run()
        {
            _pass = _fail = 0;

            var project = UiAtlasOrganizer.PlanProject(AddressableAssetSettingsDefaultObject.Settings);
            Check(!project.HasChanges, "整个项目：" + project.Describe());

            // 按分组分图集
            Expect("两个分组用 → 公共图集", Usage((A, new[] { "Scene_Main", "UI" })), new[] { Common() },
                p => Only(p, CommonPath) && Get(p, CommonPath).Add.SequenceEqual(new[] { A }));
            Expect("只有一个分组用 → 新建这个分组的图集", Usage((A, new[] { "Scene_Main" })), new[] { Common() },
                p => Get(p, MainPath) is var c && c != null && c.Create && c.Group == "Scene_Main" && c.Address == "UI/Atlas/SceneMain" && c.Add.SequenceEqual(new[] { A }));
            Expect("只有 Common 分组自己用 → 公共图集", Usage((A, new[] { "Common" })), new[] { Common() },
                p => Only(p, CommonPath) && Get(p, CommonPath).Add.SequenceEqual(new[] { A }));
            Expect("已经整理好 → 不改", Usage((A, new[] { "Scene_Main", "UI" }), (B, new[] { "Scene_Main" })), new[] { Common(A), Main(B) },
                p => !p.HasChanges);
            Expect("没人用的图从清单里去掉，公共图集没有图也保留", Usage(), new[] { Common(A) },
                p => Get(p, CommonPath) is var c && c.Remove.SequenceEqual(new[] { A }) && !c.Delete);
            Expect("分组图集没有图了 → 删除", Usage((A, new[] { "Scene_Main", "UI" })), new[] { Common(), Main(A) },
                p => Get(p, MainPath).Delete && Get(p, CommonPath).Add.SequenceEqual(new[] { A }));
            Expect("图从公共图集挪到分组图集", Usage((A, new[] { "UI" })), new[] { Common(A) },
                p => Get(p, CommonPath).Remove.SequenceEqual(new[] { A }) && Get(p, AssetConventions.AtlasPathFor("UI")) is var c && c.Create && c.Address == "UI/Atlas/UI");
            Expect("没有公共图集 → 新建", Usage(), new UiAtlasOrganizer.AtlasState[0],
                p => Get(p, CommonPath) is var c && c != null && c.Create && c.Address == "UI/Atlas/Common");

            // 现有图集的整理
            Expect("旧名字的公共图集 → 改名过去（保留 GUID）", Usage((A, new[] { "Scene_Main", "UI" })),
                new[] { State(OldCommonPath, "Common", "UI/Atlas/Common", false, A) },
                p => Get(p, CommonPath) is var c && c.MoveFrom == OldCommonPath && !c.Create && c.Add.Count == 0 && c.Remove.Count == 0 && Get(p, OldCommonPath) == null);
            Expect("文件夹条目换成单张图", Usage((A, new[] { "Scene_Main", "UI" })), new[] { Common(ButtonsFolder) },
                p => Get(p, CommonPath) is var c && c.Remove.SequenceEqual(new[] { ButtonsFolder }) && c.Add.SequenceEqual(new[] { A }));
            Expect("分组图集的条目在别的分组 → 改条目", Usage((A, new[] { "Scene_Main" })),
                new[] { Common(), State(MainPath, "UI", "UI/Atlas/SceneMain", false, A) },
                p => Get(p, MainPath) is var c && c.FixEntry && !c.Create && c.Add.Count == 0);
            Expect("图集打了 label → 改条目", Usage(), new[] { State(CommonPath, "Common", "UI/Atlas/Common", true) },
                p => Get(p, CommonPath).FixEntry);
            Expect("图集不是 Addressable → 改条目", Usage(), new[] { State(CommonPath, null, null, false) },
                p => Get(p, CommonPath).FixEntry);
            Expect("清单里有丢失的引用 → 重写", Usage(), new[] { new UiAtlasOrganizer.AtlasState(CommonPath, "Common", "UI/Atlas/Common", false, new string[0], true) },
                p => Get(p, CommonPath).Rewrite && p.HasChanges);
            Expect("Atlases 以外的图集只去掉界面图", Usage((A, new[] { "Scene_Main", "UI" })), new[] { Common(), State(GameAtlasPath, null, null, false, A, Hero) },
                p => Get(p, GameAtlasPath) is var c && !c.Managed && !c.Delete && c.Remove.SequenceEqual(new[] { A }) && Get(p, CommonPath).Add.SequenceEqual(new[] { A }));

            // 整理不了的情况：提示，检查会拦下
            Expect("只有随包内容用 → 不进图集、提示", Usage((A, new string[] { null })), new[] { Common() },
                p => !p.HasChanges && p.Notes.Count == 1);
            Expect("随包内容和一个分组用 → 进那个分组的图集、提示", Usage((A, new[] { null, "Scene_Main" })), new[] { Common() },
                p => Get(p, MainPath) is var c && c != null && c.Add.SequenceEqual(new[] { A }) && p.Notes.Count == 1);
            Expect("Loading 表现和别的分组共用 → 公共图集、提示", Usage((A, new[] { "UI_Loading", "Scene_Main" })), new[] { Common() },
                p => Get(p, CommonPath).Add.SequenceEqual(new[] { A }) && p.Notes.Count == 1);
            Expect("只有 Loading 表现用 → 它自己的图集、不提示", Usage((A, new[] { "UI_Loading" })), new[] { Common() },
                p => Get(p, AssetConventions.AtlasPathFor("UI_Loading")) is var c && c != null && c.Create && p.Notes.Count == 0);
            Expect("Large 下的大图不进图集", Usage((Large, new[] { "Scene_Main" })), new[] { Common() },
                p => !p.HasChanges);

            // 统计谁在用
            ExpectUsage("图集引用图不算用", new[] { Root(CommonPath, "Common", A) }, u => u.Count == 0);
            ExpectUsage("入口自己是界面图不算", new[] { Root(A, "UI", A) }, u => u.Count == 0);
            ExpectUsage("同一分组的两个入口算一个分组", new[] { Root("Assets/Prefabs/X.prefab", "Scene_Main", A), Root("Assets/Prefabs/Y.prefab", "Scene_Main", A) },
                u => u[A].SetEquals(new[] { "Scene_Main" }));
            ExpectUsage("Large 下的大图、界面文件夹以外的图不统计", new[] { Root("Assets/Prefabs/X.prefab", "Scene_Main", Large, Hero) }, u => u.Count == 0);
            ExpectUsage("随包的场景记成 null", new[] { Root("Assets/Scenes/Boot.unity", null, A) }, u => u[A].Contains(null));

            // 整理的动作本身：前置检查拦下、中途失败回滚（用假的 IAtlasOps，不碰项目资源）
            ApplyFailures();

            // 越界改写守卫：解析、白名单、检测、恢复入口、冲突材料、多 run、OrganizeCore 异常/降级（全部假 IO，不碰项目资源）
            GuardTests();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>ApplyPlan 的失败处理：前置检查不过时一个操作都不做；改名、写清单、写条目、存盘中途失败按做过的反向还原。</summary>
        static void ApplyFailures()
        {
            const string oldA = "Assets/Textures/UI/Atlases/OldA.spriteatlasv2";
            const string newA = "Assets/Textures/UI/Atlases/NewA.spriteatlasv2";
            const string oldB = "Assets/Textures/UI/Atlases/OldB.spriteatlasv2";
            const string newB = "Assets/Textures/UI/Atlases/NewB.spriteatlasv2";

            // 前置检查不过：报出来，一个操作都不做
            var blocked = new UiAtlasOrganizer.Plan();
            blocked.Atlases.Add(new UiAtlasOrganizer.AtlasChange
                { Path = CommonPath, Create = true, Managed = true, Group = "NoSuchGroup", Address = "UI/Atlas/Common" });
            var blockedOps = new FakeAtlasOps { MissingGroup = "NoSuchGroup" };
            string blockedError = Throws(blocked, blockedOps);
            Check(blockedError != null && blockedError.Contains("没有改任何东西") && blockedError.Contains("NoSuchGroup") && blockedOps.Calls.Count == 0,
                $"前置检查不过：报出来、一个操作都没做（{blockedError}）");

            // 第二个改名失败：第一个改名改回去
            var movePlan = new UiAtlasOrganizer.Plan();
            movePlan.Atlases.Add(new UiAtlasOrganizer.AtlasChange
                { Path = newA, MoveFrom = oldA, Managed = true, Group = "Common", Address = "UI/Atlas/A" });
            movePlan.Atlases.Add(new UiAtlasOrganizer.AtlasChange
                { Path = newB, MoveFrom = oldB, Managed = true, Group = "Common", Address = "UI/Atlas/B" });
            var moveOps = new FakeAtlasOps { MoveFailAt = 2 };
            moveOps.Paths.Add(oldA);
            moveOps.Paths.Add(oldB);
            string moveError = Throws(movePlan, moveOps);
            Check(moveError != null && moveError.Contains("注入的改名失败") && moveError.Contains("已还原：图集改名") &&
                  moveOps.Paths.Contains(oldA) && !moveOps.Paths.Contains(newA) && moveOps.Paths.Contains(oldB) && !moveOps.Paths.Contains(newB),
                $"改名中途失败：前一个改名改回去，不留改到一半（{moveError}）");

            // 第二个图集写清单失败：第一个图集的清单还原
            var writePlan = new UiAtlasOrganizer.Plan();
            writePlan.Atlases.Add(PackChange(CommonPath, A, B));
            writePlan.Atlases.Add(PackChange(MainPath, B, A));
            var writeOps = new FakeAtlasOps { WritePackablesFailAt = 2 };
            writeOps.Paths.Add(A);
            writeOps.Paths.Add(B);
            writeOps.Packables[CommonPath] = new[] { A };
            writeOps.Packables[MainPath] = new[] { B };
            string writeError = Throws(writePlan, writeOps);
            Check(writeError != null && writeError.Contains("注入的写清单失败") && writeError.Contains("已还原：改了图集清单") &&
                  writeOps.Packables[CommonPath].SequenceEqual(new[] { A }) && writeOps.Packables[MainPath].SequenceEqual(new[] { B }),
                $"写清单中途失败：前面改过的图集清单还原（{writeError}）");

            // 写 Addressables 条目失败：前面改过的清单还原，条目没动
            var entryPlan = new UiAtlasOrganizer.Plan();
            entryPlan.Atlases.Add(PackChange(CommonPath, A, B));
            entryPlan.Atlases.Add(EntryChange());
            var entryOps = new FakeAtlasOps { FailEntry = true };
            entryOps.Paths.Add(A);
            entryOps.Paths.Add(B);
            entryOps.Paths.Add(MainPath);
            entryOps.Packables[CommonPath] = new[] { A };
            entryOps.Entries[MainPath] = "UI|UI/Old|Preload_Test";
            string entryError = Throws(entryPlan, entryOps);
            Check(entryError != null && entryError.Contains("注入的写条目失败") && entryError.Contains("已还原：改了图集清单") &&
                  entryOps.Packables[CommonPath].SequenceEqual(new[] { A }) && entryOps.Entries[MainPath] == "UI|UI/Old|Preload_Test",
                $"写 Addressables 条目失败：前面改过的清单还原、条目没动（{entryError}）");

            // 存盘失败：清单、条目都还原
            var savePlan = new UiAtlasOrganizer.Plan();
            savePlan.Atlases.Add(PackChange(CommonPath, A, B));
            savePlan.Atlases.Add(EntryChange());
            var saveOps = new FakeAtlasOps { SaveError = "注入的保存失败" };
            saveOps.Paths.Add(A);
            saveOps.Paths.Add(B);
            saveOps.Paths.Add(MainPath);
            saveOps.Packables[CommonPath] = new[] { A };
            saveOps.Entries[MainPath] = "UI|UI/Old|Preload_Test";
            string saveError = Throws(savePlan, saveOps);
            Check(saveError != null && saveError.Contains("注入的保存失败") &&
                  saveError.Contains("已还原：改了图集清单") && saveError.Contains("已还原：改了 Addressables 条目") &&
                  saveOps.Packables[CommonPath].SequenceEqual(new[] { A }) && saveOps.Entries[MainPath] == "UI|UI/Old|Preload_Test",
                $"存盘失败：清单、条目都还原（{saveError}）");

            // 删除图集失败：Addressables 条目放回、文件还在、提示已还原
            var deletePlan = new UiAtlasOrganizer.Plan();
            deletePlan.Atlases.Add(new UiAtlasOrganizer.AtlasChange
                { Path = MainPath, Delete = true, Managed = true, Group = "Scene_Main", Address = "UI/Atlas/SceneMain" });
            var deleteOps = new FakeAtlasOps { DeleteFail = true };
            deleteOps.Paths.Add(MainPath);
            deleteOps.Entries[MainPath] = "Scene_Main|UI/Atlas/SceneMain|";
            string deleteError = Throws(deletePlan, deleteOps);
            Check(deleteError != null && deleteError.Contains("删除图集") && deleteError.Contains("已还原：从 Addressables 去掉条目") &&
                  deleteOps.Entries[MainPath] == "Scene_Main|UI/Atlas/SceneMain|" && deleteOps.Paths.Contains(MainPath),
                $"删除图集失败：条目放回、文件还在、提示已还原（{deleteError}）");

            // 改图设置批次中途失败：已经改过的图要进流水账，给出还原依据
            var spritePlan = new UiAtlasOrganizer.Plan();
            var spriteChange = new UiAtlasOrganizer.AtlasChange
                { Path = CommonPath, Managed = true, Rewrite = true, Group = "Common", Address = "UI/Atlas/Common" };
            spriteChange.Sprites.Add(A);
            spriteChange.Sprites.Add(B);
            spritePlan.Atlases.Add(spriteChange);
            var spriteOps = new FakeAtlasOps { SpriteFailAt = 2 };
            spriteOps.Paths.Add(A);
            spriteOps.Paths.Add(B);
            string spriteError = Throws(spritePlan, spriteOps);
            Check(spriteError != null && spriteError.Contains("注入的改图设置失败") && spriteError.Contains("已改的内容") &&
                  spriteError.Contains("改了 1 张图的导入设置") && spriteError.Contains("ButtonSynthetic.png") &&
                  spriteError.Contains("git checkout -- " + A + ".meta") && !spriteError.Contains(B + ".meta"),
                $"改图设置批次中途失败：已经改过的图进提示、给出还原依据（{spriteError}）");

            // 新建图集写清单中途失败：流水账里有新建项，回滚不留下半套
            var createPlan = new UiAtlasOrganizer.Plan();
            createPlan.Atlases.Add(new UiAtlasOrganizer.AtlasChange
                { Path = CommonPath, Create = true, Managed = true, Group = "Common", Address = "UI/Atlas/Common" });
            var createOps = new FakeAtlasOps { WritePackablesFailAt = 1 };
            string createError = Throws(createPlan, createOps);
            Check(createError != null && createError.Contains("注入的写清单失败") && createError.Contains("已改的内容") &&
                  createError.Contains("新建图集") && createError.Contains("已还原：新建图集") && !createOps.Paths.Contains(CommonPath),
                $"新建图集写清单中途失败：流水账里有新建项、回滚不留下半套（{createError}）");

            // 都成功：按计划改完、存盘
            var okPlan = new UiAtlasOrganizer.Plan();
            okPlan.Atlases.Add(new UiAtlasOrganizer.AtlasChange
                { Path = CommonPath, Create = true, Managed = true, Group = "Common", Address = "UI/Atlas/Common" });
            var okOps = new FakeAtlasOps();
            string report = UiAtlasOrganizer.ApplyPlan(okPlan, okOps);
            Check(report.Contains("新建") && okOps.Saved && okOps.Packables.ContainsKey(CommonPath),
                $"整理成功：按计划改完、存盘（{report}）");
        }

        static UiAtlasOrganizer.AtlasChange PackChange(string path, string remove, string add)
        {
            var change = new UiAtlasOrganizer.AtlasChange { Path = path, Managed = true, Group = "Common", Address = "UI/Atlas/Common" };
            change.Remove.Add(remove);
            change.Add.Add(add);
            change.Sprites.Add(add);
            return change;
        }

        static UiAtlasOrganizer.AtlasChange EntryChange() => new UiAtlasOrganizer.AtlasChange
            { Path = MainPath, Managed = true, FixEntry = true, Group = "Scene_Main", Address = "UI/Atlas/SceneMain" };

        static string Throws(UiAtlasOrganizer.Plan plan, UiAtlasOrganizer.IAtlasOps ops)
        {
            try
            {
                UiAtlasOrganizer.ApplyPlan(plan, ops);
                return null;
            }
            catch (InvalidOperationException e)
            {
                return e.Message;
            }
        }

        /// <summary>内存里的假整理操作：不碰项目资源，能按次数注入改名/写清单失败，记录改了哪些清单、条目。</summary>
        sealed class FakeAtlasOps : UiAtlasOrganizer.IAtlasOps
        {
            public readonly HashSet<string> Paths = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string[]> Packables = new Dictionary<string, string[]>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> Entries = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly List<string> Calls = new List<string>();
            public string MissingGroup;
            public int MoveFailAt;
            public int WritePackablesFailAt;
            public int SpriteFailAt;
            public bool FailEntry;
            public bool DeleteFail;
            public string SaveError;
            public bool Saved;
            public string[] Atlases = Array.Empty<string>();
            public string[] LargeImages = Array.Empty<string>();
            public string DefaultEntryGroup = "Common";
            public readonly Dictionary<string, string> EntryGroups = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> GroupAssetPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            public string SettingsAssetPathValue = "Assets/AddressableAssetsData/AddressableAssetSettings.asset";
            public Action OnSave;
            int _moves, _writes, _sprites;

            public bool Exists(string path) => Paths.Contains(path);

            public string[] ReadPackables(string path) => Packables.TryGetValue(path, out var packables) ? packables : null;

            public void WritePackables(UiAtlasOrganizer.AtlasChange change)
            {
                Calls.Add("写清单 " + change.Path);
                if (++_writes == WritePackablesFailAt) throw new InvalidOperationException("注入的写清单失败");
                if (change.Managed) Packables[change.Path] = change.Sprites.ToArray();
                else Packables[change.Path] = (Packables.TryGetValue(change.Path, out var current) ? current : new string[0])
                    .Where(p => !change.Remove.Contains(p)).ToArray();
            }

            public void RestorePackables(string path, string[] packables)
            {
                Calls.Add("还原清单 " + path);
                Packables[path] = packables ?? new string[0];
            }

            public string Move(string from, string to)
            {
                Calls.Add($"改名 {from} → {to}");
                if (++_moves == MoveFailAt) return "注入的改名失败";
                if (!Paths.Remove(from)) return $"没有 {from}";
                Paths.Add(to);
                return null;
            }

            public bool HasGroup(string group) => group != MissingGroup;

            public string ReadEntry(string path) => Entries.TryGetValue(path, out var state) ? state : null;

            public void WriteEntry(UiAtlasOrganizer.AtlasChange change)
            {
                Calls.Add("写条目 " + change.Path);
                if (FailEntry) throw new InvalidOperationException("注入的写条目失败");
                Entries[change.Path] = $"{change.Group}|{change.Address}|";
            }

            public void RestoreEntry(string path, string state)
            {
                Calls.Add("还原条目 " + path);
                Entries[path] = state;
            }

            public bool RemoveEntry(string path)
            {
                Calls.Add("去掉条目 " + path);
                return true;
            }

            public bool Delete(string path)
            {
                Calls.Add("删图集 " + path);
                if (DeleteFail) return false;
                Paths.Remove(path);
                Packables.Remove(path);
                return true;
            }

            public void BeginAssetEditing() => Calls.Add("开始改资源");
            public void EndAssetEditing() => Calls.Add("结束改资源");
            public bool ApplySpriteSettings(string path)
            {
                Calls.Add("改图设置 " + path);
                if (++_sprites == SpriteFailAt) throw new InvalidOperationException("注入的改图设置失败");
                return SpriteFailAt != 0;
            }
            public string[] FindAtlases(string folder) => Atlases ?? Array.Empty<string>();
            public string[] FindLargeImages(string folder) => LargeImages ?? Array.Empty<string>();
            public string EntryGroup(string path) => EntryGroups.TryGetValue(path ?? "", out var group) ? group : DefaultEntryGroup;
            public string GroupAssetPath(string group) => GroupAssetPaths.TryGetValue(group ?? "", out var path) ? path : null;
            public string SettingsAssetPath() => SettingsAssetPathValue;
            public bool CanReadAtlas(string path) => true;
            public bool CanReadTexture(string path) => true;
            public bool ApplyAtlasSettings(string path, string group) => false;
            public bool ApplyLargeImageSettings(string path) => false;

            public void Save()
            {
                Calls.Add("存盘");
                Saved = true;
                OnSave?.Invoke();
                if (SaveError != null) throw new InvalidOperationException(SaveError);
            }
        }

        // ---- 越界改写守卫的正反例（全部用内存里的假 IO / 假 ops，不碰项目资源） ----

        const string GuardRoot = "C:/fake-project";
        const string GuardRunsRel = "TestOutput/atlas-organize-guard/runs";
        const string GuardArchiveRel = "TestOutput/atlas-organize-guard/archive";
        const string GuardUtc = "2026-12-18T10:15:00.123Z";

        static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
        static string Sha(byte[] b) => UiAtlasOrganizeGuard.Sha256Hex(b);
        static string GuardFull(string rel) => GuardRoot + "/" + rel;
        static string RunDirFull(string runId) => GuardFull(GuardRunsRel + "/" + runId);
        static string RunFileFull(string runId, string rel) => RunDirFull(runId) + "/" + rel;

        static string[] RunIds(FakeGuardIo io) => io.GetDirectories(GuardFull(GuardRunsRel))
            .Select(d => d.Substring(d.LastIndexOf('/') + 1)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        static bool HasRuns(FakeGuardIo io) => RunIds(io).Length > 0;

        static string OnlyRunId(FakeGuardIo io)
        {
            var ids = RunIds(io);
            return ids.Length == 1 ? ids[0] : null;
        }

        static UiAtlasOrganizeGuard.Manifest ReadManifest(FakeGuardIo io, string runId) =>
            UiAtlasOrganizeGuard.TryLoadManifest(io, RunDirFull(runId), out _);

        static UiAtlasOrganizeGuard.Manifest OnlyManifest(FakeGuardIo io)
        {
            string runId = OnlyRunId(io);
            return runId == null ? null : ReadManifest(io, runId);
        }

        static bool TempCleaned(FakeGuardIo io) => io.TempDirs.Count > 0
            && io.TempDirs.All(d => io.DeletedDirs.Contains(d))
            && !io.Files.Keys.Any(k => io.TempDirs.Any(d => k.StartsWith(FakeGuardIo.N(d) + "/", StringComparison.OrdinalIgnoreCase)));

        static bool NoPersistentFiles(FakeGuardIo io) =>
            !io.Files.Keys.Any(k => k.IndexOf("TestOutput/atlas-organize-guard", StringComparison.OrdinalIgnoreCase) >= 0);

        static UiAtlasOrganizeGuard.ManifestEntry MakeModified(FakeGuardIo io, string runId, int index, string path, byte[] baseline, byte[] after,
            string baselineSource = "before-head", string status = "pending", bool baselineAbsent = false)
        {
            var entry = new UiAtlasOrganizeGuard.ManifestEntry
            {
                path = path,
                kind = "modified",
                baselineSource = baselineSource,
                baselineAbsent = baselineAbsent,
                status = status,
                message = "",
                afterAbsent = after == null,
            };
            if (!baselineAbsent && baseline != null)
            {
                string bf = "before/" + index.ToString("0000") + ".bin";
                io.Files[RunFileFull(runId, bf)] = (byte[])baseline.Clone();
                entry.baselineFile = bf;
                entry.baselineSha256 = Sha(baseline);
            }
            if (after != null)
            {
                string af = "after/" + index.ToString("0000") + ".bin";
                io.Files[RunFileFull(runId, af)] = (byte[])after.Clone();
                entry.afterFile = af;
                entry.afterSha256 = Sha(after);
            }
            return entry;
        }

        static UiAtlasOrganizeGuard.ManifestEntry MakeDeleted(FakeGuardIo io, string runId, int index, string path, byte[] baseline, string status = "pending")
        {
            var entry = new UiAtlasOrganizeGuard.ManifestEntry
            {
                path = path,
                kind = "deleted",
                baselineSource = "before-head",
                baselineAbsent = false,
                afterAbsent = true,
                status = status,
                message = "",
            };
            string bf = "before/" + index.ToString("0000") + ".bin";
            io.Files[RunFileFull(runId, bf)] = (byte[])baseline.Clone();
            entry.baselineFile = bf;
            entry.baselineSha256 = Sha(baseline);
            return entry;
        }

        static void SeedRun(FakeGuardIo io, string runId, string utc, params UiAtlasOrganizeGuard.ManifestEntry[] entries)
        {
            var manifest = new UiAtlasOrganizeGuard.Manifest
            {
                version = 1,
                runId = runId,
                utc = utc,
                beforeHead = new string('b', 40),
                status = "pending",
                entries = entries.ToList(),
            };
            UiAtlasOrganizeGuard.WriteManifestAtomic(io, RunDirFull(runId), manifest);
            io.WriteCalls.Clear();
            io.DeleteCalls.Clear();
        }

        static void MoveRunToArchive(FakeGuardIo io, string runId)
        {
            string from = RunDirFull(runId) + "/";
            string to = GuardFull(GuardArchiveRel + "/" + runId) + "/";
            foreach (string key in io.Files.Keys.Where(k => k.StartsWith(from, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                byte[] bytes = io.Files[key];
                io.Files.Remove(key);
                io.Files[to + key.Substring(from.Length)] = bytes;
            }
        }

        static Exception CatchOrganizeCore(UiAtlasOrganizer.Plan plan, UiAtlasOrganizer.IAtlasOps ops, FakeGuardIo io, out string report)
        {
            report = null;
            try
            {
                report = UiAtlasOrganizer.OrganizeCore(plan, ops, io, GuardRoot, GuardUtc);
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        static void GuardTests()
        {
            GuardParsePorcelainTests();
            GuardWhitelistTests();
            GuardDetectionTests();
            GuardOrganizeCoreTests();
            GuardRecoveryTests();
            GuardReviewFixTests();
        }

        static void GuardParsePorcelainTests()
        {
            string sample =
                " M Assets/Textures/UI/Buttons/Button.png\0" +
                "M  Assets/Config/Staged.json\0" +
                "?? Assets/New Folder/New File.txt\0" +
                " D Assets/Old/Deleted.png\0" +
                "R  Assets/中文/新名.png\0Assets/中文/旧名.png\0" +
                "?? Assets/case/File.PNG\0";
            var entries = UiAtlasOrganizeGuard.ParsePorcelainZ(sample);
            Check(entries.Count == 6, $"解析 porcelain -z：条数 6（实际 {entries.Count}）");
            Check(entries.Count == 6 && entries[0].Status == " M" && entries[0].Path == "Assets/Textures/UI/Buttons/Button.png" && entries[0].OriginalPath == null,
                "解析 porcelain -z：未暂存修改");
            Check(entries.Count == 6 && entries[1].Status == "M " && entries[1].Path == "Assets/Config/Staged.json",
                "解析 porcelain -z：已暂存修改");
            Check(entries.Count == 6 && entries[2].Status == "??" && entries[2].Path == "Assets/New Folder/New File.txt",
                "解析 porcelain -z：未跟踪与空格路径");
            Check(entries.Count == 6 && entries[3].Status == " D" && entries[3].Path == "Assets/Old/Deleted.png",
                "解析 porcelain -z：删除");
            Check(entries.Count == 6 && entries[4].Status == "R " && entries[4].Path == "Assets/中文/新名.png" && entries[4].OriginalPath == "Assets/中文/旧名.png",
                "解析 porcelain -z：改名（-z 目标在前、中文路径）");
            Check(entries.Count == 6 && entries[5].Status == "??" && entries[5].Path == "Assets/case/File.PNG",
                "解析 porcelain -z：保留大小写");
            Check(UiAtlasOrganizeGuard.ParsePorcelainZ("").Count == 0 && UiAtlasOrganizeGuard.ParsePorcelainZ(null).Count == 0,
                "解析 porcelain -z：空输入");
        }

        static void GuardWhitelistTests()
        {
            string settings = "Assets/AddressableAssetsData/AddressableAssetSettings.asset";
            string commonGroupAsset = "Assets/AddressableAssetsData/AssetGroups/Common.asset";
            string uiGroupAsset = "Assets/AddressableAssetsData/AssetGroups/UI.asset";
            string mainGroupAsset = "Assets/AddressableAssetsData/AssetGroups/Scene_Main.asset";
            string oldGroupAsset = "Assets/AddressableAssetsData/AssetGroups/OldGroup.asset";

            var ops = new FakeAtlasOps
            {
                Atlases = new[] { "Assets/Textures/UI/Atlases/Common.spriteatlasv2" },
                LargeImages = new[] { "Assets/Textures/UI/Large/Banner.png" },
                SettingsAssetPathValue = settings,
            };
            ops.GroupAssetPaths["Common"] = commonGroupAsset;
            ops.GroupAssetPaths["UI"] = uiGroupAsset;
            ops.GroupAssetPaths["Scene_Main"] = mainGroupAsset;
            ops.GroupAssetPaths["OldGroup"] = oldGroupAsset;
            ops.EntryGroups[MainPath] = "UI";
            ops.EntryGroups[OldCommonPath] = "OldGroup";

            var plan = new UiAtlasOrganizer.Plan();
            var fix = new UiAtlasOrganizer.AtlasChange { Path = MainPath, Managed = true, FixEntry = true, Group = "Scene_Main", Address = "UI/Atlas/SceneMain" };
            fix.Sprites.Add(A);
            plan.Atlases.Add(fix);
            var wl = UiAtlasOrganizeGuard.BuildWhitelist(plan, ops);
            Check(wl.Contains("Assets/Textures/UI/Atlases/Common.spriteatlasv2.meta") && wl.Contains("Assets/Textures/UI/Large/Banner.png.meta"),
                "白名单：UiAtlasFolder 全部图集的 .meta 和 UiLargeFolder 大图的 .meta");
            Check(wl.Contains(A + ".meta") && wl.Contains(MainPath) && wl.Contains(MainPath + ".meta"),
                "白名单：受管图集的 sprites .meta 与图集路径/.meta");
            Check(wl.Contains(mainGroupAsset) && wl.Contains(uiGroupAsset) && wl.Contains(settings),
                "白名单：FixEntry 的新分组、旧分组 .asset 和 AddressableAssetSettings.asset");
            Check(!wl.Contains(commonGroupAsset) && !wl.Contains("Assets/Textures/UI/Atlases/Common.spriteatlasv2"),
                "白名单：其它分组 .asset 与图集文件本身不放开");

            var plan2 = new UiAtlasOrganizer.Plan();
            plan2.Atlases.Add(new UiAtlasOrganizer.AtlasChange
            {
                Path = CommonPath, MoveFrom = OldCommonPath, Managed = true, FixEntry = true, Group = "Common", Address = "UI/Atlas/Common",
            });
            var wl2 = UiAtlasOrganizeGuard.BuildWhitelist(plan2, ops);
            Check(wl2.Contains(commonGroupAsset) && wl2.Contains(oldGroupAsset) && wl2.Contains(settings) &&
                  wl2.Contains(OldCommonPath) && wl2.Contains(OldCommonPath + ".meta") && wl2.Contains(CommonPath) && wl2.Contains(CommonPath + ".meta"),
                "白名单：MoveFrom + FixEntry 用整理前的旧路径查旧分组，旧/新路径和 .meta 都放开");

            var plan3 = new UiAtlasOrganizer.Plan();
            plan3.Atlases.Add(new UiAtlasOrganizer.AtlasChange
            {
                Path = CommonPath, MoveFrom = OldCommonPath, Managed = true, Group = "Common", Address = "UI/Atlas/Common",
            });
            var wl3 = UiAtlasOrganizeGuard.BuildWhitelist(plan3, ops);
            Check(!wl3.Contains(commonGroupAsset) && !wl3.Contains(oldGroupAsset) && !wl3.Contains(settings),
                "白名单：MoveFrom 本身不放开 Addressables");
            Check(wl3.Contains(CommonPath) && wl3.Contains(CommonPath + ".meta") && wl3.Contains(OldCommonPath) && wl3.Contains(OldCommonPath + ".meta"),
                "白名单：MoveFrom 的新旧路径和 .meta 仍放开");

            var plan4 = new UiAtlasOrganizer.Plan();
            plan4.Atlases.Add(new UiAtlasOrganizer.AtlasChange
            {
                Path = AssetConventions.AtlasPathFor("UI"), Create = true, Managed = true, Group = "UI", Address = "UI/Atlas/UI",
            });
            var wl4 = UiAtlasOrganizeGuard.BuildWhitelist(plan4, ops);
            Check(wl4.Contains(uiGroupAsset) && wl4.Contains(settings) && !wl4.Contains(commonGroupAsset),
                "白名单：Create 只放开目标分组 .asset + settings");

            var plan5 = new UiAtlasOrganizer.Plan();
            plan5.Atlases.Add(new UiAtlasOrganizer.AtlasChange
            {
                Path = MainPath, Delete = true, Managed = true, Group = "Scene_Main", Address = "UI/Atlas/SceneMain",
            });
            var wl5 = UiAtlasOrganizeGuard.BuildWhitelist(plan5, ops);
            Check(wl5.Contains(mainGroupAsset) && wl5.Contains(settings) && !wl5.Contains(commonGroupAsset),
                "白名单：Delete 只放开所属分组 .asset + settings");
        }

        static void GuardDetectionTests()
        {
            // 干净：无计划外改写 → 不落任何持久文件、无日志、报告与旧工具一致
            {
                var io = new FakeGuardIo { StatusOutput = "" };
                var ops = new FakeAtlasOps();
                string report = UiAtlasOrganizer.OrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, GuardRoot, GuardUtc);
                Check(report == "图集清单已经是整理好的（0 个图集）" && io.Errors.Count == 0 && io.Warnings.Count == 0 &&
                      NoPersistentFiles(io) && TempCleaned(io) && ops.Saved,
                    $"守卫检测：无计划外改写 → 无持久文件、报告不变（{report}）");
            }

            // 干净已跟踪文件被整理写改：基线从整理前提交取（before-head），快照/清单/报告齐全
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/LoadingGlow.mat";
                io.Files[GuardFull(rel)] = Utf8("old");
                io.HeadFiles[io.Head + ":" + rel] = Utf8("old");
                io.StatusProvider = n => n == 1 ? "" : " M " + rel + "\0";
                var ops = new FakeAtlasOps { OnSave = () => io.Files[GuardFull(rel)] = Utf8("new") };
                string report = UiAtlasOrganizer.OrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, GuardRoot, GuardUtc);
                string runId = OnlyRunId(io);
                var m = OnlyManifest(io);
                string rawJson = runId == null ? "" : Encoding.UTF8.GetString(io.Files[RunFileFull(runId, "manifest.json")]);
                Check(runId == "20261218T101500123Z-a1b2" && m != null && m.version == 1 && m.entries.Count == 1 &&
                      m.entries[0].kind == "modified" && m.entries[0].baselineSource == "before-head" && m.entries[0].status == "pending" &&
                      m.entries[0].baselineFile == "before/0001.bin" && m.entries[0].baselineSha256 == Sha(Utf8("old")) &&
                      m.entries[0].afterFile == "after/0001.bin" && m.entries[0].afterSha256 == Sha(Utf8("new")) && m.beforeHead == io.Head,
                    "守卫检测：干净文件被改 → 检出 modified，基线来自 before-head");
                Check(runId != null && io.Files[RunFileFull(runId, "before/0001.bin")].SequenceEqual(Utf8("old")) &&
                      io.Files[RunFileFull(runId, "after/0001.bin")].SequenceEqual(Utf8("new")) &&
                      io.Files.ContainsKey(RunFileFull(runId, "report.txt")) &&
                      rawJson.Contains("\"version\": 1") && rawJson.Contains("\"runId\"") && rawJson.Contains("\"utc\"") &&
                      rawJson.Contains("\"beforeHead\"") && rawJson.Contains("\"baselineSource\"") && rawJson.Contains("\"baselineAbsent\"") &&
                      rawJson.Contains("\"afterAbsent\"") && rawJson.Contains("\"status\""),
                    "守卫检测：manifest v1 字段契约 + before/after 扁平文件 + report.txt");
                Check(io.Errors.Any(e => e.Contains(rel) && e.Contains("计划外")) && report.Contains(rel) &&
                      report.Contains("res.restore-atlas-overshoot") && report.StartsWith("图集清单已经是整理好的") && TempCleaned(io),
                    "守卫检测：LogError 红字 + 报告追加行 + 临时目录清理");
            }

            // 整理前就 dirty 的文件被再改：基线用整理前工作区备份原字节（含 dirty 内容，不是 HEAD）
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/LoadingGlow.mat";
                io.Files[GuardFull(rel)] = Utf8("dirty-before");
                io.HeadFiles[io.Head + ":" + rel] = Utf8("head");
                io.StatusProvider = n => " M " + rel + "\0";
                var ops = new FakeAtlasOps { OnSave = () => io.Files[GuardFull(rel)] = Utf8("dirty-after") };
                UiAtlasOrganizer.OrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, GuardRoot, GuardUtc);
                string runId = OnlyRunId(io);
                var m = OnlyManifest(io);
                Check(m != null && m.entries.Count == 1 && m.entries[0].kind == "modified" &&
                      m.entries[0].baselineSource == "worktree-backup" &&
                      m.entries[0].baselineSha256 == Sha(Utf8("dirty-before")) && m.entries[0].afterSha256 == Sha(Utf8("dirty-after")) &&
                      runId != null && io.Files[RunFileFull(runId, "before/0001.bin")].SequenceEqual(Utf8("dirty-before")) &&
                      TempCleaned(io),
                    "守卫检测：整理前 dirty 文件 → 基线保存 dirty 原字节（worktree-backup）");
            }

            // 整理前未跟踪文件被改：worktree-backup 基线
            {
                var io = new FakeGuardIo();
                string rel = "Assets/New/Note.txt";
                io.Files[GuardFull(rel)] = Utf8("note-before");
                io.StatusProvider = n => "?? " + rel + "\0";
                var ops = new FakeAtlasOps { OnSave = () => io.Files[GuardFull(rel)] = Utf8("note-after") };
                UiAtlasOrganizer.OrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, GuardRoot, GuardUtc);
                var m = OnlyManifest(io);
                string runId = OnlyRunId(io);
                Check(m != null && m.entries.Count == 1 && m.entries[0].baselineSource == "worktree-backup" &&
                      m.entries[0].baselineSha256 == Sha(Utf8("note-before")) && m.entries[0].afterSha256 == Sha(Utf8("note-after")) &&
                      runId != null && io.Files[RunFileFull(runId, "before/0001.bin")].SequenceEqual(Utf8("note-before")),
                    "守卫检测：整理前未跟踪文件被改 → worktree-backup 基线");
            }

            // 干净已跟踪文件被删：kind=deleted、afterAbsent=true、afterFile=null
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Old/Deleted.txt";
                io.Files[GuardFull(rel)] = Utf8("base");
                io.HeadFiles[io.Head + ":" + rel] = Utf8("base");
                io.StatusProvider = n => n == 1 ? "" : " D " + rel + "\0";
                var ops = new FakeAtlasOps { OnSave = () => io.Files.Remove(GuardFull(rel)) };
                string report = UiAtlasOrganizer.OrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, GuardRoot, GuardUtc);
                string runId = OnlyRunId(io);
                var m = OnlyManifest(io);
                Check(m != null && m.entries.Count == 1 && m.entries[0].kind == "deleted" &&
                      m.entries[0].baselineSource == "before-head" && m.entries[0].afterAbsent &&
                      m.entries[0].afterFile == null && m.entries[0].baselineSha256 == Sha(Utf8("base")) &&
                      runId != null && io.Files[RunFileFull(runId, "before/0001.bin")].SequenceEqual(Utf8("base")) &&
                      !io.Files.ContainsKey(RunFileFull(runId, "after/0001.bin")) && report.Contains(rel),
                    "守卫检测：干净文件被删 → deleted / afterAbsent");
            }

            // 意外新建未跟踪文件：kind=created、status=new-listed、无 before/after 文件
            {
                var io = new FakeGuardIo();
                string rel = "Assets/New/Extra.txt";
                io.StatusProvider = n => n == 1 ? "" : "?? " + rel + "\0";
                var ops = new FakeAtlasOps { OnSave = () => io.Files[GuardFull(rel)] = Utf8("extra") };
                string report = UiAtlasOrganizer.OrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, GuardRoot, GuardUtc);
                string runId = OnlyRunId(io);
                var m = OnlyManifest(io);
                Check(m != null && m.entries.Count == 1 && m.entries[0].kind == "created" &&
                      m.entries[0].status == "new-listed" && m.entries[0].baselineSource == "none" &&
                      m.entries[0].baselineFile == null && m.entries[0].baselineSha256 == null &&
                      m.entries[0].afterFile == null && m.entries[0].afterSha256 == null &&
                      runId != null && !io.Files.ContainsKey(RunFileFull(runId, "before/0001.bin")) &&
                      !io.Files.ContainsKey(RunFileFull(runId, "after/0001.bin")) && report.Contains(rel) &&
                      io.Errors.Any(e => e.Contains(rel) && e.Contains("created")),
                    "守卫检测：意外新建未跟踪文件 → created / new-listed（无 before/after）");
            }

            // 计划内白名单不误报；其它分组仍报计划外
            {
                var io = new FakeGuardIo();
                string atlasMeta = "Assets/Textures/UI/Atlases/Common.spriteatlasv2.meta";
                string largeMeta = "Assets/Textures/UI/Large/Banner.png.meta";
                string newGrp = "Assets/AddressableAssetsData/AssetGroups/Scene_Main.asset";
                string oldGrp = "Assets/AddressableAssetsData/AssetGroups/UI.asset";
                string settings = "Assets/AddressableAssetsData/AddressableAssetSettings.asset";
                string otherGrp = "Assets/AddressableAssetsData/AssetGroups/Common.asset";
                string[] all = { atlasMeta, largeMeta, newGrp, oldGrp, settings, otherGrp };
                foreach (string rel in all)
                {
                    io.Files[GuardFull(rel)] = Utf8("old-" + rel);
                    io.HeadFiles[io.Head + ":" + rel] = Utf8("old-" + rel);
                }
                var ops = new FakeAtlasOps
                {
                    Atlases = new[] { "Assets/Textures/UI/Atlases/Common.spriteatlasv2" },
                    LargeImages = new[] { "Assets/Textures/UI/Large/Banner.png" },
                    SettingsAssetPathValue = settings,
                };
                ops.GroupAssetPaths["Scene_Main"] = newGrp;
                ops.GroupAssetPaths["UI"] = oldGrp;
                ops.GroupAssetPaths["Common"] = otherGrp;
                ops.EntryGroups[MainPath] = "UI";
                ops.Paths.Add(MainPath);
                var plan = new UiAtlasOrganizer.Plan();
                plan.Atlases.Add(new UiAtlasOrganizer.AtlasChange { Path = MainPath, Managed = true, FixEntry = true, Group = "Scene_Main", Address = "UI/Atlas/SceneMain" });
                ops.OnSave = () =>
                {
                    foreach (string rel in all) io.Files[GuardFull(rel)] = Utf8("new-" + rel);
                };
                io.StatusProvider = n => n == 1 ? "" : string.Concat(all.Select(rel => " M " + rel + "\0"));
                UiAtlasOrganizer.OrganizeCore(plan, ops, io, GuardRoot, GuardUtc);
                var m = OnlyManifest(io);
                Check(m != null && m.entries.Count == 1 && m.entries[0].path == otherGrp && m.entries[0].kind == "modified",
                    $"守卫检测：计划内白名单（含跨组 FixEntry 新旧分组 + settings + 图集/大图 .meta）不误报，其它分组仍报计划外（entries={m?.entries.Count}）");
            }
        }

        static void GuardOrganizeCoreTests()
        {
            var createPlan = new UiAtlasOrganizer.Plan();
            createPlan.Atlases.Add(new UiAtlasOrganizer.AtlasChange { Path = CommonPath, Create = true, Managed = true, Group = "Common", Address = "UI/Atlas/Common" });
            var expectedOps = new FakeAtlasOps();
            string expectedReport = UiAtlasOrganizer.ApplyPlan(createPlan, expectedOps);

            // 成功输出与旧 ApplyPlan 逐字一致
            {
                var io = new FakeGuardIo { StatusOutput = "" };
                var ops = new FakeAtlasOps();
                string report = UiAtlasOrganizer.OrganizeCore(createPlan, ops, io, GuardRoot, GuardUtc);
                Check(report == expectedReport && ops.Saved && io.Errors.Count == 0 && io.Warnings.Count == 0 &&
                      NoPersistentFiles(io) && TempCleaned(io),
                    "OrganizeCore：无计划外改写时报告与旧 ApplyPlan 逐字一致、无持久文件");
            }

            // ApplyPlan 抛错：原异常重抛、End 仍跑并报告计划外改动
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Old/Mat.mat";
                io.Files[GuardFull(rel)] = Utf8("base");
                io.HeadFiles[io.Head + ":" + rel] = Utf8("base");
                io.StatusProvider = n => n == 1 ? "" : " M " + rel + "\0";
                var ops = new FakeAtlasOps
                {
                    SaveError = "注入的保存失败",
                    OnSave = () => io.Files[GuardFull(rel)] = Utf8("changed-before-fail"),
                };
                Exception ex = CatchOrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, out _);
                Check(ex is InvalidOperationException && ex.Message.Contains("注入的保存失败") && ex.Message.Contains("整理图集中途失败"),
                    $"OrganizeCore：ApplyPlan 抛错 → 原异常重抛（{ex?.Message}）");
                Check(io.StatusCalls == 2 && HasRuns(io) && io.Errors.Any(e => e.Contains(rel)),
                    "OrganizeCore：ApplyPlan 抛错后 End 仍跑并检出计划外改动");
            }

            // End 自己失败不掩盖 ApplyPlan 原异常
            {
                var io = new FakeGuardIo();
                io.StatusProvider = n => n == 1 ? "" : throw new InvalidOperationException("注入的 git 状态失败");
                var ops = new FakeAtlasOps { SaveError = "注入的保存失败2" };
                Exception ex = CatchOrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, out _);
                Check(ex is InvalidOperationException && ex.Message.Contains("注入的保存失败2") && !ex.Message.Contains("注入的 git 状态失败"),
                    $"OrganizeCore：End 失败不掩盖原异常（{ex?.Message}）");
                Check(io.Warnings.Any(w => w.Contains("守卫检查失败")),
                    "OrganizeCore：End 失败只打警告");
            }

            // 无 git / git 失败：LogWarning 降级、整理照常、报告不变
            {
                var io = new FakeGuardIo { StatusProvider = n => null };
                var ops = new FakeAtlasOps();
                string report = UiAtlasOrganizer.OrganizeCore(createPlan, ops, io, GuardRoot, GuardUtc);
                Check(report == expectedReport && ops.Saved && io.Errors.Count == 0 &&
                      io.Warnings.Any(w => w.Contains("守卫未生效")) && NoPersistentFiles(io),
                    "OrganizeCore：git status 失败 → 警告降级、整理照常、报告不变");
            }
            {
                var io = new FakeGuardIo { HeadFail = true };
                var ops = new FakeAtlasOps();
                string report = UiAtlasOrganizer.OrganizeCore(createPlan, ops, io, GuardRoot, GuardUtc);
                Check(report == expectedReport && ops.Saved && io.Warnings.Any(w => w.Contains("守卫未生效")) && io.StatusCalls == 0 && NoPersistentFiles(io),
                    "OrganizeCore：没有 git（取不到 HEAD）→ 警告降级、整理照常");
            }

            // 整理后 status 失败：End 警告、报告不变
            {
                var io = new FakeGuardIo { StatusProvider = n => n == 1 ? "" : null };
                var ops = new FakeAtlasOps();
                string report = UiAtlasOrganizer.OrganizeCore(createPlan, ops, io, GuardRoot, GuardUtc);
                Check(report == expectedReport && ops.Saved && io.Warnings.Any(w => w.Contains("守卫检查失败")) && io.Errors.Count == 0,
                    "OrganizeCore：整理后 status 失败 → 警告降级、报告不变");
            }

            // 清单落盘失败：仍红字列文件、不抛、报告追加落盘失败提示
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/LoadingGlow.mat";
                io.Files[GuardFull(rel)] = Utf8("base");
                io.HeadFiles[io.Head + ":" + rel] = Utf8("base");
                io.StatusProvider = n => n == 1 ? "" : " M " + rel + "\0";
                io.FailWritePredicate = p => p.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase);
                var ops = new FakeAtlasOps { OnSave = () => io.Files[GuardFull(rel)] = Utf8("changed") };
                string report = UiAtlasOrganizer.OrganizeCore(new UiAtlasOrganizer.Plan(), ops, io, GuardRoot, GuardUtc);
                Check(report.Contains("清单落盘失败") && report.Contains(rel) &&
                      io.Errors.Any(e => e.Contains(rel) && e.Contains("清单落盘失败")) &&
                      ops.Saved && !HasRuns(io),
                    "OrganizeCore：清单落盘失败 → 不抛、LogError 列文件与原因、报告提示");
            }
        }

        static void GuardRecoveryTests()
        {
            const string rel = "Assets/Materials/Loading/LoadingGlow.mat";

            // 未冲突恢复（含 dirty 基线）+ 第二次幂等不重写
            {
                var io = new FakeGuardIo();
                string runId = "20261218T101500123Z-a1b2";
                var e = MakeModified(io, runId, 1, rel, Utf8("dirty-before"), Utf8("overshoot"), "worktree-backup");
                SeedRun(io, runId, "2026-12-18T10:15:00.123Z", e);
                io.Files[GuardFull(rel)] = Utf8("overshoot");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Restored == 1 && s.Conflict == 0 && s.Error == 0 && m.status == "done" && m.entries[0].status == "restored" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("dirty-before")) && io.Errors.Count == 0,
                    $"恢复：未冲突文件恢复回整理前 dirty 基线（{s.SummaryLine}）");
                io.WriteCalls.Clear();
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s2.Restored == 0 && s2.AlreadyRestored == 0 && s2.Conflict == 0 && s2.Error == 0 &&
                      !io.WriteCalls.Contains(GuardFull(rel)) && io.Files[GuardFull(rel)].SequenceEqual(Utf8("dirty-before")),
                    "恢复：第二次运行不重复写已恢复文件");
            }

            // 冲突不恢复 + 三方材料 + 两段 diff + 不重复覆盖材料 + archive 提醒
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103000000Z-conf";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snapshot"));
                SeedRun(io, runId, "2026-12-18T10:30:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("other-task");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Restored == 0 && s.Conflict == 1 && s.Error == 0 && m.status == "conflict" && m.entries[0].status == "conflict" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("other-task")),
                    $"恢复：当前 != 快照 → 冲突不写（{s.SummaryLine}）");
                string matDir = RunFileFull(runId, "conflicts/0001-LoadingGlow.mat");
                Check(io.Files.ContainsKey(matDir + "/before.bin") && io.Files.ContainsKey(matDir + "/after.bin") &&
                      io.Files.ContainsKey(matDir + "/current.bin") &&
                      io.Files[matDir + "/before.bin"].SequenceEqual(Utf8("base")) &&
                      io.Files[matDir + "/after.bin"].SequenceEqual(Utf8("snapshot")) &&
                      io.Files[matDir + "/current.bin"].SequenceEqual(Utf8("other-task")) &&
                      !io.Files.ContainsKey(matDir + "/before.absent"),
                    "恢复：冲突材料三方文件齐全（before/after/current）");
                string diff1 = Encoding.UTF8.GetString(io.Files[matDir + "/before-vs-after.diff.txt"]);
                string diff2 = Encoding.UTF8.GetString(io.Files[matDir + "/after-vs-current.diff.txt"]);
                string note = Encoding.UTF8.GetString(io.Files[matDir + "/NOTE.txt"]);
                Check(diff1.Contains("-base") && diff1.Contains("+snapshot") && diff2.Contains("-snapshot") && diff2.Contains("+other-task") &&
                      note.Contains(rel) && io.Errors.Any(x => x.Contains(rel) && x.Contains("冲突未恢复") && x.Contains("archive/" + runId)),
                    "恢复：冲突两段差异（基线→快照、快照→当前）+ NOTE + archive 提醒");
                io.WriteCalls.Clear();
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s2.Conflict == 1 && !io.WriteCalls.Any(p => p.Contains("/conflicts/")) &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("other-task")),
                    "恢复：已冲突的条目再次运行不覆盖材料、不写目标");
                MoveRunToArchive(io, runId);
                var s3 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s3.Restored == 0 && s3.AlreadyRestored == 0 && s3.Conflict == 0 && s3.NewListed == 0 && s3.Error == 0 &&
                      io.Logs.Any(l => l.Contains("没有待处理的记录")) && io.Files.ContainsKey(GuardFull(GuardArchiveRel + "/" + runId + "/manifest.json")),
                    "恢复：run 移到 archive/ 后不再扫描、无待处理");
            }

            // 缺基线 / 缺基线文件 / 基线哈希不符 / 快照哈希不符
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103100000Z-nobase";
                var e = MakeModified(io, runId, 1, rel, null, Utf8("snap"), "none");
                SeedRun(io, runId, "2026-12-18T10:31:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("缺基线") &&
                      m.status == "pending" && io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：缺基线（baselineSource=none）→ error 不写、run=pending");
            }
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103200000Z-nofile";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"), "worktree-backup");
                io.Files.Remove(RunFileFull(runId, e.baselineFile));
                SeedRun(io, runId, "2026-12-18T10:32:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("缺基线") &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：缺基线文件 → error 不写");
            }
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103300000Z-badsha";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                e.baselineSha256 = new string('0', 64);
                SeedRun(io, runId, "2026-12-18T10:33:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("基线哈希不符") &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：基线哈希不符 → error 不写");
            }
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103400000Z-badafter";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                e.afterSha256 = new string('1', 64);
                SeedRun(io, runId, "2026-12-18T10:34:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("整理后快照哈希不符") &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：整理后快照哈希不符 → error 不写");
            }

            // 坏 manifest（非 JSON / 未知版本）→ 跳过并报错
            {
                var io = new FakeGuardIo();
                io.Files[GuardFull(GuardRunsRel + "/20261218T100000000Z-bad/manifest.json")] = Utf8("{ not json");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s.Error == 1 && io.Errors.Any(e => e.Contains("坏清单")), "恢复：损坏 manifest → 跳过并报错");
            }
            {
                var io = new FakeGuardIo();
                io.Files[GuardFull(GuardRunsRel + "/20261218T100000000Z-v2/manifest.json")] =
                    Utf8("{\"version\":2,\"runId\":\"x\",\"utc\":\"2026-12-18T10:00:00.000Z\",\"entries\":[]}");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s.Error == 1 && io.Errors.Any(e => e.Contains("版本不支持")), "恢复：未知 manifest 版本 → 跳过并报错");
            }

            // 路径非法（entry 路径 / baselineFile / 符号链接）
            {
                string[] badPaths = { "Assets/../evil.txt", "C:/evil.txt", "Assets\\evil.txt", "/Assets/x.txt", "Assets/./x.txt", "Assets", "Docs/outside.txt" };
                bool allOk = true;
                foreach (string bad in badPaths)
                {
                    var io = new FakeGuardIo();
                    string runId = "20261218T103500000Z-badp";
                    var e = MakeModified(io, runId, 1, bad, Utf8("base"), Utf8("snap"));
                    SeedRun(io, runId, "2026-12-18T10:35:00.000Z", e);
                    var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                    var m = ReadManifest(io, runId);
                    bool targetUntouched = !io.WriteCalls.Any(p => !p.StartsWith(RunDirFull(runId), StringComparison.OrdinalIgnoreCase));
                    if (s.Error != 1 || m.entries[0].status != "error" || !m.entries[0].message.Contains("路径非法") || !targetUntouched)
                    {
                        allOk = false;
                        Debug.LogError($"{Tag} 路径非法正反例失败：{bad} -> {s.SummaryLine} / {m?.entries[0].message}");
                    }
                }
                Check(allOk, "恢复：entry 路径非法（../、盘符、反斜杠、绝对、./、越界前缀）→ error 不写");
            }
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103600000Z-badbf";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                e.baselineFile = "../before/0001.bin";
                SeedRun(io, runId, "2026-12-18T10:36:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("baselineFile 非法") &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：baselineFile 路径越界（..）→ error 不写");
            }
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103700000Z-badbf2";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                e.baselineFile = "after/0001.bin";
                SeedRun(io, runId, "2026-12-18T10:37:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("baselineFile 非法") &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：baselineFile 不在 before/ 下 → error 不写");
            }
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103800000Z-link";
                string linkRel = "Assets/Link/File.txt";
                io.ReparsePoints.Add(GuardFull("Assets/Link"));
                var e = MakeModified(io, runId, 1, linkRel, Utf8("base"), Utf8("snap"));
                SeedRun(io, runId, "2026-12-18T10:38:00.000Z", e);
                io.Files[GuardFull(linkRel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("路径非法") &&
                      io.Files[GuardFull(linkRel)].SequenceEqual(Utf8("snap")),
                    "恢复：路径经过符号链接/重解析点 → error 不写");
            }

            // 写前重校验失败（校验后写前内容变化）→ conflict 材料、不覆盖
            {
                var io = new FakeGuardIo();
                string runId = "20261218T103900000Z-recheck";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                SeedRun(io, runId, "2026-12-18T10:39:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                io.MutateAfterReads[GuardFull(rel)] = new FakeGuardIo.ReadMutation { AfterReads = 1, Bytes = Utf8("concurrent") };
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Conflict == 1 && s.Error == 0 && m.entries[0].status == "conflict" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("concurrent")) &&
                      io.Files[RunFileFull(runId, "conflicts/0001-LoadingGlow.mat/current.bin")].SequenceEqual(Utf8("concurrent")),
                    "恢复：写前重校验发现当前已变 → 冲突材料、不覆盖");
            }

            // 写失败可重试；已等于基线 → already-restored 幂等
            {
                var io = new FakeGuardIo();
                string runId = "20261218T104000000Z-wfail";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                SeedRun(io, runId, "2026-12-18T10:40:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                io.FailWritePaths.Add(GuardFull(rel));
                var s1 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m1 = ReadManifest(io, runId);
                Check(s1.Error == 1 && m1.entries[0].status == "error" && m1.status == "pending" &&
                      m1.entries[0].message.Contains("写回失败") && io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：写回失败 → error、run=pending、文件保持整理后快照");
                io.FailWritePaths.Clear();
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m2 = ReadManifest(io, runId);
                Check(s2.Restored == 1 && s2.Error == 0 && m2.entries[0].status == "restored" && m2.status == "done" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("base")),
                    "恢复：写失败后重试成功 → restored、run=done");
            }
            {
                var io = new FakeGuardIo();
                string runId = "20261218T104100000Z-already";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                SeedRun(io, runId, "2026-12-18T10:41:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("base");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.AlreadyRestored == 1 && s.Restored == 0 && m.entries[0].status == "already-restored" &&
                      !io.WriteCalls.Contains(GuardFull(rel)) && m.status == "done",
                    "恢复：当前 == 基线 → already-restored 幂等、不重写");
            }

            // 两 entry：entry1 成功、entry2 写失败 → run=pending → 重跑 entry1 不重写 + entry2 restored + run=done
            {
                const string rel2 = "Assets/Materials/Loading/LoadingModel.mat";
                var io = new FakeGuardIo();
                string runId = "20261218T104200000Z-two";
                var e1 = MakeModified(io, runId, 1, rel, Utf8("base1"), Utf8("snap1"));
                var e2 = MakeModified(io, runId, 2, rel2, Utf8("base2"), Utf8("snap2"));
                SeedRun(io, runId, "2026-12-18T10:42:00.000Z", e1, e2);
                io.Files[GuardFull(rel)] = Utf8("snap1");
                io.Files[GuardFull(rel2)] = Utf8("snap2");
                io.FailWritePaths.Add(GuardFull(rel2));
                var s1 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m1 = ReadManifest(io, runId);
                Check(s1.Restored == 1 && s1.Error == 1 && m1.status == "pending" &&
                      m1.entries[0].status == "restored" && m1.entries[1].status == "error" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("base1")) && io.Files[GuardFull(rel2)].SequenceEqual(Utf8("snap2")),
                    "恢复两 entry：entry1 成功 entry2 写失败 → run=pending");
                int writesRel1 = io.WriteCalls.Count(p => string.Equals(p, GuardFull(rel), StringComparison.OrdinalIgnoreCase));
                io.FailWritePaths.Clear();
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m2 = ReadManifest(io, runId);
                Check(s2.Restored == 1 && s2.Error == 0 && m2.status == "done" &&
                      m2.entries[0].status == "restored" && m2.entries[1].status == "restored" &&
                      io.Files[GuardFull(rel2)].SequenceEqual(Utf8("base2")) &&
                      io.WriteCalls.Count(p => string.Equals(p, GuardFull(rel), StringComparison.OrdinalIgnoreCase)) == writesRel1,
                    "恢复两 entry：重跑 entry1 不重写（幂等）+ entry2 restored + run=done");
            }

            // 多 run 新→旧链式恢复（新 run 先 C2→C1，旧 run 再 C1→O）
            {
                var io = new FakeGuardIo();
                string run1 = "20261218T100000000Z-old1";
                string run2 = "20261218T110000000Z-new2";
                io.Files[GuardFull(rel)] = Utf8("C2");
                SeedRun(io, run1, "2026-12-18T10:00:00.000Z", MakeModified(io, run1, 1, rel, Utf8("O"), Utf8("C1")));
                SeedRun(io, run2, "2026-12-18T11:00:00.000Z", MakeModified(io, run2, 1, rel, Utf8("C1"), Utf8("C2")));
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s.Restored == 2 && s.Conflict == 0 && s.Error == 0 &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("O")) &&
                      ReadManifest(io, run1).status == "done" && ReadManifest(io, run2).status == "done",
                    $"恢复多 run：按 utc/runId 降序（新→旧）链式恢复 C2→C1→O（{s.SummaryLine}）");
            }

            // 较新 run 写失败（error）跳过较旧 run 同 path 判定；重试成功后链式收敛
            {
                var io = new FakeGuardIo();
                string run1 = "20261218T100000000Z-old1";
                string run2 = "20261218T110000000Z-new2";
                io.Files[GuardFull(rel)] = Utf8("C2");
                SeedRun(io, run1, "2026-12-18T10:00:00.000Z", MakeModified(io, run1, 1, rel, Utf8("O"), Utf8("C1")));
                SeedRun(io, run2, "2026-12-18T11:00:00.000Z", MakeModified(io, run2, 1, rel, Utf8("C1"), Utf8("C2")));
                io.FailWritePaths.Add(GuardFull(rel));
                var s1 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m1 = ReadManifest(io, run1);
                var m2 = ReadManifest(io, run2);
                Check(s1.Error == 1 && s1.Restored == 0 && s1.Conflict == 0 &&
                      m2.entries[0].status == "error" && m2.status == "pending" &&
                      m1.entries[0].status == "pending" && m1.entries[0].message == "" && m1.status == "pending" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("C2")) && !io.Files.Keys.Any(k => k.Contains("/conflicts/")),
                    "恢复多 run：较新 run error 时跳过较旧同 path 判定（保留原 status/message、不写、不冲突）");
                io.FailWritePaths.Clear();
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s2.Restored == 2 && s2.Error == 0 && s2.Conflict == 0 &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("O")) &&
                      ReadManifest(io, run1).status == "done" && ReadManifest(io, run2).status == "done",
                    "恢复多 run：较新 run 重试成功后链式收敛到最早基线");
            }

            // 意外新建未跟踪文件（new-listed）：只列出不删、计入 J、run=conflict
            {
                var io = new FakeGuardIo();
                string runId = "20261218T104300000Z-newf";
                string newRel = "Assets/Materials/Loading/GuardDrillNew.txt";
                var e = new UiAtlasOrganizeGuard.ManifestEntry { path = newRel, kind = "created", baselineSource = "none", status = "new-listed" };
                SeedRun(io, runId, "2026-12-18T10:43:00.000Z", e);
                io.Files[GuardFull(newRel)] = Utf8("extra");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.NewListed == 1 && s.Error == 0 && m.status == "conflict" && m.entries[0].status == "new-listed" &&
                      io.Files.ContainsKey(GuardFull(newRel)) && !io.DeleteCalls.Contains(GuardFull(newRel)) &&
                      io.Errors.Any(x => x.Contains(newRel) && x.Contains("未自动删除")),
                    "恢复：意外新建未跟踪文件只列出不删、计入 J、run=conflict");
            }
        }

        static void GuardReviewFixTests()
        {
            // ---- deleted / absent / binary / afterFile 路径非法的恢复与冲突材料 ----
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/DeletedAsset.mat";
                string runId = "20261218T105000000Z-del1";
                SeedRun(io, runId, "2026-12-18T10:50:00.000Z", MakeDeleted(io, runId, 1, rel, Utf8("base")));
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Restored == 1 && s.Error == 0 && m.entries[0].status == "restored" && m.status == "done" &&
                      m.utc == "2026-12-18T10:50:00.000Z" && m.runId == runId &&
                      io.Files.ContainsKey(GuardFull(rel)) && io.Files[GuardFull(rel)].SequenceEqual(Utf8("base")),
                    "恢复：deleted 正常重建（当前不存在 == 快照 absent → 写回基线；manifest utc/runId 原样保留）");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/DeletedConflict.mat";
                string runId = "20261218T105100000Z-del2";
                SeedRun(io, runId, "2026-12-18T10:51:00.000Z", MakeDeleted(io, runId, 1, rel, Utf8("base")));
                io.Files[GuardFull(rel)] = Utf8("other");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                string matDir = RunFileFull(runId, "conflicts/0001-DeletedConflict.mat");
                string d1 = io.Files.ContainsKey(matDir + "/before-vs-after.diff.txt") ? Encoding.UTF8.GetString(io.Files[matDir + "/before-vs-after.diff.txt"]) : "";
                string d2 = io.Files.ContainsKey(matDir + "/after-vs-current.diff.txt") ? Encoding.UTF8.GetString(io.Files[matDir + "/after-vs-current.diff.txt"]) : "";
                Check(s.Conflict == 1 && s.Error == 0 && m.status == "conflict" && m.entries[0].status == "conflict" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("other")) &&
                      io.Files.ContainsKey(matDir + "/before.bin") && io.Files.ContainsKey(matDir + "/after.absent") &&
                      !io.Files.ContainsKey(matDir + "/after.bin") && io.Files.ContainsKey(matDir + "/current.bin") &&
                      d1.Contains("一侧不存在") && d2.Contains("一侧不存在"),
                    "恢复：deleted 当前存在 → 冲突不写，材料含 after.absent 与缺失侧说明");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/WasDeleted.mat";
                string runId = "20261218T105200000Z-abs1";
                string afterFile = "after/0001.bin";
                io.Files[RunFileFull(runId, afterFile)] = Utf8("snap");
                var e = new UiAtlasOrganizeGuard.ManifestEntry
                {
                    path = rel, kind = "modified", baselineSource = "none", baselineAbsent = true,
                    afterFile = afterFile, afterSha256 = Sha(Utf8("snap")), afterAbsent = false, status = "pending",
                };
                SeedRun(io, runId, "2026-12-18T10:52:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Restored == 1 && m.entries[0].status == "restored" && m.status == "done" &&
                      !io.Files.ContainsKey(GuardFull(rel)) && io.DeleteCalls.Contains(GuardFull(rel)),
                    "恢复：baselineAbsent 当前==快照 → 删除目标恢复 absent");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/BinaryAsset.asset";
                string runId = "20261218T105300000Z-bin1";
                byte[] baseline = new byte[] { 0, 1, 2, (byte)'b' };
                byte[] snapshot = new byte[] { 0, 1, 2, (byte)'s' };
                byte[] current = new byte[] { 0, 1, 2, (byte)'c' };
                SeedRun(io, runId, "2026-12-18T10:53:00.000Z", MakeModified(io, runId, 1, rel, baseline, snapshot));
                io.Files[GuardFull(rel)] = current;
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                string matDir = RunFileFull(runId, "conflicts/0001-BinaryAsset.asset");
                string d1 = io.Files.ContainsKey(matDir + "/before-vs-after.diff.txt") ? Encoding.UTF8.GetString(io.Files[matDir + "/before-vs-after.diff.txt"]) : "";
                string d2 = io.Files.ContainsKey(matDir + "/after-vs-current.diff.txt") ? Encoding.UTF8.GetString(io.Files[matDir + "/after-vs-current.diff.txt"]) : "";
                Check(s.Conflict == 1 && m.status == "conflict" && io.DiffCalls.Count == 0 &&
                      io.Files[GuardFull(rel)].SequenceEqual(current) &&
                      io.Files[matDir + "/before.bin"].SequenceEqual(baseline) &&
                      io.Files[matDir + "/after.bin"].SequenceEqual(snapshot) &&
                      io.Files[matDir + "/current.bin"].SequenceEqual(current) &&
                      d1.Contains("二进制内容") && d1.Contains("SHA-256") && d2.Contains("二进制内容") && d2.Contains("SHA-256"),
                    "恢复：二进制两侧冲突 → 材料写说明文本（大小/SHA），不做行级 diff");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/AfterPathBad.mat";
                string runId = "20261218T105400000Z-aftbad";
                var e = MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap"));
                e.afterFile = "../after/0001.bin";
                SeedRun(io, runId, "2026-12-18T10:54:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.status == "pending" && m.entries[0].status == "error" &&
                      m.entries[0].message.Contains("afterFile 非法") && io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：afterFile 路径越界（../）→ error 不写");
            }

            // ---- manifest version 必填/字段互斥、路径段/保留名、runs/run 目录重解析点 ----
            {
                var io = new FakeGuardIo();
                string runId = "20261218T105500000Z-nover";
                io.Files[RunFileFull(runId, "manifest.json")] =
                    Utf8("{\"runId\":\"r\",\"utc\":\"2026-12-18T10:55:00.000Z\",\"entries\":[]}");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s.Error == 1 && io.Errors.Any(e => e.Contains("坏清单") && e.Contains("version")),
                    "manifest 缺 version 字段 → 坏清单拒绝（不缺省当 v1）");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/BadAbsent.mat";
                string runId = "20261218T105600000Z-badabs";
                string afterFile = "after/0001.bin";
                io.Files[RunFileFull(runId, afterFile)] = Utf8("snap");
                io.Files[RunFileFull(runId, "before/0001.bin")] = Utf8("base");
                var e = new UiAtlasOrganizeGuard.ManifestEntry
                {
                    path = rel, kind = "modified", baselineSource = "none", baselineAbsent = true,
                    baselineFile = "before/0001.bin", baselineSha256 = Sha(Utf8("base")),
                    afterFile = afterFile, afterSha256 = Sha(Utf8("snap")), afterAbsent = false, status = "pending",
                };
                SeedRun(io, runId, "2026-12-18T10:56:00.000Z", e);
                io.Files[GuardFull(rel)] = Utf8("snap");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("baselineAbsent=true 却带") &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "manifest：baselineAbsent=true 带 baselineFile/Sha → error 不写");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/BadAfterAbsent.mat";
                string runId = "20261218T105700000Z-badabs2";
                io.Files[RunFileFull(runId, "before/0001.bin")] = Utf8("base");
                io.Files[RunFileFull(runId, "after/0001.bin")] = Utf8("snap");
                var e = new UiAtlasOrganizeGuard.ManifestEntry
                {
                    path = rel, kind = "deleted", baselineSource = "before-head", baselineAbsent = false,
                    baselineFile = "before/0001.bin", baselineSha256 = Sha(Utf8("base")),
                    afterAbsent = true, afterFile = "after/0001.bin", afterSha256 = Sha(Utf8("snap")), status = "pending",
                };
                SeedRun(io, runId, "2026-12-18T10:57:00.000Z", e);
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("afterAbsent=true 却带") &&
                      !io.Files.ContainsKey(GuardFull(rel)),
                    "manifest：afterAbsent=true 带 afterFile/Sha → error 不写");
            }
            {
                var io = new FakeGuardIo();
                string[] bad = { "Assets/foo./x.txt", "Assets/foo /x.txt", "Assets/CON.txt", "Assets/NUL", "Assets/COM1/x.txt", "Assets/LPT9.txt", "Assets/sub/CON.txt" };
                bool allRejected = true;
                foreach (string p in bad)
                {
                    if (UiAtlasOrganizeGuard.IsSafeRepoPath(GuardRoot, p, io, out _, out string err) || !err.Contains("路径段"))
                    {
                        allRejected = false;
                        Debug.LogError($"{Tag} 路径安全未拒绝：{p} -> {err}");
                    }
                }
                Check(allRejected && UiAtlasOrganizeGuard.IsSafeRepoPath(GuardRoot, "Assets/console/COM10.txt", io, out _, out _),
                    "路径安全：拒绝尾随点/空格段与 Windows 保留名（CON/NUL/COM1/LPT9），不误拒正常名/COM10");
            }
            {
                var io = new FakeGuardIo();
                io.ReparsePoints.Add(GuardFull(GuardRunsRel));
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s.Error == 1 && s.Restored == 0 && io.Errors.Any(e => e.Contains("runs 目录是符号链接/重解析点")),
                    "恢复：runs 根目录是重解析点 → 拒绝处理");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/ReparseRun.mat";
                string runId = "20261218T105800000Z-reparse";
                SeedRun(io, runId, "2026-12-18T10:58:00.000Z", MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap")));
                io.Files[GuardFull(rel)] = Utf8("snap");
                io.ReparsePoints.Add(RunDirFull(runId));
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s.Error == 1 && s.Restored == 0 && io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")) &&
                      io.Errors.Any(e => e.Contains("跳过重解析点目录")),
                    "恢复：run 目录是重解析点 → 跳过不处理");
            }

            // ---- result.txt 只写本 run 汇总；已 done 且本趟无变更不重写 ----
            {
                var io = new FakeGuardIo();
                string relA = "Assets/Materials/Loading/RunA.mat";
                string relB = "Assets/Materials/Loading/RunB.mat";
                string runA = "20261218T105900000Z-runA";
                string runB = "20261218T106000000Z-runB";
                SeedRun(io, runA, "2026-12-18T10:59:00.000Z", MakeModified(io, runA, 1, relA, Utf8("baseA"), Utf8("snapA")));
                SeedRun(io, runB, "2026-12-18T11:00:00.000Z", MakeModified(io, runB, 1, relB, Utf8("baseB"), Utf8("snapB")));
                io.Files[GuardFull(relA)] = Utf8("snapA");
                io.Files[GuardFull(relB)] = Utf8("snapB");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                string resA = io.Files.ContainsKey(RunFileFull(runA, "result.txt")) ? Encoding.UTF8.GetString(io.Files[RunFileFull(runA, "result.txt")]) : "";
                string resB = io.Files.ContainsKey(RunFileFull(runB, "result.txt")) ? Encoding.UTF8.GetString(io.Files[RunFileFull(runB, "result.txt")]) : "";
                Check(s.Restored == 2 && resA.Contains("summary: restored=1 already-restored=0 conflict=0 new-listed=0 error=0") &&
                      resB.Contains("summary: restored=1 already-restored=0 conflict=0 new-listed=0 error=0") &&
                      !resA.Contains("restored=2") && !resB.Contains("restored=2"),
                    "恢复：result.txt 只写本 run 汇总（不泄漏整趟全局计数）");
                io.WriteCalls.Clear();
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                Check(s2.Restored == 0 && !io.WriteCalls.Contains(RunFileFull(runA, "result.txt")) &&
                      !io.WriteCalls.Contains(RunFileFull(runB, "result.txt")),
                    "恢复：已 done 且本趟无变更的 run 不重写 result.txt");
            }

            // ---- 写冲突材料 IO 异常不逃出整趟；该 entry error 可重试、其它 entry 继续 ----
            {
                var io = new FakeGuardIo();
                string relA = "Assets/Materials/Loading/ConflictA.mat";
                string relB = "Assets/Materials/Loading/OkB.mat";
                string runId = "20261218T106100000Z-matfail";
                SeedRun(io, runId, "2026-12-18T11:01:00.000Z",
                    MakeModified(io, runId, 1, relA, Utf8("baseA"), Utf8("snapA")),
                    MakeModified(io, runId, 2, relB, Utf8("baseB"), Utf8("snapB")));
                io.Files[GuardFull(relA)] = Utf8("otherA");
                io.Files[GuardFull(relB)] = Utf8("snapB");
                io.FailWritePredicate = p => p.Contains("/conflicts/") && p.Contains("ConflictA");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && s.Restored == 1 && s.Conflict == 0 && m.status == "pending" &&
                      m.entries[0].status == "error" && m.entries[0].message.Contains("写冲突材料失败") &&
                      m.entries[1].status == "restored" &&
                      io.Files[GuardFull(relA)].SequenceEqual(Utf8("otherA")) && io.Files[GuardFull(relB)].SequenceEqual(Utf8("baseB")),
                    "恢复：冲突材料写失败 → 该 entry error 可重试、其它 entry 继续、manifest/result 落盘");
                io.FailWritePredicate = null;
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m2 = ReadManifest(io, runId);
                Check(s2.Conflict == 1 && s2.Error == 0 && m2.status == "conflict" &&
                      m2.entries[0].status == "conflict" && m2.entries[1].status == "restored" &&
                      io.Files.ContainsKey(RunFileFull(runId, "conflicts/0001-ConflictA.mat/NOTE.txt")),
                    "恢复：冲突材料写失败重试成功 → conflict、材料齐全、run=conflict");
            }

            // ---- 目标存在但读取失败 → error 可重试，不当 absent/conflict；baseline 读失败也是 error ----
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/Locked.mat";
                string runId = "20261218T106200000Z-readfail";
                SeedRun(io, runId, "2026-12-18T11:02:00.000Z", MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap")));
                io.Files[GuardFull(rel)] = Utf8("snap");
                io.FailReadPaths.Add(GuardFull(rel));
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && s.Conflict == 0 && m.status == "pending" && m.entries[0].status == "error" &&
                      m.entries[0].message.Contains("读取当前文件失败") && io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")) &&
                      !io.Files.Keys.Any(k => k.Contains("/conflicts/")),
                    "恢复：目标存在但读取失败 → error 可重试，不写 current.absent、不判冲突");
                io.FailReadPaths.Clear();
                var s2 = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m2 = ReadManifest(io, runId);
                Check(s2.Restored == 1 && m2.entries[0].status == "restored" && m2.status == "done" &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("base")),
                    "恢复：目标读取失败清除后重试成功");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/RecheckLocked.mat";
                string runId = "20261218T106300000Z-recheckfail";
                SeedRun(io, runId, "2026-12-18T11:03:00.000Z", MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap")));
                io.Files[GuardFull(rel)] = Utf8("snap");
                io.FailReadOnCall[GuardFull(rel)] = 2;
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && s.Conflict == 0 && m.entries[0].status == "error" &&
                      m.entries[0].message.Contains("写前重校验读取失败") && io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")) &&
                      !io.Files.Keys.Any(k => k.Contains("/conflicts/")),
                    "恢复：写前重校验读取失败 → error 不写不冲突");
            }
            {
                var io = new FakeGuardIo();
                string rel = "Assets/Materials/Loading/BaselineLocked.mat";
                string runId = "20261218T106400000Z-baseread";
                SeedRun(io, runId, "2026-12-18T11:04:00.000Z", MakeModified(io, runId, 1, rel, Utf8("base"), Utf8("snap")));
                io.Files[GuardFull(rel)] = Utf8("snap");
                io.FailReadPaths.Add(RunFileFull(runId, "before/0001.bin"));
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var m = ReadManifest(io, runId);
                Check(s.Error == 1 && m.entries[0].status == "error" && m.entries[0].message.Contains("缺基线：读取") &&
                      io.Files[GuardFull(rel)].SequenceEqual(Utf8("snap")),
                    "恢复：基线文件读取失败 → 缺基线 error 不写");
            }

            // ---- 较新 run 的 pending/error 只跳过旧 run 的 pending/error；conflict/new-listed 仍报告并计数 ----
            {
                var io = new FakeGuardIo();
                string relConflict = "Assets/Materials/Loading/SkipConflict.mat";
                string relNew = "Assets/Materials/Loading/SkipNew.txt";
                string newer = "20261218T106500000Z-newer";
                string older = "20261218T106400000Z-older";
                io.Files[RunFileFull(newer, "after/0001.bin")] = Utf8("s1");
                io.Files[RunFileFull(newer, "after/0002.bin")] = Utf8("s2");
                var ne1 = new UiAtlasOrganizeGuard.ManifestEntry
                {
                    path = relConflict, kind = "modified", baselineSource = "none", baselineAbsent = false,
                    afterFile = "after/0001.bin", afterSha256 = Sha(Utf8("s1")), afterAbsent = false, status = "pending",
                };
                var ne2 = new UiAtlasOrganizeGuard.ManifestEntry
                {
                    path = relNew, kind = "modified", baselineSource = "none", baselineAbsent = false,
                    afterFile = "after/0002.bin", afterSha256 = Sha(Utf8("s2")), afterAbsent = false, status = "pending",
                };
                SeedRun(io, newer, "2026-12-18T10:55:00.000Z", ne1, ne2);
                var oeConflict = new UiAtlasOrganizeGuard.ManifestEntry
                {
                    path = relConflict, kind = "modified", baselineSource = "none", baselineAbsent = false,
                    afterAbsent = false, status = "conflict", message = "old conflict",
                };
                var oeNew = new UiAtlasOrganizeGuard.ManifestEntry
                {
                    path = relNew, kind = "created", baselineSource = "none", status = "new-listed",
                };
                SeedRun(io, older, "2026-12-18T10:54:00.000Z", oeConflict, oeNew);
                io.Files[GuardFull(relConflict)] = Utf8("currentConflict");
                var s = UiAtlasOrganizeGuard.RestoreOvershoot(GuardRoot, io);
                var mo = ReadManifest(io, older);
                var mn = ReadManifest(io, newer);
                Check(s.Error == 2 && s.Conflict == 1 && s.NewListed == 1 &&
                      mo.status == "conflict" && mo.entries[0].status == "conflict" && mo.entries[1].status == "new-listed" &&
                      mn.status == "pending" &&
                      io.Errors.Any(l => l.Contains("冲突未恢复") && l.Contains(relConflict)) &&
                      io.Errors.Any(e => e.Contains("未自动删除") && e.Contains(relNew)),
                    "恢复：较新 run pending/error 只跳过旧 run 的 pending/error 判定，其它状态仍报告并计入 Conflict/J");
            }
        }

        /// <summary>内存里的假守卫 IO：虚拟文件系统 + 可配 git 状态/基线/写失败/读后突变/日志记录，不碰磁盘。</summary>
        sealed class FakeGuardIo : UiAtlasOrganizeGuard.IUiAtlasGuardIo
        {
            public sealed class ReadMutation
            {
                public int AfterReads;
                public byte[] Bytes;
            }

            public static string N(string p) => (p ?? "").Replace('\\', '/');

            public readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, byte[]> HeadFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> Logs = new List<string>();
            public readonly List<string> Warnings = new List<string>();
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> WriteCalls = new List<string>();
            public readonly List<string> DeleteCalls = new List<string>();
            public readonly List<string> DeletedDirs = new List<string>();
            public readonly List<string> TempDirs = new List<string>();
            public readonly List<string> DiffCalls = new List<string>();
            public readonly HashSet<string> ReparsePoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> FailWritePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> FailReadPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> FailReadOnCall = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, ReadMutation> MutateAfterReads = new Dictionary<string, ReadMutation>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, int> _reads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, int> _readCalls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public Func<string, bool> FailWritePredicate;
            public Func<string, bool> FailReadPredicate;
            public Func<int, string> StatusProvider;
            public string StatusOutput = "";
            public int StatusCalls;
            public string Head = new string('a', 40);
            public bool HeadFail;
            public DateTime Now = new DateTime(2026, 12, 18, 10, 15, 0, 123, DateTimeKind.Utc);
            public string RandomHex = "a1b2";
            int _temp;

            public DateTime UtcNow => Now;
            public string RandomHex4() => RandomHex;

            public string RevParseHead() => HeadFail ? null : Head;

            public string StatusPorcelainZ()
            {
                StatusCalls++;
                if (StatusProvider != null) return StatusProvider(StatusCalls);
                return StatusOutput;
            }

            public byte[] ReadHeadFile(string commit, string path)
            {
                return HeadFiles.TryGetValue(commit + ":" + path, out var bytes) ? (byte[])bytes.Clone() : null;
            }

            public bool FileExists(string fullPath) => Files.ContainsKey(N(fullPath));

            public UiAtlasOrganizeGuard.FileReadResult ReadFile(string fullPath)
            {
                string key = N(fullPath);
                _readCalls.TryGetValue(key, out int call);
                call++;
                _readCalls[key] = call;
                if ((FailReadPredicate != null && FailReadPredicate(key)) || FailReadPaths.Contains(key) ||
                    (FailReadOnCall.TryGetValue(key, out int failAt) && failAt == call))
                    return new UiAtlasOrganizeGuard.FileReadResult { Bytes = null, Exists = Files.ContainsKey(key), Error = "注入的读取失败：" + key };
                if (!Files.TryGetValue(key, out var data))
                    return new UiAtlasOrganizeGuard.FileReadResult { Bytes = null, Exists = false };
                if (MutateAfterReads.TryGetValue(key, out var rule))
                {
                    _reads.TryGetValue(key, out int count);
                    count++;
                    _reads[key] = count;
                    if (rule.AfterReads > 0 && count == rule.AfterReads)
                        Files[key] = (byte[])rule.Bytes.Clone();
                }
                return new UiAtlasOrganizeGuard.FileReadResult { Bytes = (byte[])data.Clone(), Exists = true };
            }

            public void WriteAllBytesAtomic(string fullPath, byte[] bytes)
            {
                string key = N(fullPath);
                if ((FailWritePredicate != null && FailWritePredicate(key)) || FailWritePaths.Contains(key))
                    throw new IOException("注入的写入失败：" + key);
                WriteCalls.Add(key);
                Files[key] = bytes == null ? Array.Empty<byte>() : (byte[])bytes.Clone();
            }

            public bool DeleteFile(string fullPath)
            {
                string key = N(fullPath);
                DeleteCalls.Add(key);
                Files.Remove(key);
                return true;
            }

            public string CreateTempDirectory()
            {
                string path = "C:/guard-temp/tmp" + (++_temp);
                TempDirs.Add(path);
                return path;
            }

            public void DeleteDirectory(string path)
            {
                string key = N(path).TrimEnd('/');
                string prefix = key + "/";
                foreach (string file in Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    Files.Remove(file);
                DeletedDirs.Add(key);
            }

            public string[] GetDirectories(string path)
            {
                string prefix = N(path).TrimEnd('/') + "/";
                var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in Files.Keys)
                {
                    if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string rest = key.Substring(prefix.Length);
                    int slash = rest.IndexOf('/');
                    if (slash > 0) dirs.Add(prefix + rest.Substring(0, slash));
                }
                return dirs.ToArray();
            }

            public bool IsReparsePoint(string fullPath) => ReparsePoints.Contains(N(fullPath));

            public string RunDiffNoIndex(string fullPathA, string fullPathB)
            {
                string a = N(fullPathA), b = N(fullPathB);
                DiffCalls.Add(a + "|" + b);
                byte[] ba = Files.TryGetValue(a, out var xa) ? xa : null;
                byte[] bb = Files.TryGetValue(b, out var xb) ? xb : null;
                if (ba == null || bb == null) return null;
                var sb = new StringBuilder();
                sb.Append("--- a\n+++ b\n");
                foreach (string line in Encoding.UTF8.GetString(ba).Replace("\r\n", "\n").Split('\n'))
                    if (line.Length > 0) sb.Append('-').Append(line).Append('\n');
                foreach (string line in Encoding.UTF8.GetString(bb).Replace("\r\n", "\n").Split('\n'))
                    if (line.Length > 0) sb.Append('+').Append(line).Append('\n');
                return sb.ToString();
            }

            public void Log(string message) => Logs.Add(message);
            public void LogWarning(string message) => Warnings.Add(message);
            public void LogError(string message) => Errors.Add(message);
        }

        static Dictionary<string, HashSet<string>> Usage(params (string sprite, string[] groups)[] items)
            => items.ToDictionary(i => i.sprite, i => new HashSet<string>(i.groups));

        static UiAtlasOrganizer.AtlasState State(string path, string group, string address, bool labels, params string[] packables)
            => new UiAtlasOrganizer.AtlasState(path, group, address, labels, packables);

        static UiAtlasOrganizer.AtlasState Common(params string[] packables) => State(CommonPath, "Common", "UI/Atlas/Common", false, packables);

        static UiAtlasOrganizer.AtlasState Main(params string[] packables) => State(MainPath, "Scene_Main", "UI/Atlas/SceneMain", false, packables);

        static UiAssetRules.ContentRoot Root(string path, string group, params string[] deps)
            => new UiAssetRules.ContentRoot(path, group, new[] { path }.Concat(deps).ToArray());

        static UiAtlasOrganizer.AtlasChange Get(UiAtlasOrganizer.Plan plan, string path) => plan.Atlases.FirstOrDefault(a => a.Path == path);

        /// <summary>只有 path 这个图集有改动。</summary>
        static bool Only(UiAtlasOrganizer.Plan plan, string path) => plan.Atlases.Where(a => a.HasChanges).All(a => a.Path == path);

        static void Expect(string name, Dictionary<string, HashSet<string>> usage, UiAtlasOrganizer.AtlasState[] existing, Func<UiAtlasOrganizer.Plan, bool> ok)
        {
            var plan = UiAtlasOrganizer.MakePlan(usage, existing);
            bool passed;
            try
            {
                passed = ok(plan);
            }
            catch (Exception e)
            {
                passed = false;
                Debug.LogException(e);
            }
            Check(passed, $"{name}：{plan.Describe()}");
        }

        static void ExpectUsage(string name, UiAssetRules.ContentRoot[] roots, Func<Dictionary<string, HashSet<string>>, bool> ok)
        {
            var usage = UiAtlasOrganizer.CountUsage(roots);
            Check(ok(usage), $"{name}：{string.Join("；", usage.Select(p => p.Key + " ← " + string.Join("、", p.Value.Select(g => g ?? "随包"))))}");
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
