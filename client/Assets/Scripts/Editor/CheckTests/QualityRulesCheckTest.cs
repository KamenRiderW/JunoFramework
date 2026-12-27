using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game.Quality;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：画质规矩认不认得出档位和 Quality 等级对不上、缺 URP 资源、界面渲染器设错这些问题。
    /// 查的是 QualityRules；菜单 JunoFramework/自检工具/正反例：画质规矩，结果看 [QualityRulesCheckTest] 日志
    /// （最后一行是 PASS / FAIL 数）。URP 资源、渲染器、设置资源都在内存里建，不产生文件；最后一例看整个项目。
    /// </summary>
    public static class QualityRulesCheckTest
    {
        const string Tag = "[QualityRulesCheckTest]";
        static readonly string[] Names = { "Low", "Medium", "High" };
        static int _pass, _fail;
        static readonly List<Object> Created = new List<Object>();

        public static void Run()
        {
            _pass = _fail = 0;
            try
            {
                Expect("三档都对", Setup(), null);
                Expect("档位名字和 Quality 等级对不上", Setup(tierNames: new[] { "Low", "Mid", "High" }), "一一对应");
                Expect("档位少了一档", Setup(tierNames: new[] { "Low", "High" }), "一一对应");
                Expect("默认档不存在", Setup(defaultTier: "Ultra"), "默认档");
                Expect("档位的比例超出范围", Setup(tierScale: 1.5f), "0.1–1");
                Expect("URP 资源里的渲染比例不是 1（三档都报）", Setup(urpScale: 0.8f), "渲染比例是 0.8", 3);
                Expect("有一档没有 URP 资源", Setup(missingPipeline: true), "没有 URP 资源");
                Expect("渲染器列表里没有界面渲染器（三档都报）", Setup(listSize: 1), "没有渲染器", 3);
                Expect("界面渲染器的位置是默认渲染器（三档都报）", Setup(uiIsDefault: true), "默认渲染器", 3);
                Expect("有一档用了别的界面渲染器", Setup(differentUi: true), "同一个界面渲染器");
                Expect("界面渲染器带了效果", Setup(uiFeature: true), "带了效果");
                Expect("界面渲染器总是用中间贴图", Setup(uiAlways: true), "中间贴图");
                Expect("界面渲染器是 Deferred", Setup(uiDeferred: true), "Forward");
                Expect("界面渲染器开着深度预渲染", Setup(uiDepthPriming: true), "深度预渲染");
                Expect("界面渲染器没有后处理数据", Setup(uiNoPostProcess: true), "后处理数据");
                var noSettings = QualityRules.Problems(Levels(Pipelines(1f, 2, false, false, false, false, false, false, false)), null);
                Check(noSettings.Count == 1 && noSettings[0].Contains("没有引用"), $"没引用设置资源：{Describe(noSettings)}");

                bool projectOk = QualityRules.Check(out string problem, out string report);
                Check(projectOk, projectOk ? "整个项目：" + report : "整个项目：" + problem);
            }
            finally
            {
                foreach (var o in Created) if (o != null) Object.DestroyImmediate(o);
                Created.Clear();
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        sealed class Case
        {
            public List<QualityRules.Level> Levels;
            public GameQualitySettings Settings;
        }

        /// <summary>内存里的三档：每档一个 URP 资源（默认渲染器 + 第 2 个是共用的界面渲染器），设置资源的档位和它们对应；参数改掉其中一处。</summary>
        static Case Setup(string[] tierNames = null, string defaultTier = "High", float tierScale = 0.7f, float urpScale = 1f, bool missingPipeline = false,
            int listSize = 2, bool uiIsDefault = false, bool differentUi = false, bool uiFeature = false, bool uiAlways = false,
            bool uiDeferred = false, bool uiDepthPriming = false, bool uiNoPostProcess = false)
        {
            var pipelines = Pipelines(urpScale, listSize, uiIsDefault, differentUi, uiFeature, uiAlways, uiDeferred, uiDepthPriming, uiNoPostProcess);
            if (missingPipeline) pipelines[1] = null;
            return new Case { Levels = Levels(pipelines), Settings = Settings(tierNames ?? Names, defaultTier, tierScale) };
        }

        static UniversalRenderPipelineAsset[] Pipelines(float urpScale, int listSize, bool uiIsDefault, bool differentUi, bool uiFeature, bool uiAlways,
            bool uiDeferred, bool uiDepthPriming, bool uiNoPostProcess)
        {
            var postProcess = Track(ScriptableObject.CreateInstance<PostProcessData>());
            var ui = Track(ScriptableObject.CreateInstance<UniversalRendererData>());
            ui.name = "TestUiRenderer";
            ui.intermediateTextureMode = uiAlways ? IntermediateTextureMode.Always : IntermediateTextureMode.Auto;
            ui.renderingMode = uiDeferred ? RenderingMode.Deferred : RenderingMode.Forward;
            ui.depthPrimingMode = uiDepthPriming ? DepthPrimingMode.Forced : DepthPrimingMode.Disabled;
            ui.postProcessData = uiNoPostProcess ? null : postProcess;
            if (uiFeature)
            {
                var feature = Track(ScriptableObject.CreateInstance<UnityEngine.Experimental.Rendering.Universal.RenderObjects>());
                feature.name = "TestFeature";
                ui.rendererFeatures.Add(feature);
            }
            var result = new UniversalRenderPipelineAsset[Names.Length];
            for (int i = 0; i < Names.Length; i++)
            {
                var main = Track(ScriptableObject.CreateInstance<UniversalRendererData>());
                main.name = "TestRenderer" + Names[i];
                var asset = Track(UniversalRenderPipelineAsset.Create(main));
                asset.name = "TestURP-" + Names[i];
                asset.renderScale = urpScale;
                var so = new SerializedObject(asset);
                var list = so.FindProperty("m_RendererDataList");
                list.arraySize = listSize;
                if (listSize > 1)
                {
                    var other = ui;
                    if (differentUi && i == 2)
                    {
                        other = Track(ScriptableObject.CreateInstance<UniversalRendererData>());
                        other.name = "TestOtherUiRenderer";
                        other.intermediateTextureMode = IntermediateTextureMode.Auto;
                        other.postProcessData = postProcess;
                    }
                    list.GetArrayElementAtIndex(1).objectReferenceValue = other;
                }
                if (uiIsDefault) so.FindProperty("m_DefaultRendererIndex").intValue = 1;
                so.ApplyModifiedPropertiesWithoutUndo();
                result[i] = asset;
            }
            return result;
        }

        static List<QualityRules.Level> Levels(UniversalRenderPipelineAsset[] pipelines) =>
            Names.Select((name, i) => new QualityRules.Level(name, pipelines[i])).ToList();

        static GameQualitySettings Settings(string[] tierNames, string defaultTier, float firstScale)
        {
            var settings = Track(ScriptableObject.CreateInstance<GameQualitySettings>());
            var so = new SerializedObject(settings);
            var tiers = so.FindProperty("_tiers");
            tiers.arraySize = tierNames.Length;
            for (int i = 0; i < tierNames.Length; i++)
            {
                var tier = tiers.GetArrayElementAtIndex(i);
                tier.FindPropertyRelative("_name").stringValue = tierNames[i];
                tier.FindPropertyRelative("_renderScale").floatValue = i == 0 ? firstScale : 1f;
                tier.FindPropertyRelative("_maxMegapixels").floatValue = 2f;
            }
            so.FindProperty("_defaultTier").stringValue = defaultTier;
            so.FindProperty("_uiRendererIndex").intValue = 1;
            so.ApplyModifiedPropertiesWithoutUndo();
            return settings;
        }

        static T Track<T>(T o) where T : Object
        {
            Created.Add(o);
            return o;
        }

        static void Expect(string name, Case c, string mustContain, int count = 1)
        {
            var problems = QualityRules.Problems(c.Levels, c.Settings);
            bool ok = mustContain == null ? problems.Count == 0 : problems.Count == count && problems.All(p => p.Contains(mustContain));
            Check(ok, $"{name}：{Describe(problems)}");
        }

        static string Describe(List<string> problems) => problems.Count == 0 ? "没有问题" : $"{problems.Count} 处：" + string.Join("；", problems);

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
