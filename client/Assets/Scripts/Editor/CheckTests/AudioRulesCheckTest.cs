using System;
using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game.Audio;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：声音规矩、声音导入设置的自动套用和按钮音效的自动挂上，各用写对、写错的例子看认不认得出。
    /// 查的是 AudioRules、AudioImportRules、ButtonSoundSetup；菜单 JunoFramework/自检工具/正反例：声音规矩，
    /// 结果看 [AudioRulesCheckTest] 日志（最后一行是 PASS / FAIL 数）。音效表、声音、物体都建在内存里（不存盘），最后一例检查整个项目。
    /// 代码规矩第 6 条的正反例在 CodeRulesCheckTest 里。
    /// </summary>
    public static class AudioRulesCheckTest
    {
        const string Tag = "[AudioRulesCheckTest]";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            var temporary = new List<Object>();
            try
            {
                Formats();
                SceneFileComponents();
                Tables(temporary);
                Names(temporary);
                Buttons(temporary);
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }
            finally
            {
                foreach (var o in temporary)
                    if (o != null) Object.DestroyImmediate(o);
            }

            bool projectOk = AudioRules.Check(out string problem, out string report);
            Check(projectOk, projectOk ? "整个项目：" + report : "整个项目：" + problem);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // ---- 规则 1：导入设置按文件夹、按时长分文件夹----
        static void Formats()
        {
            var sfx = AssetConventions.AudioFormatFor("Assets/Audio/Sfx/Short/UiClick.ogg");
            Check(sfx.HasValue && sfx.Value.ForceToMono && sfx.Value.LoadType == AudioClipLoadType.DecompressOnLoad && sfx.Value.Compression == AudioCompressionFormat.Vorbis
                  && Mathf.Approximately(sfx.Value.Quality, 0.7f),
                "导入设置 / Sfx/Short/ 下：单声道、加载时解压、Vorbis 70");
            var longSfx = AssetConventions.AudioFormatFor("Assets/Audio/Sfx/Long/Voice.ogg");
            Check(longSfx.HasValue && longSfx.Value.ForceToMono && longSfx.Value.LoadType == AudioClipLoadType.CompressedInMemory && longSfx.Value.LoadInBackground
                  && Mathf.Approximately(longSfx.Value.Quality, 0.5f),
                "导入设置 / Sfx/Long/ 下：单声道、压缩放内存、后台加载、Vorbis 50");
            var ambience = AssetConventions.AudioFormatFor("Assets/Audio/Ambience/Forest.ogg");
            Check(ambience.HasValue && !ambience.Value.ForceToMono && ambience.Value.LoadType == AudioClipLoadType.CompressedInMemory && ambience.Value.LoadInBackground,
                "导入设置 / Ambience/ 下：保留声道、压缩放内存、后台加载");
            var music = AssetConventions.AudioFormatFor("Assets/Audio/Music/MenuTheme.wav");
            Check(music.HasValue && !music.Value.ForceToMono && music.Value.LoadType == AudioClipLoadType.CompressedInMemory && music.Value.LoadInBackground,
                "导入设置 / Music/ 下：保留声道、压缩放内存（不用 WebGL 不支持的流式）、后台加载");
            Check(AssetConventions.AudioFormatFor("Assets/Sounds/Click.ogg") == null && AssetConventions.AudioFormatFor("Assets/Audio/Click.ogg") == null
                  && AssetConventions.AudioFormatFor("Assets/Audio/Sfx/Click.ogg") == null,
                "导入设置 / 不在这几个文件夹下的（含直接放在 Sfx/ 下的）没有规矩可套（检查会报\"位置不对\"）");
            Check(AudioImportRules.Problem("Assets/Audio/Click.ogg")?.Contains("不在") == true && AudioImportRules.Problem("Assets/Audio/Sfx/Click.ogg")?.Contains("不在") == true,
                "导入设置 / 位置不对的报出来");

            // Ambisonic：Apply 会关掉，Problem 要查同一组。只改内存里的导入器，测完还原，不存盘。
            const string clipPath = "Assets/Audio/Sfx/Short/UiClick.ogg";
            var importer = AssetImporter.GetAtPath(clipPath) as AudioImporter;
            if (importer == null)
            {
                Check(false, $"导入设置 / 正反例要用的声音文件不在：{clipPath}");
            }
            else
            {
                string before = AudioImportRules.Problem(clipPath);
                Check(before == null, $"导入设置 / 设置对的声音文件不报问题：{before}");
                bool ambisonic = importer.ambisonic;
                try
                {
                    importer.ambisonic = true;
                    string problem = AudioImportRules.Problem(clipPath);
                    Check(problem != null && problem.Contains("Ambisonic"), $"导入设置 / 勾了 Ambisonic 报出来：{problem}");
                }
                finally
                {
                    importer.ambisonic = ambisonic;
                }
                Check(AudioImportRules.Problem(clipPath) == null, "导入设置 / 还原 Ambisonic 以后又不报了");
            }

            const string shortPath = "Assets/Audio/Sfx/Short/A.ogg", longPath = "Assets/Audio/Sfx/Long/B.ogg";
            Check(AssetConventions.AudioDurationProblem(shortPath, 5f) == null && AssetConventions.AudioDurationProblem(shortPath, 0.1f) == null,
                "时长 / Sfx/Short/ 里 5 秒以内的合格（正好 5 秒算短）");
            Check(AssetConventions.AudioDurationProblem(shortPath, 5.01f)?.Contains(AssetConventions.SfxLongFolder) == true,
                "时长 / Sfx/Short/ 里超过 5 秒的拦下，说要挪去 Sfx/Long/");
            Check(AssetConventions.AudioDurationProblem(longPath, 5.01f) == null && AssetConventions.AudioDurationProblem(longPath, 74f) == null,
                "时长 / Sfx/Long/ 里超过 5 秒的合格");
            Check(AssetConventions.AudioDurationProblem(longPath, 5f)?.Contains(AssetConventions.SfxShortFolder) == true,
                "时长 / Sfx/Long/ 里 5 秒以内的拦下，说要挪去 Sfx/Short/");
            Check(AssetConventions.AudioDurationProblem("Assets/Audio/Ambience/F.ogg", 45f) == null && AssetConventions.AudioDurationProblem("Assets/Audio/Music/M.wav", 2f) == null,
                "时长 / Ambience/、Music/ 不按时长分");
        }

        // ---- 规则 2：场景、预制体里的声音组件 ----
        static void SceneFileComponents()
        {
            const string listener = "--- !u!81 &123\nAudioListener:\n  m_ObjectHideFlags: 0\n  m_Enabled: 1\n";
            const string source = "--- !u!82 &456\nAudioSource:\n  m_ObjectHideFlags: 0\n  OutputAudioMixerGroup: {fileID: 0}\n";
            const string field = "--- !u!114 &789\nMonoBehaviour:\n  m_Script: {fileID: 11500000}\n  _audioSource: {fileID: 0}\n  AudioSource: 3\n";
            Check(AudioRules.AudioComponentsIn("a.unity", listener).Count() == 1, "声音组件 / 场景里的 AudioListener 拦下");
            Check(AudioRules.AudioComponentsIn("a.prefab", source + listener).Count() == 2, "声音组件 / 预制体里的 AudioSource 和 AudioListener 都拦下");
            Check(!AudioRules.AudioComponentsIn("a.prefab", field).Any(), "声音组件 / 字段名里带 AudioSource 的不算（只认组件的类型行）");
        }

        // ---- 规则 3：音效表 ----
        static void Tables(List<Object> temporary)
        {
            var clip = Clip(temporary);
            Check(SoundTable.EntryProblem(Entry("UiClick", SoundKind.Ui, clip)) == null, "音效表 / 合格的一条");
            Check(SoundTable.EntryProblem(Entry("uiClick", SoundKind.Ui, clip)) != null, "音效表 / 名字小写开头拦下");
            Check(SoundTable.EntryProblem(Entry("Ui_Click", SoundKind.Ui, clip)) != null, "音效表 / 名字有下划线拦下");
            Check(SoundTable.EntryProblem(Entry("UiClick", SoundKind.Ui)) != null, "音效表 / 没有声音文件拦下");
            Check(SoundTable.EntryProblem(Entry("UiClick", SoundKind.Ui, clip, null)) != null, "音效表 / 有空的声音文件拦下");
            var badPitch = Entry("UiClick", SoundKind.Ui, clip);
            badPitch.Pitch = new Vector2(1.2f, 0.9f);
            Check(SoundTable.EntryProblem(badPitch) != null, "音效表 / 音高范围最小比最大大拦下");

            var a = Table(temporary, "A", Entry("UiClick", SoundKind.Ui, clip), Entry("Shoot", SoundKind.Sfx, clip));
            var b = Table(temporary, "B", Entry("Hit", SoundKind.Sfx, clip));
            var dup = Table(temporary, "Dup", Entry("Shoot", SoundKind.Sfx, clip));
            Check(AudioRules.TableProblems(new[] { ("a.asset", a), ("b.asset", b) }).Count == 0, "音效表 / 两张表名字不重复：通过");
            var dupProblems = AudioRules.TableProblems(new[] { ("a.asset", a), ("dup.asset", dup) });
            Check(dupProblems.Count == 1 && dupProblems[0].Contains("Shoot"), "音效表 / 两张表里名字重复拦下");

            // 玩法音效（3D）的距离
            var near = Entry("Shoot", SoundKind.Sfx, clip);
            near.MinDistance = 0f;
            Check(SoundTable.EntryProblem(near) != null, "音效表 / 玩法音效的最近距离是 0 拦下");
            var far = Entry("Shoot", SoundKind.Sfx, clip);
            far.MinDistance = 5f;
            far.MaxDistance = 5f;
            Check(SoundTable.EntryProblem(far) != null, "音效表 / 玩法音效的最远距离不比最近远拦下");
            var ui = Entry("UiClick", SoundKind.Ui, clip);
            ui.MinDistance = 0f;
            ui.MaxDistance = 0f;
            Check(SoundTable.EntryProblem(ui) == null && SoundTable.EntryProblem(Entry("Shoot", SoundKind.Sfx, clip)) == null,
                "音效表 / 默认距离（1、25 米）合格；界面音效不用距离、不查");

            // 声音文件按类别在对的文件夹下（玩法音效是 3D 的，只能用单声道）
            Check(AudioRules.ClipFolderProblem(SoundKind.Sfx, "Assets/Audio/Sfx/Short/Shoot1.ogg") == null
                  && AudioRules.ClipFolderProblem(SoundKind.Sfx, "Assets/Audio/Sfx/Long/Engine.ogg") == null
                  && AudioRules.ClipFolderProblem(SoundKind.Ui, "Assets/Audio/Sfx/Short/UiClick.ogg") == null,
                "文件夹 / 玩法音效、界面音效在 Sfx/Short/、Sfx/Long/ 下：通过");
            Check(AudioRules.ClipFolderProblem(SoundKind.Sfx, "Assets/Audio/Ambience/Forest.ogg")?.Contains("单声道") == true,
                "文件夹 / 玩法音效用了 Ambience/ 的立体声文件拦下（说明 3D 只能用单声道）");
            Check(AudioRules.ClipFolderProblem(SoundKind.Ambience, "Assets/Audio/Ambience/Forest.ogg") == null
                  && AudioRules.ClipFolderProblem(SoundKind.Ambience, "Assets/Audio/Sfx/Long/Wind.ogg")?.Contains(AssetConventions.AmbienceFolder) == true,
                "文件夹 / 环境声只能在 Ambience/ 下");
            Check(AudioRules.ClipFolderProblem(SoundKind.Music, "Assets/Audio/Music/MenuTheme.wav") == null
                  && AudioRules.ClipFolderProblem(SoundKind.Music, "Assets/Audio/Sfx/Long/Theme.ogg") != null
                  && AudioRules.ClipFolderProblem(SoundKind.Sfx, "Assets/Audio/Music/MenuTheme.wav") != null,
                "文件夹 / 音乐只能在 Music/ 下，音效不能用 Music/ 的文件");
            Check(AudioRules.ClipFolderProblem(SoundKind.Ui, "Assets/Audio/Ambience/Forest.ogg") != null,
                "文件夹 / 界面音效用了 Ambience/ 的文件拦下");
        }

        // ---- 规则 4：引用的声音名字 ----
        static void Names(List<Object> temporary)
        {
            var clip = Clip(temporary);
            var tables = new[]
            {
                Table(temporary, "Names", Entry("UiClick", SoundKind.Ui, clip), Entry("Shoot", SoundKind.Sfx, clip), Entry("MenuTheme", SoundKind.Music, clip)),
            };
            Check(AudioRules.NameProblem("", SoundKind.Ui, tables) == null && AudioRules.NameProblem(null, null, tables) == null, "名字 / 空 = 不出声，不查");
            Check(AudioRules.NameProblem("UiClick", SoundKind.Ui, tables) == null, "名字 / 界面音效的字段引用界面音效：通过");
            Check(AudioRules.NameProblem("Shoot", null, tables) == null, "名字 / 不限类别的字段：通过");
            Check(AudioRules.NameProblem("UiClik", SoundKind.Ui, tables) != null, "名字 / 写错的名字拦下");
            Check(AudioRules.NameProblem("MenuTheme", SoundKind.Ui, tables) != null, "名字 / 按钮音效引用了音乐拦下");
            Check(AudioRules.NameProblem("Shoot", SoundKind.Music, tables) != null, "名字 / 场景音乐引用了音效拦下");

            var go = Temp(temporary, "SoundNameFields", typeof(RectTransform), typeof(Button), typeof(UiButtonSound));
            var fields = AudioRules.SoundNameFields(go.GetComponent<UiButtonSound>()).ToList();
            Check(fields.Count == 1 && fields[0].Field == "_sound" && fields[0].Kinds.Count == 1 && fields[0].Kinds[0] == SoundKind.Ui && fields[0].Value == UiButtonSound.DefaultSound,
                $"名字 / 找得到组件上标了 [SoundName] 的字段（UiButtonSound._sound，默认 {UiButtonSound.DefaultSound}）");

            // 场景里的声源（SoundEmitter）：玩法音效和环境声都行，界面音效、音乐不行
            var emitterTables = new[]
            {
                Table(temporary, "EmitterNames", Entry("Shoot", SoundKind.Sfx, clip), Entry("Forest", SoundKind.Ambience, clip), Entry("UiClick", SoundKind.Ui, clip)),
            };
            var emitter = Temp(temporary, "Emitter", typeof(SoundEmitter)).GetComponent<SoundEmitter>();
            var emitterFields = AudioRules.SoundNameFields(emitter).ToList();
            bool kindsRight = emitterFields.Count == 1 && emitterFields[0].Kinds.Contains(SoundKind.Sfx) && emitterFields[0].Kinds.Contains(SoundKind.Ambience)
                              && emitterFields[0].Kinds.Count == 2;
            Check(kindsRight && AudioRules.NameProblem("Shoot", emitterFields[0].Kinds, emitterTables) == null
                             && AudioRules.NameProblem("Forest", emitterFields[0].Kinds, emitterTables) == null,
                "名字 / SoundEmitter 的字段能填玩法音效和环境声");
            Check(kindsRight && AudioRules.NameProblem("UiClick", emitterFields[0].Kinds, emitterTables)?.Contains("玩法音效或环境声") == true,
                "名字 / SoundEmitter 填了界面音效拦下（说明要玩法音效或环境声）");
        }

        // ---- 提醒：按钮音效 ----
        static void Buttons(List<Object> temporary)
        {
            var canvas = Temp(temporary, "Canvas", typeof(RectTransform), typeof(Canvas));
            var button = Child(canvas, "Button", typeof(RectTransform), typeof(Image), typeof(Button));
            var toggle = Child(canvas, "Toggle", typeof(RectTransform), typeof(Toggle));
            var slider = Child(canvas, "Slider", typeof(RectTransform), typeof(Slider));
            var outside = Temp(temporary, "NotUi", typeof(Button));
            Check(ButtonSoundSetup.NeedsButtonSound(button.GetComponent<Button>()), "按钮音效 / 画布下的 Button 要挂");
            Check(ButtonSoundSetup.NeedsButtonSound(toggle.GetComponent<Toggle>()), "按钮音效 / 画布下的 Toggle 要挂");
            Check(!ButtonSoundSetup.NeedsButtonSound(slider.GetComponent<Slider>()), "按钮音效 / Slider 不管");
            Check(!ButtonSoundSetup.NeedsButtonSound(outside.GetComponent<Button>()), "按钮音效 / 不在界面里的不管");
            Check(AudioRules.ButtonSoundReminder(button.GetComponent<Button>()) != null, "按钮音效 / 没挂的提醒");
            var sound = button.AddComponent<UiButtonSound>();
            Check(!ButtonSoundSetup.NeedsButtonSound(button.GetComponent<Button>()) && AudioRules.ButtonSoundReminder(button.GetComponent<Button>()) == null,
                "按钮音效 / 挂了的不提醒");
            sound.Sound = "";
            Check(sound.IsSilent && AudioRules.ButtonSoundReminder(button.GetComponent<Button>()) == null &&
                  AudioRules.NameProblem(sound.Sound, SoundKind.Ui, Array.Empty<SoundTable>()) == null,
                "按钮音效 / 选了\"不出声\"的：不提醒、名字不查");
        }

        // ---- 小工具 ----

        static AudioClip Clip(List<Object> temporary)
        {
            var clip = AudioClip.Create("TestClip", 441, 1, 44100, false);
            clip.hideFlags = HideFlags.HideAndDontSave;
            temporary.Add(clip);
            return clip;
        }

        static SoundTable.Entry Entry(string name, SoundKind kind, params AudioClip[] clips) =>
            new SoundTable.Entry { Name = name, Kind = kind, Clips = clips };

        static SoundTable Table(List<Object> temporary, string name, params SoundTable.Entry[] entries)
        {
            var table = ScriptableObject.CreateInstance<SoundTable>();
            table.name = name;
            table.hideFlags = HideFlags.HideAndDontSave;
            table.DevSetEntries(entries);
            temporary.Add(table);
            return table;
        }

        static GameObject Temp(List<Object> temporary, string name, params Type[] components)
        {
            var go = new GameObject(name, components) { hideFlags = HideFlags.HideAndDontSave };
            temporary.Add(go);
            return go;
        }

        static GameObject Child(GameObject parent, string name, params Type[] components)
        {
            var go = new GameObject(name, components) { hideFlags = HideFlags.HideAndDontSave };
            go.transform.SetParent(parent.transform, false);
            return go;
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
