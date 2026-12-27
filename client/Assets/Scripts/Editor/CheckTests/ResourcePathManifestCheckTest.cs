using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>稳定资源路径清单的正反例。生成确定性、规范化哈希、四维漂移、采集问题的 N/A 边界、多内容根拒绝和 consumer 视图；raw 日志写 TestOutput/CheckTests/（可用 CheckTestEvidence.UseOutputRoot 作用域重定向）。</summary>
    public static class ResourcePathManifestCheckTest
    {
        const string Tag = "[ResourcePathManifestCheckTest]";
        const string EvidencePath = "TestOutput/CheckTests/test.resource-path-manifest.log";
        // 当前项目内容的 expected 契约（测试/证据事实，不是框架核心的通用常量）。
        // 2026-12-21：移除原 Scene_Level02 分组后为 14 组 / 883 条；新增 Spitter 5 条
        // （Shared_GameKitAnim +1 Char/Animator/SpitterProject；Shared_GameKitChar +4 Char/SpitterEnemy、Char/Archetype/SpitterEnemy、
        // Char/Material/SpitterBodyMat、Char/Material/SpitterInternalsMat）后为 14 组 / 888 条；再把 Level 2 酸池与 Spit 共用的
        // Spitter_Acid_Particle_Mat 提升为 Shared_GameKitMisc FX/Material/SpitterAcidParticleMat 消除重复打包后为 14 组 / 889 条。
        // 2026-12-21：新增 Grenadier 3 条（Shared_GameKitAnim +1 Char/Animator/GrenadierProject；
        // Shared_GameKitChar +2 Char/GrenadierEnemy、Char/Archetype/GrenadierEnemy），再把 Grenade_Trail_Mat / Dropship 共用的
        // ShipEngine01_Particle.tif 提升为 Shared_GameKitMisc FX/Texture/ShipEngine01Particle 消除重复打包后为 14 组 / 893 条。
        const int ProjectExpectedGroups = 14;
        const int ProjectExpectedEntries = 893;

        static int _pass, _fail;

        public static void Run()
        {
            CheckTestEvidence.Result evidence = CheckTestEvidence.Capture(RunChecks, EvidencePath, Tag);
            Debug.Log($"{Tag} 证据日志：{evidence.Path}（{evidence.Lines} 行）");
        }

        static void RunChecks()
        {
            _pass = _fail = 0;
            try
            {
                DeterministicManifest();
                ExpectedVolatileFieldsIgnored();
                GroupHashIgnoresOrder();
                ExpectedDriftInjection();
                KeysDriftInjection();
                GroupDriftInjection();
                ManifestDriftInjection();
                NoGroupsIsNa();
                CollectionProblemsBeforeNa();
                DerivedContract();
                MultiRootRejected();
                FrameworkOnlyCopy();
                RealFrameworkOnlyShape();
                RealProject();
                ConsumerViewFixture();
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void DeterministicManifest()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot();
            var errors = new List<string>();
            JObject first = ResourcePathManifestCore.BuildManifest(snapshot, errors);
            JObject second = ResourcePathManifestCore.BuildManifest(SyntheticSnapshot(), new List<string>());
            Check(errors.Count == 0, "合成输入生成清单无错误：" + string.Join("；", errors));
            Check(first != null && second != null, "合成输入两次都生成清单");
            if (first == null || second == null) return;
            string firstText = ResourcePathManifestCore.ToFileJson(first);
            string secondText = ResourcePathManifestCore.ToFileJson(second);
            Check(firstText == secondText, "同一输入两次生成字节一致");
            Check(firstText.Contains("\"schemaVersion\": 1"), "清单 schemaVersion=1");
            Check(!firstText.Contains("generatedAtUtc") && !firstText.Contains("codeCommit") &&
                  !firstText.Contains("timestamp"), "清单没有时间戳或 codeCommit");
            Check(first["groups"]?.Count() == 12, "清单 groups 段 12 组");
            Check(first["contentRoots"]?.Count() == 1, "清单 contentRoots 段 1 个内容根");
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(first, snapshot);
            Check(problems.Count == 0, "合成清单校验 PASS：" + string.Join("；", problems));
        }

        static void ExpectedVolatileFieldsIgnored()
        {
            JObject expected = SyntheticExpectedJson(SyntheticGroupNames(12), 707);
            string baseline = ResourcePathManifestCore.ExpectedCanonicalSha256(expected);
            JObject volatileOnly = (JObject)expected.DeepClone();
            volatileOnly["generatedAtUtc"] = "2030-01-01T00:00:00Z";
            volatileOnly["codeCommit"] = "deadbeef+dirty";
            volatileOnly["notes"] = new JArray("改说明不算契约变化");
            volatileOnly["recordedBuilds"] = new JObject { ["online-windows"] = new JObject { ["buildLogSha256"] = "0" } };
            volatileOnly["derivation"] = new JObject { ["rule"] = "changed" };
            volatileOnly["source"] = new JObject { ["groupAssets"] = "changed" };
            JObject firstGroup = (JObject)volatileOnly["groups"][SyntheticGroupNames(12)[0]];
            firstGroup["groupAssetSha256"] = "f" + new string('0', 63);
            firstGroup["bundleCount"] = 99;
            firstGroup["bundleCountReason"] = "changed";
            ((JObject)firstGroup["schema"])["path"] = "Assets/changed.asset";
            Check(ResourcePathManifestCore.ExpectedCanonicalSha256(volatileOnly) == baseline,
                "expected 规范化哈希忽略 generatedAtUtc/codeCommit/notes/recordedBuilds/derivation/source/raw group hash");
            JObject reorderedScope = (JObject)expected.DeepClone();
            reorderedScope["assertionScope"] = new JArray(Enumerable.Reverse(SyntheticGroupNames(12)));
            Check(ResourcePathManifestCore.ExpectedCanonicalSha256(reorderedScope) == baseline,
                "expected 规范化哈希忽略 assertionScope 顺序");
            JObject semantic = (JObject)expected.DeepClone();
            semantic["groups"][SyntheticGroupNames(12)[0]]["entries"] =
                semantic["groups"][SyntheticGroupNames(12)[0]].Value<int>("entries") + 1;
            Check(ResourcePathManifestCore.ExpectedCanonicalSha256(semantic) != baseline,
                "expected 组条目数变化会改变规范化哈希");
        }

        static void GroupHashIgnoresOrder()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot();
            ResourcePathManifestCore.GroupView group = snapshot.Groups[0];
            string baseline = ResourcePathManifestCore.GroupCanonicalSha256(group);
            ResourcePathManifestCore.GroupView reversed = new ResourcePathManifestCore.GroupView
            {
                Name = group.Name,
                Schema = group.Schema,
                KeyCount = group.KeyCount,
                Entries = Enumerable.Reverse(group.Entries).ToList(),
            };
            Check(ResourcePathManifestCore.GroupCanonicalSha256(reversed) == baseline,
                "组哈希忽略条目输入顺序（Addressables 重序列化不产生假漂移）");
            reversed.Entries[0].Labels = new List<string> { "Boot" };
            Check(ResourcePathManifestCore.GroupCanonicalSha256(reversed) != baseline,
                "组条目 label 变化会改变组哈希");
            ResourcePathManifestCore.GroupView schemaChanged = new ResourcePathManifestCore.GroupView
            {
                Name = group.Name,
                KeyCount = group.KeyCount,
                Entries = group.Entries,
                Schema = new ResourcePathManifestCore.GroupSchemaView
                {
                    HasBundled = true,
                    IncludeInBuild = false,
                    BundleModePackTogether = true,
                    HasContentUpdate = true,
                },
            };
            Check(ResourcePathManifestCore.GroupCanonicalSha256(schemaChanged) != baseline,
                "组 schema 语义变化会改变组哈希");
        }

        static void ExpectedDriftInjection()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot();
            JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, new List<string>());
            string firstName = snapshot.Groups[0].Name;
            snapshot.Expected.Entries[firstName] = snapshot.Expected.Entries[firstName] + 1;
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(manifest, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeExpected),
                "注入 expected 12/707 漂移（expected 条目数 +1）→ 只有 EXPD-EXPECTED 红：" + Describe(problems));

            ResourcePathManifestCore.LiveSnapshot hashSnapshot = SyntheticSnapshot();
            JObject stale = ResourcePathManifestCore.BuildManifest(hashSnapshot, new List<string>());
            JObject changed = (JObject)hashSnapshot.Expected.Json.DeepClone();
            string firstGroup = hashSnapshot.Expected.Scope[0];
            changed["groups"][firstGroup]["entries"] = changed["groups"][firstGroup].Value<int>("entries") + 1;
            hashSnapshot.Expected.Json = changed;
            problems = ResourcePathManifestCore.Validate(stale, hashSnapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeExpected),
                "注入 expected 文件变化（组条目数改掉）→ 只有 EXPD-EXPECTED 红：" + Describe(problems));
        }

        static void KeysDriftInjection()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot();
            JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, new List<string>());
            JObject keysChanged = (JObject)manifest.DeepClone();
            keysChanged["keys"]["assetKeysSha256"] = new string('0', 64);
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(keysChanged, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeKeys),
                "注入 AssetKeys 哈希漂移 → 只有 EXPD-KEYS 红：" + Describe(problems));

            JObject labelsChanged = (JObject)manifest.DeepClone();
            labelsChanged["keys"]["assetLabelsSha256"] = new string('1', 64);
            problems = ResourcePathManifestCore.Validate(labelsChanged, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeLabels),
                "注入 AssetLabels 哈希漂移 → 只有 EXPD-LABELS 红：" + Describe(problems));
        }

        static void GroupDriftInjection()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot();
            JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, new List<string>());
            JObject changed = (JObject)manifest.DeepClone();
            changed["groups"][0]["canonicalGroupSha256"] = new string('2', 64);
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(changed, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeGroup),
                "注入 canonical group 哈希漂移 → 只有 EXPD-GROUP 红：" + Describe(problems));

            JObject countChanged = (JObject)manifest.DeepClone();
            countChanged["groups"][0]["entryCount"] = countChanged["groups"][0].Value<int>("entryCount") + 1;
            problems = ResourcePathManifestCore.Validate(countChanged, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeGroup),
                "注入组 entryCount 漂移 → 只有 EXPD-GROUP 红：" + Describe(problems));
        }

        static void ManifestDriftInjection()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot();
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(null, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeManifest),
                "有分组但缺清单 → 只有 EXPD-MANIFEST 红：" + Describe(problems));

            JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, new List<string>());
            JObject changed = (JObject)manifest.DeepClone();
            changed["knownMissing"]["sha256"] = new string('3', 64);
            problems = ResourcePathManifestCore.Validate(changed, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeManifest),
                "注入 manifest-vs-live（knownMissing 哈希）→ 只有 EXPD-MANIFEST 红：" + Describe(problems));

            JObject rootChanged = (JObject)manifest.DeepClone();
            rootChanged["contentRoots"][0]["root"] = "Assets/ThirdParty/Other";
            problems = ResourcePathManifestCore.Validate(rootChanged, snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeManifest),
                "注入 manifest-vs-live（contentRoots）→ 只有 EXPD-MANIFEST 红：" + Describe(problems));
        }

        static void NoGroupsIsNa()
        {
            var snapshot = new ResourcePathManifestCore.LiveSnapshot
            {
                AssetKeysSha256 = new string('a', 64),
                AssetLabelsSha256 = new string('b', 64),
            };
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(null, snapshot);
            Check(problems.Count == 0, "没有任何 Addressables 分组时清单校验 N/A（不红）");
        }

        /// <summary>采集问题必须先于“0 组 N/A”：设置缺失/损坏不能被 0 组掩盖成假绿。</summary>
        static void CollectionProblemsBeforeNa()
        {
            var snapshot = new ResourcePathManifestCore.LiveSnapshot();
            snapshot.Problems.Add("ADDRESSABLES-SETTINGS-MISSING: 找不到 Addressables 设置（fixture）");
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(null, snapshot);
            Check(problems.Count == 1 && problems[0].Code == ResourcePathManifestCore.CodeManifest &&
                  problems[0].Message.Contains("ADDRESSABLES-SETTINGS-MISSING"),
                "0 组但采集有问题时必须 FAIL，不能按 N/A 假绿：" + Describe(problems));

            snapshot = SyntheticSnapshot();
            snapshot.Problems.Add("ADDRESSABLES-SETTINGS-CORRUPT: fixture");
            problems = ResourcePathManifestCore.Validate(null, snapshot);
            Check(problems.Count >= 2 &&
                  problems.All(problem => problem.Code == ResourcePathManifestCore.CodeManifest) &&
                  problems.Any(problem => problem.Message.Contains("ADDRESSABLES-SETTINGS-CORRUPT")) &&
                  problems.Any(problem => problem.Message.Contains("清单缺失")),
                "有分组时采集问题和缺清单都必须报：" + Describe(problems));

            var report = new MatrixReport { Pass = true };
            ResourceMatrixPreflightCheck.Result verdict = ResourceMatrixPreflightCheck.Evaluate(report, problems);
            Check(!verdict.Pass && verdict.Summary.Contains("清单 FAIL") && !verdict.Summary.Contains("清单 N/A"),
                "合成判定在 0 组且有清单问题时必须 FAIL，不能写 N/A：" + verdict.Summary);
        }

        /// <summary>组数/条目数由 expected 自身和 live 推导：非 12/707 的合法契约也要 PASS，契约内部不一致要红。</summary>
        static void DerivedContract()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot(5, 23);
            var errors = new List<string>();
            JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, errors);
            Check(errors.Count == 0 && manifest != null,
                "非 12/707 的合法 expected 契约必须能生成：" + string.Join("；", errors));
            if (manifest == null) return;
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(manifest, snapshot);
            Check(problems.Count == 0,
                "5 组 / 23 条的合法契约必须 PASS（组数/条目数由 expected 推导）：" + Describe(problems));

            snapshot.Expected.TotalEntries += 1;
            problems = ResourcePathManifestCore.Validate((JObject)manifest.DeepClone(), snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeExpected) &&
                  problems.Any(problem => problem.Message.Contains("totals")),
                "totals.entries 与各组之和不一致必须报 EXPD-EXPECTED：" + Describe(problems));
            snapshot.Expected.TotalEntries -= 1;

            snapshot.Expected.Entries["OutsideScope"] = 1;
            problems = ResourcePathManifestCore.Validate((JObject)manifest.DeepClone(), snapshot);
            Check(Only(problems, ResourcePathManifestCore.CodeExpected) &&
                  problems.Any(problem => problem.Message.Contains("assertionScope 之外")),
                "expected groups 里出现 assertionScope 之外的组必须报 EXPD-EXPECTED：" + Describe(problems));
        }

        /// <summary>schemaVersion 1 只能绑一个内容根：多根时生成报错、校验明确 FAIL，不按第一个根猜。</summary>
        static void MultiRootRejected()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot();
            snapshot.ContentRoots.Add(new ResourcePathManifestCore.ContentRootView
            {
                Root = "Assets/ThirdParty/Synthetic2",
                SourceManifest = "Assets/ThirdParty/Synthetic2/source-manifest.json",
                KnownMissing = "ArtSource/Synthetic2/known-missing.json",
                Generated = "ArtSource/Synthetic2/generated-files.json",
            });
            var errors = new List<string>();
            JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, errors);
            Check(manifest != null &&
                  errors.Any(error => error.StartsWith(
                      $"{ResourcePathManifestCore.CodeManifest}: CONTENT-ROOT-MULTI", StringComparison.Ordinal)),
                "多内容根生成时必须报 CONTENT-ROOT-MULTI：" + string.Join("；", errors));
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(manifest, snapshot);
            Check(problems.Count == 1 &&
                  problems[0].Code == ResourcePathManifestCore.CodeManifest &&
                  problems[0].Message.StartsWith("CONTENT-ROOT-MULTI", StringComparison.Ordinal),
                "多内容根校验必须明确 FAIL，不按第一个根猜：" + Describe(problems));
        }

        static void FrameworkOnlyCopy()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = SyntheticSnapshot(10, 120, withContentRoot: false);
            var errors = new List<string>();
            JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, errors);
            Check(errors.Count == 0 && manifest != null, "框架-only 快照（无内容根）能生成清单");
            if (manifest == null) return;
            Check(((JArray)manifest["contentRoots"]).Count == 0, "框架-only 清单 contentRoots 为空");
            Check(manifest["expected"] == null || manifest["expected"].Type == JTokenType.Null,
                "框架-only 清单 expected 为 null");
            Check(manifest["knownMissing"] == null || manifest["knownMissing"].Type == JTokenType.Null,
                "框架-only 清单 knownMissing 为 null");
            Check(((JArray)manifest["groups"]).Count == 10, "框架-only 清单仍生成 10 个框架组段");
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(manifest, snapshot);
            Check(problems.Count == 0, "框架-only 清单校验 PASS：" + Describe(problems));
        }

        static void RealFrameworkOnlyShape()
        {
            ResourcePathManifestCore.LiveSnapshot real = ResourcePathManifest.Collect();
            if (real.Groups.Count == 0)
            {
                Check(true, "当前项目没有 Addressables 分组：框架-only 形状按 N/A");
                return;
            }
            int groups = real.Groups.Count;
            // 模拟只带框架层的框架-only 副本：框架组都在，但没有内容根，所以 expected/注册表/内容根段为空。
            real.ContentRoots.Clear();
            real.Expected = null;
            real.KnownMissing = null;
            real.Generated = null;
            real.Problems.Clear();
            var errors = new List<string>();
            JObject manifest = ResourcePathManifestCore.BuildManifest(real, errors);
            Check(errors.Count == 0 && manifest != null,
                $"真实框架组 {groups} 个、没有内容根也能生成清单：" + string.Join("；", errors));
            if (manifest == null) return;
            Check(((JArray)manifest["groups"]).Count == groups,
                $"框架-only 形状的清单 groups 段保留全部 {groups} 个框架组");
            Check(((JArray)manifest["contentRoots"]).Count == 0, "框架-only 形状的 contentRoots 为空");
            List<ResourcePathManifestCore.ManifestProblem> problems =
                ResourcePathManifestCore.Validate(manifest, real);
            Check(problems.Count == 0, "框架-only 形状的清单校验 PASS：" + Describe(problems));
        }

        static void RealProject()
        {
            ResourcePathManifestCore.LiveSnapshot snapshot = ResourcePathManifest.Collect();
            if (snapshot.Groups.Count == 0)
            {
                Check(true, "当前项目没有 Addressables 分组：清单校验按 N/A");
                return;
            }
            string path = ResourcePathManifest.ManifestFullPath;
            if (!File.Exists(path))
            {
                List<ResourcePathManifestCore.ManifestProblem> problems =
                    ResourcePathManifestCore.Validate(null, snapshot);
                Check(Only(problems, ResourcePathManifestCore.CodeManifest),
                    "当前项目有分组但没清单：按 EXPD-MANIFEST 红（首次先跑生成菜单）");
                return;
            }
            JObject manifest = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
            List<ResourcePathManifestCore.ManifestProblem> realProblems =
                ResourcePathManifestCore.Validate(manifest, snapshot);
            Check(realProblems.Count == 0,
                "当前项目的清单和 live 一致：" + Describe(realProblems));
            if (snapshot.Expected != null)
            {
                Check(snapshot.Expected.Scope.Count == ProjectExpectedGroups &&
                      snapshot.Expected.TotalEntries == ProjectExpectedEntries,
                    $"当前 expected 契约 {snapshot.Expected.Scope.Count} 组 / {snapshot.Expected.TotalEntries} 条（本项目的测试事实 {ProjectExpectedGroups}/{ProjectExpectedEntries}）");
            }
            Check(!File.ReadAllText(path, Encoding.UTF8).Contains("generatedAtUtc"),
                "当前项目清单没有 generatedAtUtc");
        }

        /// <summary>
        /// Consumer 视图：只按文档字段解析 JunoFrameworkResourcePaths.json，不经过 ResourcePathManifestCore 的生成路径/内部类型；
        /// 独立实现规范化哈希，再和 live/注册表核对一个内容根、一个分组、expected、keys 和 knownMissing。
        /// 这只证明“契约可被独立消费”；接入方仍要负责真实消费（签名/校验/按清单加载）。
        /// </summary>
        static void ConsumerViewFixture()
        {
            const string manifestPath = "ProjectSettings/JunoFrameworkResourcePaths.json";
            string fullPath = FullProjectPath(manifestPath);
            Check(File.Exists(fullPath), "consumer fixture 需要当前清单存在（先跑生成菜单）");
            if (!File.Exists(fullPath)) return;
            JObject manifest = JObject.Parse(File.ReadAllText(fullPath, Encoding.UTF8));
            Check((int?)manifest["schemaVersion"] == 1, "consumer 只认识 schemaVersion 1");

            var contentRoots = manifest["contentRoots"] as JArray;
            Check(contentRoots != null, "consumer 按 schemaVersion 1 读取 contentRoots");
            if (contentRoots == null) return;
            // 本仓库（框架-only，移除 GameKit 后）：没有内容根，expected/knownMissing/generated 为 null，
            // 仍按文档字段独立核对全部框架组的计数/哈希与 keys。
            if (contentRoots.Count == 0)
            {
                ConsumerViewFrameworkOnly(manifest);
                return;
            }
            Check(contentRoots.Count == 1, "consumer 按 schemaVersion 1 单根契约读取 contentRoots");
            if (contentRoots.Count != 1) return;
            string root = (string)contentRoots[0]["root"];
            string sourceManifest = (string)contentRoots[0]["sourceManifest"];
            Check(!string.IsNullOrEmpty(root) && Directory.Exists(FullProjectPath(root)),
                $"consumer 定位内容根存在：{root}");
            Check(!string.IsNullOrEmpty(sourceManifest) && File.Exists(FullProjectPath(sourceManifest)),
                $"consumer 定位内容根源清单存在：{sourceManifest}");

            string knownMissingPath = (string)manifest["knownMissing"]?["path"];
            Check(!string.IsNullOrEmpty(knownMissingPath) && File.Exists(FullProjectPath(knownMissingPath)),
                $"consumer 定位 knownMissing 路径存在：{knownMissingPath}");
            if (!string.IsNullOrEmpty(knownMissingPath) && File.Exists(FullProjectPath(knownMissingPath)))
            {
                JObject knownMissing = JObject.Parse(File.ReadAllText(FullProjectPath(knownMissingPath), Encoding.UTF8));
                int fileEntries = (knownMissing["entries"] as JArray)?.Count ?? 0;
                Check(string.Equals((string)manifest["knownMissing"]["sha256"],
                          IndependentFileSha256(knownMissingPath), StringComparison.Ordinal),
                    "consumer 独立复算 knownMissing 文件 sha256 一致");
                Check((int?)manifest["knownMissing"]["counts"]?["entries"] == fileEntries,
                    $"consumer 读 knownMissing 条目数 {fileEntries} 与清单 counts.entries 一致");
            }

            string expectedPath = (string)manifest["expected"]?["path"];
            Check(!string.IsNullOrEmpty(expectedPath) && File.Exists(FullProjectPath(expectedPath)),
                $"consumer 定位 expected 路径存在：{expectedPath}");
            if (!string.IsNullOrEmpty(expectedPath) && File.Exists(FullProjectPath(expectedPath)))
            {
                JObject expected = JObject.Parse(File.ReadAllText(FullProjectPath(expectedPath), Encoding.UTF8));
                string independentHash = IndependentCanonicalHash(IndependentExpectedProjection(expected));
                Check(string.Equals((string)manifest["expected"]["canonicalSha256"], independentHash,
                          StringComparison.Ordinal),
                    "consumer 独立复算 expected 规范化哈希一致");
            }

            Check(string.Equals((string)manifest["keys"]?["assetKeysSha256"],
                      IndependentFileSha256(AssetKeysGenerator.OutputPath), StringComparison.Ordinal),
                "consumer 独立复算 AssetKeys 文件 sha256 一致");
            Check(string.Equals((string)manifest["keys"]?["assetLabelsSha256"],
                      IndependentFileSha256(AssetKeysGenerator.LabelsOutputPath), StringComparison.Ordinal),
                "consumer 独立复算 AssetLabels 文件 sha256 一致");

            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            Check(settings != null && settings.groups != null && settings.groups.Count > 0,
                "consumer 需要 live Addressables 分组来核对一个分组");
            if (settings == null || settings.groups == null || settings.groups.Count == 0) return;
            AddressableAssetGroup group = settings.groups.Where(value => value != null)
                .OrderBy(value => value.name, StringComparer.Ordinal).First();
            JObject recordedGroup = ((JArray)manifest["groups"])?.OfType<JObject>()
                .FirstOrDefault(value => string.Equals((string)value["name"], group.name, StringComparison.Ordinal));
            Check(recordedGroup != null, $"consumer 在清单 groups 里定位到分组 {group.name}");
            if (recordedGroup == null) return;
            int liveEntries = group.entries?.Count ?? 0;
            Check((int?)recordedGroup["entryCount"] == liveEntries,
                $"consumer 核对分组 {group.name} entryCount {liveEntries}");
            int liveKeys = AssetKeysGenerator.CollectKeyOwners(settings).Values
                .Count(owner => string.Equals(owner, group.name, StringComparison.Ordinal));
            Check((int?)recordedGroup["keyCount"] == liveKeys,
                $"consumer 核对分组 {group.name} keyCount {liveKeys}");
            Check(string.Equals((string)recordedGroup["canonicalGroupSha256"],
                      IndependentCanonicalHash(IndependentGroupProjection(group)), StringComparison.Ordinal),
                $"consumer 独立复算分组 {group.name} 的 canonicalGroupSha256 一致");

            Debug.Log($"{Tag} consumer fixture：只按文档字段解析清单，独立复算并核对内容根/分组/expected/keys/knownMissing；" +
                      "契约可被消费，后续接入工作仍负责真实消费（签名/校验/按清单加载）。");
            Check(true, "consumer fixture 证明清单契约可被独立消费（后续接入工作仍负责真实消费）");
        }

        /// <summary>
        /// 框架-only 契约（移除 GameKit 后 contentRoots 为空）：独立复算全部框架组的 entryCount/keyCount/
        /// canonicalGroupSha256 与 AssetKeys/AssetLabels 哈希，并确认 expected/knownMissing/generated 为 null。
        /// </summary>
        static void ConsumerViewFrameworkOnly(JObject manifest)
        {
            Check(manifest["expected"] == null || manifest["expected"].Type == JTokenType.Null,
                "consumer 框架-only：expected 为 null");
            Check(manifest["knownMissing"] == null || manifest["knownMissing"].Type == JTokenType.Null,
                "consumer 框架-only：knownMissing 为 null");
            Check(manifest["generated"] == null || manifest["generated"].Type == JTokenType.Null,
                "consumer 框架-only：generated 为 null");
            Check(string.Equals((string)manifest["keys"]?["assetKeysSha256"],
                      IndependentFileSha256(AssetKeysGenerator.OutputPath), StringComparison.Ordinal),
                "consumer 独立复算 AssetKeys 文件 sha256 一致");
            Check(string.Equals((string)manifest["keys"]?["assetLabelsSha256"],
                      IndependentFileSha256(AssetKeysGenerator.LabelsOutputPath), StringComparison.Ordinal),
                "consumer 独立复算 AssetLabels 文件 sha256 一致");
            var recordedGroups = manifest["groups"] as JArray;
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            Check(recordedGroups != null && settings != null && settings.groups != null && settings.groups.Count > 0,
                "consumer 框架-only 需要清单 groups 与 live Addressables 分组");
            if (recordedGroups == null || settings == null || settings.groups == null) return;
            List<AddressableAssetGroup> liveGroups = settings.groups.Where(value => value != null)
                .OrderBy(value => value.name, StringComparer.Ordinal).ToList();
            Check(recordedGroups.Count == liveGroups.Count && liveGroups.Count > 0,
                $"consumer 框架-only groups {recordedGroups.Count} 与 live {liveGroups.Count} 一致");
            Check(recordedGroups.OfType<JObject>().All(value => !((string)value["name"] ?? "").Contains("GameKit")),
                "consumer 框架-only 清单不含 GameKit 分组");
            var keyOwners = AssetKeysGenerator.CollectKeyOwners(settings);
            foreach (AddressableAssetGroup group in liveGroups)
            {
                JObject recordedGroup = recordedGroups.OfType<JObject>()
                    .FirstOrDefault(value => string.Equals((string)value["name"], group.name, StringComparison.Ordinal));
                Check(recordedGroup != null, $"consumer 在清单 groups 里定位到分组 {group.name}");
                if (recordedGroup == null) continue;
                int liveEntries = group.entries?.Count ?? 0;
                Check((int?)recordedGroup["entryCount"] == liveEntries,
                    $"consumer 核对分组 {group.name} entryCount {liveEntries}");
                int liveKeys = keyOwners.Values.Count(owner => string.Equals(owner, group.name, StringComparison.Ordinal));
                Check((int?)recordedGroup["keyCount"] == liveKeys,
                    $"consumer 核对分组 {group.name} keyCount {liveKeys}");
                Check(string.Equals((string)recordedGroup["canonicalGroupSha256"],
                          IndependentCanonicalHash(IndependentGroupProjection(group)), StringComparison.Ordinal),
                    $"consumer 独立复算分组 {group.name} 的 canonicalGroupSha256 一致");
            }
            Debug.Log($"{Tag} consumer framework-only fixture：只按文档字段解析清单，独立复算并核对 {liveGroups.Count} 个框架组与 keys；" +
                      "contentRoots/expected/knownMissing 为空。");
            Check(true, "consumer fixture 证明框架-only 清单契约可被独立消费（后续接入工作仍负责真实消费）");
        }

        // ---- consumer 视图的独立实现（故意不用 ResourcePathManifestCore 的哈希/投影） ----

        static string FullProjectPath(string projectRelative) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", projectRelative ?? ""));

        static string IndependentSha256(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(new UTF8Encoding(false).GetBytes(text ?? ""));
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) builder.Append(value.ToString("x2"));
                return builder.ToString();
            }
        }

        static string IndependentFileSha256(string projectRelative)
        {
            string path = FullProjectPath(projectRelative);
            if (!File.Exists(path)) return null;
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) builder.Append(value.ToString("x2"));
                return builder.ToString();
            }
        }

        static string IndependentCanonicalHash(JToken token) =>
            IndependentSha256(IndependentCanonical(token).ToString(Formatting.None));

        static JToken IndependentCanonical(JToken token)
        {
            if (token is JObject obj)
            {
                var result = new JObject();
                foreach (JProperty property in obj.Properties().OrderBy(value => value.Name, StringComparer.Ordinal))
                    result[property.Name] = IndependentCanonical(property.Value);
                return result;
            }
            if (token is JArray array)
                return new JArray(array.Select(IndependentCanonical)
                    .OrderBy(item => item.ToString(Formatting.None), StringComparer.Ordinal));
            return token?.DeepClone() ?? JValue.CreateNull();
        }

        static JToken IndependentChild(JToken token, string name) =>
            token?[name]?.DeepClone() ?? JValue.CreateNull();

        /// <summary>consumer 按文档保留的 expected 断言字段（和生成方投影语义相同，但实现独立）。</summary>
        static JObject IndependentExpectedProjection(JObject expected)
        {
            var root = new JObject
            {
                ["schemaVersion"] = IndependentChild(expected, "schemaVersion"),
                ["assertionScope"] = IndependentChild(expected, "assertionScope"),
                ["moduleClosure"] = IndependentChild(expected, "moduleClosure"),
            };
            var groups = new JObject();
            if (expected?["groups"] is JObject sourceGroups)
            {
                foreach (JProperty property in sourceGroups.Properties()
                             .OrderBy(value => value.Name, StringComparer.Ordinal))
                {
                    JToken group = property.Value;
                    groups[property.Name] = new JObject
                    {
                        ["entries"] = IndependentChild(group, "entries"),
                        ["entriesByCategory"] = IndependentChild(group, "entriesByCategory"),
                        ["sceneKeys"] = IndependentChild(group, "sceneKeys"),
                        ["labels"] = IndependentChild(group, "labels"),
                        ["schema"] = new JObject
                        {
                            ["includeInBuild"] = IndependentChild(IndependentChild(group, "schema"), "includeInBuild"),
                            ["bundleModePackTogether"] =
                                IndependentChild(IndependentChild(group, "schema"), "bundleModePackTogether"),
                        },
                    };
                }
            }
            root["groups"] = groups;
            root["totals"] = IndependentChild(expected, "totals");
            return root;
        }

        /// <summary>consumer 按文档复算组哈希投影：组名 + 排序条目（address/guid/labels）+ schema 语义。</summary>
        static JObject IndependentGroupProjection(AddressableAssetGroup group)
        {
            List<AddressableAssetEntry> entries = (group.entries ??
                    (ICollection<AddressableAssetEntry>)Array.Empty<AddressableAssetEntry>())
                .Where(entry => entry != null).ToList();
            var projected = entries.Select(entry => new
                {
                    Entry = entry,
                    Labels = (entry.labels ?? new HashSet<string>())
                        .Where(label => !string.IsNullOrEmpty(label)).Distinct(StringComparer.Ordinal)
                        .OrderBy(label => label, StringComparer.Ordinal).ToList(),
                })
                .OrderBy(value => value.Entry.address ?? "", StringComparer.Ordinal)
                .ThenBy(value => value.Entry.guid ?? "", StringComparer.Ordinal)
                .ThenBy(value => string.Join("\n", value.Labels), StringComparer.Ordinal)
                .ToList();
            var array = new JArray(projected.Select(value => new JObject
            {
                ["address"] = value.Entry.address ?? "",
                ["guid"] = value.Entry.guid ?? "",
                ["labels"] = new JArray(value.Labels),
            }));
            BundledAssetGroupSchema bundled = group.GetSchema<BundledAssetGroupSchema>();
            ContentUpdateGroupSchema update = group.GetSchema<ContentUpdateGroupSchema>();
            PlayerDataGroupSchema player = group.GetSchema<PlayerDataGroupSchema>();
            var schema = new JObject
            {
                ["bundledAsset"] = bundled == null
                    ? JValue.CreateNull()
                    : new JObject
                    {
                        ["includeInBuild"] = bundled.IncludeInBuild,
                        ["bundleModePackTogether"] =
                            bundled.BundleMode == BundledAssetGroupSchema.BundlePackingMode.PackTogether,
                    },
                ["contentUpdate"] = update == null
                    ? JValue.CreateNull()
                    : new JObject { ["staticContent"] = update.StaticContent },
                ["playerData"] = player != null,
            };
            return new JObject
            {
                ["name"] = group.name ?? "",
                ["entries"] = array,
                ["schema"] = schema,
            };
        }

        // ---- 合成输入 ----

        static List<string> SyntheticGroupNames(int count) =>
            Enumerable.Range(0, count).Select(index => $"G{index:D2}").ToList();

        static ResourcePathManifestCore.LiveSnapshot SyntheticSnapshot(
            int groupCount = 12, int totalEntries = 707, bool withContentRoot = true)
        {
            var snapshot = new ResourcePathManifestCore.LiveSnapshot
            {
                AssetKeysPath = "Assets/Scripts/Game/Generated/AssetKeys.cs",
                AssetKeysSha256 = new string('a', 64),
                AssetLabelsPath = "Assets/Scripts/Game/Generated/AssetLabels.cs",
                AssetLabelsSha256 = new string('b', 64),
            };
            List<string> names = SyntheticGroupNames(groupCount);
            int perGroup = totalEntries / Math.Max(1, groupCount);
            int remainder = totalEntries % Math.Max(1, groupCount);
            for (int index = 0; index < groupCount; index++)
            {
                int entryCount = perGroup + (index < remainder ? 1 : 0);
                var group = new ResourcePathManifestCore.GroupView
                {
                    Name = names[index],
                    KeyCount = index,
                    Schema = new ResourcePathManifestCore.GroupSchemaView
                    {
                        HasBundled = true,
                        IncludeInBuild = true,
                        BundleModePackTogether = true,
                        HasContentUpdate = true,
                        StaticContent = false,
                    },
                };
                for (int entry = 0; entry < entryCount; entry++)
                {
                    group.Entries.Add(new ResourcePathManifestCore.GroupEntryView
                    {
                        Address = $"Synthetic/{names[index]}/Item{entry:D3}",
                        Guid = $"{index:x8}{entry:x24}",
                        Labels = new List<string>(),
                    });
                }
                snapshot.Groups.Add(group);
            }

            if (withContentRoot)
            {
                // expected/knownMissing/generated 都挂在内容根下：框架-only 副本没有内容根，也就没有这些段。
                var expected = new ResourcePathManifestCore.ExpectedView
                {
                    Path = "ArtSource/Synthetic/addressables-expected.json",
                    Json = SyntheticExpectedJson(names, totalEntries),
                    SchemaVersion = 3,
                    TotalEntries = totalEntries,
                };
                foreach (ResourcePathManifestCore.GroupView group in snapshot.Groups)
                {
                    expected.Scope.Add(group.Name);
                    expected.Entries[group.Name] = group.Entries.Count;
                    expected.IncludeInBuild[group.Name] = true;
                    expected.PackTogether[group.Name] = true;
                }
                expected.Prefixes.Add("G");
                snapshot.Expected = expected;

                snapshot.ContentRoots.Add(new ResourcePathManifestCore.ContentRootView
                {
                    Root = "Assets/ThirdParty/Synthetic",
                    SourceManifest = "Assets/ThirdParty/Synthetic/source-manifest.json",
                    KnownMissing = "ArtSource/Synthetic/known-missing.json",
                    Generated = "ArtSource/Synthetic/generated-files.json",
                });
                snapshot.KnownMissing = new ResourcePathManifestCore.RegistryView
                {
                    Path = "ArtSource/Synthetic/known-missing.json",
                    Sha256 = new string('c', 64),
                    Counts = new JObject
                    {
                        ["entries"] = 3,
                        ["byBucket"] = new JObject { ["missing-asset"] = 2, ["known-gap"] = 1 },
                        ["byKind"] = new JObject { ["asset"] = 3 },
                    },
                };
                snapshot.Generated = new ResourcePathManifestCore.RegistryView
                {
                    Path = "ArtSource/Synthetic/generated-files.json",
                    Sha256 = new string('d', 64),
                };
            }
            return snapshot;
        }

        static JObject SyntheticExpectedJson(IEnumerable<string> names, int totalEntries)
        {
            List<string> scope = names.ToList();
            int perGroup = totalEntries / Math.Max(1, scope.Count);
            int remainder = totalEntries % Math.Max(1, scope.Count);
            var groups = new JObject();
            for (int index = 0; index < scope.Count; index++)
            {
                groups[scope[index]] = new JObject
                {
                    ["entries"] = perGroup + (index < remainder ? 1 : 0),
                    ["entriesByCategory"] = new JObject { ["Synthetic"] = perGroup },
                    ["sceneKeys"] = new JArray(),
                    ["labels"] = new JArray(),
                    ["groupAssetSha256"] = new string('e', 64),
                    ["bundleCount"] = 1,
                    ["bundleCountReason"] = "synthetic",
                    ["schema"] = new JObject
                    {
                        ["path"] = "Assets/SyntheticGroupSchema.asset",
                        ["includeInBuild"] = true,
                        ["bundleModePackTogether"] = true,
                    },
                };
            }
            return new JObject
            {
                ["schemaVersion"] = 3,
                ["scope"] = "synthetic",
                ["generatedAtUtc"] = "2026-11-23T00:00:00Z",
                ["codeCommit"] = "synthetic",
                ["assertionScope"] = new JArray(scope),
                ["moduleClosure"] = new JObject
                {
                    ["moduleId"] = "synthetic",
                    ["onDemandGroups"] = new JArray(scope),
                    ["notOnDemand"] = new JObject(),
                    ["closureGroupPrefixes"] = new JArray("G"),
                },
                ["derivation"] = new JObject { ["rule"] = "synthetic" },
                ["source"] = new JObject { ["groupAssets"] = new JObject() },
                ["groups"] = groups,
                ["totals"] = new JObject { ["entries"] = totalEntries, ["bundles"] = scope.Count },
                ["notes"] = new JArray("synthetic"),
                ["recordedBuilds"] = new JObject(),
            };
        }

        static bool Only(List<ResourcePathManifestCore.ManifestProblem> problems, string code) =>
            problems.Count > 0 && problems.All(problem => problem.Code == code);

        static string Describe(List<ResourcePathManifestCore.ManifestProblem> problems) =>
            problems.Count == 0 ? "无问题" : string.Join("；", problems.Select(problem => problem.ToString()));

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL {message}");
            }
        }
    }
}
