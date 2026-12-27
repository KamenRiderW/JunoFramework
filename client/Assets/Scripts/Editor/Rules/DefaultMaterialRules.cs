using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 默认材质检查：在显式场景集里找 renderer 的空材质槽（只报告）和“非空但仍是默认 URP Lit”的槽（红）。
    /// 判据沿用 4a 的 TempA5Diag：材质名 Lit、shader 是 Universal Render Pipeline/Lit、没有 _BaseMap 贴图、_BaseColor.r ≈ 0.5。
    /// 只读：场景叠加打开，看完关掉，并恢复原来的活动场景；不保存、不写 Assets。
    /// </summary>
    public static class DefaultMaterialRules
    {
        const string LitMaterialName = "Lit";
        const string LitShaderName = "Universal Render Pipeline/Lit";
        const float BaseColorTolerance = 0.01f;

        /// <summary>一个场景的扫描结果；DefaultItems/NullItems 是排好序的“场景 + 对象路径 + 槽号”文本。</summary>
        public sealed class SceneScan
        {
            public string Path;
            public int Renderers;
            public int Slots;
            public int NonNullDefault;
            public int NullSlots;
            public List<string> DefaultItems = new List<string>();
            public List<string> NullItems = new List<string>();
            public string Failure;
        }

        /// <summary>整组场景的扫描结果；Failures 非空表示有场景没查成（矩阵要 FAIL）。</summary>
        public sealed class ScanResult
        {
            public List<SceneScan> Scenes = new List<SceneScan>();
            public List<string> Failures = new List<string>();
            public List<string> Opened = new List<string>();
            public string Failure;

            public int NonNullDefault => Scenes.Sum(scene => scene.NonNullDefault);
            public int NullSlots => Scenes.Sum(scene => scene.NullSlots);
            public List<string> DefaultItems => Scenes.SelectMany(scene => scene.DefaultItems).OrderBy(value => value, StringComparer.Ordinal).ToList();
            public List<string> NullItems => Scenes.SelectMany(scene => scene.NullItems).OrderBy(value => value, StringComparer.Ordinal).ToList();
        }

        /// <summary>这个材质是不是“非空但仍是默认 Lit”（判据见类注释）；null 返回 false。</summary>
        public static bool IsDefaultLit(Material material)
        {
            if (material == null) return false;
            if (material.name != LitMaterialName) return false;
            if (material.shader == null || material.shader.name != LitShaderName) return false;
            if (material.HasProperty("_BaseMap") && material.GetTexture("_BaseMap") != null) return false;
            if (!material.HasProperty("_BaseColor")) return false;
            return Mathf.Abs(material.GetColor("_BaseColor").r - 0.5f) <= BaseColorTolerance;
        }

        /// <summary>场景已打开时扫描它的所有 renderer；不改变场景内容。路径排序、槽号从 0 起。</summary>
        public static SceneScan ScanScene(Scene scene)
        {
            var scan = new SceneScan { Path = scene.path };
            foreach (var root in scene.GetRootGameObjects().OrderBy(root => root.name, StringComparer.Ordinal))
            {
                foreach (var renderer in root.GetComponentsInChildren<Renderer>(true)
                             .OrderBy(renderer => PathOf(renderer.transform), StringComparer.Ordinal))
                {
                    scan.Renderers++;
                    var materials = renderer.sharedMaterials;
                    for (int slot = 0; slot < materials.Length; slot++)
                    {
                        scan.Slots++;
                        var material = materials[slot];
                        string where = $"{scene.path} :: {PathOf(renderer.transform)} [{renderer.GetType().Name}] 槽 {slot}";
                        if (material == null)
                        {
                            scan.NullSlots++;
                            scan.NullItems.Add(where + " = null");
                        }
                        else if (IsDefaultLit(material))
                        {
                            scan.NonNullDefault++;
                            scan.DefaultItems.Add(where + " = " + material.name);
                        }
                    }
                }
            }
            scan.DefaultItems.Sort(StringComparer.Ordinal);
            scan.NullItems.Sort(StringComparer.Ordinal);
            return scan;
        }

        /// <summary>
        /// 显式场景集叠加打开、逐个扫描、关掉本次打开的场景，并恢复原来的活动场景。
        /// 先查 Play/未保存场景；不满足时 Failure 写原因、不打开任何场景。单个场景失败记进 Failures，其他场景照常扫描。
        /// </summary>
        public static ScanResult Scan(IEnumerable<string> scenePaths)
        {
            var paths = (scenePaths ?? Enumerable.Empty<string>())
                .Where(path => !string.IsNullOrEmpty(path))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
            var result = new ScanResult();
            if (!UiLayoutRules.CanOpenScenes(out string reason))
            {
                result.Failure = reason;
                result.Failures.Add(reason);
                return result;
            }

            Scene original = SceneManager.GetActiveScene();
            try
            {
                foreach (string path in paths)
                {
                    Scene scene = SceneManager.GetSceneByPath(path);
                    bool opened = !scene.IsValid() || !scene.isLoaded;
                    try
                    {
                        if (opened)
                        {
                            scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                            result.Opened.Add(path);
                        }
                        result.Scenes.Add(ScanScene(scene));
                    }
                    catch (Exception e)
                    {
                        result.Failures.Add($"{path}: {e.Message}");
                        result.Scenes.Add(new SceneScan { Path = path, Failure = e.Message });
                    }
                    finally
                    {
                        if (opened && scene.IsValid() && scene.isLoaded)
                            EditorSceneManager.CloseScene(scene, true);
                    }
                }
            }
            finally
            {
                if (original.IsValid() && original.isLoaded)
                    SceneManager.SetActiveScene(original);
            }
            return result;
        }

        /// <summary>场景内的对象路径；每级带兄弟序号，名字相同的兄弟节点也能区分，报告因此稳定且不丢明细。</summary>
        static string PathOf(Transform transform)
        {
            var names = new List<string>();
            for (var current = transform; current != null; current = current.parent)
                names.Add(current.name + "[" + current.GetSiblingIndex() + "]");
            names.Reverse();
            return string.Join("/", names);
        }
    }
}
