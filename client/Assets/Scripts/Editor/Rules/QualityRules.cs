using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game;
using JunoFramework.Game.Quality;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 画质规矩：出包前检查每个画质档的设置、URP 资源和界面渲染器配得对不对。
    /// 出包前（开发包、正式包）和正式包内容检查都会查，也可以用菜单 JunoFramework/检查/画质规矩；正反例 JunoFramework/自检工具/正反例：画质规矩。
    /// 画质设置（Quality 设置、URP 资源、GameQuality 的设置资源）都随安装包、不走热更，所以只在出包时查。
    /// 1. SystemSettings 引用了 GameQuality 的设置资源；它的档位和 Quality 设置的等级一一对应（名字、顺序），默认档是其中一档；比例在 0.1–1 之间，像素上限不是负数。
    /// 2. 每一档都有 URP 资源（Quality 设置里那一级的 Render Pipeline Asset），资源里的渲染比例是 1——比例只放在 GameQuality 的设置里，
    ///    资源里不是 1 时运行时会被 GameQuality 盖掉（编辑器里预览却是资源的值），容易误会。
    /// 3. 每一档的渲染器列表里，设置资源写的位置（UiRendererIndex）是同一个界面渲染器：不是那一档的默认渲染器，不带任何效果（Renderer Feature），
    ///    中间贴图是 Auto，渲染方式是 Forward，深度预渲染（Depth Priming）关着。界面相机用它（UiManager 运行时设）：带效果、"总是用中间贴图"、
    ///    Deferred、深度预渲染是 Forced / Auto（会顺带建颜色贴图）时，横屏结构下界面相机会先画到中间贴图，再拷到屏幕时把主相机的画面盖掉
    ///    （整块变黑）；只在横屏模式、部分平台上才看得出来，所以出包前拦。
    ///    界面渲染器还要**带后处理数据**（PostProcessData，界面相机自己不开后处理）：URP 把 FXAA、FSR 放大、TAA 锐化放在相机栈最后一台的
    ///    "最终后处理"里做，要那台的渲染器带后处理数据；竖屏的叠加结构里最后一台是界面相机，不带的话这些效果竖屏下没有、横屏下有，也不报错。
    /// 界面相机自己的设置（不清屏、不开 HDR / MSAA / 后处理……）由 UiManager 在运行时设，不在这里查。
    /// </summary>
    public static class QualityRules
    {
        /// <summary>一档要查的内容：Quality 等级的名字和它的 URP 资源。</summary>
        public readonly struct Level
        {
            public Level(string name, RenderPipelineAsset pipeline)
            {
                Name = name;
                Pipeline = pipeline;
            }

            public string Name { get; }
            public RenderPipelineAsset Pipeline { get; }
        }

        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log("[QualityRules] 画质规矩检查通过：" + report);
            else Debug.LogError("[QualityRules] " + problem);
        }

        /// <summary>查整个项目。没问题返回 true 和一句说明；有问题时 problem 列出每一处。</summary>
        public static bool Check(out string problem, out string report)
        {
            var settings = ProjectSettingsAsset();
            var levels = ProjectLevels();
            var problems = Problems(levels, settings != null ? settings.Quality : null);
            if (settings == null) problems.Insert(0, "找不到 SystemSettings 资源（Assets/Data/System/SystemSettings.asset）");
            problem = problems.Count == 0 ? null : "画质规矩不符合（docs/modules/input-camera-rendering-quality.md）：\n- " + string.Join("\n- ", problems);
            report = null;
            if (problem != null) return false;
            var quality = settings.Quality;
            var ui = RendererAt(levels[0].Pipeline as UniversalRenderPipelineAsset, quality.UiRendererIndex);
            report = $"{levels.Count} 档（{string.Join("、", levels.Select(l => l.Name))}），默认 {quality.DefaultTier}；每档都有 URP 资源、资源里的渲染比例是 1；" +
                     $"界面渲染器 {ui.name} 在每档渲染器列表的第 {quality.UiRendererIndex + 1} 个、不带效果、Forward、带后处理数据";
            return true;
        }

        /// <summary>项目里的 Quality 等级和它们的渲染管线（那一级没设时是 Graphics 设置里的默认管线）。</summary>
        public static List<Level> ProjectLevels()
        {
            var result = new List<Level>();
            var names = QualitySettings.names;
            for (int i = 0; i < names.Length; i++)
                result.Add(new Level(names[i], QualitySettings.GetRenderPipelineAssetAt(i) ?? GraphicsSettings.defaultRenderPipeline));
            return result;
        }

        /// <summary>项目的 SystemSettings 资源（找不到时 null）。</summary>
        public static SystemSettings ProjectSettingsAsset()
        {
            foreach (string guid in AssetDatabase.FindAssets("t:" + nameof(SystemSettings)))
            {
                var asset = AssetDatabase.LoadAssetAtPath<SystemSettings>(AssetDatabase.GUIDToAssetPath(guid));
                if (asset != null) return asset;
            }
            return null;
        }

        /// <summary>规矩本身（正反例也用它）：levels 是 Quality 等级（名字 + URP 资源），settings 是 GameQuality 的设置资源。</summary>
        public static List<string> Problems(IReadOnlyList<Level> levels, GameQualitySettings settings)
        {
            var problems = new List<string>();
            if (levels == null || levels.Count == 0)
            {
                problems.Add("Quality 设置里没有等级");
                return problems;
            }
            if (settings == null)
            {
                problems.Add("SystemSettings 没有引用 GameQuality 的设置资源（Assets/Data/System/GameQuality.asset）");
                return problems;
            }

            // 1. 档位和 Quality 等级一一对应
            var tiers = settings.Tiers ?? new GameQualitySettings.Tier[0];
            string levelNames = string.Join("、", levels.Select(l => l.Name));
            string tierNames = string.Join("、", tiers.Select(t => t != null ? t.Name : "（空）"));
            bool sameOrder = tiers.Length == levels.Count;
            for (int i = 0; sameOrder && i < levels.Count; i++) sameOrder = tiers[i] != null && tiers[i].Name == levels[i].Name;
            if (!sameOrder)
                problems.Add($"GameQuality 设置里的档位（{tierNames}）和 Quality 设置的等级（{levelNames}）要一一对应，名字、顺序都一样（加一档时两边都加）");
            if (levels.All(l => l.Name != settings.DefaultTier))
                problems.Add($"默认档 '{settings.DefaultTier}' 不是 Quality 设置里的等级（{levelNames}）");
            foreach (var tier in tiers)
            {
                if (tier == null) continue;
                if (tier.RenderScale < 0.1f || tier.RenderScale > 1f) problems.Add($"档位 {tier.Name} 的渲染比例 {tier.RenderScale} 要在 0.1–1 之间");
                if (tier.MaxMegapixels < 0f) problems.Add($"档位 {tier.Name} 的像素上限 {tier.MaxMegapixels} 不能是负数（0 = 不限）");
            }
            if (settings.MinRenderScale < 0.1f || settings.MinRenderScale > 1f) problems.Add($"保底比例 {settings.MinRenderScale} 要在 0.1–1 之间");
            if (settings.MinSharedRenderScale < 0.1f || settings.MinSharedRenderScale > 1f) problems.Add($"叠加时的下限 {settings.MinSharedRenderScale} 要在 0.1–1 之间");

            // 2、3. 每档的 URP 资源和界面渲染器
            int uiIndex = settings.UiRendererIndex;
            ScriptableRendererData uiRenderer = null;
            foreach (var level in levels)
            {
                var urp = level.Pipeline as UniversalRenderPipelineAsset;
                if (urp == null)
                {
                    problems.Add($"Quality 等级 {level.Name} 没有 URP 资源（Render Pipeline Asset）");
                    continue;
                }
                if (Mathf.Abs(urp.renderScale - 1f) > 0.0001f)
                    problems.Add($"{urp.name}（{level.Name}）的渲染比例是 {urp.renderScale}，要是 1：渲染比例放在 GameQuality 的设置里（Assets/Data/System/GameQuality.asset），运行时由 GameQuality 设");

                var so = new SerializedObject(urp);
                var list = so.FindProperty("m_RendererDataList");
                int count = list != null ? list.arraySize : 0;
                int defaultIndex = so.FindProperty("m_DefaultRendererIndex")?.intValue ?? 0;
                var renderer = uiIndex >= 0 && uiIndex < count ? list.GetArrayElementAtIndex(uiIndex).objectReferenceValue as ScriptableRendererData : null;
                if (renderer == null)
                {
                    problems.Add($"{urp.name}（{level.Name}）的渲染器列表里第 {uiIndex + 1} 个没有渲染器：要放界面渲染器（不带效果，界面相机用它）");
                    continue;
                }
                if (uiIndex == defaultIndex)
                    problems.Add($"{urp.name}（{level.Name}）的界面渲染器的位置（第 {uiIndex + 1} 个）是默认渲染器：界面渲染器要单独一个，场景相机用默认的");
                if (uiRenderer == null) uiRenderer = renderer;
                else if (renderer != uiRenderer)
                    problems.Add($"{urp.name}（{level.Name}）的渲染器列表第 {uiIndex + 1} 个是 {renderer.name}，别的档是 {uiRenderer.name}：每一档要用同一个界面渲染器");
            }
            if (uiRenderer != null)
            {
                if (uiRenderer.rendererFeatures.Count > 0)
                    problems.Add($"界面渲染器 {uiRenderer.name} 带了效果（{string.Join("、", uiRenderer.rendererFeatures.Select(f => f != null ? f.name : "null"))}）：" +
                                 "横屏结构下界面相机会先画到中间贴图、盖掉主相机的画面，界面渲染器不能带任何效果");
                if (uiRenderer is UniversalRendererData universal)
                {
                    if (universal.intermediateTextureMode != IntermediateTextureMode.Auto)
                        problems.Add($"界面渲染器 {uiRenderer.name} 的中间贴图（Intermediate Texture）是 {universal.intermediateTextureMode}，要是 Auto：否则界面相机总是先画到中间贴图、盖掉主相机的画面");
                    if (universal.renderingMode != RenderingMode.Forward)
                        problems.Add($"界面渲染器 {uiRenderer.name} 的渲染方式（Rendering Path）是 {universal.renderingMode}，要是 Forward：Deferred 总是先画到中间贴图、盖掉主相机的画面");
                    if (universal.depthPrimingMode != DepthPrimingMode.Disabled)
                        problems.Add($"界面渲染器 {uiRenderer.name} 的深度预渲染（Depth Priming Mode）是 {universal.depthPrimingMode}，要是 Disabled：开着会顺带建颜色贴图，界面相机先画到中间贴图、盖掉主相机的画面");
                    if (universal.postProcessData == null)
                        problems.Add($"界面渲染器 {uiRenderer.name} 没有后处理数据（Post-processing Data），要填上（和别的档一样的那份）：竖屏的叠加结构里界面相机是相机栈的最后一台，" +
                                     "主相机开的 FXAA、FSR 放大、TAA 锐化要它的渲染器带后处理数据才做（界面相机自己不开后处理）");
                }
            }
            return problems;
        }

        static ScriptableRendererData RendererAt(UniversalRenderPipelineAsset urp, int index)
        {
            if (urp == null) return null;
            var list = new SerializedObject(urp).FindProperty("m_RendererDataList");
            return list != null && index >= 0 && index < list.arraySize ? list.GetArrayElementAtIndex(index).objectReferenceValue as ScriptableRendererData : null;
        }
    }
}
