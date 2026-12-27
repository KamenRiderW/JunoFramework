using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：用临时场景看出包检查认不认得出每个场景的主相机缺了、多了或设错了。
    /// 查的是出包检查"场景主相机"那一条（PlayerBuild.SceneCameraProblem / InspectSceneCamera）；第 11 项加了"挂 CameraFit"。
    /// 菜单 JunoFramework/自检工具/正反例：场景相机，结果看 [SceneCameraCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// 前几例在内存里的临时场景上测，不产生文件；"主相机在预制体实例里"要有存盘的场景文件，在 TempFolder 里临时建预制体和场景，测完删掉。
    /// 不改变编辑器里打开的场景。
    /// </summary>
    public static class SceneCameraCheckTest
    {
        const string Tag = "[SceneCameraCheckTest]";
        const string TempFolder = "Assets/__SceneCameraCheckTest";

        static int _pass, _fail;

        public static void Run()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError($"{Tag} 先退出 Play。");
                return;
            }
            _pass = _fail = 0;

            Expect("没有相机", scene => { }, "没有标成 MainCamera 的相机");
            Expect("标成 MainCamera 的物体上没有相机", scene => New("Main Camera").tag = "MainCamera", "没有标成 MainCamera 的相机");
            Expect("主相机没有 URP 相机数据", scene => AddCamera("Main Camera", true, false), "没有 URP 相机数据组件");
            Expect("主相机没有、别的相机有 URP 相机数据", scene =>
            {
                AddCamera("Main Camera", true, false);
                AddCamera("Other Camera", false, true);
            }, "没有 URP 相机数据组件");
            Expect("两个主相机", scene =>
            {
                AddCamera("Main Camera", true, true);
                AddCamera("Main Camera 2", true, true);
            }, "只能有一个");
            Expect("主相机是叠加相机", scene => AddCamera("Main Camera", true, true).GetComponent<UniversalAdditionalCameraData>().renderType = CameraRenderType.Overlay,
                "要是 Base");
            Expect("主相机没挂 CameraFit", scene => AddCamera("Main Camera", true, true, false), "没挂 CameraFit");
            Expect("正常", scene =>
            {
                AddCamera("Main Camera", true, true);
                AddCamera("Other Camera", false, false); // 别的相机缺组件不影响
            }, null);
            Expect("正常（主相机在未激活的子物体上）", scene =>
            {
                var parent = New("Rig");
                var camera = AddCamera("Main Camera", true, true);
                camera.transform.SetParent(parent.transform, false);
                camera.gameObject.SetActive(false);
            }, null);
            PrefabInstance();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>在内存里的临时场景上搭 build，检查结果应包含 expected（null = 没问题）。</summary>
        static void Expect(string name, Action<Scene> build, string expected)
        {
            var previous = SceneManager.GetActiveScene();
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            string problem;
            try
            {
                SceneManager.SetActiveScene(scene); // new GameObject 建在这个场景里
                build(scene);
                problem = PlayerBuild.SceneCameraProblem(scene);
            }
            finally
            {
                SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(scene, true);
            }
            bool ok = expected == null ? problem == null : problem != null && problem.Contains(expected);
            Check(ok, $"{name}: {problem ?? "没问题"}");
        }

        /// <summary>主相机在预制体实例里：场景文件里只有预制体实例和改动，找不到 MainCamera 标签（原来的文本粗查会误报），打开场景查应该没问题。</summary>
        static void PrefabInstance()
        {
            var previous = SceneManager.GetActiveScene();
            string prefabPath = $"{TempFolder}/PrefabCamera.prefab";
            string scenePath = $"{TempFolder}/PrefabCamera.unity";
            try
            {
                if (!AssetDatabase.IsValidFolder(TempFolder)) AssetDatabase.CreateFolder("Assets", Path.GetFileName(TempFolder));
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.SetActiveScene(scene);
                var source = AddCamera("Main Camera", true, true).gameObject;
                var prefab = PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                UnityEngine.Object.DestroyImmediate(source);
                PrefabUtility.InstantiatePrefab(prefab, scene);
                EditorSceneManager.SaveScene(scene, scenePath);
                SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(scene, true);

                bool textHasTag = File.ReadAllText(scenePath).Contains("m_TagString: MainCamera");
                string problem = PlayerBuild.InspectSceneCamera(scenePath);
                bool closed = !SceneManager.GetSceneByPath(scenePath).isLoaded;
                Check(problem == null && !textHasTag && closed,
                    $"主相机在预制体实例里（场景文件里{(textHasTag ? "有" : "没有")} MainCamera 标签；查完场景已关闭：{closed}）: {problem ?? "没问题"}");
            }
            finally
            {
                if (SceneManager.GetActiveScene() != previous && previous.IsValid()) SceneManager.SetActiveScene(previous);
                AssetDatabase.DeleteAsset(TempFolder);
            }
        }

        static GameObject New(string name) => new GameObject(name);

        /// <summary>建一个相机；主相机默认挂 CameraFit（起是要求之一），withFit = false 时不挂。</summary>
        static Camera AddCamera(string name, bool main, bool withData, bool withFit = true)
        {
            var go = New(name);
            if (main) go.tag = "MainCamera";
            var camera = go.AddComponent<Camera>();
            bool has = go.TryGetComponent<UniversalAdditionalCameraData>(out var data);
            if (withData && !has) go.AddComponent<UniversalAdditionalCameraData>();
            if (!withData && has) UnityEngine.Object.DestroyImmediate(data);
            if (main && withFit) go.AddComponent<JunoFramework.Game.CameraFit>();
            return camera;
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
