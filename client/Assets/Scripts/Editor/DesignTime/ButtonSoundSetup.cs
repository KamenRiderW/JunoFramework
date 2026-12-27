using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 新加按钮时自动挂上按钮音效，新建的物体去掉多余的 AudioListener。
    /// 按钮音效和声音组件的设计时处理：
    /// - 在编辑器里新加 Button / Toggle（菜单建的、Add Component 加的）时，在游戏界面里（声音规矩的提醒同一个判断）就自动挂上 UiButtonSound（默认 UiClick），
    ///   测试界面（Test 文件夹）、预制体实例里的不管。不想出声的按钮在 Inspector 里选"(不出声)"。
    /// - 新建的物体带 AudioListener（Unity 新建相机时自带）时自动去掉：唯一的 AudioListener 在 GameAudio 上（声音规矩第 2 条会拦）。
    /// - 菜单 JunoFramework/资源/整理按钮音效（Organize）：给现有游戏界面里没挂的补上。
    /// </summary>
    public static class ButtonSoundSetup
    {
        [InitializeOnLoadMethod]
        static void Hook()
        {
            ObjectChangeEvents.changesPublished -= OnChanges;
            ObjectChangeEvents.changesPublished += OnChanges;
        }

        static void OnChanges(ref ObjectChangeEventStream stream)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            var ids = new List<int>();
            for (int i = 0; i < stream.length; i++)
            {
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(i, out var created);
                        ids.Add(created.instanceId);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(i, out var structure);
                        ids.Add(structure.instanceId);
                        break;
                }
            }
            if (ids.Count == 0) return;
            // 在事件回调外面改（回调里改会再触发事件、和 Undo 的记录交错）。
            EditorApplication.delayCall += () => Fix(ids);
        }

        static void Fix(List<int> ids)
        {
            foreach (int id in ids)
            {
                if (!(EditorUtility.InstanceIDToObject(id) is GameObject go) || go == null) continue;
                string context = ContextPath(go);
                if (UiLayoutRules.IsTestPath(context)) continue;
                foreach (var listener in go.GetComponentsInChildren<AudioListener>(true))
                {
                    if (UiLayoutRules.IsInstancePart(listener.gameObject)) continue;
                    Debug.Log($"[AudioRules] 去掉了 {listener.name} 上的 AudioListener：唯一的 AudioListener 在 GameAudio 的常驻物体上（docs/modules/audio.md）。");
                    Undo.DestroyObjectImmediate(listener);
                }
                foreach (var selectable in go.GetComponentsInChildren<Selectable>(true))
                {
                    if (!NeedsButtonSound(selectable)) continue;
                    Undo.AddComponent<UiButtonSound>(selectable.gameObject);
                    Debug.Log($"[AudioRules] 给 {selectable.name} 挂上了按钮音效 UiButtonSound（默认 {UiButtonSound.DefaultSound}；不想出声就在 Inspector 里选\"{SoundNameDrawer.SilentLabel}\"）。");
                }
            }
        }

        /// <summary>要挂按钮音效：游戏界面里的 Button / Toggle、还没挂、不是预制体实例里的。</summary>
        public static bool NeedsButtonSound(Selectable selectable) =>
            (selectable is Button || selectable is Toggle) && !selectable.TryGetComponent<UiButtonSound>(out _) &&
            !UiLayoutRules.IsInstancePart(selectable.gameObject) && UiLayoutRules.IsInGameUi(selectable);

        static string ContextPath(GameObject go)
        {
            var stage = PrefabStageUtility.GetPrefabStage(go);
            return stage != null ? stage.assetPath : go.scene.path ?? "";
        }

        internal static void OrganizeMenu()
        {
            if (!UiLayoutRules.CanOpenScenes(out string reason))
            {
                Debug.LogError("[AudioRules] 整理按钮音效没跑：" + reason);
                return;
            }
            var changed = Organize();
            Debug.Log(changed.Count == 0
                ? "[AudioRules] 游戏界面里的按钮都挂了按钮音效。"
                : $"[AudioRules] 挂上了 {changed.Count} 个按钮音效（默认 {UiButtonSound.DefaultSound}）：\n- " + string.Join("\n- ", changed));
        }

        /// <summary>给 Assets/Prefabs、Assets/Scenes 下（Test 除外）游戏界面里没挂的 Button / Toggle 挂上 UiButtonSound。返回挂了的地方。</summary>
        public static List<string> Organize()
        {
            var changed = new List<string>();
            foreach (string path in AssetDatabase.FindAssets("t:Prefab", ScreenFitSetup.PrefabFolders).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p))
            {
                if (UiLayoutRules.IsTestPath(path)) continue;
                var contents = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    var fixes = AddMissing(contents, path);
                    if (fixes.Count > 0)
                    {
                        var saved = PrefabUtility.SaveAsPrefabAsset(contents, path, out bool success);
                        if (saved == null || !success)
                        {
                            Debug.LogError($"[AudioRules] 存 {path} 失败，这一处改动没保存（下次再跑一次）：{string.Join("；", fixes)}");
                            continue;
                        }
                        changed.AddRange(fixes);
                    }
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                }
            }
            foreach (string path in AssetDatabase.FindAssets("t:Scene", ScreenFitSetup.SceneFolders).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p))
            {
                if (UiLayoutRules.IsTestPath(path)) continue;
                var scene = UiLayoutRules.OpenSceneIfNeeded(path, out bool opened);
                try
                {
                    var fixes = new List<string>();
                    foreach (var root in scene.GetRootGameObjects()) fixes.AddRange(AddMissing(root, path));
                    if (fixes.Count > 0)
                    {
                        EditorSceneManager.MarkSceneDirty(scene);
                        if (!EditorSceneManager.SaveScene(scene))
                        {
                            Debug.LogError($"[AudioRules] 存场景 {path} 失败，这一处改动没保存（下次再跑一次）：{string.Join("；", fixes)}");
                            continue;
                        }
                        changed.AddRange(fixes);
                    }
                }
                finally
                {
                    if (opened) EditorSceneManager.CloseScene(scene, true);
                }
            }
            AssetDatabase.SaveAssets();
            return changed;
        }

        static List<string> AddMissing(GameObject root, string path)
        {
            var fixes = new List<string>();
            foreach (var selectable in root.GetComponentsInChildren<Selectable>(true))
            {
                if (!NeedsButtonSound(selectable)) continue;
                selectable.gameObject.AddComponent<UiButtonSound>();
                fixes.Add($"{path} › {ScreenFitSetup.PathOf(selectable.transform)}");
            }
            return fixes;
        }
    }
}
