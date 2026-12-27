using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using JunoFramework.EditorTools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：层、标签和碰撞矩阵映射。临时复制项目设置验证幂等、层/矩阵/标签错位能报出来；
    /// 临时场景和预制体验证真实资产里的 m_Layer、LayerMask 翻译；测完删掉临时 fixture，不改项目设置。菜单 JunoFramework/自检工具/正反例：层和物理映射。
    /// </summary>
    public static class LayerPhysicsMappingCheckTest
    {
        const string Tag = "[LayerPhysicsMappingCheckTest]";
        const string Parent = "Assets/__LayerPhysicsMappingCheckTest";
        const string Root = Parent + "/__Fixture__";
        const string OverrideRoot = Parent + "/__Override__";
        const string NegativeRoot = Parent + "/__Negative__";
        const string TempDir = "Library/JunoFramework/LayerPhysicsMappingCheckTest";
        // 状态文件必须在 Library 外：S1 用例会删掉 Library 下的测试临时目录再重跑。
        const string StateDir = "ProjectSettings/JunoFramework/LayerPhysicsMappingCheckTest";
        const string StatePath = TempDir + "/fixture-state.json";
        const string NegativeStatePath = TempDir + "/negative-state.json";
        const string OverrideStatePath = TempDir + "/override-state.json";
        const string PersistentStatePath = StateDir + "/persistent-state.json";
        const string VolatileStatePath = TempDir + "/volatile-state.json";
        const string BoundaryStatePath = StateDir + "/boundary-state.json";
        const string ScopeStatePath = StateDir + "/scope-state.json";

        static int _pass, _fail;
        static string _reportDir;

        public static void Run()
        {
            _pass = _fail = 0;
            _reportDir = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_LAYER_MAPPING_REPORT_DIR");
            if (string.IsNullOrEmpty(_reportDir)) _reportDir = TempDir;
            Directory.CreateDirectory(_reportDir);

            // 上一次正反例留下的映射状态会让新 fixture 被当成“映射后又改过”；每次从干净状态开始。
            foreach (string stale in new[] { StatePath, NegativeStatePath, OverrideStatePath, PersistentStatePath, VolatileStatePath })
                if (File.Exists(stale)) File.Delete(stale);
            if (Directory.Exists(StateDir)) Directory.Delete(StateDir, true);

            string realTag = "ProjectSettings/TagManager.asset";
            string realDynamics = "ProjectSettings/DynamicsManager.asset";
            string tagBefore = LayerPhysicsMapping.Hash(File.ReadAllBytes(realTag));
            string dynamicsBefore = LayerPhysicsMapping.Hash(File.ReadAllBytes(realDynamics));

            try
            {
                SettingsBoundary();
                SettingsIdempotencyAndNegatives();
                MatrixRules();
                AssetFixture();
                CaseInsensitiveRoot();
                AssetOverrideFixture();
                AssetNegatives();
                StatePersistence();
                StateBoundary();
                StateRootScope();
                Check(tagBefore == LayerPhysicsMapping.Hash(File.ReadAllBytes(realTag)) &&
                      dynamicsBefore == LayerPhysicsMapping.Hash(File.ReadAllBytes(realDynamics)),
                    "项目设置没被正反例改动（A5：只在临时副本上跑）");
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }
            finally
            {
                AssetDatabase.DeleteAsset(Parent);
                AssetDatabase.Refresh();
                if (Directory.Exists(StateDir)) Directory.Delete(StateDir, true);
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>batchmode 入口用：返回失败数，0 = 全过。</summary>
        public static int RunForBatchmode()
        {
            Run();
            return _fail;
        }

        /// <summary>batchmode 入口：跑正反例并按失败数退出。</summary>
        public static void BatchRun()
        {
            EditorApplication.Exit(RunForBatchmode() == 0 ? 0 : 1);
        }

        static void SettingsBoundary()
        {
            var layers = LayerPhysicsMapping.ReadLayers(File.ReadAllText("ProjectSettings/TagManager.asset"));
            Check(layers.Length == 32, $"当前 TagManager 有 32 层（{layers.Length}）");
            var expectedBefore = new[] { "Default", "TransparentFX", "Ignore Raycast", "", "Water", "UI", "", "",
                "LoadingStage", "LoadingUI", "Notice", "ScreenFrame" };
            bool unchanged = true;
            for (int i = 0; i < expectedBefore.Length; i++) unchanged &= layers[i] == expectedBefore[i];
            Check(unchanged, "0–11 现有层名仍是 JunoFramework 原值（A5）");
            Check(LayerPhysicsMapping.Table.Count == 22, $"映射表 22 条（{LayerPhysicsMapping.Table.Count}）");
            Check(LayerPhysicsMapping.Table.Select(e => e.Target).Distinct().Count() == 20,
                "映射表落到 20 个目标层（12–31）");
            Check(LayerPhysicsMapping.Table.Select(e => e.TargetName).Distinct().Count() == 20,
                "目标层名 20 个互不重复");
            Check(LayerPhysicsMapping.Table.Any(e => e.Source == 14 && e.TargetName == "Props") &&
                  LayerPhysicsMapping.Table.Any(e => e.Source == 21 && e.TargetName == "Terrain") &&
                  LayerPhysicsMapping.Table.Any(e => e.Source == 22 && e.TargetName == "Terrain"),
                "合并规则：Vehicles→Props、WaterGeometry/Terrain→Terrain");
            Check(LayerPhysicsMapping.FlythroughTag == "FlythroughCam", "标签 FlythroughCam 在映射数据里");
        }

        static void SettingsIdempotencyAndNegatives()
        {
            Directory.CreateDirectory(TempDir);
            string tag = TempDir + "/TagManager.asset";
            string dynamics = TempDir + "/DynamicsManager.asset";
            File.Copy("ProjectSettings/TagManager.asset", tag, true);
            File.Copy("ProjectSettings/DynamicsManager.asset", dynamics, true);
            MakeBaselineCopy(tag, dynamics);

            var first = LayerPhysicsMapping.ApplySettings(tag, dynamics);
            WriteReport("settings-first.json", first.ToJson());
            Check(first.Ok && first.Changed > 0, $"第一次套项目设置成功且有改动（changed={first.Changed}）");
            Check(first.LayerChanges.Count == 20, $"写了 20 个目标层名（{first.LayerChanges.Count}）");
            Check(first.TagChanges.Count == 1, $"补了 1 个标签（{first.TagChanges.Count}）");
            Check(first.MatrixChanges.Count > 0, $"至少改了一条矩阵边（{first.MatrixChanges.Count}）");

            var problems = LayerPhysicsMapping.ValidateSettings(tag, dynamics);
            Check(problems.Count == 0, $"套完后校验通过（{problems.Count} 个问题）" + string.Join(" | ", problems.Take(3)));

            string tagAfter1 = LayerPhysicsMapping.Hash(File.ReadAllBytes(tag));
            string dynamicsAfter1 = LayerPhysicsMapping.Hash(File.ReadAllBytes(dynamics));
            var layers = LayerPhysicsMapping.ReadLayers(File.ReadAllText(tag));
            Check(layers[12] == "Skybox" && layers[13] == "Player" && layers[22] == "Terrain" &&
                  layers[23] == "Enemy" && layers[31] == "Level", "目标层名落在 12–31 的约定位置");
            Check(layers[8] == "LoadingStage" && layers[9] == "LoadingUI" && layers[11] == "ScreenFrame",
                "8–11 的原层名没被覆盖（A5）");
            Check(LayerPhysicsMapping.ReadTags(File.ReadAllText(tag)).Count(t => t == "FlythroughCam") == 1,
                "FlythroughCam 只加一次");

            var second = LayerPhysicsMapping.ApplySettings(tag, dynamics);
            WriteReport("settings-second.json", second.ToJson());
            Check(second.Ok && second.Changed == 0,
                $"第二次套项目设置 changed=0（{second.Changed}）");
            Check(tagAfter1 == LayerPhysicsMapping.Hash(File.ReadAllBytes(tag)) &&
                  dynamicsAfter1 == LayerPhysicsMapping.Hash(File.ReadAllBytes(dynamics)),
                "第二次套设置文件字节没变（幂等）");

            // 负例 1：层名错位——Player 和 SetDressing 互换。
            string badTag = TempDir + "/TagManager-bad-layer.asset";
            File.Copy(tag, badTag, true);
            File.WriteAllText(badTag, SetLayer(File.ReadAllText(badTag), 13, "SetDressing"));
            File.WriteAllText(badTag, SetLayer(File.ReadAllText(badTag), 15, "Player"));
            var badLayer = LayerPhysicsMapping.ValidateSettings(badTag, dynamics);
            Expect("错位层名被抓到", badLayer, "层 13 应为 Player");
            Expect("错位层名被抓到（第二个）", badLayer, "层 15 应为 SetDressing");
            var badApply = LayerPhysicsMapping.ApplySettings(badTag, dynamics);
            Expect("占用层名时拒绝覆盖", badApply.Errors, "为避免覆盖现有层，停止");

            // 负例 2：标签缺失。
            string badTag2 = TempDir + "/TagManager-bad-tag.asset";
            File.WriteAllText(badTag2, File.ReadAllText(tag)
                .Replace("  - FlythroughCam\r\n", "").Replace("  - FlythroughCam\n", ""));
            Expect("缺标签被抓到", LayerPhysicsMapping.ValidateSettings(badTag2, dynamics), "标签 FlythroughCam 缺失");

            // 负例 3：矩阵错位——Player×Collider 被关、Player×Enemy 被打开。
            string badDynamics = TempDir + "/DynamicsManager-bad-matrix.asset";
            File.Copy(dynamics, badDynamics, true);
            uint[] rows = LayerPhysicsMapping.ReadMatrix(File.ReadAllText(badDynamics));
            rows[13] &= ~(1u << 28); rows[28] &= ~(1u << 13);
            rows[13] |= 1u << 23; rows[23] |= 1u << 13;
            File.WriteAllText(badDynamics, LayerPhysicsMapping.WriteMatrix(File.ReadAllText(badDynamics), rows));
            var badMatrix = LayerPhysicsMapping.ValidateSettings(tag, badDynamics);
            Expect("矩阵该碰的被关被抓到", badMatrix, "碰撞矩阵 Player(13) × Collider(28)：应为碰撞，实际忽略");
            Expect("矩阵该忽略的打开被抓到", badMatrix, "碰撞矩阵 Player(13) × Enemy(23)：应为忽略，实际碰撞");
            WriteReport("settings-negative.txt", string.Join("\n", badLayer.Concat(badMatrix).Distinct()));
        }

        static void MatrixRules()
        {
            Check(LayerPhysicsMapping.SourceMatrix.Length == 32, "示例矩阵 32 行");
            bool symmetric = true;
            for (int i = 0; i < 32; i++)
                for (int j = 0; j < 32; j++)
                    symmetric &= ((LayerPhysicsMapping.SourceMatrix[i] >> j) & 1) == ((LayerPhysicsMapping.SourceMatrix[j] >> i) & 1);
            Check(symmetric, "示例矩阵对称（读法正确，没有把字节序读反）");

            // 目标×8–11 的“保持现状”必须用混合基线测：全 1 基线会让任何实现都恒真。
            uint[] current = Enumerable.Repeat(uint.MaxValue, 32).ToArray();
            var mixedTargetProjectEdges = new List<KeyValuePair<int, int>>();
            int mixedOn = 0, mixedOff = 0;
            for (int a = 12; a < 32; a++)
                for (int b = 8; b <= 11; b++)
                {
                    bool on = ((a * 7 + b) % 3) != 0;
                    SetSymmetric(current, a, b, on);
                    mixedTargetProjectEdges.Add(new KeyValuePair<int, int>(a, b));
                    if (on) mixedOn++; else mixedOff++;
                }
            uint[] expected = LayerPhysicsMapping.ExpectedMatrix(current);
            Check(Bit(expected, 13, 28), "Player(13) 与 Collider(28) 碰撞");
            Check(!Bit(expected, 13, 23), "Player(13) 与 Enemy(23) 忽略");
            Check(Bit(expected, 23, 28), "Enemy(23) 与 Collider(28) 碰撞");
            Check(Bit(expected, 13, 29), "Player(13) 与 Checkpoint(29) 碰撞（触发器用）");
            Check(!Bit(expected, 13, 26), "Player(13) 与 Avoid(26) 忽略（负例触发器用）");
            Check(Bit(expected, 27, 24), "CameraCollider(27) 与 Cameras(24) 碰撞");
            Check(!Bit(expected, 27, 17), "CameraCollider(27) 与 Environment(17) 忽略");
            Check(Bit(expected, 25, 13), "Props(25) 与 Player(13) 碰撞（合并的 Vehicles）");
            Check(Bit(expected, 22, 13), "Terrain(22) 与 Player(13) 碰撞（合并的 WaterGeometry）");
            Check(!Bit(expected, 28, 20), "Collider(28) 与 Effects(20) 忽略");
            Check(Bit(expected, 28, 0) && !Bit(expected, 13, 0), "公共内置层按示例翻译：Collider×Default 碰、Player×Default 忽略");
            Check(mixedOn > 0 && mixedOff > 0 && mixedTargetProjectEdges.All(p =>
                      Bit(expected, p.Key, p.Value) == (((p.Key * 7 + p.Value) % 3) != 0)),
                $"目标层 × JunoFramework 专有 8–11 的 80 条边保持输入矩阵现状（混合基线：{mixedOn} 开 / {mixedOff} 关，A5）");

            string matrixYaml = "  m_LayerCollisionMatrix: " + new string('f', 256) + "\n";
            uint[] roundtrip = LayerPhysicsMapping.ReadMatrix(LayerPhysicsMapping.WriteMatrix(matrixYaml, expected));
            Check(roundtrip.SequenceEqual(expected), "矩阵写回再读回来完全一致（256 位含对角线）");
        }

        static void AssetFixture()
        {
            CreateFixture();
            string emptyScene = Root + "/Empty.unity";
            string emptyPrefab = Root + "/Empty.prefab";
            string fixture = Root + "/Fixture.prefab";
            string emptySceneHash = LayerPhysicsMapping.Hash(File.ReadAllBytes(emptyScene));
            string emptyPrefabHash = LayerPhysicsMapping.Hash(File.ReadAllBytes(emptyPrefab));

            var first = LayerPhysicsMapping.ApplyAssets(Root, StatePath);
            WriteReport("assets-first.json", first.ToJson());
            Check(first.Ok && first.ChangedFiles == 1, $"第一次只改有内容的预制体（changed={first.ChangedFiles}）");
            Check(first.LayerValues == 7, $"改了 7 个 GameObject 的层（{first.LayerValues}）");
            Check(first.MaskFields == 3, $"改了 3 个 LayerMask 字段（相机 + Rigidbody 收/排，{first.MaskFields}）");
            Check(first.SampleLayerValues.OrderBy(v => v).SequenceEqual(new[] { 8, 9, 10, 11, 14, 16, 21 }),
                "改到的源层正好是 8/9/10/11/14/16/21：" + string.Join(",", first.SampleLayerValues));
            Check(first.TargetLayerValues.OrderBy(v => v).SequenceEqual(new[] { 12, 13, 14, 15, 17, 22, 25 }),
                "落到的目标层正好是 12/13/14/15/17/22/25：" + string.Join(",", first.TargetLayerValues));
            Check(emptySceneHash == LayerPhysicsMapping.Hash(File.ReadAllBytes(emptyScene)) &&
                  emptyPrefabHash == LayerPhysicsMapping.Hash(File.ReadAllBytes(emptyPrefab)),
                "空场景和空预制体字节没变");

            AssetDatabase.ImportAsset(fixture, ImportAssetOptions.ForceUpdate);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(fixture);
            Check(prefab != null, "映射后的预制体能被 Unity 读出来");
            if (prefab != null)
            {
                var go = prefab.GetComponentsInChildren<Transform>(true).ToDictionary(t => t.name, t => t.gameObject);
                Check(LayerOf(go, "Skybox") == 12 && LayerOf(go, "Player") == 13 &&
                      LayerOf(go, "PostProcessing") == 14 && LayerOf(go, "SetDressing") == 15 &&
                      LayerOf(go, "Vehicles") == 25 && LayerOf(go, "Environment") == 17 &&
                      LayerOf(go, "WaterGeometry") == 22 && LayerOf(go, "Terrain") == 22,
                    "Unity 读回的 m_Layer：8→12、9→13、10→14、11→15、14→25、16→17、21/22→22");
                var camera = prefab.GetComponentInChildren<Camera>(true);
                Check(camera != null && camera.cullingMask == ExpectedCullingMask(),
                    $"相机 cullingMask 按位翻译（实际 {(camera != null ? camera.cullingMask.ToString("x8") : "无")}，期望 {ExpectedCullingMask().ToString("x8")}）");
                var body = prefab.GetComponentsInChildren<Rigidbody>(true).FirstOrDefault();
                Check(body != null && body.includeLayers == ((1 << 12) | (1 << 13) | (1 << 25)),
                    $"Rigidbody includeLayers 按位翻译（实际 {(body != null ? ((int)body.includeLayers).ToString("x8") : "无")}）");
                Check(body != null && body.excludeLayers == ((1 << 17) | (1 << 22)),
                    $"Rigidbody excludeLayers 按位翻译（实际 {(body != null ? ((int)body.excludeLayers).ToString("x8") : "无")}）");
            }

            var second = LayerPhysicsMapping.ApplyAssets(Root, StatePath);
            WriteReport("assets-second.json", second.ToJson());
            Check(second.Ok && second.ChangedFiles == 0 && second.UnchangedFiles >= 3,
                $"第二次跑资产 changed=0（changed={second.ChangedFiles}, unchanged={second.UnchangedFiles}）");
            var validate = LayerPhysicsMapping.ValidateAssets(Root, StatePath);
            Check(validate.Count == 0, $"映射后资产校验通过（{validate.Count} 个问题）" + string.Join(" | ", validate.Take(3)));

            // 负例 4：映射后又改文件，工具拒绝再次平移，避免层号被移两次。
            string original = File.ReadAllText(fixture);
            File.WriteAllText(fixture, original.Replace("m_Layer: 12", "m_Layer: 10"));
            var tampered = LayerPhysicsMapping.ApplyAssets(Root, StatePath);
            Expect("映射后改动被拒绝再平移", tampered.Errors, "映射后又被改过");
            File.WriteAllText(fixture, original);
        }


        /// <summary>Windows 下同一内容根用大小写不同的写法重跑：不二次平移、Changed=0、校验 0 问题。</summary>
        static void CaseInsensitiveRoot()
        {
            string root = Parent + "/__CaseProbe__";
            string probe = root + "/CaseProbe.prefab";
            string statePath = StateDir + "/case-state.json";
            CreateLayerProbe(root, "CaseProbe");
            var first = LayerPhysicsMapping.ApplyAssets(root, statePath);
            WriteReport("case-first.json", first.ToJson());
            Check(first.Ok && first.ChangedFiles == 1, $"大小写根：第一次映射 11→15（changed={first.ChangedFiles}）");
            string afterHash = LayerPhysicsMapping.Hash(File.ReadAllBytes(probe));
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Check(true, "大小写根：非 Windows 平台按原路径比较（跳过大小写重跑）");
                return;
            }

            string lowerAbsolute = Application.dataPath.Replace('\\', '/').ToLowerInvariant()
                                   + "/__LayerPhysicsMappingCheckTest/__CaseProbe__";
            var second = LayerPhysicsMapping.ApplyAssets(lowerAbsolute, statePath);
            WriteReport("case-second.json", second.ToJson());
            Check(second.Ok && second.ChangedFiles == 0 && second.UnchangedFiles == 1,
                $"大小写根：小写绝对路径重跑 changed=0（changed={second.ChangedFiles}, unchanged={second.UnchangedFiles}）");
            Check(afterHash == LayerPhysicsMapping.Hash(File.ReadAllBytes(probe)),
                "大小写根：重跑文件字节不变（没有二次平移）");
            Check(LayerPhysicsMapping.ValidateAssets(lowerAbsolute, statePath).Count == 0,
                "大小写根：小写绝对路径校验 0 问题");

            string lowerRelative = root.ToLowerInvariant();
            var third = LayerPhysicsMapping.ApplyAssets(lowerRelative, statePath, dryRun: true);
            WriteReport("case-third.json", third.ToJson());
            Check(third.Ok && third.ChangedFiles == 0 && third.UnchangedFiles == 1,
                $"大小写根：小写相对路径重跑 changed=0（changed={third.ChangedFiles}, unchanged={third.UnchangedFiles}）");
            Check(LayerPhysicsMapping.ValidateAssets(lowerRelative, statePath).Count == 0,
                "大小写根：小写相对路径校验 0 问题");
            Check(File.ReadAllText(statePath).Contains("Assets/__LayerPhysicsMappingCheckTest/__CaseProbe__/CaseProbe.prefab"),
                "大小写根：状态文件里的键仍是实际大小写（没有另存成第二个键）");
        }

        /// <summary>M2：真实预制体实例覆盖（propertyPath + value）的翻译、Unity 读回值和二次幂等。</summary>
        static void AssetOverrideFixture()
        {
            string prefabPath = OverrideRoot + "/OverrideSource.prefab";
            string scenePath = OverrideRoot + "/OverrideInstance.unity";
            CreateOverrideFixture();

            var first = LayerPhysicsMapping.ApplyAssets(OverrideRoot, OverrideStatePath);
            WriteReport("assets-override-first.json", first.ToJson());
            Check(first.Ok, "预制体实例覆盖：第一次映射无错误" + string.Join(" | ", first.Errors.Take(3)));
            Check(first.ChangedFiles == 2, $"源预制体和场景都改了（changed={first.ChangedFiles}）");
            Check(first.LayerValues == 1, $"源预制体直接 m_Layer=11 翻译 1 条（{first.LayerValues}）");
            Check(first.MaskFields == 3, $"源预制体直接 LayerMask 翻译 3 条（{first.MaskFields}）");
            Check(first.InstanceOverridesScanned == 4, $"识别 4 条实例覆盖对（{first.InstanceOverridesScanned}）");
            Check(first.InstanceLayerValues == 1, $"翻译实例 m_Layer 覆盖 1 条（{first.InstanceLayerValues}）");
            Check(first.InstanceMaskFields == 3, $"翻译实例遮罩覆盖 3 条（{first.InstanceMaskFields}）");

            string prefabText = File.ReadAllText(prefabPath);
            string sceneText = File.ReadAllText(scenePath);
            Check(Regex.IsMatch(prefabText, @"(?m)^\s*m_Layer:\s*15\s*$"), "源预制体的直接 m_Layer 11→15");
            Check(OverrideValue(sceneText, "m_Layer") == 25,
                $"实例覆盖的层 14→25（实际 {OverrideValue(sceneText, "m_Layer")}）");
            Check(OverrideValue(sceneText, "m_CullingMask.m_Bits") == ((1 << 12) | (1 << 22)),
                $"相机 cullingMask 实例覆盖按位翻译（实际 {OverrideValue(sceneText, "m_CullingMask.m_Bits")}）");
            Check(OverrideValue(sceneText, "m_IncludeLayers.m_Bits") == (1 << 13),
                $"Rigidbody includeLayers 实例覆盖按位翻译（实际 {OverrideValue(sceneText, "m_IncludeLayers.m_Bits")}）");
            Check(OverrideValue(sceneText, "m_ExcludeLayers.m_Bits") == (1 << 17),
                $"Rigidbody excludeLayers 实例覆盖按位翻译（实际 {OverrideValue(sceneText, "m_ExcludeLayers.m_Bits")}）");

            AssetDatabase.ImportAsset(prefabPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceUpdate);
            Scene loaded = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            try
            {
                var child = loaded.GetRootGameObjects()
                    .SelectMany(g => g.GetComponentsInChildren<Transform>(true))
                    .FirstOrDefault(t => t.name == "OverrideChild");
                Check(child != null && child.gameObject.layer == 25,
                    $"Unity 读回的实例层=25（实际 {(child != null ? child.gameObject.layer : -1)}）");
                var camera = child != null ? child.GetComponent<Camera>() : null;
                Check(camera != null && camera.cullingMask == ((1 << 12) | (1 << 22)),
                    $"Unity 读回的实例 cullingMask 按位翻译（实际 {(camera != null ? camera.cullingMask.ToString("x8") : "无")}）");
                var body = child != null ? child.GetComponent<Rigidbody>() : null;
                Check(body != null && body.includeLayers == (1 << 13),
                    $"Unity 读回的实例 includeLayers 按位翻译（实际 {(body != null ? ((int)body.includeLayers).ToString("x8") : "无")}）");
                Check(body != null && body.excludeLayers == (1 << 17),
                    $"Unity 读回的实例 excludeLayers 按位翻译（实际 {(body != null ? ((int)body.excludeLayers).ToString("x8") : "无")}）");
            }
            finally
            {
                EditorSceneManager.CloseScene(loaded, true);
            }

            string prefabAfter = LayerPhysicsMapping.Hash(File.ReadAllBytes(prefabPath));
            string sceneAfter = LayerPhysicsMapping.Hash(File.ReadAllBytes(scenePath));
            var second = LayerPhysicsMapping.ApplyAssets(OverrideRoot, OverrideStatePath);
            WriteReport("assets-override-second.json", second.ToJson());
            Check(second.Ok && second.ChangedFiles == 0 && second.UnchangedFiles == 2,
                $"预制体实例覆盖第二次 changed=0（changed={second.ChangedFiles}, unchanged={second.UnchangedFiles}）");
            Check(prefabAfter == LayerPhysicsMapping.Hash(File.ReadAllBytes(prefabPath)) &&
                  sceneAfter == LayerPhysicsMapping.Hash(File.ReadAllBytes(scenePath)),
                "预制体实例覆盖第二次文件字节没变（幂等）");
            var validate = LayerPhysicsMapping.ValidateAssets(OverrideRoot, OverrideStatePath);
            Check(validate.Count == 0, $"预制体实例覆盖映射后校验通过（{validate.Count} 个问题）" +
                                       string.Join(" | ", validate.Take(3)));
        }

        static void CreateOverrideFixture()
        {
            Directory.CreateDirectory(OverrideRoot);
            AssetDatabase.Refresh();

            var source = new GameObject("OverrideSource");
            var child = Add(source, "OverrideChild", 11);
            child.AddComponent<Camera>().cullingMask = (1 << 14) | (1 << 21);
            var body = child.AddComponent<Rigidbody>();
            body.includeLayers = 1 << 14;
            body.excludeLayers = 1 << 21;
            PrefabUtility.SaveAsPrefabAsset(source, OverrideRoot + "/OverrideSource.prefab");
            Object.DestroyImmediate(source);
            AssetDatabase.Refresh();

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(OverrideRoot + "/OverrideSource.prefab");
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            var instanceChild = instance.transform.Find("OverrideChild").gameObject;
            instanceChild.layer = 14;
            instanceChild.GetComponent<Camera>().cullingMask = (1 << 8) | (1 << 22);
            var instanceBody = instanceChild.GetComponent<Rigidbody>();
            instanceBody.includeLayers = 1 << 9;
            instanceBody.excludeLayers = 1 << 16; // 与源预制体的 21 不同，才算实例覆盖
            EditorSceneManager.SaveScene(scene, OverrideRoot + "/OverrideInstance.unity");
            EditorSceneManager.CloseScene(scene, true);
            AssetDatabase.Refresh();

            Check(File.ReadAllText(OverrideRoot + "/OverrideInstance.unity").Contains("propertyPath: m_Layer"),
                "fixture 场景真的写出了 propertyPath: m_Layer 实例覆盖（不是直接 m_Layer）");
        }

        /// <summary>S1：状态文件默认在 Library 外；清 Library 后重跑仍 changed=0，放 Library 里则会二次平移（对照）。</summary>
        static void StatePersistence()
        {
            Check(LayerPhysicsMapping.DefaultStatePath.Replace('\\', '/') ==
                  "ProjectSettings/JunoFramework/4a-layer-mapping-state.json" &&
                  !LayerPhysicsMapping.DefaultStatePath.StartsWith("Library/", StringComparison.OrdinalIgnoreCase),
                $"默认状态文件在 Library 外（{LayerPhysicsMapping.DefaultStatePath}）");

            string persistRoot = Parent + "/__StatePersist__";
            string volatileRoot = Parent + "/__StateVolatile__";
            CreateLayerProbe(persistRoot, "PersistentProbe");
            CreateLayerProbe(volatileRoot, "VolatileProbe");

            var firstPersist = LayerPhysicsMapping.ApplyAssets(persistRoot, PersistentStatePath);
            Check(firstPersist.Ok && firstPersist.ChangedFiles == 1,
                $"持久路径第一次映射 11→15（changed={firstPersist.ChangedFiles}）");
            string persistedPath = persistRoot + "/PersistentProbe.prefab";
            string persistedAfter = LayerPhysicsMapping.Hash(File.ReadAllBytes(persistedPath));

            // 模拟清 Library：删掉本用例在 Library 下的临时目录（真实 Library 不能整体删）。状态在 ProjectSettings 下，不受影响。
            if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true);
            var secondPersist = LayerPhysicsMapping.ApplyAssets(persistRoot, PersistentStatePath);
            Check(secondPersist.Ok && secondPersist.ChangedFiles == 0 && secondPersist.UnchangedFiles == 1,
                $"清掉 Library 后重跑仍 changed=0（changed={secondPersist.ChangedFiles}, unchanged={secondPersist.UnchangedFiles}）");
            Check(persistedAfter == LayerPhysicsMapping.Hash(File.ReadAllBytes(persistedPath)),
                "清掉 Library 后重跑文件字节没变（没有被二次平移）");

            // 对照：状态放 Library 里，被清掉后同一内容会被再平移一次（11→15→16）。
            var firstVolatile = LayerPhysicsMapping.ApplyAssets(volatileRoot, VolatileStatePath);
            Check(firstVolatile.Ok && firstVolatile.ChangedFiles == 1, "对照：状态放 Library 第一次也映射 11→15");
            if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true);
            var secondVolatile = LayerPhysicsMapping.ApplyAssets(volatileRoot, VolatileStatePath);
            Check(secondVolatile.ChangedFiles == 1,
                $"对照：状态放 Library 被清后会二次平移（changed={secondVolatile.ChangedFiles}）");
            Check(Regex.IsMatch(File.ReadAllText(volatileRoot + "/VolatileProbe.prefab"), @"(?m)^\s*m_Layer:\s*16\s*$"),
                "对照：层已从 15 再平移成 16，证明状态路径选择有意义");
        }

        static void CreateLayerProbe(string root, string name)
        {
            Directory.CreateDirectory(root);
            var go = new GameObject(name);
            go.layer = 11;
            PrefabUtility.SaveAsPrefabAsset(go, root + "/" + name + ".prefab");
            Object.DestroyImmediate(go);
            AssetDatabase.Refresh();
        }

        /// <summary>S2：状态文件存在但空/截断/条目数对不上时必须拒绝，不能当空状态把已映射的层再平移；删掉坏状态后能 reset。</summary>
        static void StateBoundary()
        {
            string root = Parent + "/__StateBoundary__";
            CreateLayerProbe(root, "BoundaryProbe");
            string probePath = root + "/BoundaryProbe.prefab";
            string before = LayerPhysicsMapping.Hash(File.ReadAllBytes(probePath));

            Directory.CreateDirectory(StateDir);
            File.WriteAllText(BoundaryStatePath, "");
            var empty = LayerPhysicsMapping.ApplyAssets(root, BoundaryStatePath);
            WriteReport("state-empty.json", empty.ToJson());
            Check(!empty.Ok, "空状态文件被拒绝（没有当成没映射过）");
            Expect("空状态文件报出 reset 步骤", empty.Errors, "状态文件是空的");
            Check(before == LayerPhysicsMapping.Hash(File.ReadAllBytes(probePath)),
                "空状态文件被拒绝时内容字节没变");
            Expect("校验也拒绝空状态文件", LayerPhysicsMapping.ValidateAssets(root, BoundaryStatePath), "状态文件是空的");

            File.WriteAllText(BoundaryStatePath,
                "{\"version\": \"4a-p2-v1\", \"root\": \"Assets\", \"files\": { \"Assets/x.prefab\": { \"before\": \"ab\"");
            var truncated = LayerPhysicsMapping.ApplyAssets(root, BoundaryStatePath);
            WriteReport("state-truncated.json", truncated.ToJson());
            Check(!truncated.Ok, "截断的状态文件被拒绝");
            Expect("截断状态文件报出完整性", truncated.Errors, "不是完整的 JSON");
            Check(before == LayerPhysicsMapping.Hash(File.ReadAllBytes(probePath)),
                "截断状态文件被拒绝时内容字节没变");

            File.WriteAllText(BoundaryStatePath,
                "{\"version\": \"4a-p2-v1\", \"root\": \"Assets\", \"files\": {\n" +
                "  \"Assets/x.prefab\": {\"before\": \"aa\", \"after\": \"bb\"},\n" +
                "  \"Assets/y.prefab\": {\"before\": \"cc\"}\n" +
                "}}");
            var mismatch = LayerPhysicsMapping.ApplyAssets(root, BoundaryStatePath);
            WriteReport("state-mismatch.json", mismatch.ToJson());
            Check(!mismatch.Ok, "条目数对不上的状态文件被拒绝");
            Expect("条目数对不上报出原因", mismatch.Errors, "条目数对不上");
            Check(before == LayerPhysicsMapping.Hash(File.ReadAllBytes(probePath)),
                "条目数对不上的状态文件被拒绝时内容字节没变");

            File.Delete(BoundaryStatePath);
            var reset = LayerPhysicsMapping.ApplyAssets(root, BoundaryStatePath);
            WriteReport("state-reset.json", reset.ToJson());
            Check(reset.Ok && reset.ChangedFiles == 1,
                $"删掉坏状态文件后能重置重跑（changed={reset.ChangedFiles}）");
            Check(Regex.IsMatch(File.ReadAllText(probePath), @"(?m)^\s*m_Layer:\s*15\s*$"),
                "重置后层 11→15（没有被坏状态挡住，也没有二次平移）");
        }

        /// <summary>S3：状态根与本次根必须一致/互相包含；完整根→子根→完整根不丢根外条目、不二次平移；不相交的根拒绝。</summary>
        static void StateRootScope()
        {
            string root = Parent + "/__StateScope__";
            string subRoot = root + "/Sub";
            CreateLayerProbe(root, "OuterProbe");
            CreateLayerProbe(subRoot, "InnerProbe");
            string outerPath = root + "/OuterProbe.prefab";
            string innerPath = subRoot + "/InnerProbe.prefab";

            var fullFirst = LayerPhysicsMapping.ApplyAssets(root, ScopeStatePath);
            WriteReport("state-scope-full-first.json", fullFirst.ToJson());
            Check(fullFirst.Ok && fullFirst.ChangedFiles == 2,
                $"状态根：完整根第一次映射 2 个文件（changed={fullFirst.ChangedFiles}）");
            string outerAfter = LayerPhysicsMapping.Hash(File.ReadAllBytes(outerPath));
            string innerAfter = LayerPhysicsMapping.Hash(File.ReadAllBytes(innerPath));
            Check(File.ReadAllText(ScopeStatePath).Contains("OuterProbe.prefab") &&
                  File.ReadAllText(ScopeStatePath).Contains("InnerProbe.prefab"),
                "状态文件同时记了根和子目录里的文件");

            var sub = LayerPhysicsMapping.ApplyAssets(subRoot, ScopeStatePath);
            WriteReport("state-scope-sub.json", sub.ToJson());
            Check(sub.Ok && sub.ChangedFiles == 0 && sub.UnchangedFiles == 1,
                $"状态根：子根重跑 changed=0（changed={sub.ChangedFiles}, unchanged={sub.UnchangedFiles}）");
            Check(sub.PreservedOutsideFiles == 1, $"子根重跑保留根外条目 1 条（{sub.PreservedOutsideFiles}）");
            Check(File.ReadAllText(ScopeStatePath).Contains("OuterProbe.prefab") &&
                  File.ReadAllText(ScopeStatePath).Contains("InnerProbe.prefab"),
                "子根重跑后状态仍保留根外条目");
            Check(LayerPhysicsMapping.ValidateAssets(subRoot, ScopeStatePath).Count == 0, "子根校验通过");
            Check(outerAfter == LayerPhysicsMapping.Hash(File.ReadAllBytes(outerPath)) &&
                  innerAfter == LayerPhysicsMapping.Hash(File.ReadAllBytes(innerPath)),
                "子根重跑文件字节没变");

            var fullSecond = LayerPhysicsMapping.ApplyAssets(root, ScopeStatePath);
            WriteReport("state-scope-full-second.json", fullSecond.ToJson());
            Check(fullSecond.Ok && fullSecond.ChangedFiles == 0 && fullSecond.UnchangedFiles == 2,
                $"状态根：完整根再跑 changed=0（changed={fullSecond.ChangedFiles}, unchanged={fullSecond.UnchangedFiles}）");
            Check(fullSecond.PreservedOutsideFiles == 0,
                $"完整根再跑没有根外条目（{fullSecond.PreservedOutsideFiles}）");
            Check(outerAfter == LayerPhysicsMapping.Hash(File.ReadAllBytes(outerPath)) &&
                  innerAfter == LayerPhysicsMapping.Hash(File.ReadAllBytes(innerPath)),
                "完整根再跑文件字节没变（没有二次平移）");

            string other = Parent + "/__StateScopeOther__";
            CreateLayerProbe(other, "OtherProbe");
            string otherPath = other + "/OtherProbe.prefab";
            string otherBefore = LayerPhysicsMapping.Hash(File.ReadAllBytes(otherPath));
            var disjoint = LayerPhysicsMapping.ApplyAssets(other, ScopeStatePath);
            WriteReport("state-scope-disjoint.json", disjoint.ToJson());
            Check(!disjoint.Ok, "不相交的根被拒绝");
            Expect("不相交的根报出原因", disjoint.Errors, "不是同一个根");
            Check(otherBefore == LayerPhysicsMapping.Hash(File.ReadAllBytes(otherPath)),
                "不相交的根被拒绝时内容字节没变");
        }

        static void AssetNegatives()
        {
            Directory.CreateDirectory(NegativeRoot);
            var bad = new GameObject("BadEmptyLayer");
            bad.layer = 12; // 示例里 12 是空层，不应出现在资产里
            string badPath = NegativeRoot + "/BadEmptyLayer.prefab";
            PrefabUtility.SaveAsPrefabAsset(bad, badPath);
            Object.DestroyImmediate(bad);

            // 负例：预制体实例覆盖也要被识别——层覆盖和遮罩覆盖都指向空层 12。
            var badSource = new GameObject("BadOverrideSource");
            var badChild = Add(badSource, "BadChild", 0);
            badChild.AddComponent<Camera>().cullingMask = 1;
            PrefabUtility.SaveAsPrefabAsset(badSource, NegativeRoot + "/BadOverrideSource.prefab");
            Object.DestroyImmediate(badSource);
            AssetDatabase.Refresh();

            var badPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(NegativeRoot + "/BadOverrideSource.prefab");
            var badScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var badInstance = (GameObject)PrefabUtility.InstantiatePrefab(badPrefab, badScene);
            var badInstanceChild = badInstance.transform.Find("BadChild").gameObject;
            badInstanceChild.layer = 12;
            badInstanceChild.GetComponent<Camera>().cullingMask = 1 << 12;
            EditorSceneManager.SaveScene(badScene, NegativeRoot + "/BadOverride.unity");
            EditorSceneManager.CloseScene(badScene, true);
            AssetDatabase.Refresh();

            var report = LayerPhysicsMapping.ApplyAssets(NegativeRoot, NegativeStatePath);
            WriteReport("assets-negative.json", report.ToJson());
            Expect("空层 12 出现在资产里被抓到", report.Errors, "m_Layer=12 在示例里是空层");
            Expect("预制体实例 m_Layer=12 被抓到", report.Errors, "预制体实例覆盖 m_Layer=12 在示例里是空层");
            Expect("预制体实例遮罩含空层 12 被抓到", report.Errors, "预制体实例覆盖 m_CullingMask.m_Bits：遮罩含未映射层 12");
            Check(!report.Ok, "有未映射空层时报告不是 Ok");

            var noState = LayerPhysicsMapping.ValidateAssets(NegativeRoot, TempDir + "/missing-state.json");
            Expect("没有状态文件时校验报未映射", noState, "没有可用的映射状态");
        }

        static void CreateFixture()
        {
            AssetDatabase.DeleteAsset(Parent);
            Directory.CreateDirectory(Root);
            AssetDatabase.Refresh();

            // batchmode 默认停在一个没有路径的空场景上，这样的场景没保存时不能加建场景；
            // 先把它存进 Temp（不在 Assets 里，不会进项目），内容原样保留。
            Scene active = SceneManager.GetActiveScene();
            if (string.IsNullOrEmpty(active.path))
            {
                Directory.CreateDirectory("Temp");
                EditorSceneManager.SaveScene(active, "Temp/4aG5P2CheckTestUntitled.unity");
                Debug.Log($"{Tag} 先把当前未命名场景存到 Temp，避免加建 fixture 场景时报错");
            }

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            EditorSceneManager.SaveScene(scene, Root + "/Empty.unity");
            EditorSceneManager.CloseScene(scene, true);

            var empty = new GameObject("Empty");
            PrefabUtility.SaveAsPrefabAsset(empty, Root + "/Empty.prefab");
            Object.DestroyImmediate(empty);

            var root = new GameObject("LayerFixture");
            Add(root, "Skybox", 8);
            Add(root, "Player", 9);
            Add(root, "Vehicles", 14);
            Add(root, "Environment", 16);
            Add(root, "WaterGeometry", 21);
            Add(root, "Terrain", 22);
            Add(root, "CameraCollider", 27);
            Add(root, "Collider", 28);
            var camGo = Add(root, "PostProcessing", 10);
            var camera = camGo.AddComponent<Camera>();
            camera.cullingMask = (1 << 8) | (1 << 9) | (1 << 10) | (1 << 11) |
                                 (1 << 14) | (1 << 16) | (1 << 21) | (1 << 22) | (1 << 25);
            var dressing = Add(root, "SetDressing", 11);
            dressing.AddComponent<BoxCollider>();
            var body = root.transform.Find("Player").gameObject.AddComponent<Rigidbody>();
            body.includeLayers = (1 << 8) | (1 << 9) | (1 << 14);
            body.excludeLayers = (1 << 16) | (1 << 21) | (1 << 22);
            PrefabUtility.SaveAsPrefabAsset(root, Root + "/Fixture.prefab");
            Object.DestroyImmediate(root);
            AssetDatabase.Refresh();
        }

        static GameObject Add(GameObject parent, string name, int layer)
        {
            var go = new GameObject(name);
            go.layer = layer;
            go.transform.SetParent(parent.transform, false);
            return go;
        }

        static int ExpectedCullingMask() =>
            (1 << 12) | (1 << 13) | (1 << 14) | (1 << 15) | (1 << 17) | (1 << 22) | (1 << 25);

        static int LayerOf(Dictionary<string, GameObject> go, string name) =>
            go.TryGetValue(name, out GameObject found) ? found.layer : -1;

        static bool Bit(uint[] matrix, int a, int b) => ((matrix[a] >> b) & 1) != 0;

        static void SetSymmetric(uint[] matrix, int a, int b, bool value)
        {
            uint maskA = 1u << b, maskB = 1u << a;
            if (value)
            {
                matrix[a] |= maskA;
                matrix[b] |= maskB;
            }
            else
            {
                matrix[a] &= ~maskA;
                matrix[b] &= ~maskB;
            }
        }

        /// <summary>读预制体实例覆盖：propertyPath 后同一项的 value（没有返回 null）。</summary>
        static long? OverrideValue(string text, string property)
        {
            var m = Regex.Match(text, @"propertyPath:[ \t]*" + Regex.Escape(property) +
                                      @"[ \t]*\r?\n[ \t]*value:[ \t]*(-?\d+)");
            return m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : (long?)null;
        }

        /// <summary>把复制来的项目设置还原成 4a 前的基线：12–31 空、无 FlythroughCam、矩阵全开。</summary>
        static void MakeBaselineCopy(string tag, string dynamics)
        {
            string text = File.ReadAllText(tag);
            for (int i = 12; i < 32; i++) text = SetLayer(text, i, "");
            text = text.Replace("  - FlythroughCam\r\n", "").Replace("  - FlythroughCam\n", "");
            File.WriteAllText(tag, text);
            string matrix = File.ReadAllText(dynamics);
            File.WriteAllText(dynamics, LayerPhysicsMapping.WriteMatrix(matrix,
                Enumerable.Repeat(uint.MaxValue, 32).ToArray()));
        }

        static string SetLayer(string text, int index, string name)
        {
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            int start = lines.FindIndex(l => l == "  layers:");
            if (start < 0 || start + 1 + index >= lines.Count) throw new InvalidDataException("找不到 layers 行");
            lines[start + 1 + index] = "  - " + name;
            string result = string.Join(nl, lines);
            return text.EndsWith("\n") && !result.EndsWith(nl) ? result + nl : result;
        }

        static void Expect(string name, IEnumerable<string> problems, string substring)
        {
            string text = string.Join("\n", problems.Where(p => p != null));
            Check(text.Contains(substring), $"{name}（要含「{substring}」）：{text}");
        }

        static void WriteReport(string name, string content)
        {
            Directory.CreateDirectory(_reportDir);
            File.WriteAllText(Path.Combine(_reportDir, name), content, new UTF8Encoding(false));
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
