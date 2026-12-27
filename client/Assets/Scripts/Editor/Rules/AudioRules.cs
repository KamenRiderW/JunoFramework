using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using JunoFramework.Game.Audio;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 声音规矩：构建前检查声音文件、音效表和引用的声音名字，以及有没有绕过 GameAudio 的声音组件。
    /// docs/modules/audio.md。Addressables 完整构建和热更构建前（出包也经过它）、正式包内容检查都会跑，
    /// 也可以用菜单 JunoFramework/检查/声音规矩。正反例：菜单 JunoFramework/自检工具/正反例：声音规矩（AudioRulesCheckTest）。
    /// 1. 声音文件都在 Assets/Audio/Sfx/Short/、Sfx/Long/、Ambience/、Music/ 下，导入设置按 AssetConventions.AudioFormats，
    ///   Sfx/Short/ 里的不超过 5 秒、Sfx/Long/ 里的超过 5 秒（AudioImportRules.Problem）。
    /// 2. 场景、预制体（Assets 下全部）里没有 AudioListener、AudioSource：唯一的 AudioListener 和所有声音源在 GameAudio 的常驻物体上，
    ///    绕过它的声音不受音量设置管（按文件内容查，不用打开场景）。
    /// 3. 音效表：每一条的设置对（SoundTable.EntryProblem，含玩法音效的距离）；名字在所有表里不重复；声音文件按类别在对的文件夹下
    ///    （界面音效、玩法音效 → Sfx/Short/、Sfx/Long/（单声道），环境声 → Ambience/，音乐 → Music/；ClipFolderProblem）。
    /// 4. 引用的声音名字（Assets/Prefabs、Assets/Scenes 下组件里标了 [SoundName] 的字段，比如按钮音效、场景音乐）在音效表里、类别对；空 = 不出声，不查。
    /// 提醒（不算问题、不影响出包）：正式内容的游戏界面里 Button / Toggle 没挂 UiButtonSound（不出声的按钮挂上后选"(不出声)"）。
    /// </summary>
    public static class AudioRules
    {
        static readonly Regex AudioComponentHeader = new Regex(@"^(AudioListener|AudioSource):\s*$", RegexOptions.Multiline);

        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log("[AudioRules] " + report);
            else Debug.LogError("[AudioRules] " + problem);
        }

        /// <summary>
        /// 检查整个项目。没问题返回 true；有问题时 problem 列出每一处。场景要先保存、不能在 Play（规则 4 和提醒要打开场景）。
        /// 提醒当场打一条警告，并写进 report（出包时 Console 会被清，构建完成的日志里还看得到）。
        /// </summary>
        public static bool Check(out string problem, out string report)
        {
            report = null;
            if (!UiLayoutRules.CanOpenScenes(out string reason))
            {
                problem = "声音规矩检查没跑成：" + reason;
                return false;
            }
            var problems = new List<string>();
            var clips = AudioImportRules.AllClipPaths().Where(p => !AssetConventions.IsAudioBenchFile(p)).ToList(); // 测量资源不查
            foreach (string path in clips)
            {
                string issue = AudioImportRules.Problem(path);
                if (issue != null) problems.Add($"{path}：{issue}（菜单 {JunoFrameworkTools.MenuOrganizeAudio} 能改好设置）");
            }
            int files = 0;
            foreach (string path in SceneAndPrefabFiles())
            {
                files++;
                problems.AddRange(AudioComponentsIn(path, File.ReadAllText(path)));
            }
            var tables = SoundTables.All();
            problems.AddRange(TableProblems(tables.Select(t => (AssetDatabase.GetAssetPath(t), t))));

            var warnings = new List<string>();
            int references = 0, buttons = 0;
            UiLayoutRules.ForEachRoot((root, path) =>
            {
                foreach (var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (behaviour == null || UiLayoutRules.IsInstancePart(behaviour.gameObject)) continue;
                    foreach (var (field, kinds, value) in SoundNameFields(behaviour))
                    {
                        references++;
                        string issue = NameProblem(value, kinds, tables);
                        if (issue != null) problems.Add($"{path} › {ScreenFitSetup.PathOf(behaviour.transform)} › {behaviour.GetType().Name}.{field}：{issue}");
                    }
                }
                if (UiLayoutRules.IsTestPath(path)) return;
                foreach (var selectable in root.GetComponentsInChildren<Selectable>(true))
                {
                    if (!(selectable is Button || selectable is Toggle) || UiLayoutRules.IsInstancePart(selectable.gameObject)) continue;
                    if (!UiLayoutRules.IsInGameUi(selectable)) continue;
                    buttons++;
                    string reminder = ButtonSoundReminder(selectable);
                    if (reminder != null) warnings.Add($"{path} › {ScreenFitSetup.PathOf(selectable.transform)}：{reminder}");
                }
            });

            problem = problems.Count == 0 ? null : RuleHelpers.ProblemList("声音规矩", "docs/modules/audio.md", problems);
            report = $"声音规矩检查通过（{clips.Count} 个声音文件、{files} 个场景和预制体、{tables.Count} 张音效表、{references} 处声音名字的引用、{buttons} 个游戏界面的按钮）";
            if (warnings.Count > 0)
            {
                string text = $"声音规矩有 {warnings.Count} 条提醒（不影响出包）：\n- " + string.Join("\n- ", warnings);
                Debug.LogWarning("[AudioRules] " + text);
                report += "。" + text;
            }
            return problems.Count == 0;
        }

        /// <summary>提醒：游戏界面的按钮没挂 UiButtonSound（没有时返回 null）。</summary>
        public static string ButtonSoundReminder(Selectable selectable) =>
            selectable.TryGetComponent<UiButtonSound>(out _) ? null
                : $"{(selectable is Toggle ? "Toggle" : "按钮")}没挂按钮音效 UiButtonSound（菜单 {JunoFrameworkTools.MenuOrganizeButtonSounds} 能补上；有意不出声的挂上后选\"{SoundNameDrawer.SilentLabel}\"）";

        /// <summary>规则 2：一个场景 / 预制体文件里的 AudioListener、AudioSource（按 YAML 的类型行找）。</summary>
        public static IEnumerable<string> AudioComponentsIn(string path, string text)
        {
            if (SourceManifests.ExemptsAudioComponents(path)) yield break; // source-manifest 的 audio-components 豁免：只对声明的根内生效
            foreach (Match m in AudioComponentHeader.Matches(text))
                yield return $"{path}：有 {m.Groups[1].Value}（场景、预制体里不放声音组件：AudioListener 只有 GameAudio 的那一个，声音用 GameAudio.Play / PlayMusic 和音效表）";
        }

        /// <summary>规则 3：音效表的问题（表的路径、表）。</summary>
        public static List<string> TableProblems(IEnumerable<(string Path, SoundTable Table)> tables)
        {
            var problems = new List<string>();
            var owners = new Dictionary<string, string>();
            foreach (var (path, table) in tables)
            {
                foreach (var entry in table.Entries)
                {
                    string issue = SoundTable.EntryProblem(entry);
                    if (issue != null)
                    {
                        problems.Add($"{path}：{issue}");
                        continue;
                    }
                    if (owners.TryGetValue(entry.Name, out string other)) problems.Add($"{path}：名字 '{entry.Name}' 和 {other} 里的重复（所有表里的名字不能重复）");
                    else owners[entry.Name] = path;
                    foreach (var clip in entry.Clips)
                    {
                        string clipPath = AssetDatabase.GetAssetPath(clip);
                        if (string.IsNullOrEmpty(clipPath)) continue;
                        string folderIssue = ClipFolderProblem(entry.Kind, clipPath);
                        if (folderIssue != null) problems.Add($"{path}：'{entry.Name}' 的{folderIssue}");
                    }
                }
            }
            return problems;
        }

        /// <summary>
        /// 规则 3：这一类声音的文件放在这里对不对（没问题返回 null）。界面音效、玩法音效 → Sfx/Short/、Sfx/Long/（单声道：玩法音效是 3D 的，
        /// 只能用单声道）；环境声 → Ambience/（保留立体声）；音乐 → Music。导入设置按文件夹套用，所以类别对上文件夹，设置也就对了。
        /// </summary>
        public static string ClipFolderProblem(SoundKind kind, string clipPath)
        {
            var manifest = SourceManifests.ForAsset(clipPath);
            string[] folders = manifest == null ? NormalAudioFolders(kind)
                : manifest.AudioFolders.Where(f => FolderMatchesKind(kind, f)).Select(f => manifest.Root + "/" + f + "/").ToArray();
            if (folders.Any(f => clipPath.StartsWith(f, StringComparison.Ordinal))) return null;
            if (folders.Length == 0)
                return $"声音文件 {clipPath} 是{KindName(kind)}，但它的 source-manifest 没声明对应的音频文件夹（{string.Join("、", SourceManifests.AllowedAudioFolders)}）";
            string why = kind == SoundKind.Sfx ? "（玩法音效是 3D 的，只能用单声道文件）" : kind == SoundKind.Ui ? "（界面音效是短的单声道文件）" : "";
            return $"声音文件 {clipPath} 是{KindName(kind)}，要在 {string.Join(" 或 ", folders)} 下{why}（导入设置按文件夹套用）";
        }

        static string[] NormalAudioFolders(SoundKind kind)
        {
            switch (kind)
            {
                case SoundKind.Music: return new[] { AssetConventions.MusicFolder };
                case SoundKind.Ambience: return new[] { AssetConventions.AmbienceFolder };
                default: return new[] { AssetConventions.SfxShortFolder, AssetConventions.SfxLongFolder };
            }
        }

        static bool FolderMatchesKind(SoundKind kind, string folder)
        {
            switch (kind)
            {
                case SoundKind.Music: return folder.EndsWith("Music", StringComparison.Ordinal);
                case SoundKind.Ambience: return folder.EndsWith("Ambience", StringComparison.Ordinal);
                default:
                    return folder.EndsWith("Sfx/Short", StringComparison.Ordinal) ||
                           folder.EndsWith("Sfx/Long", StringComparison.Ordinal);
            }
        }

        /// <summary>规则 4：一个声音名字在这些表里的问题（空 = 不出声，没问题）。kinds 是字段要求的类别（空 = 不限）。</summary>
        public static string NameProblem(string soundName, IReadOnlyList<SoundKind> kinds, IEnumerable<SoundTable> tables)
        {
            if (string.IsNullOrEmpty(soundName)) return null;
            foreach (var table in tables)
            {
                var entry = table.Find(soundName);
                if (entry == null) continue;
                return SoundNameAttribute.Allows(kinds, entry.Kind) ? null : $"'{soundName}' 是{KindName(entry.Kind)}，这里要{string.Join("或", kinds.Select(KindName))}";
            }
            return $"声音 '{soundName}' 不在任何音效表里（名字填错了？不出声要选\"{SoundNameDrawer.SilentLabel}\"）";
        }

        /// <summary>规则 4（只要一类的写法）。</summary>
        public static string NameProblem(string soundName, SoundKind kind, IEnumerable<SoundTable> tables) => NameProblem(soundName, new[] { kind }, tables);

        /// <summary>组件上标了 [SoundName] 的字段（含基类的私有字段）：字段名、要求的类别（空 = 不限）、值。</summary>
        public static IEnumerable<(string Field, IReadOnlyList<SoundKind> Kinds, string Value)> SoundNameFields(object component)
        {
            for (var type = component.GetType(); type != null && type != typeof(MonoBehaviour); type = type.BaseType)
            {
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType != typeof(string)) continue;
                    var attribute = field.GetCustomAttribute<SoundNameAttribute>();
                    if (attribute != null) yield return (field.Name, attribute.Kinds, (string)field.GetValue(component));
                }
            }
        }

        static string KindName(SoundKind kind)
        {
            switch (kind)
            {
                case SoundKind.Music: return "音乐";
                case SoundKind.Ui: return "界面音效";
                case SoundKind.Ambience: return "环境声";
                default: return "玩法音效";
            }
        }

        static IEnumerable<string> SceneAndPrefabFiles() =>
            AssetDatabase.FindAssets("t:Scene t:Prefab", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(".unity", StringComparison.Ordinal) || p.EndsWith(".prefab", StringComparison.Ordinal)).Distinct().OrderBy(p => p);
    }
}
