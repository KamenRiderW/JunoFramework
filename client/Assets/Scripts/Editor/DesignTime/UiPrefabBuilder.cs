using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using TMPro;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 生成界面：按布局描述生成窗口预制体、放进 Addressables，生成后检查整个项目。
    /// docs/modules/ui-system.md 第 5 节。没有菜单，在代码里调：
    /// <c>UiPrefabBuilder.Build("描述.json")</c> 返回报告（成没成、问题、建了什么）。
    /// - 结构照现有的窗口：根节点铺满（一张 Image 当暗底、挡点击，挂界面类）→ SafeArea（SafeAreaFitter）→ 描述里的节点。根节点不带画布（UI 系统打开时加）。
    /// - 套用项目的界面规矩：文字是 TextMeshProUGUI + UiTextStyle + UiLocalizedText（只有数字、符号的不挂），不能点的图和文字关射线，
    ///   按钮挂 UiButtonSound，点暗底关闭的是 SafeArea 下最底层铺满的透明按钮 Backdrop（这时 SafeArea 下第一层的图片默认挡点击：窗口本体，点在里面不关；
    ///   铺满 SafeArea 的图片除外，挡了就把 Backdrop 盖住了），设了九宫格的切图用 Sliced，Buttons/ 下的切图按药丸形设 pixelsPerUnitMultiplier（按切图的九宫格边算）；按名字绑界面类的字段。
    /// - 生成前先全部查一遍，有问题一个都不写：描述里没有的键、节点类型、重名、切图不在 / 不是 Sprite / 拉伸了却没设九宫格、样式名、文本 key、音效名、
    ///   界面类和它的字段（每个引用类型的序列化字段都要绑、类型对得上）、口子组件的字段（托管的组件）、关闭按钮（窗口至少一个，要绑到字段上）、预加载、分组、名字、key 重复。
    ///   口子组件在整棵树建完以后才挂，字段能绑任何一个节点。
    /// - 放进 Addressables（分组、key UI/名字、Preload_ label），重新生成 AssetKeys（之后 Unity 会编译、重载）。
    /// - 不冲掉人改过的：生成后记下预制体文件的 hash 和放进的分组、label（Library/JunoFramework/UiPrefabBuilder.json，不进 git）；再生成时预制体和记下的不一样（人改过、
    ///   不是这个工具生成的，或者记录丢了）就拒绝，Groups 窗口里分组、label 被人改过的也拒绝。预制体是源：交给人以后只在 Unity 里改。Play 中不生成、不删。
    /// - 生成以后跑 CheckProject：整理图集清单，再跑界面资源、界面文字、界面适配、声音四项规矩。
    /// 正反例：菜单 JunoFramework/自检工具/正反例：按布局描述生成界面（UiPrefabBuilderCheckTest）。
    /// </summary>
    public static class UiPrefabBuilder
    {
        public const string DefaultFolder = "Assets/Prefabs/UI";
        public const string DefaultGroup = "UI";
        public const string KeyPrefix = "UI/";
        public const string RecordsPath = "Library/JunoFramework/UiPrefabBuilder.json";
        public const string SilentSound = "none";
        public const string CloseRole = "close";
        public const string AssetPrefix = "asset:";

        /// <summary>点暗底关闭时 SafeArea 下最底层那个铺满的透明按钮（能点的控件要在 SafeAreaFitter 里，所以不放在根节点上）。</summary>
        public const string BackdropName = "Backdrop";

        /// <summary>关闭按钮（role 是 close、点暗底关闭的 Backdrop）默认的音效。</summary>
        public const string CloseSound = "UiBack";

        /// <summary>暗底的颜色：和现有的窗口一样（黑色 60%）。</summary>
        static readonly Color32 DimColor = new Color32(0, 0, 0, 153);

        const float AutoSizeMinRatio = 0.7f;
        const string ButtonsFolder = "Buttons/";
        static readonly Regex NamePattern = new Regex("^[A-Z][A-Za-z0-9]*$");

        public sealed class Options
        {
            /// <summary>放进 Addressables、重新生成 AssetKeys（正反例关掉）。</summary>
            public bool Addressables = true;

            /// <summary>只查、不写。</summary>
            public bool ValidateOnly;

            /// <summary>不打日志（正反例用）。</summary>
            public bool Quiet;
        }

        public sealed class Result
        {
            public bool Ok => Errors.Count == 0;
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> Notes = new List<string>();
            public string PrefabPath;
            public string Key;

            public override string ToString()
            {
                var sb = new StringBuilder();
                sb.AppendLine(Ok ? $"[UiPrefabBuilder] 生成了 {PrefabPath}（key {Key ?? "-"}）" : $"[UiPrefabBuilder] 没生成：{Errors.Count} 个问题");
                foreach (var e in Errors) sb.AppendLine("  问题：" + e);
                foreach (var n in Notes) sb.AppendLine("  " + n);
                return sb.ToString().TrimEnd();
            }
        }

        // ---- 入口 ----

        /// <summary>读描述文件生成（路径相对项目根目录）。</summary>
        public static Result Build(string descriptionPath, Options options = null)
        {
            if (!File.Exists(descriptionPath))
            {
                var missing = new Result();
                missing.Errors.Add($"找不到描述文件 {descriptionPath}");
                return Log(missing);
            }
            return BuildFromJson(File.ReadAllText(descriptionPath, Encoding.UTF8), options);
        }

        public static Result BuildFromJson(string json, Options options = null)
        {
            options = options ?? new Options();
            var result = new Result();
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                // Play 中生成会在预览场景里跑界面类的 Awake，重新生成 AssetKeys 会在 Play 中触发编译
                result.Errors.Add("先退出 Play 再生成");
                return options.Quiet ? result : Log(result);
            }
            var spec = UiLayoutSpecReader.Parse(json, out string parseError);
            if (spec == null)
            {
                result.Errors.Add(parseError);
                return options.Quiet ? result : Log(result);
            }
            var context = new Context(spec, result, options);
            context.Validate();
            if (result.Ok && !options.ValidateOnly) context.BuildAndSave();
            return options.Quiet ? result : Log(result);
        }

        /// <summary>
        /// 生成以后查整个项目：整理图集清单（生成的界面用到的新切图进图集），再跑界面资源、界面文字、界面适配、声音四项规矩。
        /// 返回问题（空 = 都通过）；整理图集改了什么、各项的报告写进 notes。几十秒（适配规矩要排布每个界面）。
        /// </summary>
        public static List<string> CheckProject(List<string> notes = null)
        {
            var problems = new List<string>();
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                problems.Add("没有 Addressables 设置");
                return problems;
            }
            notes?.Add("图集：" + UiAtlasOrganizer.Organize(settings));
            if (UiAssetRules.Check(settings, out string p, out string r)) notes?.Add("界面资源规矩：" + r);
            else problems.Add("界面资源规矩：" + p);
            if (UiTextRules.Check(settings, out p, out r)) notes?.Add("界面文字规矩：" + r);
            else problems.Add("界面文字规矩：" + p);
            if (UiLayoutRules.Check(out p, out r)) notes?.Add("界面适配规矩：" + r);
            else problems.Add("界面适配规矩：" + p);
            if (AudioRules.Check(out p, out r)) notes?.Add("声音规矩：" + r);
            else problems.Add("声音规矩：" + p);
            return problems;
        }

        /// <summary>
        /// 删掉这个工具生成、之后没改过的预制体（返工时换名字、试完工具时用）：从 Addressables 去掉、删文件、忘掉生成记录、重新生成 AssetKeys。
        /// 人改过的、不是生成的不删（返回 false 和原因：请人在 Unity 里删）。删完要整理图集的话跑 CheckProject。
        /// </summary>
        public static bool Delete(string prefabPath, out string problem)
        {
            problem = null;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                problem = "先退出 Play 再删";
                return false;
            }
            if (!File.Exists(prefabPath))
            {
                problem = $"没有 {prefabPath}";
                return false;
            }
            var records = LoadRecords();
            if (!records.TryGetValue(prefabPath, out string record) || HashOf(record) != FileHash(prefabPath))
            {
                problem = $"{prefabPath} 不是这个工具上一次生成的样子（{NotGeneratedReasons}）：不删，请人在 Unity 里删";
                return false;
            }
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            string guid = AssetDatabase.AssetPathToGUID(prefabPath);
            if (settings != null && settings.FindAssetEntry(guid) != null)
            {
                if (!settings.RemoveAssetEntry(guid))
                {
                    // 条目没去掉：文件、记录都不动，下次还能再删（失败不留下半套）。
                    problem = $"从 Addressables 去掉 {prefabPath} 失败：文件、生成记录都没动，可以再点一次删除";
                    return false;
                }
                AssetDatabase.SaveAssets(); // 只改内存的话分组文件里还留着它（下次别的地方存盘才写进去）
            }
            bool deleted = DeleteAssetHook != null ? DeleteAssetHook(prefabPath) : AssetDatabase.DeleteAsset(prefabPath);
            if (!deleted)
            {
                // 文件没删掉：把刚去掉的 Addressables 条目放回去，记录保留（失败不留下半套）。
                string restored = settings == null || EntryOf(record) == null
                    ? "生成记录里没有分组，没能还原 Addressables 条目"
                    : RestoreEntry(settings, prefabPath, guid, EntryOf(record));
                problem = $"删除 {prefabPath} 失败（文件可能被占用或者没有权限）。Addressables 条目：{restored}；生成记录保留，可以再点一次删除";
                return false;
            }
            records.Remove(prefabPath);
            string saveError = SaveRecords(records);
            if (settings != null) AssetKeysGenerator.Generate(settings);
            if (saveError != null)
            {
                problem = $"删了 {prefabPath}，但{saveError}。生成记录里还留着它，下次生成同一个名字会覆盖这条记录";
                Debug.LogError($"[UiPrefabBuilder] {problem}");
                return false;
            }
            Debug.Log($"[UiPrefabBuilder] 删了 {prefabPath}");
            return true;
        }

        /// <summary>正反例注入：删除预制体文件（null 用 AssetDatabase.DeleteAsset）。返回 false 表示没删掉。</summary>
        internal static Func<string, bool> DeleteAssetHook;

        /// <summary>正反例注入：放进 Addressables 时直接报这个原因（null 正常放）。</summary>
        internal static Func<string> AddressablesProblemForTest;

        /// <summary>正反例注入：查分组（null 用 settings.FindGroup）。返回 null 模拟分组在检查后消失。</summary>
        internal static Func<string, AddressableAssetGroup> FindGroupForTest;

        /// <summary>Delete 中途失败时把 Addressables 条目放回原来的分组、key、label（记录里只有分组和 label）。</summary>
        static string RestoreEntry(AddressableAssetSettings settings, string prefabPath, string guid, string state)
        {
            int at = state.IndexOf(':');
            string groupName = at < 0 ? state : state.Substring(0, at);
            string labels = at < 0 ? "" : state.Substring(at + 1);
            var group = settings.FindGroup(groupName);
            if (group == null) return $"找不到原来的分组 {groupName}，请人在 Groups 窗口放回去";
            try
            {
                var entry = settings.CreateOrMoveEntry(guid, group, false, false);
                if (entry == null) return "CreateOrMoveEntry 失败，请人在 Groups 窗口放回去";
                entry.SetAddress(KeyPrefix + Path.GetFileNameWithoutExtension(prefabPath), false);
                foreach (string label in labels.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    entry.SetLabel(label, true, false, false);
                settings.SetDirty(AddressableAssetSettings.ModificationEvent.EntryModified, entry, true, true);
                AssetDatabase.SaveAssets();
                return "已放回原分组";
            }
            catch (Exception e)
            {
                return $"还原条目失败（{e.Message}），请人在 Groups 窗口放回去";
            }
        }

        static Result Log(Result result)
        {
            if (result.Ok) Debug.Log(result.ToString());
            else Debug.LogWarning(result.ToString());
            return result;
        }

        // ---- 生成记录（不冲掉人改过的）----
        // 每个预制体一条："文件 hash|Addressables 的分组:label,label"（不放进 Addressables 时只有 hash）。分组和 label 也记下，人在 Groups 窗口改过的再生成时不冲掉。

        const string NotGeneratedReasons = "人改过、不是这个工具生成的，或者生成记录丢了：Library 清过、换了机器";

        static string HashOf(string record) => record?.Split('|')[0];

        /// <summary>记下的分组和 label；旧的记录、没放进 Addressables 的是 null。</summary>
        static string EntryOf(string record)
        {
            int at = record?.IndexOf('|') ?? -1;
            return at < 0 ? null : record.Substring(at + 1);
        }

        static string EntryState(string group, IEnumerable<string> labels) => group + ":" + string.Join(",", labels.OrderBy(l => l, StringComparer.Ordinal));

        static Dictionary<string, string> LoadRecords()
        {
            try
            {
                return File.Exists(RecordsPath)
                    ? JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(RecordsPath)) ?? new Dictionary<string, string>()
                    : new Dictionary<string, string>();
            }
            catch (JsonException)
            {
                return new Dictionary<string, string>();
            }
        }

        /// <summary>
        /// 写生成记录：先写临时文件再替换，写到一半（磁盘满、断电）不会留下半份 JSON。
        /// 成功返回 null，失败返回原因（调用方据此返回失败，不静默当成功）。
        /// </summary>
        static string SaveRecords(Dictionary<string, string> records)
        {
            string temp = RecordsPath + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecordsPath));
                File.WriteAllText(temp, JsonConvert.SerializeObject(records, Formatting.Indented));
                if (File.Exists(RecordsPath)) File.Replace(temp, RecordsPath, null);
                else File.Move(temp, RecordsPath);
                return null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                string cleanup = "";
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception cleanupError)
                {
                    cleanup = $"；临时文件 {temp} 也没删掉：{cleanupError.Message}";
                }
                return $"写生成记录 {RecordsPath} 失败：{e.Message}{cleanup}";
            }
        }

        /// <summary>忘掉一个预制体的生成记录（正反例删掉自己生成的预制体时用）。</summary>
        internal static void ForgetRecord(string prefabPath)
        {
            var records = LoadRecords();
            if (!records.Remove(prefabPath)) return;
            string error = SaveRecords(records);
            if (error != null) Debug.LogError($"[UiPrefabBuilder] {error}");
        }

        internal static string FileHash(string path)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "");
        }

        // ---- 一次生成 ----

        sealed class Context
        {
            readonly UiLayoutSpec _spec;
            readonly Result _result;
            readonly Options _options;
            UiTextStyleSheet _sheet;
            Type _panelType;
            List<string> _sounds;
            string _folder, _group, _prefabPath, _key;
            readonly HashSet<string> _closePaths = new HashSet<string>();

            /// <summary>建节点时记下要挂口子组件的节点：整棵树（含 Backdrop）建完以后统一挂，字段才能绑任何一个节点。</summary>
            readonly List<(GameObject Go, UiLayoutNode Node)> _pendingComponents = new List<(GameObject, UiLayoutNode)>();

            public Context(UiLayoutSpec spec, Result result, Options options)
            {
                _spec = spec;
                _result = result;
                _options = options;
            }

            void Error(string message) => _result.Errors.Add(message);

            // ---- 查 ----

            public void Validate()
            {
                _sheet = AssetDatabase.LoadAssetAtPath<UiTextStyleSheet>(AssetConventions.UiTextStyleSheetPath);
                if (_sheet == null) Error($"找不到文字样式表 {AssetConventions.UiTextStyleSheetPath}");
                _sounds = SoundTables.Names(new[] { SoundKind.Ui });

                if (string.IsNullOrEmpty(_spec.Name) || !NamePattern.IsMatch(_spec.Name)) Error($"name \"{_spec.Name}\"：预制体名要首字母大写、只用字母和数字");
                _folder = string.IsNullOrEmpty(_spec.Folder) ? DefaultFolder : _spec.Folder.TrimEnd('/');
                if (!_folder.StartsWith("Assets/") || !AssetDatabase.IsValidFolder(_folder)) Error($"folder \"{_folder}\"：要是 Assets 下已经有的文件夹");
                _prefabPath = $"{_folder}/{_spec.Name}.prefab";
                _key = KeyPrefix + _spec.Name;

                ValidatePanel();
                if (_options.Addressables) ValidateAddressables();
                ValidateOverwrite();

                if (_spec.Nodes == null || _spec.Nodes.Count == 0) Error("nodes：没有节点");
                else ValidateNodes(_spec.Nodes, "");
                if (_spec.CloseOnBackdrop) ValidateBackdrop();
                ValidateFields();
                ValidateMockup();
            }

            void ValidateBackdrop()
            {
                _closePaths.Add(BackdropName);
                if (!_sounds.Contains(CloseSound)) Error($"closeOnBackdrop：音效表里没有界面音效 {CloseSound}（{BackdropName} 用它）");
                if (_spec.Nodes == null) return;
                if (_spec.Nodes.Any(n => n?.Name == BackdropName)) Error($"closeOnBackdrop 会在 SafeArea 下建 {BackdropName}，节点不能再叫这个名字");
                if (!_spec.Nodes.Any(n => BlocksBackdrop(n, true)))
                    Error("closeOnBackdrop：没有挡点击的窗口本体，点窗口里的空白处也会关掉。SafeArea 下第一层的图片默认挡（raycast 不写或写 true）；" +
                          "第一层没有图片的，给面板的图片写 \"raycast\": true");
                foreach (var node in _spec.Nodes.Where(n => n != null))
                {
                    if (node.Type == "image" && CoversSafeArea(node))
                    {
                        if (node.Raycast == true) Error($"{node.Name}：铺满 SafeArea 的图片挡点击会把 {BackdropName} 整个盖住，点窗口外面关不掉：去掉 raycast（铺满的图片默认不挡）");
                        else _result.Notes.Add($"提醒：{node.Name} 铺满 SafeArea，默认不挡点击（挡的话点窗口外面关不掉）");
                    }
                    else if (node.Type != "button" && !BlocksBackdrop(node, true))
                        _result.Notes.Add($"提醒：点暗底关闭的窗口，第一层的 {node.Name} 不挡点击，点在它上面会关窗口；要挡的话给它（或它下面的图片）写 \"raycast\": true");
                }
            }

            /// <summary>这个节点（或它下面的）是挡点击的图片：点暗底关闭时，点在它上面不会落到 Backdrop 上。按钮不算（按钮点了是它自己的事）。</summary>
            static bool BlocksBackdrop(UiLayoutNode node, bool topLevel)
            {
                if (node == null) return false;
                if (node.Type == "image" && (node.Raycast ?? (topLevel && !CoversSafeArea(node)))) return true;
                return node.Children != null && node.Children.Any(c => BlocksBackdrop(c, false));
            }

            /// <summary>铺满 SafeArea（两个方向都拉伸、没往里缩）：点暗底关闭时这种图片默认不挡点击，不然 Backdrop 整个被盖住。</summary>
            static bool CoversSafeArea(UiLayoutNode node) =>
                TryAnchor(node.Anchor, out var min, out var max) && min == Vector2.zero && max == Vector2.one &&
                (node.Size == null || (node.Size.Length == 2 && node.Size[0] >= 0f && node.Size[1] >= 0f));

            void ValidatePanel()
            {
                if (string.IsNullOrEmpty(_spec.Panel))
                {
                    Error("panel：没写界面类");
                    return;
                }
                var candidates = TypeCache.GetTypesDerivedFrom<UiPanel>()
                    .Where(t => !t.IsAbstract && !t.IsGenericTypeDefinition && (t.FullName == _spec.Panel || t.Name == _spec.Panel)).ToList();
                if (candidates.Count == 0) Error($"panel \"{_spec.Panel}\"：没有这个界面类（UiPanel 的子类，要先写好、编译过）");
                else if (candidates.Count > 1) Error($"panel \"{_spec.Panel}\"：有 {candidates.Count} 个同名的界面类，写全名：{string.Join("、", candidates.Select(t => t.FullName))}");
                else _panelType = candidates[0];
            }

            void ValidateAddressables()
            {
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                if (settings == null)
                {
                    Error("没有 Addressables 设置");
                    return;
                }
                _group = string.IsNullOrEmpty(_spec.Group) ? DefaultGroup : _spec.Group;
                if (_group != DefaultGroup && !_group.StartsWith(DefaultGroup + "_")) Error($"group \"{_group}\"：界面放 UI 组或 UI_ 开头的组");
                else if (settings.FindGroup(_group) == null) Error($"group \"{_group}\"：还没有这个分组（新建后执行菜单 JunoFramework/远程内容/分组套用本地远程模板）");

                if (_spec.Preload == null) Error("preload：没写预加载。写会打开它的场景的 label（如 [\"Preload_Main\"]）；打开时才下载的写 []");
                else
                {
                    var labels = settings.GetLabels();
                    foreach (var label in _spec.Preload)
                        if (label == null || !label.StartsWith(AssetConventions.PreloadLabelPrefix) || !labels.Contains(label))
                            Error($"preload \"{label}\"：要是已经有的 Preload_ label（现有：{string.Join("、", labels.Where(l => l.StartsWith(AssetConventions.PreloadLabelPrefix)))}）");
                }

                string guid = AssetDatabase.AssetPathToGUID(_prefabPath);
                foreach (var group in settings.groups.Where(g => g != null))
                foreach (var entry in group.entries)
                    if (entry.address == _key && entry.guid != guid)
                        Error($"key {_key} 已经给 {entry.AssetPath} 用了");

                // 重新生成：人在 Groups 窗口改过分组、label 的不冲掉（和上一次生成时记下的不一样，也不是描述要的样子）
                var existing = string.IsNullOrEmpty(guid) ? null : settings.FindAssetEntry(guid);
                if (existing != null && _spec.Preload != null && LoadRecords().TryGetValue(_prefabPath, out string record) && EntryOf(record) is string recorded)
                {
                    string now = EntryState(existing.parentGroup.Name, existing.labels), wanted = EntryState(_group, _spec.Preload);
                    if (now != recorded && now != wanted)
                        Error($"Addressables 里 {_prefabPath} 的分组和 label 是 {now}，和上一次生成时（{recorded}）不一样：有人在 Groups 窗口改过，不冲掉。" +
                              $"要按描述放（{wanted}），先在 Groups 窗口改回去；要保留现在的，把描述的 group、preload 改成现在的样子");
                }
            }

            void ValidateOverwrite()
            {
                if (!File.Exists(_prefabPath)) return;
                var records = LoadRecords();
                if (!records.TryGetValue(_prefabPath, out string record) || HashOf(record) != FileHash(_prefabPath))
                    Error($"{_prefabPath} 已经有了，而且不是这个工具上一次生成的样子（{NotGeneratedReasons}）：不覆盖。预制体是源，在 Unity 里改它；要重新生成，先请人在 Unity 里删掉它");
            }

            void ValidateNodes(List<UiLayoutNode> nodes, string parentPath)
            {
                var names = new HashSet<string>();
                foreach (var node in nodes)
                {
                    if (node == null)
                    {
                        Error($"{Where(parentPath)}：有一个空的节点");
                        continue;
                    }
                    string path = Join(parentPath, node.Name);
                    if (string.IsNullOrEmpty(node.Name) || node.Name.Contains("/")) Error($"{Where(parentPath)}：节点要有名字，不能带 /");
                    else if (!names.Add(node.Name)) Error($"{path}：同一个父节点下有两个叫 {node.Name} 的节点");
                    ValidateNode(node, path);
                    if (node.Children != null) ValidateNodes(node.Children, path);
                }
            }

            void ValidateNode(UiLayoutNode node, string path)
            {
                switch (node.Type)
                {
                    case "image":
                        if (string.IsNullOrEmpty(node.Sprite)) Error($"{path}：图片要写 sprite");
                        else ValidateSprite(node, path);
                        break;
                    case "button":
                        if (!string.IsNullOrEmpty(node.Sprite)) ValidateSprite(node, path);
                        else if (MissingSize(node)) Error($"{path}：没有切图的按钮要写 size（{SizeRule}）");
                        string sound = node.Sound ?? (node.Role == CloseRole ? CloseSound : UiButtonSound.DefaultSound);
                        if (sound != SilentSound && !_sounds.Contains(sound)) Error($"{path}：音效表里没有界面音效 {sound}（不出声写 \"none\"）");
                        if (node.Role != null && node.Role != CloseRole) Error($"{path}：role 只有 close");
                        if (node.Role == CloseRole) _closePaths.Add(path);
                        ValidateGray(node, path);
                        break;
                    case "text":
                        ValidateText(node, path);
                        break;
                    case "empty":
                        if (MissingSize(node)) Error($"{path}：empty 节点要写 size（{SizeRule}）");
                        break;
                    case "list":
                        if (MissingSize(node)) Error($"{path}：列表要写 size（{SizeRule}）");
                        if (node.Direction != null && node.Direction != "vertical" && node.Direction != "horizontal") Error($"{path}：direction 只有 vertical、horizontal");
                        if (node.Children != null) Error($"{path}：列表不能写 children（格子里的东西写在 item 的 children 里）");
                        if (node.Item == null) Error($"{path}：列表要写 item（格子模板）");
                        else ValidateItem(node.Item, path + "/Item");
                        break;
                    default:
                        Error($"{path}：type \"{node.Type}\" 不认识（image、text、button、empty、list）");
                        break;
                }
                if (node.Type != "button" && (node.Role != null || node.Sound != null || node.GraySprite != null || node.GrayStyle != null))
                    Error($"{path}：role、sound、graySprite、grayStyle 只给按钮用");
                if (node.Type != "text" && (node.Key != null || node.Keys != null || node.Style != null || node.FontSize != null))
                    Error($"{path}：key、keys、style、fontSize 只给文字用");
                ValidateRect(node, path);
                if (node.Color != null && !ColorUtility.TryParseHtmlString(node.Color, out _)) Error($"{path}：color \"{node.Color}\" 要写 #RRGGBB 或 #RRGGBBAA");
                if (node.Type == "button" && !string.IsNullOrEmpty(node.Sprite) && node.Sprite.StartsWith(ButtonsFolder) && node.Ppum == null &&
                    TryAnchor(node.Anchor, out var bMin, out var bMax) && bMin.y != bMax.y)
                    Error($"{path}：竖向拉伸的药丸形按钮要写 ppum（高度到运行时才知道；两端正好半圆时是 (九宫格的上边 + 下边) / 高度）");
                ValidateComponents(node, path);
            }

            /// <summary>只在拉伸的方向上可以不写 size（没拉伸的方向没有大小）；带切图的图片、按钮不写时用切图在那个方向的原大小。</summary>
            const string SizeRule = "只在两个方向都拉伸时可以不写";

            static bool MissingSize(UiLayoutNode node) =>
                node.Size == null && !(TryAnchor(node.Anchor, out var min, out var max) && min.x != max.x && min.y != max.y);

            /// <summary>列表的格子模板：列表在运行时复制它，只认 type、sprite、size、color、imageType、preserveAspect、raycast、ppum、children（写了别的不生效，报出来）。</summary>
            void ValidateItem(UiLayoutNode item, string path)
            {
                if (item.Type != "image" && item.Type != "empty") Error($"{path}：格子模板的 type 是 image 或 empty");
                if (item.Size == null || item.Size.Length != 2) Error($"{path}：格子模板要写 size（两个数，格子大小固定）");
                if (item.Type == "image") ValidateSprite(item, path);
                else if (item.Sprite != null) Error($"{path}：empty 的格子模板不能写 sprite");
                if (item.Color != null && !ColorUtility.TryParseHtmlString(item.Color, out _)) Error($"{path}：color \"{item.Color}\" 要写 #RRGGBB 或 #RRGGBBAA");
                var ignored = new List<string>();
                if (item.Name != null && item.Name != "Item") ignored.Add("name");
                if (item.Anchor != null) ignored.Add("anchor");
                if (item.Pivot != null) ignored.Add("pivot");
                if (item.Pos != null) ignored.Add("pos");
                if (item.Components != null) ignored.Add("components");
                if (item.Role != null || item.Sound != null || item.GraySprite != null || item.GrayStyle != null) ignored.Add("role / sound / graySprite / grayStyle");
                if (item.Key != null || item.Keys != null || item.Style != null || item.FontSize != null || item.Sample != null) ignored.Add("文字的键");
                if (item.Direction != null || item.Item != null) ignored.Add("direction / item");
                if (ignored.Count > 0) Error($"{path}：格子模板不能写 {string.Join("、", ignored)}（只认 type、sprite、size、color、imageType、preserveAspect、raycast、ppum、children；名字固定是 Item）");
                if (item.Children != null) ValidateNodes(item.Children, path);
            }

            /// <summary>按钮灰的样子（UiButtonLook）：底图要是 Sprite，样式在样式表里、按钮下要有文字。</summary>
            void ValidateGray(UiLayoutNode node, string path)
            {
                if (node.GraySprite != null && LoadSprite(node.GraySprite, out _, out string problem) == null) Error($"{path}：graySprite：{problem}");
                if (node.GrayStyle == null) return;
                if (_sheet != null && _sheet.Find(node.GrayStyle) == null) Error($"{path}：grayStyle：样式表里没有样式 {node.GrayStyle}");
                if (!HasText(node)) Error($"{path}：grayStyle：按钮下没有文字（换样式的是按钮下第一个文字）");
            }

            static bool HasText(UiLayoutNode node) => node.Children != null && node.Children.Any(c => c != null && (c.Type == "text" || HasText(c)));

            void ValidateRect(UiLayoutNode node, string path)
            {
                if (!TryAnchor(node.Anchor, out _, out _)) Error($"{path}：anchor 不认识（预设名或 [minX, minY, maxX, maxY]）");
                if (node.Pivot != null && node.Pivot.Length != 2) Error($"{path}：pivot 要两个数");
                if (node.Pos != null && node.Pos.Length != 2) Error($"{path}：pos 要两个数");
                if (node.Size != null && node.Size.Length != 2) Error($"{path}：size 要两个数");
            }

            /// <summary>
            /// 口子组件：类型要找得到；字段按反射找得到的（托管的组件）先在这里查值的类型、绑的节点和资源，找不到的（引擎内置的组件）生成时用 SerializedObject 再查。
            /// </summary>
            void ValidateComponents(UiLayoutNode node, string path)
            {
                if (node.Components == null) return;
                foreach (var component in node.Components)
                {
                    var type = FindType(component?.Type, typeof(Component));
                    if (type == null)
                    {
                        Error($"{path}：组件 {component?.Type} 找不到（写全名或唯一的类名）");
                        continue;
                    }
                    if (component.Fields == null) continue;
                    foreach (var pair in component.Fields)
                    {
                        var field = SerializedFieldOf(type, pair.Key);
                        if (field == null) continue;
                        string problem = CheckComponentValue(field.FieldType, pair.Value);
                        if (problem != null) Error($"{path} 的 {type.Name}.{pair.Key}：{problem}");
                    }
                }
            }

            string CheckComponentValue(Type fieldType, JToken value)
            {
                if (value == null || value.Type == JTokenType.Null) return "值不能是 null";
                if (typeof(Object).IsAssignableFrom(fieldType))
                {
                    if (value.Type != JTokenType.String) return "要写节点路径或 \"asset:资源路径\"";
                    string target = value.Value<string>();
                    if (target.StartsWith(AssetPrefix))
                    {
                        string assetPath = target.Substring(AssetPrefix.Length);
                        return AssetDatabase.LoadAllAssetsAtPath(assetPath).Any(fieldType.IsInstanceOfType) ? null : $"{assetPath} 里没有 {fieldType.Name} 类型的资源";
                    }
                    if (InList(target)) return $"不能绑格子里的节点 {target}（格子由列表在运行时复制）";
                    if (!NodeExists(target)) return $"没有节点 {target}";
                    if (fieldType != typeof(GameObject) && typeof(Component).IsAssignableFrom(fieldType) && !ComponentsAt(target).Any(fieldType.IsAssignableFrom))
                        return $"{(target == "" ? "根节点" : "节点 " + target + " ")}上没有 {fieldType.Name}";
                    return null;
                }
                if (fieldType == typeof(bool)) return value.Type == JTokenType.Boolean ? null : "要写 true 或 false";
                if (fieldType == typeof(int) || fieldType == typeof(long) || fieldType == typeof(short) || fieldType == typeof(byte))
                    return value.Type == JTokenType.Integer ? null : "要写整数";
                if (fieldType == typeof(float) || fieldType == typeof(double))
                    return value.Type == JTokenType.Integer || value.Type == JTokenType.Float ? null : "要写数";
                if (fieldType == typeof(string)) return value.Type == JTokenType.String ? null : "要写字符串";
                if (fieldType.IsEnum)
                    return value.Type == JTokenType.String && Enum.GetNames(fieldType).Contains(value.Value<string>()) ? null : $"枚举写名字（有：{string.Join("、", Enum.GetNames(fieldType))}）";
                if (fieldType == typeof(Color) || fieldType == typeof(Color32))
                    return value.Type == JTokenType.String && ColorUtility.TryParseHtmlString(value.Value<string>(), out _) ? null : "颜色写 #RRGGBB 或 #RRGGBBAA";
                if (fieldType == typeof(Vector2))
                    return value is JArray v && v.Count == 2 && v.All(t => t.Type == JTokenType.Integer || t.Type == JTokenType.Float) ? null : "写 [x, y]";
                return $"这种字段（{fieldType.Name}）口子里不支持";
            }

            void ValidateSprite(UiLayoutNode node, string path)
            {
                var sprite = LoadSprite(node.Sprite, out string spritePath, out string problem);
                if (sprite == null)
                {
                    Error($"{path}：{problem}");
                    return;
                }
                bool hasBorder = sprite.border != Vector4.zero;
                if (node.ImageType == "sliced" && !hasBorder) Error($"{path}：{spritePath} 没设九宫格，不能用 sliced（在 Sprite Editor 里设 Border，docs/modules/ui-system.md 第 5 节）");
                else if (node.ImageType != null && node.ImageType != "sliced" && node.ImageType != "simple") Error($"{path}：imageType 只有 simple、sliced");
                bool sliced = node.ImageType == "sliced" || (node.ImageType == null && hasBorder);
                if (!sliced && !node.PreserveAspect && node.Size != null && node.Size.Length == 2 && !IsStretch(node))
                {
                    var native = NativeSize(sprite);
                    float aspect = native.x / Mathf.Max(1f, native.y), wanted = node.Size[0] / Mathf.Max(1f, node.Size[1]);
                    if (Mathf.Abs(aspect - wanted) > aspect * 0.02f)
                        Error($"{path}：{spritePath} 被拉伸了（原大小 {native.x:0}×{native.y:0}，写的 {node.Size[0]:0}×{node.Size[1]:0}）却没设九宫格：设九宫格、写 preserveAspect，或者按原比例");
                }
            }

            void ValidateText(UiLayoutNode node, string path)
            {
                if (string.IsNullOrEmpty(node.Style)) Error($"{path}：文字要写 style");
                else if (_sheet != null && _sheet.Find(node.Style) == null) Error($"{path}：样式表里没有样式 {node.Style}（有：{string.Join("、", _sheet.Styles.Select(s => s.Name))}）");
                if (node.FontSize == null || node.FontSize <= 0) Error($"{path}：文字要写 fontSize");
                if (node.Key != null && node.Keys != null) Error($"{path}：key（固定文字）和 keys（代码设置）只写一个");
                var keys = node.Key != null ? new List<string> { node.Key } : node.Keys ?? new List<string>();
                foreach (var key in keys)
                    if (!TextTableCache.Has(key)) Error($"{path}：文本表里没有 key {key}（先用 Tools/edit_text.py 加，再在 Unity 里转换表格）");
                if (node.Key == null && (node.Keys == null || node.Keys.Count == 0) && UiTextRules.HasLetters(node.Sample ?? ""))
                    Error($"{path}：有字母、汉字的文字要写 key 或 keys（界面文字规矩）；只有数字、符号的写 sample");
                if (node.Key == null && (node.Keys == null || node.Keys.Count == 0) && string.IsNullOrEmpty(node.Sample)) Error($"{path}：文字要写 key、keys 或 sample");
                if (node.Align != null && !Aligns.ContainsKey(node.Align)) Error($"{path}：align 不认识（{string.Join("、", Aligns.Keys)}）");
                if (node.Overflow != null && !Overflows.ContainsKey(node.Overflow)) Error($"{path}：overflow 只有 overflow、truncate、ellipsis");
                if (node.AutoSize != null && !(node.AutoSize.Type == JTokenType.Boolean ||
                                               (node.AutoSize is JArray a && a.Count == 2 && a.All(v => v.Type == JTokenType.Integer || v.Type == JTokenType.Float))))
                    Error($"{path}：autoSize 写 true、false 或 [下限, 上限]");
                if (MissingSize(node)) Error($"{path}：文字要写 size（{SizeRule}）");
            }

            void ValidateFields()
            {
                if (_panelType == null) return;
                var fields = ReferenceFields(_panelType).ToDictionary(f => f.Name);
                var given = _spec.Fields ?? new Dictionary<string, JToken>();
                foreach (var pair in given)
                {
                    if (!fields.TryGetValue(pair.Key, out var field))
                    {
                        Error($"fields \"{pair.Key}\"：{_panelType.Name} 没有这个引用类型的序列化字段（有：{string.Join("、", fields.Keys)}）");
                        continue;
                    }
                    var targets = Targets(pair.Value, out bool isArray);
                    if (targets == null)
                    {
                        Error($"fields \"{pair.Key}\"：值要写节点路径、\"asset:资源路径\"，或者它们的数组");
                        continue;
                    }
                    if (isArray != IsCollection(field.FieldType)) Error($"fields \"{pair.Key}\"：{(isArray ? "字段不是数组，写一个值" : "字段是数组，写成 [...]")}");
                    var elementType = ElementType(field.FieldType);
                    foreach (var target in targets)
                    {
                        if (target.StartsWith(AssetPrefix))
                        {
                            string assetPath = target.Substring(AssetPrefix.Length);
                            if (AssetDatabase.LoadAssetAtPath(assetPath, elementType) == null) Error($"fields \"{pair.Key}\"：{assetPath} 没有 {elementType.Name} 类型的资源");
                        }
                        else if (InList(target)) Error($"fields \"{pair.Key}\"：不能绑格子里的节点 {target}（格子由列表在运行时复制，界面代码在列表的回调里拿格子）");
                        else if (!NodeExists(target)) Error($"fields \"{pair.Key}\"：没有节点 {target}");
                        else if (elementType != typeof(GameObject) && !ComponentsAt(target).Any(elementType.IsAssignableFrom))
                            Error($"fields \"{pair.Key}\"：{(target == "" ? "根节点" : "节点 " + target + " ")}上没有 {elementType.Name}" +
                                  (target == "" && typeof(Button).IsAssignableFrom(elementType) ? $"（点暗底关闭写 closeOnBackdrop，字段绑 {BackdropName}）" : ""));
                    }
                }
                foreach (var name in fields.Keys.Where(n => !given.ContainsKey(n)))
                    Error($"fields：{_panelType.Name} 的字段 {name} 没绑（运行时会是空的）");

                if (_closePaths.Count == 0)
                    Error("没有关闭按钮：窗口至少要有一个 role 是 close 的按钮，或者 closeOnBackdrop（安卓包默认没有返回键，docs/modules/ui-system.md 第 2 节）");
                var bound = new HashSet<string>(given.Values.SelectMany(v => Targets(v, out _) ?? new List<string>()));
                foreach (var close in _closePaths.Where(p => !bound.Contains(p)))
                    Error($"关闭按钮 {(close == "" ? "（根节点）" : close)} 没绑到界面类的字段上：界面代码接不到它");
            }

            void ValidateMockup()
            {
                if (_spec.Mockup == null) return;
                if (string.IsNullOrEmpty(_spec.Mockup.Image) || !File.Exists(_spec.Mockup.Image)) Error($"mockup.image \"{_spec.Mockup.Image}\"：找不到示例图");
                if (_spec.Mockup.Node == SafeAreaNodeName) Error($"mockup.node：整屏的示例图写 \"\"（节点路径相对 SafeArea），不写 \"{SafeAreaNodeName}\"");
                else if (_spec.Mockup.Node == null || InList(_spec.Mockup.Node) || !NodeExists(_spec.Mockup.Node)) Error($"mockup.node \"{_spec.Mockup.Node}\"：没有这个节点");
            }

            const string SafeAreaNodeName = "SafeArea";

            bool NodeExists(string path) => path == "" || (_spec.CloseOnBackdrop && path == BackdropName) || FindNode(path, out _) != null;

            /// <summary>路径经过列表的格子模板（List/Item/...）：格子由列表在运行时复制，生成后也不在这个路径上，不能绑。</summary>
            bool InList(string path) => path != "" && FindNode(path, out bool inList) != null && inList;

            /// <summary>按路径（相对 SafeArea）找描述里的节点；列表的格子模板叫 Item（inList：路径经过了它）。</summary>
            UiLayoutNode FindNode(string path, out bool inList)
            {
                inList = false;
                var nodes = _spec.Nodes;
                UiLayoutNode found = null;
                UiLayoutNode item = null;
                foreach (var part in path.Split('/'))
                {
                    if (item != null)
                    {
                        if (part != "Item") return null;
                        found = item;
                        inList = true;
                        item = null;
                        nodes = found.Children;
                        continue;
                    }
                    if (nodes == null) return null;
                    found = nodes.FirstOrDefault(n => n != null && n.Name == part);
                    if (found == null) return null;
                    item = found.Type == "list" ? found.Item : null;
                    nodes = found.Type == "list" ? null : found.Children;
                }
                return found;
            }

            /// <summary>生成以后这个节点上会有的组件（绑字段时查类型对不对得上）。</summary>
            IEnumerable<Type> ComponentsAt(string path)
            {
                var types = new List<Type> { typeof(Transform), typeof(RectTransform) };
                if (path == "")
                {
                    types.Add(typeof(Image));
                    if (_panelType != null) types.Add(_panelType);
                    return types;
                }
                if (_spec.CloseOnBackdrop && path == BackdropName)
                {
                    types.AddRange(new[] { typeof(Image), typeof(Button), typeof(UiButtonSound) });
                    return types;
                }
                var node = FindNode(path, out _);
                switch (node?.Type)
                {
                    case "image": types.Add(typeof(Image)); break;
                    case "button":
                        types.AddRange(new[] { typeof(Image), typeof(Button), typeof(UiButtonSound) });
                        if (node.GraySprite != null || node.GrayStyle != null) types.Add(typeof(UiButtonLook));
                        break;
                    case "text":
                        types.AddRange(new[] { typeof(TextMeshProUGUI), typeof(UiTextStyle) });
                        if (node.Key != null || (node.Keys != null && node.Keys.Count > 0)) types.Add(typeof(UiLocalizedText));
                        break;
                    case "list": types.AddRange(new[] { typeof(Image), typeof(ScrollRect), typeof(UiRecycleList) }); break;
                }
                if (node?.Components != null) types.AddRange(node.Components.Select(c => FindType(c?.Type, typeof(Component))).Where(c => c != null));
                return types;
            }

            // ---- 建 ----

            public void BuildAndSave()
            {
                var scene = EditorSceneManager.NewPreviewScene();
                GameObject root = null;
                try
                {
                    root = new GameObject(_spec.Name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                    SceneManager.MoveGameObjectToScene(root, scene);
                    var rootRect = (RectTransform)root.transform;
                    Stretch(rootRect);
                    var dim = root.GetComponent<Image>();
                    dim.color = _spec.Dim ? DimColor : Color.clear;
                    dim.raycastTarget = true;
                    var panel = (UiPanel)root.AddComponent(_panelType);

                    var safeArea = new GameObject("SafeArea", typeof(RectTransform), typeof(SafeAreaFitter));
                    safeArea.transform.SetParent(root.transform, false);
                    Stretch((RectTransform)safeArea.transform);
                    if (_spec.CloseOnBackdrop)
                    {
                        var backdrop = new GameObject(BackdropName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                        backdrop.transform.SetParent(safeArea.transform, false);
                        Stretch((RectTransform)backdrop.transform);
                        var image = backdrop.GetComponent<Image>();
                        image.color = Color.clear;
                        image.raycastTarget = true;
                        SetupButton(backdrop, image, CloseSound);
                    }

                    foreach (var node in _spec.Nodes) BuildNode(node, safeArea.transform, true);
                    foreach (var (go, node) in _pendingComponents) ApplyComponents(go, node);
                    BindFields(panel, root.transform, safeArea.transform);
                    if (panel.Layer != UiLayer.Window) Error($"{_panelType.Name} 的 Layer 是 {panel.Layer}：这个工具只生成窗口栈的界面");
                    foreach (var t in root.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = UiManager.UiRenderLayer;
                    if (_spec.CloseOnBackdrop) NoteOverhangs(rootRect, (RectTransform)safeArea.transform);
                    if (!_result.Ok) return;

                    var prefab = PrefabUtility.SaveAsPrefabAsset(root, _prefabPath, out bool saved);
                    if (prefab == null || !saved || !File.Exists(_prefabPath))
                    {
                        // 存档失败：可能留下一个空文件/半份资源，删掉，不留半套。
                        if (File.Exists(_prefabPath)) AssetDatabase.DeleteAsset(_prefabPath);
                        Error($"存 {_prefabPath} 失败，已删掉生成到一半的文件");
                        return;
                    }
                    AssetDatabase.SaveAssets();
                    _result.Notes.Add($"节点 {root.GetComponentsInChildren<Transform>(true).Length} 个，绑了字段 {(_spec.Fields?.Count ?? 0)} 个");
                    var records = LoadRecords();
                    string hash = FileHash(_prefabPath);
                    records[_prefabPath] = hash;
                    string recordError = SaveRecords(records); // 先记 hash：放进 Addressables 时出了错，再跑一次照样能覆盖
                    if (recordError != null)
                    {
                        CleanupFailedBuild(records);
                        Error(recordError + "；生成的预制体已删掉，不留半套");
                        return;
                    }
                    if (_options.Addressables)
                    {
                        string entryState;
                        try
                        {
                            entryState = AddToAddressables(out string addressProblem);
                            if (addressProblem != null)
                            {
                                CleanupFailedBuild(records);
                                Error($"放进 Addressables 失败：{addressProblem}；生成的预制体已删掉，不留半套");
                                return;
                            }
                        }
                        catch (Exception e)
                        {
                            // CreateOrMoveEntry/SetAddress/SaveAssets 中途抛异常也要走同一套清理。
                            CleanupFailedBuild(records);
                            Error($"放进 Addressables 失败：{e.Message}；生成的预制体已删掉，不留半套");
                            return;
                        }
                        records[_prefabPath] = hash + "|" + entryState;
                        recordError = SaveRecords(records);
                        if (recordError != null)
                        {
                            CleanupFailedBuild(records);
                            Error(recordError + "；生成的预制体已删掉，不留半套");
                            return;
                        }
                        GenerateKeys();
                    }
                    _result.PrefabPath = _prefabPath;
                }
                finally
                {
                    if (root != null) Object.DestroyImmediate(root);
                    EditorSceneManager.ClosePreviewScene(scene);
                }
            }

            /// <summary>放进分组、设 key 和 label、存盘；返回记进生成记录的分组和 label。失败时 problem 非 null。</summary>
            string AddToAddressables(out string problem)
            {
                problem = AddressablesProblemForTest?.Invoke();
                if (problem != null) return null;
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                if (settings == null)
                {
                    problem = "没有 Addressables 设置";
                    return null;
                }
                var group = FindGroupForTest != null ? FindGroupForTest(_group) : settings.FindGroup(_group);
                if (group == null)
                {
                    problem = $"找不到分组 {_group}（先在 Groups 窗口新建，再跑一次分组套用本地远程模板）";
                    return null;
                }
                string guid = AssetDatabase.AssetPathToGUID(_prefabPath);
                if (string.IsNullOrEmpty(guid))
                {
                    problem = $"{_prefabPath} 还没导入，拿不到 GUID";
                    return null;
                }
                var entry = settings.CreateOrMoveEntry(guid, group, false, false);
                if (entry == null)
                {
                    problem = $"CreateOrMoveEntry 没有返回条目（分组 {_group}）";
                    return null;
                }
                entry.SetAddress(_key, false);
                foreach (var label in entry.labels.ToList()) entry.SetLabel(label, false, false, false);
                foreach (var label in _spec.Preload) entry.SetLabel(label, true, false, false);
                settings.SetDirty(AddressableAssetSettings.ModificationEvent.EntryModified, entry, true, true);
                AssetDatabase.SaveAssets();
                return EntryState(entry.parentGroup.Name, entry.labels);
            }

            /// <summary>生成/放进 Addressables 中途失败：把这次生成的预制体和条目、记录删掉（失败不留下半套）。</summary>
            void CleanupFailedBuild(Dictionary<string, string> records)
            {
                try
                {
                    var settings = AddressableAssetSettingsDefaultObject.Settings;
                    string guid = AssetDatabase.AssetPathToGUID(_prefabPath);
                    if (settings != null && !string.IsNullOrEmpty(guid) && settings.FindAssetEntry(guid) != null)
                        settings.RemoveAssetEntry(guid);
                    if (File.Exists(_prefabPath) && !AssetDatabase.DeleteAsset(_prefabPath))
                        Debug.LogError($"[UiPrefabBuilder] 回滚时删不掉 {_prefabPath}，请人在 Unity 里删掉它");
                    if (records.Remove(_prefabPath))
                    {
                        string error = SaveRecords(records);
                        if (error != null) Debug.LogError($"[UiPrefabBuilder] {error}");
                    }
                    AssetDatabase.SaveAssets();
                }
                catch (Exception e)
                {
                    Debug.LogError($"[UiPrefabBuilder] 回滚失败：{e.Message}。请人在 Unity 里删掉 {_prefabPath} 和它的 Addressables 条目");
                }
            }

            void GenerateKeys()
            {
                AssetKeysGenerator.Generate(AddressableAssetSettingsDefaultObject.Settings);
                _result.Key = _key;
                _result.Notes.Add($"放进分组 {_group}，key {_key}，label {(_spec.Preload.Count > 0 ? string.Join("、", _spec.Preload) : "无（打开时才下载）")}；AssetKeys 重新生成了，等 Unity 编译完再用 AssetKeys.UI_{_spec.Name}");
            }

            /// <summary>
            /// 点暗底关闭：按设计分辨率摆一次，找出有一部分不在挡点击的范围里的图片和文字（比如伸出面板的丝带标题），点在那里会落到 Backdrop 上、关掉窗口，写进报告提醒。
            /// 根节点没有画布，临时按设计分辨率给大小，量完还原。
            /// </summary>
            void NoteOverhangs(RectTransform rootRect, RectTransform safeArea)
            {
                rootRect.sizeDelta = GameScreen.DesignSizeOf(ScreenFitSetup.ProjectMode);
                try
                {
                    var backdrop = safeArea.Find(BackdropName);
                    Rect RectOf(RectTransform t)
                    {
                        var corners = new Vector3[4];
                        t.GetWorldCorners(corners);
                        Vector2 a = safeArea.InverseTransformPoint(corners[0]), b = safeArea.InverseTransformPoint(corners[2]);
                        return Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
                    }
                    var graphics = safeArea.GetComponentsInChildren<Graphic>(true).Where(g => backdrop == null || !g.transform.IsChildOf(backdrop)).ToList();
                    var blocking = graphics.Where(g => g.raycastTarget).Select(g => RectOf(g.rectTransform)).ToList();
                    var safeRect = RectOf(safeArea);
                    // 第一层整个不挡点击的（查描述时已经提醒过）不再逐个报
                    Transform FirstLevel(Transform t)
                    {
                        while (t.parent != null && t.parent != safeArea) t = t.parent;
                        return t;
                    }
                    var unblockedFirstLevel = new HashSet<Transform>(graphics.Select(g => FirstLevel(g.transform))
                        .Where(f => !f.GetComponentsInChildren<Graphic>(true).Any(g => g.raycastTarget)));
                    foreach (var g in graphics.Where(g => !g.raycastTarget))
                    {
                        if (unblockedFirstLevel.Contains(FirstLevel(g.transform))) continue;
                        if (g is Image image && image.sprite == null && image.color.a <= 0f) continue;
                        var r = RectOf(g.rectTransform);
                        if (r.width <= 1f || r.height <= 1f || (r.width >= safeRect.width - 1f && r.height >= safeRect.height - 1f)) continue;
                        bool outside = false;
                        for (int i = 0; i <= 4 && !outside; i++)
                        for (int j = 0; j <= 4 && !outside; j++)
                        {
                            var p = new Vector2(Mathf.Lerp(r.xMin + 1f, r.xMax - 1f, i / 4f), Mathf.Lerp(r.yMin + 1f, r.yMax - 1f, j / 4f));
                            outside = !blocking.Any(b => b.Contains(p));
                        }
                        if (outside)
                            _result.Notes.Add($"提醒：{ScreenFitSetup.PathOf(g.transform)} 有一部分不在挡点击的范围里（比如伸出了面板），点在那里会关窗口；" +
                                              "要挡的话给它（图片）写 \"raycast\": true，或者挪进面板");
                    }
                }
                finally
                {
                    Stretch(rootRect);
                }
            }

            /// <param name="topLevel">SafeArea 下第一层：点暗底关闭时，这一层的图片默认挡点击（窗口本体）。</param>
            void BuildNode(UiLayoutNode node, Transform parent, bool topLevel = false)
            {
                GameObject go;
                switch (node.Type)
                {
                    case "list":
                        var list = UiRecycleListEditor.Build(parent, node.Direction == "horizontal" ? UiRecycleList.ScrollDirection.Horizontal : UiRecycleList.ScrollDirection.Vertical);
                        go = list.gameObject;
                        go.name = node.Name;
                        var template = list.Template;
                        if (node.Item.Type == "image") ApplyImage(template.GetComponent<Image>(), node.Item, false);
                        else Object.DestroyImmediate(template.GetComponent<Image>());
                        template.sizeDelta = new Vector2(node.Item.Size[0], node.Item.Size[1]);
                        if (node.Item.Children != null)
                            foreach (var child in node.Item.Children) BuildNode(child, template);
                        ApplyRect((RectTransform)go.transform, node, null);
                        if (node.Components != null) _pendingComponents.Add((go, node));
                        return;
                    case "text":
                        // 先关着加 TextMeshProUGUI、设好字体再打开：开着加的话 TMP 当场找默认字体（项目里没有 LiberationSans），每个文字打一串警告。
                        go = new GameObject(node.Name, typeof(RectTransform), typeof(CanvasRenderer));
                        go.SetActive(false);
                        go.AddComponent<TextMeshProUGUI>().font = _sheet.Font;
                        go.SetActive(true);
                        break;
                    case "empty":
                        go = new GameObject(node.Name, typeof(RectTransform));
                        break;
                    default:
                        go = new GameObject(node.Name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                        break;
                }
                go.transform.SetParent(parent, false);
                Sprite sprite = null;
                if (node.Type == "image" || node.Type == "button")
                    sprite = ApplyImage(go.GetComponent<Image>(), node, node.Type == "button", topLevel && _spec.CloseOnBackdrop && !CoversSafeArea(node));
                if (node.Type == "button")
                    SetupButton(go, go.GetComponent<Image>(), node.Sound ?? (node.Role == CloseRole ? CloseSound : UiButtonSound.DefaultSound));
                if (node.Type == "text") SetupText(go, node);
                var rect = (RectTransform)go.transform;
                ApplyRect(rect, node, sprite);
                // 药丸形按钮：上下两条边正好占满高度、两端是半圆（竖向拉伸的高度要到运行时才知道，查描述时要求写 ppum）
                if (sprite != null && go.TryGetComponent<Image>(out var image) && image.type == Image.Type.Sliced && node.Ppum == null && node.Sprite.StartsWith(ButtonsFolder)
                    && rect.anchorMin.y == rect.anchorMax.y)
                    image.pixelsPerUnitMultiplier = (sprite.border.y + sprite.border.w) * (100f / sprite.pixelsPerUnit) / Mathf.Max(1f, rect.sizeDelta.y);
                if (node.Children != null)
                    foreach (var child in node.Children) BuildNode(child, go.transform);
                if (node.Type == "button" && (node.GraySprite != null || node.GrayStyle != null)) SetupButtonLook(go, node);
                // 口子组件等整棵树建完再挂（字段能绑任何一个节点，包括后面才建的）
                if (node.Components != null) _pendingComponents.Add((go, node));
            }

            /// <param name="blocksByDefault">没写 raycast 时也挡点击（点暗底关闭的窗口本体，试点时发现：不挡的话点窗口里的空白处会落到 Backdrop 上关掉）。</param>
            Sprite ApplyImage(Image image, UiLayoutNode node, bool clickable, bool blocksByDefault = false)
            {
                Sprite sprite = string.IsNullOrEmpty(node.Sprite) ? null : LoadSprite(node.Sprite, out _, out _);
                image.sprite = sprite;
                bool hasBorder = sprite != null && sprite.border != Vector4.zero;
                image.type = node.ImageType == "sliced" || (node.ImageType == null && hasBorder) ? Image.Type.Sliced : Image.Type.Simple;
                image.preserveAspect = node.PreserveAspect;
                image.raycastTarget = clickable || (node.Raycast ?? blocksByDefault);
                if (node.Ppum != null) image.pixelsPerUnitMultiplier = node.Ppum.Value;
                if (node.Color != null && ColorUtility.TryParseHtmlString(node.Color, out var color)) image.color = color;
                else if (sprite == null) image.color = Color.clear;
                return sprite;
            }

            static void SetupButton(GameObject go, Graphic target, string sound)
            {
                var button = go.AddComponent<Button>();
                button.targetGraphic = target;
                button.transition = Selectable.Transition.ColorTint;
                var buttonSound = go.AddComponent<UiButtonSound>();
                var so = new SerializedObject(buttonSound);
                so.FindProperty("_sound").stringValue = sound == SilentSound ? "" : sound;
                so.ApplyModifiedPropertiesWithoutUndo();
            }

            /// <summary>按钮灰的样子：挂 UiButtonLook，配灰底图、灰样式和换样式的文字（按钮下第一个文字，子节点建完以后才找得到）。</summary>
            static void SetupButtonLook(GameObject go, UiLayoutNode node)
            {
                var look = go.AddComponent<UiButtonLook>();
                var so = new SerializedObject(look);
                if (node.GraySprite != null) so.FindProperty("_graySprite").objectReferenceValue = LoadSprite(node.GraySprite, out _, out _);
                so.FindProperty("_grayStyle").stringValue = node.GrayStyle ?? "";
                so.FindProperty("_label").objectReferenceValue = go.GetComponentInChildren<UiTextStyle>(true);
                so.ApplyModifiedPropertiesWithoutUndo();
            }

            void SetupText(GameObject go, UiLayoutNode node)
            {
                var text = go.GetComponent<TextMeshProUGUI>();
                var style = go.AddComponent<UiTextStyle>();
                var so = new SerializedObject(style);
                so.FindProperty("_sheet").objectReferenceValue = _sheet;
                so.FindProperty("_style").stringValue = node.Style;
                so.ApplyModifiedPropertiesWithoutUndo();
                style.Apply();

                float size = node.FontSize ?? 30f;
                text.fontSize = size;
                if (node.AutoSize is JArray range)
                {
                    text.enableAutoSizing = true;
                    text.fontSizeMin = range[0].Value<float>();
                    text.fontSizeMax = range[1].Value<float>();
                }
                else if (node.AutoSize != null && node.AutoSize.Type == JTokenType.Boolean && !node.AutoSize.Value<bool>()) text.enableAutoSizing = false;
                else
                {
                    text.enableAutoSizing = true;
                    text.fontSizeMin = Mathf.Round(size * AutoSizeMinRatio);
                    text.fontSizeMax = size;
                }
                text.alignment = Aligns[node.Align ?? "center"];
                text.enableWordWrapping = node.Wrap;
                text.overflowMode = Overflows[node.Overflow ?? "overflow"];
                text.raycastTarget = false;

                var keys = node.Key != null ? new List<string> { node.Key } : node.Keys ?? new List<string>();
                text.text = node.Sample ?? (keys.Count > 0 ? TextTableCache.Preview(keys[0]) : "");
                if (keys.Count == 0) return;
                var localized = go.AddComponent<UiLocalizedText>();
                var lso = new SerializedObject(localized);
                lso.FindProperty("_source").enumValueIndex = node.Key != null ? (int)UiLocalizedText.Source.Key : (int)UiLocalizedText.Source.Code;
                if (node.Key != null) lso.FindProperty("_key").FindPropertyRelative("_key").stringValue = node.Key;
                else
                {
                    var possible = lso.FindProperty("_possibleKeys");
                    possible.arraySize = keys.Count;
                    for (int i = 0; i < keys.Count; i++) possible.GetArrayElementAtIndex(i).FindPropertyRelative("_key").stringValue = keys[i];
                }
                lso.ApplyModifiedPropertiesWithoutUndo();
            }

            static void ApplyRect(RectTransform rect, UiLayoutNode node, Sprite sprite)
            {
                TryAnchor(node.Anchor, out var min, out var max);
                rect.anchorMin = min;
                rect.anchorMax = max;
                rect.pivot = node.Pivot != null
                    ? new Vector2(node.Pivot[0], node.Pivot[1])
                    : new Vector2(min.x == max.x ? min.x : 0.5f, min.y == max.y ? min.y : 0.5f);
                rect.anchoredPosition = node.Pos != null ? new Vector2(node.Pos[0], node.Pos[1]) : Vector2.zero;
                // 不写 size：拉伸的方向和锚点框一样大，没拉伸的方向用切图在那个方向的原大小（没有切图的查描述时已经要求写 size）
                var native = sprite != null ? NativeSize(sprite) : Vector2.zero;
                rect.sizeDelta = node.Size != null
                    ? new Vector2(node.Size[0], node.Size[1])
                    : new Vector2(min.x != max.x ? 0f : native.x, min.y != max.y ? 0f : native.y);
            }

            void ApplyComponents(GameObject go, UiLayoutNode node)
            {
                if (node.Components == null) return;
                foreach (var spec in node.Components)
                {
                    var type = FindType(spec.Type, typeof(Component));
                    // 不能写 ??：编辑器里 GetComponent 找不到引擎内置的组件时返回"假的 null"（C# 里不是 null），?? 不会去加
                    var component = go.GetComponent(type);
                    if (component == null) component = go.AddComponent(type);
                    if (component == null)
                    {
                        Error($"{ScreenFitSetup.PathOf(go.transform)}：加不上组件 {type.Name}（和节点上已有的组件冲突，比如一个节点只能有一个图形组件）");
                        continue;
                    }
                    if (spec.Fields == null) continue;
                    var so = new SerializedObject(component);
                    foreach (var pair in spec.Fields)
                    {
                        var property = so.FindProperty(pair.Key);
                        string problem = property == null ? "没有这个序列化字段" : SetValue(property, pair.Value, go.transform.root);
                        if (problem != null) Error($"{ScreenFitSetup.PathOf(go.transform)} 的 {type.Name}.{pair.Key}：{problem}");
                    }
                    so.ApplyModifiedPropertiesWithoutUndo();
                }
            }

            string SetValue(SerializedProperty property, JToken value, Transform root)
            {
                if (value == null || value.Type == JTokenType.Null) return "值不能是 null";
                try
                {
                    return SetValueUnchecked(property, value, root);
                }
                catch (Exception e) when (e is FormatException || e is InvalidCastException || e is ArgumentException || e is OverflowException)
                {
                    return $"值 {value.ToString(Formatting.None)} 的类型不对（字段是 {property.propertyType}）";
                }
            }

            string SetValueUnchecked(SerializedProperty property, JToken value, Transform root)
            {
                switch (property.propertyType)
                {
                    case SerializedPropertyType.Integer: property.intValue = value.Value<int>(); return null;
                    case SerializedPropertyType.Float: property.floatValue = value.Value<float>(); return null;
                    case SerializedPropertyType.Boolean: property.boolValue = value.Value<bool>(); return null;
                    case SerializedPropertyType.String: property.stringValue = value.Value<string>(); return null;
                    case SerializedPropertyType.Enum:
                        int index = Array.IndexOf(property.enumNames, value.Value<string>());
                        if (index < 0) return $"枚举没有 {value}（有：{string.Join("、", property.enumNames)}）";
                        property.enumValueIndex = index;
                        return null;
                    case SerializedPropertyType.Color:
                        if (!ColorUtility.TryParseHtmlString(value.Value<string>(), out var color)) return "颜色写 #RRGGBB 或 #RRGGBBAA";
                        property.colorValue = color;
                        return null;
                    case SerializedPropertyType.Vector2:
                        if (!(value is JArray v) || v.Count != 2) return "写 [x, y]";
                        property.vector2Value = new Vector2(v[0].Value<float>(), v[1].Value<float>());
                        return null;
                    case SerializedPropertyType.ObjectReference:
                        if (value.Type != JTokenType.String) return "要写节点路径或 \"asset:资源路径\"";
                        var target = value.Value<string>();
                        // 字段类型对不上的对象赋不进去（还是 null），所以把候选挨个试：资源试文件里的每一个（PNG 的主资源是 Texture2D、Sprite 是子资源），节点试 GameObject 和它的组件
                        IEnumerable<Object> candidates;
                        if (target.StartsWith(AssetPrefix)) candidates = AssetDatabase.LoadAllAssetsAtPath(target.Substring(AssetPrefix.Length));
                        else
                        {
                            var node = target == "" ? root : root.Find(SafeAreaNodeName)?.Find(target);
                            candidates = node == null ? Array.Empty<Object>() : new Object[] { node.gameObject }.Concat(node.GetComponents<Component>());
                        }
                        bool any = false;
                        foreach (var candidate in candidates)
                        {
                            any = true;
                            property.objectReferenceValue = candidate;
                            if (property.objectReferenceValue != null) return null;
                        }
                        return any ? $"{target} 的类型对不上" : $"找不到 {target}";
                    default:
                        return $"这种字段（{property.propertyType}）口子里不支持";
                }
            }

            void BindFields(UiPanel panel, Transform root, Transform safeArea)
            {
                if (_spec.Fields == null) return;
                var so = new SerializedObject(panel);
                var fields = ReferenceFields(_panelType).ToDictionary(f => f.Name);
                foreach (var pair in _spec.Fields)
                {
                    var field = fields[pair.Key];
                    var elementType = ElementType(field.FieldType);
                    var targets = Targets(pair.Value, out bool isArray);
                    var property = so.FindProperty(pair.Key);
                    if (property == null)
                    {
                        Error($"fields \"{pair.Key}\"：Unity 不序列化这个字段");
                        continue;
                    }
                    if (isArray) property.arraySize = targets.Count;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        var value = Resolve(targets[i], elementType, root, safeArea, out string problem);
                        if (problem != null)
                        {
                            Error($"fields \"{pair.Key}\"：{problem}");
                            continue;
                        }
                        (isArray ? property.GetArrayElementAtIndex(i) : property).objectReferenceValue = value;
                    }
                }
                so.ApplyModifiedPropertiesWithoutUndo();
            }

            static Object Resolve(string target, Type type, Transform root, Transform safeArea, out string problem)
            {
                problem = null;
                if (target.StartsWith(AssetPrefix)) return AssetDatabase.LoadAssetAtPath(target.Substring(AssetPrefix.Length), type);
                var node = target == "" ? root : safeArea.Find(target);
                if (node == null)
                {
                    problem = $"没有节点 {target}";
                    return null;
                }
                if (type == typeof(GameObject)) return node.gameObject;
                if (typeof(Component).IsAssignableFrom(type))
                {
                    var component = node.GetComponent(type);
                    if (component == null) problem = $"{(target == "" ? "根节点" : "节点 " + target + " ")}上没有 {type.Name}";
                    return component;
                }
                problem = $"{type.Name} 类型的字段只能绑资源（asset:路径）";
                return null;
            }
        }

        // ---- 小工具 ----

        static readonly Dictionary<string, TextAlignmentOptions> Aligns = new Dictionary<string, TextAlignmentOptions>
        {
            ["center"] = TextAlignmentOptions.Center, ["left"] = TextAlignmentOptions.Left, ["right"] = TextAlignmentOptions.Right,
            ["top"] = TextAlignmentOptions.Top, ["bottom"] = TextAlignmentOptions.Bottom,
            ["top-left"] = TextAlignmentOptions.TopLeft, ["top-right"] = TextAlignmentOptions.TopRight,
            ["bottom-left"] = TextAlignmentOptions.BottomLeft, ["bottom-right"] = TextAlignmentOptions.BottomRight,
        };

        static readonly Dictionary<string, TextOverflowModes> Overflows = new Dictionary<string, TextOverflowModes>
        {
            ["overflow"] = TextOverflowModes.Overflow, ["truncate"] = TextOverflowModes.Truncate, ["ellipsis"] = TextOverflowModes.Ellipsis,
        };

        static readonly Dictionary<string, Vector4> AnchorPresets = new Dictionary<string, Vector4>
        {
            ["center"] = new Vector4(0.5f, 0.5f, 0.5f, 0.5f), ["top"] = new Vector4(0.5f, 1f, 0.5f, 1f), ["bottom"] = new Vector4(0.5f, 0f, 0.5f, 0f),
            ["left"] = new Vector4(0f, 0.5f, 0f, 0.5f), ["right"] = new Vector4(1f, 0.5f, 1f, 0.5f),
            ["top-left"] = new Vector4(0f, 1f, 0f, 1f), ["top-right"] = new Vector4(1f, 1f, 1f, 1f),
            ["bottom-left"] = new Vector4(0f, 0f, 0f, 0f), ["bottom-right"] = new Vector4(1f, 0f, 1f, 0f),
            ["stretch"] = new Vector4(0f, 0f, 1f, 1f), ["top-stretch"] = new Vector4(0f, 1f, 1f, 1f), ["bottom-stretch"] = new Vector4(0f, 0f, 1f, 0f),
            ["middle-stretch"] = new Vector4(0f, 0.5f, 1f, 0.5f), ["left-stretch"] = new Vector4(0f, 0f, 0f, 1f),
            ["right-stretch"] = new Vector4(1f, 0f, 1f, 1f), ["center-stretch"] = new Vector4(0.5f, 0f, 0.5f, 1f),
        };

        static bool TryAnchor(JToken anchor, out Vector2 min, out Vector2 max)
        {
            Vector4 v;
            if (anchor == null || anchor.Type == JTokenType.Null) v = AnchorPresets["center"];
            else if (anchor.Type == JTokenType.String && AnchorPresets.TryGetValue(anchor.Value<string>(), out v)) { }
            else if (anchor is JArray a && a.Count == 4 && a.All(t => t.Type == JTokenType.Integer || t.Type == JTokenType.Float))
                v = new Vector4(a[0].Value<float>(), a[1].Value<float>(), a[2].Value<float>(), a[3].Value<float>());
            else
            {
                min = max = new Vector2(0.5f, 0.5f);
                return false;
            }
            min = new Vector2(v.x, v.y);
            max = new Vector2(v.z, v.w);
            return true;
        }

        static bool IsStretch(UiLayoutNode node) => TryAnchor(node.Anchor, out var min, out var max) && (min.x != max.x || min.y != max.y);

        static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        static Sprite LoadSprite(string name, out string path, out string problem)
        {
            problem = null;
            // 切图名默认拼 Assets/Textures/UI/；测试夹具可以直接写 asset: 前缀或完整 Assets/... 路径
            if (name != null && name.StartsWith(AssetPrefix)) path = name.Substring(AssetPrefix.Length);
            else if (name != null && name.StartsWith("Assets/", StringComparison.Ordinal)) path = name;
            else path = AssetConventions.UiTexturesFolder + name + ".png";
            if (!File.Exists(path))
            {
                problem = $"切图 {path} 不存在";
                return null;
            }
            var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(path);
            if (sprite == null) problem = $"{path} 没导入成 Sprite（Texture Type 改成 Sprite，docs/modules/ui-system.md 第 5 节）";
            return sprite;
        }

        /// <summary>切图的原大小（画布的参考 pixels per unit 是 100）。</summary>
        static Vector2 NativeSize(Sprite sprite) => sprite.rect.size * (100f / sprite.pixelsPerUnit);

        static IEnumerable<FieldInfo> ReferenceFields(Type type)
        {
            for (var t = type; t != null && t != typeof(UiPanel) && t != typeof(MonoBehaviour); t = t.BaseType)
                foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!field.IsNotSerialized && (field.IsPublic || field.GetCustomAttribute<SerializeField>() != null) &&
                        typeof(Object).IsAssignableFrom(ElementType(field.FieldType)))
                        yield return field;
        }

        /// <summary>按名字找 Unity 会序列化的字段（公开的、或标了 SerializeField 的，含父类的私有字段）；引擎内置组件的字段反射找不到，返回 null。</summary>
        static FieldInfo SerializedFieldOf(Type type, string name)
        {
            for (var t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(Component); t = t.BaseType)
            {
                var field = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null && !field.IsNotSerialized && (field.IsPublic || field.GetCustomAttribute<SerializeField>() != null)) return field;
            }
            return null;
        }

        static bool IsCollection(Type type) => type.IsArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>));

        static Type ElementType(Type type) => type.IsArray ? type.GetElementType() : IsCollection(type) ? type.GetGenericArguments()[0] : type;

        static List<string> Targets(JToken value, out bool isArray)
        {
            isArray = value is JArray;
            if (value.Type == JTokenType.String) return new List<string> { value.Value<string>() };
            if (value is JArray array && array.All(t => t.Type == JTokenType.String)) return array.Select(t => t.Value<string>()).ToList();
            return null;
        }

        static Type FindType(string name, Type baseType)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var matches = TypeCache.GetTypesDerivedFrom(baseType).Where(t => !t.IsAbstract && (t.FullName == name || t.Name == name)).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        static string Join(string parent, string name) => parent == "" ? name : parent + "/" + name;

        static string Where(string path) => path == "" ? "nodes" : path;
    }
}
