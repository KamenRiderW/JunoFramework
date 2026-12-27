using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 屏幕适配的项目设置：把界面画布和相机整理成适配要的样子，把屏幕方向套用到 Player Settings。
    /// 分两样：
    /// - **整理屏幕适配设置**（菜单 JunoFramework/资源/整理屏幕适配设置）：Assets/Prefabs 下的预制体和 Assets/Scenes 下的场景里，
    ///   游戏界面的根画布（不走世界空间、不在 ScreenFrame 里的）CanvasScaler 设成 Scale With Screen Size + 当前模式的设计区 + Expand，补上 UiScreenFit；
    ///   基础相机（ScreenFrame 的填充相机除外）补上 CameraFit（设计值取相机现在的视角 / 正交尺寸）；挂了 UiModeLayout 的节点摆成当前模式的样子
    ///   （编辑时看到的和运行时一样）。换了屏幕模式（设计区变了）后跑一次。
    ///   预制体里的东西改预制体本身，场景里的预制体实例不单独改。
    /// - **Player Settings 的方向**（菜单 JunoFramework/出包/屏幕方向套用到 Player Settings）：默认方向 Auto Rotation；横屏模式只允许左右两个横向；
    ///   竖屏模式允许竖屏和两个横向（非手机要锁横屏，iOS 上运行时只能在这里允许的方向里选）；都不允许倒过来的竖屏。Windows 包的窗口不能拖动改大小。
    ///   出包前检查（PlayerBuild）不符合就中止。
    /// 屏幕模式在 SystemSettings（Assets/Data/System/SystemSettings.asset）。
    /// </summary>
    public static class ScreenFitSetup
    {
        public const string SystemSettingsPath = "Assets/Data/System/SystemSettings.asset";
        public static readonly string[] PrefabFolders = { "Assets/Prefabs" };
        public static readonly string[] SceneFolders = { "Assets/Scenes" };

        /// <summary>项目的屏幕模式（SystemSettings 资源里的）；读不到时是代码里的默认值。</summary>
        public static ScreenMode ProjectMode
        {
            get
            {
                var settings = AssetDatabase.LoadAssetAtPath<SystemSettings>(SystemSettingsPath);
                return settings != null ? settings.ScreenMode : SystemSettings.Current.ScreenMode;
            }
        }

        // ---- Player Settings 的方向 ----

        /// <summary>Player Settings 的方向设置和屏幕模式对不上的地方，没问题返回 null。</summary>
        public static string OrientationProblem(ScreenMode mode)
        {
            var problems = new List<string>();
            if (PlayerSettings.defaultInterfaceOrientation != UIOrientation.AutoRotation)
                problems.Add($"默认方向是 {PlayerSettings.defaultInterfaceOrientation}，要是 Auto Rotation（运行时由 GameScreen 按设备锁定）");
            bool portrait = mode == ScreenMode.Portrait;
            if (PlayerSettings.allowedAutorotateToPortrait != portrait)
                problems.Add(portrait ? "要允许竖屏（手机锁竖屏）" : "不能允许竖屏（横屏模式）");
            if (PlayerSettings.allowedAutorotateToPortraitUpsideDown) problems.Add("不能允许倒过来的竖屏");
            if (!PlayerSettings.allowedAutorotateToLandscapeLeft || !PlayerSettings.allowedAutorotateToLandscapeRight)
                problems.Add(portrait ? "要允许两个横向（竖屏模式下非手机锁横屏、显示中间竖条）" : "要允许两个横向");
            if (PlayerSettings.resizableWindow) problems.Add("Windows 包的窗口不能拖动改大小（Resizable Window 要关掉；大小在设置里选，GameScreen.SetDisplay）");
            return problems.Count == 0 ? null
                : $"Player Settings 的方向设置和屏幕模式（{mode}，{SystemSettingsPath}）不一致：{string.Join("；", problems)}。用菜单 {JunoFrameworkTools.MenuApplyOrientation} 改好";
        }

        internal static void ApplyOrientationMenu()
        {
            var mode = ProjectMode;
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.AutoRotation;
            PlayerSettings.allowedAutorotateToPortrait = mode == ScreenMode.Portrait;
            PlayerSettings.allowedAutorotateToPortraitUpsideDown = false;
            PlayerSettings.allowedAutorotateToLandscapeLeft = true;
            PlayerSettings.allowedAutorotateToLandscapeRight = true;
            PlayerSettings.resizableWindow = false;
            // 通过 PlayerSettings 的属性改值不会把它标成已修改，SaveAssets 不会写盘；先标上再存。
            var asset = Unsupported.GetSerializedAssetInterfaceSingleton("PlayerSettings");
            if (asset != null) EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssets();
            string problem = OrientationProblem(mode);
            if (problem == null) Debug.Log($"[Screen] Player Settings 的方向已按屏幕模式 {mode} 设好（默认 Auto Rotation，{(mode == ScreenMode.Portrait ? "竖屏 + 两个横向" : "只有两个横向")}，窗口不能改大小）。");
            else Debug.LogError("[Screen] " + problem);
        }

        // ---- 画布和相机 ----

        /// <summary>
        /// 要按设计区缩放的画布：根画布（上面没有别的画布）、不是世界空间、不在 ScreenFrame（两边填充、"请横过来"提示）里，
        /// 也不是滚动复用列表 Content 上的嵌套画布（窗口预制体自己没有画布时，它在预制体里看起来像根画布，运行时在 UI 系统的层画布下面）。
        /// </summary>
        public static bool IsGameCanvas(Canvas canvas)
        {
            var parent = canvas.transform.parent;
            if (parent != null && parent.GetComponentInParent<Canvas>(true) != null) return false;
            if (IsRecycleListCanvas(canvas)) return false;
            if (canvas.renderMode == RenderMode.WorldSpace) return false;
            return canvas.GetComponentInParent<ScreenFrame>(true) == null;
        }

        /// <summary>滚动复用列表 Content 上的嵌套画布。</summary>
        public static bool IsRecycleListCanvas(Canvas canvas)
        {
            var list = canvas.GetComponentInParent<UiRecycleList>(true);
            return list != null && list.ScrollRect.content == canvas.transform;
        }

        /// <summary>游戏界面根画布的设置问题（没问题返回 null）：CanvasScaler 是 Scale With Screen Size + 设计区 + Expand，挂了 UiScreenFit。</summary>
        public static string CanvasProblem(Canvas canvas, Vector2 design)
        {
            var problems = new List<string>();
            if (!canvas.TryGetComponent(out CanvasScaler scaler)) problems.Add("没有 CanvasScaler");
            else
            {
                if (scaler.uiScaleMode != CanvasScaler.ScaleMode.ScaleWithScreenSize) problems.Add($"CanvasScaler 是 {scaler.uiScaleMode}，要是 Scale With Screen Size");
                if (scaler.referenceResolution != design) problems.Add($"参考分辨率是 {scaler.referenceResolution.x:F0}×{scaler.referenceResolution.y:F0}，要是设计区 {design.x:F0}×{design.y:F0}");
                if (scaler.screenMatchMode != CanvasScaler.ScreenMatchMode.Expand) problems.Add($"Screen Match Mode 是 {scaler.screenMatchMode}，要是 Expand");
            }
            if (!canvas.TryGetComponent<UiScreenFit>(out _)) problems.Add("没挂 UiScreenFit");
            return problems.Count == 0 ? null : string.Join("，", problems);
        }

        /// <summary>要挂 CameraFit 的相机：URP 基础相机，不在 ScreenFrame 里。</summary>
        public static bool IsGameCamera(Camera camera)
        {
            if (camera.GetComponentInParent<ScreenFrame>(true) != null) return false;
            return !camera.TryGetComponent<UniversalAdditionalCameraData>(out var data) || data.renderType == CameraRenderType.Base;
        }

        static bool FixCanvas(Canvas canvas, Vector2 design)
        {
            if (CanvasProblem(canvas, design) == null) return false;
            if (!canvas.TryGetComponent(out CanvasScaler scaler)) scaler = canvas.gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = design;
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
            if (!canvas.TryGetComponent<UiScreenFit>(out _)) canvas.gameObject.AddComponent<UiScreenFit>();
            return true;
        }

        static bool FixCamera(Camera camera)
        {
            if (camera.TryGetComponent<CameraFit>(out _)) return false;
            var fit = camera.gameObject.AddComponent<CameraFit>();
            var so = new SerializedObject(fit);
            so.FindProperty("_designFieldOfView").floatValue = camera.fieldOfView;
            so.FindProperty("_designOrthographicSize").floatValue = camera.orthographicSize;
            so.ApplyModifiedPropertiesWithoutUndo();
            return true;
        }

        public static string PathOf(Transform t)
        {
            string path = t.name;
            for (var p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
            return path;
        }

        internal static void OrganizeMenu()
        {
            if (!UiLayoutRules.CanOpenScenes(out string reason))
            {
                Debug.LogError("[Screen] 整理屏幕适配设置没跑：" + reason);
                return;
            }
            var changed = Organize(ProjectMode);
            Debug.Log(changed.Count == 0
                ? $"[Screen] 屏幕适配设置已经是整理好的（模式 {ProjectMode}，设计区 {GameScreen.DesignSizeOf(ProjectMode)}）。"
                : $"[Screen] 整理了 {changed.Count} 处（模式 {ProjectMode}，设计区 {GameScreen.DesignSizeOf(ProjectMode)}）：\n- " + string.Join("\n- ", changed));
        }

        /// <summary>整理（见类的说明）。返回改了的地方。场景要先保存、不能在 Play。</summary>
        public static List<string> Organize(ScreenMode mode)
        {
            var changed = new List<string>();
            foreach (string path in AssetDatabase.FindAssets("t:Prefab", PrefabFolders).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p))
            {
                var contents = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    var fixes = FixObjects(contents, path, mode);
                    if (fixes.Count > 0)
                    {
                        var saved = PrefabUtility.SaveAsPrefabAsset(contents, path, out bool success);
                        if (saved == null || !success)
                        {
                            Debug.LogError($"[Screen] 存 {path} 失败，这一处改动没保存（下次再跑一次）：{string.Join("；", fixes)}");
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
            foreach (string path in AssetDatabase.FindAssets("t:Scene", SceneFolders).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p))
            {
                var scene = UiLayoutRules.OpenSceneIfNeeded(path, out bool opened);
                try
                {
                    var fixes = new List<string>();
                    foreach (var root in scene.GetRootGameObjects()) fixes.AddRange(FixObjects(root, path, mode));
                    if (fixes.Count > 0)
                    {
                        EditorSceneManager.MarkSceneDirty(scene);
                        if (!EditorSceneManager.SaveScene(scene))
                        {
                            Debug.LogError($"[Screen] 存场景 {path} 失败，这一处改动没保存（下次再跑一次）：{string.Join("；", fixes)}");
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

        /// <summary>预制体内容或场景里的一棵层级：预制体实例里的（嵌套的预制体、场景里的预制体实例）跳过，改它们自己的预制体。</summary>
        static List<string> FixObjects(GameObject root, string path, ScreenMode mode)
        {
            var design = GameScreen.DesignSizeOf(mode);
            var changed = new List<string>();
            foreach (var canvas in root.GetComponentsInChildren<Canvas>(true))
                if (IsGameCanvas(canvas) && !PrefabUtility.IsPartOfPrefabInstance(canvas.gameObject) && FixCanvas(canvas, design))
                    changed.Add($"{path} › {PathOf(canvas.transform)}（画布）");
            foreach (var camera in root.GetComponentsInChildren<Camera>(true))
                if (IsGameCamera(camera) && !PrefabUtility.IsPartOfPrefabInstance(camera.gameObject) && FixCamera(camera))
                    changed.Add($"{path} › {PathOf(camera.transform)}（相机）");
            foreach (var layout in root.GetComponentsInChildren<UiModeLayout>(true))
                if (!PrefabUtility.IsPartOfPrefabInstance(layout.gameObject) && layout.Apply(mode))
                    changed.Add($"{path} › {PathOf(layout.transform)}（摆成{(mode == ScreenMode.Portrait ? "竖屏" : "横屏")}的样子）");
            return changed;
        }
    }
}
