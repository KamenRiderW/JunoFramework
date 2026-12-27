using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 3D 示例工程的层、标签和碰撞矩阵映射：按固定表幂等写项目设置和内容根资产，并生成可核对的报告。
    /// </summary>
    public static class LayerPhysicsMapping
    {
        public const string StateVersion = "4a-p2-v1";
        public const string FlythroughTag = "FlythroughCam";

        /// <summary>映射状态文件。放在 ProjectSettings 下，清 Library/干净 checkout 不会丢；丢了会把已映射的层再平移一次。</summary>
        public const string DefaultStatePath = "ProjectSettings/JunoFramework/4a-layer-mapping-state.json";

        /// <summary>预制体实例里以 propertyPath 覆盖的 LayerMask 字段（Unity 2022 写成 m_X.m_Bits，旧版可能直接写 m_X）。</summary>
        static readonly string[] MaskPropertyPaths =
        {
            "m_CullingMask.m_Bits", "m_CullingMask",
            "m_IncludeLayers.m_Bits", "m_IncludeLayers",
            "m_ExcludeLayers.m_Bits", "m_ExcludeLayers",
        };

        /// <summary>示例自定义层 → JunoFramework 层。22 个源层，Vehicles 并入 Props、WaterGeometry 并入 Terrain。</summary>
        public static readonly LayerMapEntry[] LayerTable =
        {
            new LayerMapEntry(8, "Skybox", 12, "Skybox"),
            new LayerMapEntry(9, "Player", 13, "Player"),
            new LayerMapEntry(10, "PostProcessing", 14, "PostProcessing"),
            new LayerMapEntry(11, "SetDressing", 15, "SetDressing"),
            new LayerMapEntry(14, "Vehicles", 25, "Props"),
            new LayerMapEntry(15, "Navmesh", 16, "Navmesh"),
            new LayerMapEntry(16, "Environment", 17, "Environment"),
            new LayerMapEntry(17, "Characters", 18, "Characters"),
            new LayerMapEntry(18, "Vegetation", 19, "Vegetation"),
            new LayerMapEntry(19, "Effects", 20, "Effects"),
            new LayerMapEntry(20, "Ragdoll", 21, "Ragdoll"),
            new LayerMapEntry(21, "WaterGeometry", 22, "Terrain"),
            new LayerMapEntry(22, "Terrain", 22, "Terrain"),
            new LayerMapEntry(23, "Enemy", 23, "Enemy"),
            new LayerMapEntry(24, "Cameras", 24, "Cameras"),
            new LayerMapEntry(25, "Props", 25, "Props"),
            new LayerMapEntry(26, "Avoid", 26, "Avoid"),
            new LayerMapEntry(27, "CameraCollider", 27, "CameraCollider"),
            new LayerMapEntry(28, "Collider", 28, "Collider"),
            new LayerMapEntry(29, "Checkpoint", 29, "Checkpoint"),
            new LayerMapEntry(30, "DoNotDraw", 30, "DoNotDraw"),
            new LayerMapEntry(31, "Level", 31, "Level"),
        };

        /// <summary>JunoFramework 0–7 内置层；示例同名，只用来核对矩阵的公共边。</summary>
        public static readonly string[] BuiltInLayerNames =
        {
            "Default", "TransparentFX", "Ignore Raycast", "", "Water", "UI", "", "",
        };

        /// <summary>JunoFramework 已有的 8–11 自定义层。它们与新增层的矩阵关系保持 JunoFramework 现状（A5）。</summary>
        public const int ProjectOnlyLayerFirst = 8;
        public const int ProjectOnlyLayerLast = 11;

        /// <summary>示例的 32×32 碰撞矩阵，每行一个 uint（位 N = 与层 N 碰撞）。</summary>
        public static readonly uint[] SourceMatrix =
        {
            0x100000c8, 0x100000c8, 0x100000c8, 0xffffffff, 0x100002c8, 0x100000c8, 0xffffffff, 0xffffffff,
            0x100000c8, 0xb16740d8, 0x100000c8, 0x100000c8, 0x100000c8, 0x100000c8, 0x119202c8, 0x100000c8,
            0x119a02c8, 0x91d742c8, 0x119202c8, 0x000900c8, 0x90c740c8, 0x100002c8, 0x919202c8, 0x91d740c8,
            0x98c742c8, 0x100000c8, 0x100000c8, 0x110000c8, 0xfff7ffff, 0x100002c8, 0x100000c8, 0x11d202c8,
        };

        public static readonly int[] TargetIndices = Enumerable.Range(12, 20).ToArray();

        // ---- 映射表查询 ----

        public static IReadOnlyList<LayerMapEntry> Table => LayerTable;

        public static int TargetOf(int source)
        {
            for (int i = 0; i < LayerTable.Length; i++)
                if (LayerTable[i].Source == source) return LayerTable[i].Target;
            return -1;
        }

        public static int[] SourcesOf(int target)
        {
            var list = new List<int>();
            for (int i = 0; i < LayerTable.Length; i++)
                if (LayerTable[i].Target == target) list.Add(LayerTable[i].Source);
            return list.ToArray();
        }

        public static string TargetName(int index)
        {
            for (int i = 0; i < LayerTable.Length; i++)
                if (LayerTable[i].Target == index) return LayerTable[i].TargetName;
            return null;
        }

        public static bool IsTargetLayer(int index) => index >= 12 && index <= 31;

        /// <summary>映射表的可读行，报告和文档引用同一份。</summary>
        public static IEnumerable<string> TableLines()
        {
            foreach (var e in LayerTable)
                yield return $"{e.SourceName}({e.Source}) -> {e.TargetName}({e.Target})";
        }

        // ---- 项目设置 ----

        /// <summary>
        /// 把层名、FlythroughCam 标签和碰撞矩阵写进 ProjectSettings。只写映射表要求的目标层（12–31）
        /// 与“目标层 × 公共层/目标层”的矩阵边；0–7 的层名、8–11 的现有层名和它们与新增层的矩阵边保持不变。
        /// 连续跑两次第二次返回 Changed=0；目标层已被别的名字占用时拒绝覆盖并报错。
        /// </summary>
        public static SettingsReport ApplySettings(string tagManagerPath = null, string dynamicsManagerPath = null)
        {
            tagManagerPath = tagManagerPath ?? "ProjectSettings/TagManager.asset";
            dynamicsManagerPath = dynamicsManagerPath ?? "ProjectSettings/DynamicsManager.asset";
            var report = new SettingsReport
            {
                TagPath = NormalizeAssetPath(tagManagerPath),
                DynamicsPath = NormalizeAssetPath(dynamicsManagerPath),
            };

            byte[] tagBefore = null, dynamicsBefore = null;
            try
            {
                tagBefore = File.ReadAllBytes(tagManagerPath);
                dynamicsBefore = File.ReadAllBytes(dynamicsManagerPath);
            }
            catch (Exception e)
            {
                report.Errors.Add($"读不到项目设置：{e.Message}");
                return report;
            }

            report.TagBeforeHash = Hash(tagBefore);
            report.DynamicsBeforeHash = Hash(dynamicsBefore);
            string tagText = Decode(tagBefore, out bool tagBom);
            string dynamicsText = Decode(dynamicsBefore, out bool dynamicsBom);

            string[] existingLayers;
            try
            {
                existingLayers = ReadLayers(tagText);
            }
            catch (Exception e)
            {
                report.Errors.Add($"解析 TagManager.asset 失败：{e.Message}");
                return report;
            }

            CheckTargetLayerNames(existingLayers, report);
            if (report.Errors.Count > 0) return report;

            var tags = ReadTags(tagText);
            if (!tags.Contains(FlythroughTag))
            {
                report.TagChanges.Add($"加标签 {FlythroughTag}");
                tags.Add(FlythroughTag);
            }

            var names = (string[])existingLayers.Clone();
            for (int i = 0; i < LayerTable.Length; i++)
            {
                var e = LayerTable[i];
                if (names[e.Target] != e.TargetName)
                {
                    report.LayerChanges.Add($"层 {e.Target}：{Display(names[e.Target])} -> {e.TargetName}");
                    names[e.Target] = e.TargetName;
                }
            }

            string newTagText = tags.Count == ReadTags(tagText).Count ? tagText : WriteTags(tagText, tags);
            string newTagText2 = WriteLayers(newTagText, names);

            uint[] matrix;
            try
            {
                matrix = ReadMatrix(dynamicsText);
            }
            catch (Exception e)
            {
                report.Errors.Add($"解析 DynamicsManager.asset 失败：{e.Message}");
                return report;
            }

            uint[] expected = ExpectedMatrix(matrix);
            var matrixDiff = DiffMatrix(matrix, expected);
            foreach (var d in matrixDiff) report.MatrixChanges.Add(d);
            string newDynamicsText = matrixDiff.Count == 0 ? dynamicsText : WriteMatrix(dynamicsText, expected);

            report.Changed = report.LayerChanges.Count + report.TagChanges.Count + report.MatrixChanges.Count;
            if (report.Changed > 0)
            {
                try
                {
                    if (newTagText2 != tagText)
                        File.WriteAllBytes(tagManagerPath, Encode(newTagText2, tagBom));
                    if (newDynamicsText != dynamicsText)
                        File.WriteAllBytes(dynamicsManagerPath, Encode(newDynamicsText, dynamicsBom));
                }
                catch (Exception e)
                {
                    report.Errors.Add($"写项目设置失败：{e.Message}");
                    return report;
                }
            }

            report.TagAfterHash = Hash(File.ReadAllBytes(tagManagerPath));
            report.DynamicsAfterHash = Hash(File.ReadAllBytes(dynamicsManagerPath));
            report.Ok = report.Errors.Count == 0;
            return report;
        }

        /// <summary>读项目设置并核对层名、标签、映射层之间的矩阵边；返回可读问题列表（空 = 通过）。</summary>
        public static List<string> ValidateSettings(string tagManagerPath = null, string dynamicsManagerPath = null)
        {
            tagManagerPath = tagManagerPath ?? "ProjectSettings/TagManager.asset";
            dynamicsManagerPath = dynamicsManagerPath ?? "ProjectSettings/DynamicsManager.asset";
            var problems = new List<string>();
            string tagText, dynamicsText;
            try
            {
                tagText = File.ReadAllText(tagManagerPath, Encoding.UTF8);
                dynamicsText = File.ReadAllText(dynamicsManagerPath, Encoding.UTF8);
            }
            catch (Exception e)
            {
                problems.Add($"读不到项目设置：{e.Message}");
                return problems;
            }

            string[] layers;
            try
            {
                layers = ReadLayers(tagText);
            }
            catch (Exception e)
            {
                problems.Add($"解析 TagManager.asset 失败：{e.Message}");
                return problems;
            }

            foreach (int target in TargetIndices)
            {
                string expected = TargetName(target);
                string actual = layers[target];
                if (actual != expected)
                    problems.Add($"层 {target} 应为 {expected}，实际是 {Display(actual)}");
            }

            if (!ReadTags(tagText).Contains(FlythroughTag))
                problems.Add($"标签 {FlythroughTag} 缺失");

            uint[] matrix;
            try
            {
                matrix = ReadMatrix(dynamicsText);
            }
            catch (Exception e)
            {
                problems.Add($"解析 DynamicsManager.asset 失败：{e.Message}");
                return problems;
            }

            uint[] expectedMatrix = ExpectedMatrix(matrix);
            foreach (var d in DiffMatrix(matrix, expectedMatrix)) problems.Add(d);
            return problems;
        }

        static void CheckTargetLayerNames(string[] layers, SettingsReport report)
        {
            var seen = new Dictionary<string, int>();
            for (int i = 0; i < layers.Length; i++)
            {
                string name = layers[i];
                if (string.IsNullOrEmpty(name)) continue;
                bool isTargetName = LayerTable.Any(e => e.TargetName == name);
                if (isTargetName && (i < 12 || !IsTargetLayer(i)))
                {
                    report.Errors.Add($"层 {i} 已占用 {name}：这个层名是映射目标，应先腾空或改回原层名");
                    continue;
                }
                if (seen.TryGetValue(name, out int other))
                    report.Errors.Add($"层 {other} 和 {i} 同名 {name}：Unity 不允许重名层");
                else seen[name] = i;
            }

            foreach (int target in TargetIndices)
            {
                string expected = TargetName(target);
                string actual = layers[target];
                if (!string.IsNullOrEmpty(actual) && actual != expected)
                    report.Errors.Add($"层 {target} 当前是 {actual}，不是空的也不是 {expected}；为避免覆盖现有层，停止");
            }
        }

        /// <summary>batchmode 入口：套一次项目设置，输出报告，按结果退出（0 = 成功）。</summary>
        public static void BatchApplySettings()
        {
            var report = ApplySettings();
            Debug.Log("[LayerPhysicsMapping] " + report.ToJson());
            EditorApplication.Exit(report.Ok ? 0 : 1);
        }

        /// <summary>batchmode 入口：连续套两次，输出两次的 changed，第二次必须 0。</summary>
        public static void BatchApplySettingsTwice()
        {
            var first = ApplySettings();
            var second = ApplySettings();
            Debug.Log("[LayerPhysicsMapping] FIRST " + first.ToJson());
            Debug.Log("[LayerPhysicsMapping] SECOND " + second.ToJson());
            Debug.Log($"[LayerPhysicsMapping] first.changed={first.Changed} second.changed={second.Changed}");
            EditorApplication.Exit(first.Ok && second.Ok && second.Changed == 0 ? 0 : 1);
        }

        /// <summary>batchmode 入口：核对真实项目设置，有问题非 0 退出。</summary>
        public static void BatchValidateSettings()
        {
            var problems = ValidateSettings();
            foreach (var p in problems) Debug.LogError("[LayerPhysicsMapping] " + p);
            Debug.Log($"[LayerPhysicsMapping] validate problems={problems.Count}");
            EditorApplication.Exit(problems.Count == 0 ? 0 : 1);
        }

        // ---- 内容资产 ----

        /// <summary>
        /// 把内容根下 .unity/.prefab 里的层和 LayerMask 按映射表改写：既改直接序列化的 m_Layer/m_Bits，
        /// 也改预制体实例覆盖（m_Modifications 里成对的 propertyPath: m_Layer/m_CullingMask.m_Bits 与 value:）。
        /// 状态文件记录每个文件映射前后的哈希：第二次跑不变的文件跳过，changed=0；映射后又改过的文件拒绝再次平移并报错。
        /// 状态文件存在但空/截断/条目数对不上时拒绝映射并给出 reset 步骤（不能当空状态重跑）；状态根与本次根
        /// 必须相等或互相包含，本次根更窄时根外条目原样保留，避免二次平移或丢记录。
        /// 不要对整个 Assets 跑（会改到现有框架资产），根为 Assets 时拒绝。
        /// </summary>
        public static AssetReport ApplyAssets(string root, string statePath = null, bool dryRun = false)
        {
            _diskCaseCache.Clear();
            statePath = statePath ?? DefaultStatePath;
            var report = new AssetReport { Root = NormalizeAssetPath(root), StatePath = NormalizeAssetPath(statePath) };
            string normalizedRoot = report.Root.TrimEnd('/');
            if (string.Equals(normalizedRoot, "Assets", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFullPath(root).TrimEnd('\\', '/'),
                    Path.GetFullPath("Assets").TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                report.Errors.Add("映射根不能是整个 Assets：只对导入的内容根（如 Assets/ThirdParty/3DGameKit）跑，避免改现有框架资产");
                return report;
            }
            if (!Directory.Exists(root))
            {
                report.Errors.Add($"映射根不存在：{root}");
                return report;
            }

            var oldState = ReadState(statePath, report);
            if (!oldState.Valid) return report;
            if (oldState.Version.Length > 0 && oldState.Version != StateVersion)
            {
                report.Errors.Add($"状态文件版本是 {oldState.Version}，本工具是 {StateVersion}；先核对旧映射，必要时把内容恢复成导入前的源文件，再删状态文件");
                return report;
            }

            // 状态文件只记一套根（可以是完整根或它的子根）。根不一致时拒绝，避免把根外条目丢掉后二次平移。
            string currentRoot = CanonicalAssetPath(normalizedRoot);
            string stateRoot = CanonicalAssetPath(oldState.Root);
            if (stateRoot.Length == 0) stateRoot = currentRoot; // 第一次映射：状态从本次根开始记。
            if (oldState.Root.Length > 0)
            {
                bool same = string.Equals(currentRoot, stateRoot, StringComparison.OrdinalIgnoreCase);
                bool currentInside = IsAssetPathUnder(currentRoot, stateRoot);
                bool stateInside = IsAssetPathUnder(stateRoot, currentRoot);
                if (!same && !currentInside && !stateInside)
                {
                    report.Errors.Add($"状态文件记录的根是 {oldState.Root}，本次是 {report.Root}：两者不是同一个根、也不互相包含；" +
                                      "为避免根外条目丢失或二次平移，拒绝映射。确需换一个根时，先把旧根内容恢复成导入前的源文件并删状态文件");
                    return report;
                }
                // 本次根更窄（在旧根里）：状态继续记更宽的旧根；本次根更宽：状态升级成更宽的根。
                stateRoot = same || currentInside ? CanonicalAssetPath(oldState.Root) : currentRoot;
            }

            var newState = new StateFile
            {
                Version = StateVersion,
                Root = stateRoot,
                Files = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase),
            };
            // 根外条目原样保留：完整根→子根→完整根时，子根这一轮不会把根外已映射文件当成没映射过。
            foreach (var pair in oldState.Files)
            {
                if (IsAssetPathUnder(pair.Key, currentRoot)) continue;
                newState.Files[pair.Key] = pair.Value;
                report.PreservedOutsideFiles++;
            }
            var files = Directory.GetFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(p => p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string file in files)
            {
                string assetPath = CanonicalAssetPath(file);
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(file);
                }
                catch (Exception e)
                {
                    report.Errors.Add($"{assetPath}：读文件失败 {e.Message}");
                    continue;
                }
                string beforeHash = Hash(bytes);
                oldState.Files.TryGetValue(assetPath, out StateEntry old);
                string afterHash = old?.After ?? beforeHash;
                if (old != null)
                {
                    if (beforeHash == old.After)
                    {
                        // 已经映射过且之后没改：原样记入新状态，不算 changed。
                        newState.Files[assetPath] = old;
                        report.UnchangedFiles++;
                        continue;
                    }
                    if (beforeHash != old.Before)
                    {
                        report.Errors.Add($"{assetPath}：映射后又被改过（当前哈希 {Short(beforeHash)}，映射后 {Short(old.After)}）；" +
                                          "为避免把已平移的层再平移一次，未再次映射。确需重映射时先把内容恢复成导入前的源文件，再删状态文件");
                        newState.Files[assetPath] = old;
                        continue;
                    }
                }

                string text = Decode(bytes, out bool bom);
                var rewritten = RewriteAsset(text, assetPath, report);
                if (rewritten != text && !dryRun)
                {
                    try
                    {
                        File.WriteAllBytes(file, Encode(rewritten, bom));
                    }
                    catch (Exception e)
                    {
                        report.Errors.Add($"{assetPath}：写文件失败 {e.Message}");
                        continue;
                    }
                    afterHash = Hash(File.ReadAllBytes(file));
                    report.ChangedFiles++;
                }
                else if (rewritten != text)
                {
                    afterHash = "dry-run";
                    report.ChangedFiles++;
                }

                newState.Files[assetPath] = new StateEntry { Before = beforeHash, After = afterHash };
                report.ScannedFiles++;
            }

            if (!dryRun)
            {
                try
                {
                    WriteState(statePath, newState);
                }
                catch (Exception e)
                {
                    report.Errors.Add($"写状态文件失败：{e.Message}");
                }
            }

            report.Ok = report.Errors.Count == 0;
            report.Files = newState.Files.Count;
            return report;
        }

        /// <summary>核对内容根每个 .unity/.prefab 都映射过、映射后没再改；返回可读问题列表（空 = 通过）。</summary>
        public static List<string> ValidateAssets(string root, string statePath = null)
        {
            _diskCaseCache.Clear();
            statePath = statePath ?? DefaultStatePath;
            var problems = new List<string>();
            var state = ReadState(statePath, null);
            if (!state.Valid)
            {
                problems.Add(InvalidStateMessage(statePath, state.InvalidReason));
                return problems;
            }
            if (state.Version != StateVersion)
            {
                problems.Add($"没有可用的映射状态：{statePath}（应为 {StateVersion}）");
                return problems;
            }
            string currentRoot = CanonicalAssetPath(root);
            string stateRoot = CanonicalAssetPath(state.Root);
            if (stateRoot.Length > 0 && !string.Equals(currentRoot, stateRoot, StringComparison.OrdinalIgnoreCase) &&
                !IsAssetPathUnder(currentRoot, stateRoot) && !IsAssetPathUnder(stateRoot, currentRoot))
            {
                problems.Add($"状态文件的根是 {state.Root}，校验根是 {NormalizeAssetPath(root)}：两者不是同一个根、也不互相包含");
                return problems;
            }

            var files = new List<string>();
            if (Directory.Exists(root))
                files.AddRange(Directory.GetFiles(root, "*.*", SearchOption.AllDirectories)
                    .Where(p => p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
                                p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            foreach (string file in files)
            {
                string assetPath = CanonicalAssetPath(file);
                if (!state.Files.TryGetValue(assetPath, out StateEntry entry))
                {
                    problems.Add($"{assetPath}：没有映射记录（可能是新导入或还没跑映射）");
                    continue;
                }
                string hash = Hash(File.ReadAllBytes(file));
                if (hash != entry.After)
                    problems.Add($"{assetPath}：映射后又改过（当前哈希 {Short(hash)}，映射后 {Short(entry.After)}）；检查前应重新映射或确认改动");
            }
            return problems;
        }

        static string RewriteAsset(string text, string assetPath, AssetReport report)
        {
            string rewritten = Regex.Replace(text, @"(?m)^(\s*m_Layer:\s*)(-?\d+)(\s*)$", m =>
            {
                int value = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                int mapped = TargetOf(value);
                if (mapped < 0)
                {
                    if (value == 12 || value == 13)
                        report.Errors.Add($"{assetPath}：m_Layer={value} 在示例里是空层，不应出现；保留原值");
                    return m.Value;
                }
                if (mapped != value)
                {
                    report.LayerValues++;
                    if (!report.SampleLayerValues.Contains(value)) report.SampleLayerValues.Add(value);
                    if (!report.TargetLayerValues.Contains(mapped)) report.TargetLayerValues.Add(mapped);
                }
                return m.Groups[1].Value + mapped.ToString(CultureInfo.InvariantCulture) + m.Groups[3].Value;
            });

            rewritten = Regex.Replace(rewritten, @"(?m)^(\s*m_Bits:\s*)(\d+)(\s*)$", m =>
            {
                uint bits = uint.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                uint mapped = MapMask(bits, assetPath, report);
                if (mapped != bits)
                {
                    report.MaskFields++;
                    report.SampleBits |= bits;
                    report.TargetBits |= mapped;
                }
                return m.Groups[1].Value + mapped.ToString(CultureInfo.InvariantCulture) + m.Groups[3].Value;
            });

            // 预制体实例的覆盖不写 m_Layer:/m_Bits:，而是 m_Modifications 里成对的 propertyPath + value。
            return RewriteInstanceOverrides(rewritten, assetPath, report);
        }

        /// <summary>
        /// 翻译 PrefabInstance → m_Modifications 里的实例覆盖：propertyPath 为 m_Layer / 遮罩字段时，
        /// 改写同一项紧随的 value。直接字段的正则碰不到这种形式（真实关卡约 1 万条层覆盖是这种）。
        /// </summary>
        static string RewriteInstanceOverrides(string text, string assetPath, AssetReport report)
        {
            var lines = SplitLinesKeepEnds(text);
            bool inPrefabInstance = false;
            int modificationsIndent = -1;
            bool changed = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string body = Body(lines[i]);
                string trimmed = body.TrimStart();
                int indent = body.Length - trimmed.Length;

                if (trimmed.StartsWith("---", StringComparison.Ordinal))
                {
                    inPrefabInstance = false;
                    modificationsIndent = -1;
                    continue;
                }
                if (!inPrefabInstance)
                {
                    if (trimmed == "PrefabInstance:") inPrefabInstance = true;
                    continue;
                }
                if (trimmed == "m_Modifications:")
                {
                    modificationsIndent = indent;
                    continue;
                }
                if (modificationsIndent < 0) continue;
                if (indent <= modificationsIndent && !trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    modificationsIndent = -1;
                    continue;
                }
                if (!trimmed.StartsWith("propertyPath:", StringComparison.Ordinal)) continue;

                string property = trimmed.Substring("propertyPath:".Length).Trim();
                bool isLayer = property == "m_Layer";
                bool isMask = MaskPropertyPaths.Contains(property);
                if (!isLayer && !isMask) continue;

                int valueIndex = FindModificationValue(lines, i, indent);
                if (valueIndex < 0) continue;
                report.InstanceOverridesScanned++;

                string valueText = Body(lines[valueIndex]).TrimStart()
                    .Substring("value:".Length).Trim().Trim('"');
                if (isLayer)
                {
                    if (!int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                    {
                        report.Errors.Add($"{assetPath}：预制体实例覆盖 m_Layer 的值无法解析：{valueText}；保留原值");
                        continue;
                    }
                    int mapped = TargetOf(value);
                    if (mapped < 0)
                    {
                        if (value == 12 || value == 13)
                            report.Errors.Add($"{assetPath}：预制体实例覆盖 m_Layer={value} 在示例里是空层，不应出现；保留原值");
                        continue;
                    }
                    if (mapped != value)
                    {
                        report.InstanceLayerValues++;
                        lines[valueIndex] = ReplaceModificationValue(lines[valueIndex], mapped.ToString(CultureInfo.InvariantCulture));
                        changed = true;
                    }
                }
                else
                {
                    if (!TryParseBits(valueText, out uint bits))
                    {
                        report.Errors.Add($"{assetPath}：预制体实例覆盖 {property} 的值无法解析：{valueText}；保留原值");
                        continue;
                    }
                    uint mapped = MapMask(bits, $"{assetPath}：预制体实例覆盖 {property}", report);
                    if (mapped != bits)
                    {
                        report.InstanceMaskFields++;
                        lines[valueIndex] = ReplaceModificationValue(lines[valueIndex], mapped.ToString(CultureInfo.InvariantCulture));
                        changed = true;
                    }
                }
            }
            return changed ? string.Concat(lines) : text;
        }

        /// <summary>从 propertyPath 行往下找同一项（同缩进、未到下一项）的 value 行；找不到返回 -1。</summary>
        static int FindModificationValue(List<string> lines, int propertyIndex, int propertyIndent)
        {
            for (int j = propertyIndex + 1; j < lines.Count; j++)
            {
                string body = Body(lines[j]);
                string trimmed = body.TrimStart();
                if (trimmed.Length == 0) continue;
                int indent = body.Length - trimmed.Length;
                if (indent < propertyIndent) return -1;
                if (indent == propertyIndent &&
                    (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                     trimmed.StartsWith("propertyPath:", StringComparison.Ordinal)))
                    return -1;
                if (indent == propertyIndent && trimmed.StartsWith("value:", StringComparison.Ordinal)) return j;
            }
            return -1;
        }

        static string ReplaceModificationValue(string line, string value)
        {
            string eol = Eol(line);
            var m = Regex.Match(Body(line), @"^(\s*value:\s*)(-?\d+)([ \t]*)$");
            return m.Success ? m.Groups[1].Value + value + m.Groups[3].Value + eol : line;
        }

        static bool TryParseBits(string text, out uint bits)
        {
            if (uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out bits)) return true;
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed))
            {
                bits = unchecked((uint)signed); // LayerMask 的 m_Bits 是 int，-1 表示全开
                return true;
            }
            return false;
        }

        public static uint MapMask(uint bits, string context = null, AssetReport report = null)
        {
            uint result = 0;
            for (int source = 0; source < 32; source++)
            {
                if ((bits & (1u << source)) == 0) continue;
                int target = TargetOf(source);
                if (target < 0)
                {
                    result |= 1u << source;
                    if ((source == 12 || source == 13) && report != null)
                        report.Errors.Add($"{context}：遮罩含未映射层 {source}（示例里是空层），保留原位");
                }
                else
                {
                    result |= 1u << target;
                }
            }
            return result;
        }

        // ---- 矩阵 ----

        /// <summary>按示例矩阵和映射表算目标矩阵：只改“目标层 × 目标层”和“目标层 × 0–7 公共层”的边，
        /// 目标层 × JunoFramework 专有 8–11 的边保持现状；合并层（Vehicles→Props、WaterGeometry→Terrain）按位或。</summary>
        public static uint[] ExpectedMatrix(uint[] current)
        {
            var expected = (uint[])current.Clone();
            foreach (int a in TargetIndices)
            {
                int[] sourcesA = SourcesOf(a);
                foreach (int b in TargetIndices)
                {
                    int[] sourcesB = SourcesOf(b);
                    bool collide = false;
                    foreach (int sa in sourcesA)
                        foreach (int sb in sourcesB)
                            if ((SourceMatrix[sa] & (1u << sb)) != 0) collide = true;
                    SetBit(expected, a, b, collide);
                }

                foreach (int common in Enumerable.Range(0, 8))
                {
                    bool collide = sourcesA.Any(sa => (SourceMatrix[sa] & (1u << common)) != 0);
                    SetBit(expected, a, common, collide);
                }
            }
            return expected;
        }

        static void SetBit(uint[] matrix, int a, int b, bool value)
        {
            uint maskA = 1u << b;
            uint maskB = 1u << a;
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

        static List<string> DiffMatrix(uint[] actual, uint[] expected)
        {
            var diff = new List<string>();
            var seen = new HashSet<string>();
            for (int a = 12; a < 32; a++)
            {
                for (int b = 0; b < 32; b++)
                {
                    if (b >= ProjectOnlyLayerFirst && b <= ProjectOnlyLayerLast) continue;
                    bool got = (actual[a] & (1u << b)) != 0;
                    bool want = (expected[a] & (1u << b)) != 0;
                    if (got == want) continue;
                    int x = Math.Min(a, b), y = Math.Max(a, b);
                    if (!seen.Add(x + "-" + y)) continue;
                    diff.Add($"碰撞矩阵 {MatrixName(x)} × {MatrixName(y)}：应为{(want ? "碰撞" : "忽略")}，实际{(got ? "碰撞" : "忽略")}");
                }
            }
            return diff;
        }

        static string MatrixName(int index)
        {
            string target = TargetName(index);
            if (!string.IsNullOrEmpty(target)) return $"{target}({index})";
            if (index < BuiltInLayerNames.Length && !string.IsNullOrEmpty(BuiltInLayerNames[index]))
                return $"{BuiltInLayerNames[index]}({index})";
            return $"层{index}";
        }

        // ---- YAML 读写（只碰固定行，保留其他内容和换行） ----

        public static string[] ReadLayers(string text)
        {
            var lines = SplitLinesKeepEnds(text);
            int start = FindLine(lines, "  layers:");
            if (start < 0) throw new InvalidDataException("找不到 layers:");
            var names = new List<string>();
            for (int i = start + 1; i < lines.Count && Body(lines[i]).StartsWith("  - "); i++)
                names.Add(Body(lines[i]).Substring(4).Trim());
            if (names.Count != 32) throw new InvalidDataException($"layers 应有 32 行，实际 {names.Count} 行");
            return names.ToArray();
        }

        public static List<string> ReadTags(string text)
        {
            var lines = SplitLinesKeepEnds(text);
            int index = FindTagsLine(lines);
            if (index < 0) throw new InvalidDataException("找不到 tags:");
            string rest = Body(lines[index]).Substring("  tags:".Length).Trim();
            var tags = new List<string>();
            if (rest == "[]") return tags;
            if (rest.Length > 0) throw new InvalidDataException($"tags 行格式不认识：{Body(lines[index])}");
            for (int i = index + 1; i < lines.Count && Body(lines[i]).StartsWith("  - "); i++)
                tags.Add(Body(lines[i]).Substring(4).Trim());
            return tags;
        }

        static string WriteLayers(string text, string[] names)
        {
            var lines = SplitLinesKeepEnds(text);
            int start = FindLine(lines, "  layers:");
            if (start < 0) throw new InvalidDataException("找不到 layers:");
            int count = 0;
            for (int i = start + 1; i < lines.Count && Body(lines[i]).StartsWith("  - "); i++)
            {
                if (count >= 32) throw new InvalidDataException("layers 超过 32 行");
                string eol = Eol(lines[i]);
                lines[i] = "  - " + names[count] + eol;
                count++;
            }
            if (count != 32) throw new InvalidDataException($"layers 应有 32 行，实际 {count} 行");
            return string.Concat(lines);
        }

        static string WriteTags(string text, List<string> tags)
        {
            var lines = SplitLinesKeepEnds(text);
            int index = FindTagsLine(lines);
            if (index < 0) throw new InvalidDataException("找不到 tags:");
            string rest = Body(lines[index]).Substring("  tags:".Length).Trim();
            string eol = Eol(lines[index]);
            if (eol.Length == 0) eol = DetectNewLine(text);
            if (rest == "[]")
            {
                lines[index] = "  tags:" + eol;
                for (int i = 0; i < tags.Count; i++) lines.Insert(index + 1 + i, "  - " + tags[i] + eol);
                return string.Concat(lines);
            }
            int lastTag = index;
            for (int i = index + 1; i < lines.Count && Body(lines[i]).StartsWith("  - "); i++) lastTag = i;
            int existing = lastTag - index;
            for (int i = existing; i < tags.Count; i++) lines.Insert(lastTag + 1 + (i - existing), "  - " + tags[i] + eol);
            return string.Concat(lines);
        }

        public static uint[] ReadMatrix(string text)
        {
            var m = Regex.Match(text, @"(?m)^  m_LayerCollisionMatrix:[ \t]*([0-9a-fA-F]+)[ \t]*$");
            if (!m.Success) throw new InvalidDataException("找不到 m_LayerCollisionMatrix");
            string hex = m.Groups[1].Value;
            if (hex.Length != 256) throw new InvalidDataException($"碰撞矩阵应为 256 个十六进制字符，实际 {hex.Length}");
            var rows = new uint[32];
            for (int i = 0; i < 32; i++)
            {
                string chunk = hex.Substring(i * 8, 8);
                byte[] bytes = new byte[4];
                for (int j = 0; j < 4; j++)
                    bytes[j] = byte.Parse(chunk.Substring(j * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                rows[i] = BitConverter.ToUInt32(bytes, 0); // 小端：Unity 的 256 字符是每行 uint 的字节序
            }
            return rows;
        }

        public static string WriteMatrix(string text, uint[] rows)
        {
            var sb = new StringBuilder(256);
            for (int i = 0; i < 32; i++)
            {
                byte[] bytes = BitConverter.GetBytes(rows[i]);
                for (int j = 0; j < 4; j++) sb.Append(bytes[j].ToString("x2", CultureInfo.InvariantCulture));
            }
            return Regex.Replace(text, @"(?m)^(  m_LayerCollisionMatrix:[ \t]*)[0-9a-fA-F]+([ \t]*)$",
                m => m.Groups[1].Value + sb + m.Groups[2].Value);
        }

        // ---- 状态/报告 ----

        public sealed class LayerMapEntry
        {
            public readonly int Source;
            public readonly string SourceName;
            public readonly int Target;
            public readonly string TargetName;
            public LayerMapEntry(int source, string sourceName, int target, string targetName)
            {
                Source = source;
                SourceName = sourceName;
                Target = target;
                TargetName = targetName;
            }
        }

        public sealed class SettingsReport
        {
            public bool Ok;
            public int Changed;
            public string TagPath = "";
            public string DynamicsPath = "";
            public string TagBeforeHash = "";
            public string TagAfterHash = "";
            public string DynamicsBeforeHash = "";
            public string DynamicsAfterHash = "";
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> LayerChanges = new List<string>();
            public readonly List<string> TagChanges = new List<string>();
            public readonly List<string> MatrixChanges = new List<string>();

            public string ToJson()
            {
                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append($"  \"ok\": {Bool(Ok)},\n");
                sb.Append($"  \"changed\": {Changed},\n");
                sb.Append($"  \"tagPath\": {Str(TagPath)},\n");
                sb.Append($"  \"dynamicsPath\": {Str(DynamicsPath)},\n");
                sb.Append($"  \"tagBefore\": {Str(TagBeforeHash)},\n");
                sb.Append($"  \"tagAfter\": {Str(TagAfterHash)},\n");
                sb.Append($"  \"dynamicsBefore\": {Str(DynamicsBeforeHash)},\n");
                sb.Append($"  \"dynamicsAfter\": {Str(DynamicsAfterHash)},\n");
                sb.Append($"  \"layerChanges\": {Array(LayerChanges)},\n");
                sb.Append($"  \"tagChanges\": {Array(TagChanges)},\n");
                sb.Append($"  \"matrixChanges\": {Array(MatrixChanges)},\n");
                sb.Append($"  \"errors\": {Array(Errors)}\n");
                sb.Append("}");
                return sb.ToString();
            }
        }

        public sealed class AssetReport
        {
            public bool Ok;
            public string Root = "";
            public string StatePath = "";
            public int Files;
            public int ScannedFiles;
            public int UnchangedFiles;
            public int ChangedFiles;
            public int LayerValues;
            public int MaskFields;
            /// <summary>碰到的预制体实例覆盖对（propertyPath + value）总数，含未改值的。</summary>
            public int InstanceOverridesScanned;
            /// <summary>改写了 value 的 m_Layer 实例覆盖条数。</summary>
            public int InstanceLayerValues;
            /// <summary>改写了 value 的遮罩实例覆盖条数。</summary>
            public int InstanceMaskFields;
            /// <summary>状态里在本次根外、原样保留的条目数（完整根→子根时不清掉根外记录）。</summary>
            public int PreservedOutsideFiles;
            public uint SampleBits;
            public uint TargetBits;
            public readonly List<int> SampleLayerValues = new List<int>();
            public readonly List<int> TargetLayerValues = new List<int>();
            public readonly List<string> Errors = new List<string>();

            public string ToJson()
            {
                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append($"  \"ok\": {Bool(Ok)},\n");
                sb.Append($"  \"root\": {Str(Root)},\n");
                sb.Append($"  \"statePath\": {Str(StatePath)},\n");
                sb.Append($"  \"files\": {Files},\n");
                sb.Append($"  \"scannedFiles\": {ScannedFiles},\n");
                sb.Append($"  \"unchangedFiles\": {UnchangedFiles},\n");
                sb.Append($"  \"changedFiles\": {ChangedFiles},\n");
                sb.Append($"  \"layerValues\": {LayerValues},\n");
                sb.Append($"  \"maskFields\": {MaskFields},\n");
                sb.Append($"  \"instanceOverridesScanned\": {InstanceOverridesScanned},\n");
                sb.Append($"  \"instanceLayerValues\": {InstanceLayerValues},\n");
                sb.Append($"  \"instanceMaskFields\": {InstanceMaskFields},\n");
                sb.Append($"  \"preservedOutsideFiles\": {PreservedOutsideFiles},\n");
                sb.Append($"  \"sampleBits\": {Str("0x" + SampleBits.ToString("x8"))},\n");
                sb.Append($"  \"targetBits\": {Str("0x" + TargetBits.ToString("x8"))},\n");
                sb.Append($"  \"sampleLayerValues\": {IntArray(SampleLayerValues)},\n");
                sb.Append($"  \"targetLayerValues\": {IntArray(TargetLayerValues)},\n");
                sb.Append($"  \"errors\": {Array(Errors)}\n");
                sb.Append("}");
                return sb.ToString();
            }
        }

        sealed class StateFile
        {
            public string Version = "";
            public string Root = "";
            /// <summary>文件不存在 = 有效空状态（第一次映射）；文件存在但空/坏 = 无效，拒绝当空状态用。</summary>
            public bool Valid = true;
            public string InvalidReason = "";
            public Dictionary<string, StateEntry> Files = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase);
        }

        sealed class StateEntry
        {
            public string Before = "";
            public string After = "";
        }

        /// <summary>
        /// 读状态文件：不存在当空状态；存在但空/截断/缺字段/条目数对不上时判无效并给出 reset 步骤，
        /// 不能当空状态重跑——已平移过的层会再平移一次。
        /// </summary>
        static StateFile ReadState(string path, AssetReport report)
        {
            var state = new StateFile();
            if (!File.Exists(path)) return state;
            string json;
            try
            {
                json = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception e)
            {
                return InvalidState(path, $"读状态文件失败：{e.Message}", report);
            }
            if (string.IsNullOrWhiteSpace(json))
                return InvalidState(path, "状态文件是空的", report);
            if (!BracesBalanced(json))
                return InvalidState(path, "状态文件不是完整的 JSON（花括号不配对，可能被截断）", report);

            string version = JsonString(json, "version");
            string root = JsonString(json, "root");
            if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(root) ||
                !Regex.IsMatch(json, "\"files\"\\s*:"))
                return InvalidState(path, "缺少 version/root/files 字段", report);

            int beforeCount = Regex.Matches(json, "\"before\"\\s*:").Count;
            int afterCount = Regex.Matches(json, "\"after\"\\s*:").Count;
            foreach (Match m in Regex.Matches(json,
                "\"([^\"]+)\"\\s*:\\s*\\{\\s*\"before\"\\s*:\\s*\"([0-9a-f]*)\"\\s*,\\s*\"after\"\\s*:\\s*\"([0-9a-f]*)\"\\s*\\}"))
            {
                state.Files[CanonicalAssetPath(Unescape(m.Groups[1].Value))] = new StateEntry
                {
                    Before = m.Groups[2].Value,
                    After = m.Groups[3].Value,
                };
            }
            if (beforeCount != state.Files.Count || afterCount != state.Files.Count)
                return InvalidState(path,
                    $"状态文件条目数对不上（before {beforeCount} / after {afterCount} / 解析出 {state.Files.Count}），可能被截断或手工改坏",
                    report);
            state.Version = version;
            state.Root = root;
            return state;
        }

        static StateFile InvalidState(string path, string reason, AssetReport report)
        {
            report?.Errors.Add(InvalidStateMessage(path, reason));
            return new StateFile { Valid = false, InvalidReason = reason };
        }

        static string InvalidStateMessage(string path, string reason)
        {
            return $"状态文件 {NormalizeAssetPath(path)} 不可用：{reason}。" +
                   "如果内容还没映射过，删掉这个状态文件重跑；如果已经映射过，先把内容恢复成导入前的源文件，再删状态文件重跑" +
                   "（直接当空状态重跑会把已平移的层再平移一次）";
        }

        /// <summary>数花括号（忽略字符串里的），截断的 JSON 能靠它认出来。</summary>
        static bool BracesBalanced(string json)
        {
            int depth = 0;
            bool inString = false, escaped = false;
            foreach (char c in json)
            {
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}' && --depth < 0) return false;
            }
            return depth == 0 && !inString;
        }

        static void WriteState(string path, StateFile state)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append($"  \"version\": {Str(state.Version)},\n");
            sb.Append($"  \"root\": {Str(state.Root)},\n");
            sb.Append("  \"files\": {\n");
            int i = 0;
            foreach (var pair in state.Files.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append($"    {Str(pair.Key)}: {{\"before\": {Str(pair.Value.Before)}, \"after\": {Str(pair.Value.After)}}}");
                if (++i < state.Files.Count) sb.Append(',');
                sb.Append('\n');
            }
            sb.Append("  }\n}");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        // ---- 小工具 ----

        static string Display(string name) => string.IsNullOrEmpty(name) ? "空" : name;

        public static string NormalizeAssetPath(string path) => (path ?? "").Replace('\\', '/');

        static readonly Dictionary<string, string> _diskCaseCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 把相对/绝对路径统一成项目内相对路径（正斜杠，如 Assets/ThirdParty/3DGameKit）；项目外的绝对路径原样返回。
        /// Windows 上按磁盘实际大小写校正项目内已有的路径段（assets/... 与 Assets/... 落到同一个键）。
        /// 状态文件用同一套写法记键和根，比较时不受分隔符、工作目录和大小写影响。
        /// </summary>
        static string CanonicalAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string normalized = NormalizeAssetPath(path).TrimEnd('/');
            string full;
            try
            {
                full = Path.IsPathRooted(path)
                    ? Path.GetFullPath(path)
                    : Path.GetFullPath(Path.Combine(ProjectRoot(), normalized));
            }
            catch
            {
                return normalized;
            }
            full = full.Replace('\\', '/').TrimEnd('/');
            string project = ProjectRoot().Replace('\\', '/').TrimEnd('/');
            if (full.Length > project.Length + 1 &&
                full.StartsWith(project + "/", StringComparison.OrdinalIgnoreCase))
            {
                string relative = full.Substring(project.Length + 1);
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    relative = MatchDiskCase(project.Replace('/', Path.DirectorySeparatorChar), relative);
                return relative;
            }
            return full;
        }

        /// <summary>Windows（不分大小写）上把相对路径的每一段换成磁盘上的实际大小写；不存在的后半段原样拼回。</summary>
        static string MatchDiskCase(string projectRoot, string relative)
        {
            string[] parts = relative.Split('/');
            var resolved = new List<string>(parts.Length);
            string current = projectRoot;
            for (int i = 0; i < parts.Length; i++)
            {
                string actual = FindDiskName(current, parts[i]);
                if (actual == null)
                {
                    for (int j = i; j < parts.Length; j++) resolved.Add(parts[j]);
                    break;
                }
                resolved.Add(actual);
                current = Path.Combine(current, actual);
            }
            return string.Join("/", resolved);
        }

        static string FindDiskName(string directory, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string key = directory + "|" + name;
            if (_diskCaseCache.TryGetValue(key, out string cached)) return cached;
            string found = null;
            try
            {
                if (Directory.Exists(directory))
                {
                    foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        string entryName = Path.GetFileName(entry);
                        if (!string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase)) continue;
                        found = entryName;
                        if (string.Equals(entryName, name, StringComparison.Ordinal)) break;
                    }
                }
            }
            catch (Exception)
            {
                found = null;
            }
            _diskCaseCache[key] = found;
            return found;
        }

        /// <summary>path 等于 root 或在 root 之下（都用规范化路径比较）。</summary>
        static bool IsAssetPathUnder(string path, string root)
        {
            string p = CanonicalAssetPath(path);
            string r = CanonicalAssetPath(root);
            if (p.Length == 0 || r.Length == 0) return false;
            if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase)) return true;
            return p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase);
        }

        static string ProjectRoot()
        {
            string dataPath = Application.dataPath; // <project>/Assets
            string parent = Path.GetDirectoryName(dataPath);
            return string.IsNullOrEmpty(parent) ? Path.GetFullPath(".") : parent;
        }

        public static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        static string Short(string hash) => hash.Length > 12 ? hash.Substring(0, 12) : hash;

        static string Decode(byte[] bytes, out bool bom)
        {
            bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            return new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        }

        static byte[] Encode(string text, bool bom)
        {
            byte[] body = new UTF8Encoding(false).GetBytes(text);
            if (!bom) return body;
            var result = new byte[body.Length + 3];
            result[0] = 0xEF; result[1] = 0xBB; result[2] = 0xBF;
            Buffer.BlockCopy(body, 0, result, 3, body.Length);
            return result;
        }

        static List<string> SplitLinesKeepEnds(string text)
        {
            var lines = new List<string>();
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') continue;
                lines.Add(text.Substring(start, i - start + 1));
                start = i + 1;
            }
            if (start < text.Length) lines.Add(text.Substring(start));
            return lines;
        }

        static string Body(string line) => line.TrimEnd('\r', '\n');

        static string Eol(string line)
        {
            if (line.EndsWith("\r\n", StringComparison.Ordinal)) return "\r\n";
            if (line.EndsWith("\n", StringComparison.Ordinal)) return "\n";
            return "";
        }

        static string DetectNewLine(string text) => text.Contains("\r\n") ? "\r\n" : "\n";

        static int FindLine(List<string> lines, string body)
        {
            for (int i = 0; i < lines.Count; i++)
                if (Body(lines[i]) == body) return i;
            return -1;
        }

        /// <summary>tags 行既可能是空的「tags:」，也可能写成「tags: []」（JunoFramework 现在的写法）。</summary>
        static int FindTagsLine(List<string> lines)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                string body = Body(lines[i]);
                if (body == "  tags:" || body.StartsWith("  tags: ", StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        static string JsonString(string json, string key)
        {
            var m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Unescape(m.Groups[1].Value) : null;
        }

        static string Str(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in value ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        static string Unescape(string value) =>
            Regex.Replace(value, "\\\\(.)", m =>
                m.Groups[1].Value == "n" ? "\n" :
                m.Groups[1].Value == "r" ? "\r" :
                m.Groups[1].Value == "t" ? "\t" : m.Groups[1].Value);

        static string Bool(bool value) => value ? "true" : "false";

        static string Array(IEnumerable<string> values) =>
            "[" + string.Join(", ", values.Select(Str)) + "]";

        static string IntArray(IEnumerable<int> values) =>
            "[" + string.Join(", ", values.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]";
    }
}
