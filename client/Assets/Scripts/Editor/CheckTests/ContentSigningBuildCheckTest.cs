using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 内容签名构建侧的正反例：公钥配置、选键、构建身份和 update=None。
    /// 细节：公钥配置 schema/重复 keyId/base64/exponent/testOnly、
    /// 开发/生产键选择、构建身份字段和 update=None 例外。测试只在内存里构造配置/计划，不写 Assets、不构建 Player；
    /// 未注册进 smoke（和 01/02 的契约测试一样用反射调用）。
    /// </summary>
    public static class ContentSigningBuildCheckTest
    {
        const string Tag = "[ContentSigningBuildTest]";

        // 项目 ProjectSettings/JunoFrameworkContentSigning.json 里的测试公钥（只有公钥；私钥在 TestOutput，不进 git）。
        const string TestModulus =
            "lo070GRdQ1ohCt3fkCM+8xFMjKXPItRfrYd5Np6DcKIJkigq6jiOZzumPPZm7S8z0yi4jQeCjvsr3QjHYEXvqjU13IYoyCekvu4iOjnY6wqBlgr5NePCcb7N4lUnQhMe1+thYqBiAV1WE/2gsHcA7T9qO8CvgsMwDYoU5CVv78XNwlsGrU2eIkdKMcGdsAleQY0MdVXsDPml8dXePsXCEeKnNpWScyrkOoQIyaSe+WP4BqXiBLfmOd8drk0wFtMc7E4gKpl4Vz4xx2qkYNXROFsbEr/Ye49An1bBbU3+cruF8zMkqCXtKOK4aAQOjxpvF453Jaci2yFwiJZz2eG2ew==";
        const string TestExponent = "AQAB";

        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            ValidConfig();
            ConfigNegatives();
            KeySelection();
            Identity();
            RealConfig();
            StagedCatalogCases();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void ValidConfig()
        {
            string json = ConfigJson("test-key-1", "prod-key-1",
                KeyJson("test-key-1", TestModulus, TestExponent, true) + "," +
                KeyJson("prod-key-1", TestModulus, TestExponent, false));
            Check(ContentSigningBuild.TryParseConfig(json, out var config, out string problem),
                "有效配置：开发测试键 + 生产键解析通过" + Describe(problem));
            Check(config != null && config.schemaVersion == 1 && config.keys.Count == 2 &&
                  config.developmentKeyId == "test-key-1" && config.productionKeyId == "prod-key-1" &&
                  config.allowedKinds.Count == 1 && config.allowedKinds[0] == "catalog_*.hash",
                "有效配置：schema/键数量/development/production/allowedKinds");

            string minimal = "{\"schemaVersion\":1,\"developmentKeyId\":\"test-key-1\",\"productionKeyId\":\"\"," +
                             "\"keys\":[" + KeyJson("test-key-1", TestModulus, TestExponent, true) + "]}";
            Check(ContentSigningBuild.TryParseConfig(minimal, out var minimalConfig, out problem),
                "有效配置：productionKeyId 可为空、allowedKinds 可省略（模板态）" + Describe(problem));
            Check(minimalConfig != null && minimalConfig.allowedKinds.Count == 0,
                "有效配置：allowedKinds 缺省为空");

            var key = new ContentSigningBuild.SigningKeyConfig
            {
                keyId = "test-key-1",
                modulus = TestModulus,
                exponent = TestExponent,
                testOnly = true,
            };
            Check(ContentSigningBuild.PublicKeyDigest(key) ==
                  "aa6b22a31d192540c71dca81c6c1220aa3f4513959cee8b767a02ff9ea659227",
                "公钥摘要：和 CLI 的 publicKeySha256 同口径（SHA-256(keyId\\0modulus\\0exponent)）");
        }

        static void ConfigNegatives()
        {
            string validKey = KeyJson("test-key-1", TestModulus, TestExponent, true);
            ExpectConfigRejected("schemaVersion 不是 1", "{\"schemaVersion\":2,\"developmentKeyId\":\"test-key-1\"," +
                "\"productionKeyId\":\"\",\"keys\":[" + validKey + "]}", "schemaVersion");
            ExpectConfigRejected("根字段不认识", "{\"schemaVersion\":1,\"developmentKeyId\":\"test-key-1\"," +
                "\"productionKeyId\":\"\",\"keys\":[" + validKey + "],\"extra\":1}", "不认识的字段");
            ExpectConfigRejected("keys 为空", ConfigJson("test-key-1", "", ""), "keys 不能为空");
            ExpectConfigRejected("重复 keyId", ConfigJson("test-key-1", "",
                validKey + "," + KeyJson("test-key-1", TestModulus, TestExponent, true)), "重复");
            ExpectConfigRejected("缺 testOnly", ConfigJson("test-key-1", "",
                "{\"keyId\":\"test-key-1\",\"modulus\":\"" + TestModulus + "\",\"exponent\":\"" + TestExponent + "\"}"),
                "testOnly");
            ExpectConfigRejected("modulus 不是 base64", ConfigJson("test-key-1", "",
                KeyJson("test-key-1", "not base64 !!", TestExponent, true)), "base64");
            ExpectConfigRejected("modulus 不是 256 字节", ConfigJson("test-key-1", "",
                KeyJson("test-key-1", Convert.ToBase64String(new byte[255]), TestExponent, true)), "256 字节");

            byte[] evenModulus = Convert.FromBase64String(TestModulus);
            evenModulus[evenModulus.Length - 1] &= 0xFE;
            ExpectConfigRejected("modulus 是偶数", ConfigJson("test-key-1", "",
                KeyJson("test-key-1", Convert.ToBase64String(evenModulus), TestExponent, true)), "偶数");

            byte[] topBitClear = Convert.FromBase64String(TestModulus);
            topBitClear[0] &= 0x7F;
            ExpectConfigRejected("modulus 最高位不是 1", ConfigJson("test-key-1", "",
                KeyJson("test-key-1", Convert.ToBase64String(topBitClear), TestExponent, true)), "最高位");

            ExpectConfigRejected("exponent 是偶数", ConfigJson("test-key-1", "",
                KeyJson("test-key-1", TestModulus, Convert.ToBase64String(new byte[] { 1, 0, 2 }), true)), "奇数");
            ExpectConfigRejected("exponent 为 0", ConfigJson("test-key-1", "",
                KeyJson("test-key-1", TestModulus, Convert.ToBase64String(new byte[] { 0, 0, 0 }), true)), ">=3");
            ExpectConfigRejected("developmentKeyId 指向不存在的键", ConfigJson("missing-key", "",
                validKey), "developmentKeyId");
            ExpectConfigRejected("productionKeyId 指向测试键", ConfigJson("test-key-1", "test-key-1",
                validKey), "testOnly");
            ExpectConfigRejected("allowedKinds 不是数组", "{\"schemaVersion\":1,\"developmentKeyId\":\"test-key-1\"," +
                "\"productionKeyId\":\"\",\"keys\":[" + validKey + "],\"allowedKinds\":\"catalog_*.hash\"}", "allowedKinds");
        }

        static void KeySelection()
        {
            string json = ConfigJson("test-key-1", "prod-key-1",
                KeyJson("test-key-1", TestModulus, TestExponent, true) + "," +
                KeyJson("prod-key-1", TestModulus, TestExponent, false));
            ContentSigningBuild.TryParseConfig(json, out var config, out _);

            Check(ContentSigningBuild.TrySelectKey(config, true, out var development, out string problem) &&
                  development.keyId == "test-key-1" && development.testOnly,
                "选键：开发包/ReleaseLocal 选 developmentKeyId（testOnly=true）" + Describe(problem));
            Check(ContentSigningBuild.TrySelectKey(config, false, out var production, out problem) &&
                  production.keyId == "prod-key-1" && !production.testOnly,
                "选键：正式发布选 productionKeyId（testOnly=false）" + Describe(problem));

            ContentSigningBuild.TryParseConfig(ConfigJson("test-key-1", "", KeyJson("test-key-1", TestModulus,
                TestExponent, true)), out var template, out _);
            Check(!ContentSigningBuild.TrySelectKey(template, false, out _, out problem) &&
                  problem.Contains("productionKeyId"),
                "选键反例：正式发布缺 productionKeyId 被 SIGN-KEY 拦");
            Check(ContentSigningBuild.TrySelectKey(template, true, out _, out problem),
                "选键：模板态开发包仍可用 developmentKeyId");

            ContentSigningBuild.TryParseConfig(ConfigJson("test-key-1", "prod-key-1",
                KeyJson("test-key-1", TestModulus, TestExponent, false) + "," +
                KeyJson("prod-key-1", TestModulus, TestExponent, true)), out var mixed, out problem);
            Check(mixed == null && problem.Contains("developmentKeyId"),
                "配置反例：developmentKeyId 指向 testOnly=false 的键被 SIGN-CONFIG 拦");

            ExpectConfigRejected("生产键 testOnly=true", ConfigJson("test-key-1", "prod-key-1",
                KeyJson("test-key-1", TestModulus, TestExponent, true) + "," +
                KeyJson("prod-key-1", TestModulus, TestExponent, true)), "productionKeyId");
        }

        static void Identity()
        {
            var key = new ContentSigningBuild.SigningKeyConfig
            {
                keyId = "test-key-1",
                modulus = TestModulus,
                exponent = TestExponent,
                testOnly = true,
            };
            var plan = new BuildPlan
            {
                Product = new BuildPlanProduct
                {
                    Id = "online-windows",
                    Platform = "StandaloneWindows64",
                    Distribution = "Standalone",
                    Update = "Resources",
                    ContentGeneration = 3,
                    MinimumLoaderVersion = "1.2.3",
                },
            };
            Check(ContentSigningBuild.IsSigningApplicable(plan), "身份：update=Resources 需要注入");
            Check(ContentSigningBuild.TryBuildIdentity(plan, BuildTarget.StandaloneWindows64, true, key,
                    out var identity, out string problem),
                "身份：产品计划 + 测试键生成身份" + Describe(problem));
            Check(identity != null &&
                  identity.product == "online-windows" && identity.channel == "online-windows" &&
                  identity.platform == "StandaloneWindows64" && identity.distribution == "Standalone" &&
                  identity.contentGeneration == 3 && identity.minimumLoaderVersion == "1.2.3" &&
                  identity.keyId == "test-key-1" && identity.schemaVersion == 1,
                "身份：product/channel/platform/generation/minLoad/distribution/keyId 一致");

            plan.Product.Update = "None";
            Check(!ContentSigningBuild.IsSigningApplicable(plan), "身份：update=None 不注入/不签名");
            plan.Product.Update = "Resources";

            plan.Product.MinimumLoaderVersion = "abc";
            Check(!ContentSigningBuild.TryBuildIdentity(plan, BuildTarget.StandaloneWindows64, true, key,
                    out _, out problem) && problem.Contains("minimumLoaderVersion"),
                "身份反例：minimumLoaderVersion 不是 System.Version");
            plan.Product.MinimumLoaderVersion = "";
            Check(ContentSigningBuild.TryBuildIdentity(plan, BuildTarget.StandaloneWindows64, true, key,
                    out var fallback, out problem) && Version.TryParse(fallback.minimumLoaderVersion, out _),
                "身份：minimumLoaderVersion 空时用构建版本" + Describe(problem));

            plan.Product.ContentGeneration = -1;
            Check(!ContentSigningBuild.TryBuildIdentity(plan, BuildTarget.StandaloneWindows64, true, key,
                    out _, out problem) && problem.Contains("contentGeneration"),
                "身份反例：contentGeneration 为负");
            plan.Product.ContentGeneration = 1;

            Check(!ContentSigningBuild.TryBuildIdentity(plan, BuildTarget.Android, true, key,
                    out _, out problem) && problem.Contains("platform"),
                "身份反例：产品和构建平台不一致");
            Check(!ContentSigningBuild.TryBuildIdentity(plan, BuildTarget.StandaloneWindows64, false, key,
                    out _, out problem) && problem.Contains("testOnly"),
                "身份反例：正式发布用测试键");
        }

        static void RealConfig()
        {
            Check(ContentSigningBuild.TryLoadConfig(out var config, out string problem),
                "仓库配置：ProjectSettings/JunoFrameworkContentSigning.json 解析通过" + Describe(problem));
            if (config == null) return;
            Check(ContentSigningBuild.TrySelectKey(config, true, out var development, out problem) &&
                  development.testOnly,
                "仓库配置：开发/ReleaseLocal 有测试键可用" + Describe(problem));
            Check(config.productionKeyId == "" &&
                  !ContentSigningBuild.TrySelectKey(config, false, out _, out problem) &&
                  problem.Contains("productionKeyId"),
                "仓库配置：productionKeyId 为空（模板态），正式发布会被 SIGN-KEY 拦");
        }


        static void StagedCatalogCases()
        {
            string root = BuildPaths.Resolve("Temp/JunoFramework/ContentSigningBuildCheckTest");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            try
            {
                MethodInfo collect = typeof(ContentSigningBuild).GetMethod("TryCollectReleaseFiles", BindingFlags.NonPublic | BindingFlags.Static);
                ParameterInfo[] parameters = collect?.GetParameters();
                bool withVersion = parameters != null && parameters.Length == 7;
                if (collect == null || !(parameters.Length == 6 || withVersion))
                {
                    Check(false, "F-05 暂存区 catalog：找不到 TryCollectReleaseFiles 的预期签名");
                    return;
                }

                string dual = MakeStaging(root, "dual", new[] { "0.1.0", "0.1.1" }, "0.1.1");
                InvokeCollect(collect, withVersion, dual, "0.1.1", out bool dualOk, out string dualCatalogName,
                    out string dualHashName, out string dualHash, out string dualProblem);
                Check(dualOk && dualCatalogName == "catalog_0.1.1.json" && dualHashName == "catalog_0.1.1.hash"
                      && dualHash == "hash-0.1.1" && dualProblem == null,
                    $"F-05 暂存区有旧 catalog_0.1.0.json 和当前 catalog_0.1.1.json：按当前版本收集成功（{dualProblem ?? dualCatalogName}）");

                string oldOnly = MakeStaging(root, "old-only", new[] { "0.1.0" }, "0.1.0");
                InvokeCollect(collect, withVersion, oldOnly, "0.1.1", out bool oldOk, out _, out _, out _, out string oldProblem);
                Check(!oldOk && oldProblem != null && oldProblem.Contains("catalog_0.1.1.json"),
                    $"F-05 暂存区只有旧 catalog_0.1.0.json：当前版本 0.1.1 找不到要的 catalog（{oldProblem}）");

                string none = MakeStaging(root, "none", new string[0], "0.1.1");
                InvokeCollect(collect, withVersion, none, "0.1.1", out bool noneOk, out _, out _, out _, out string noneProblem);
                Check(!noneOk && noneProblem != null && noneProblem.Contains("catalog_0.1.1.json"),
                    $"F-05 暂存区没有 catalog：当前版本 0.1.1 找不到要的 catalog（{noneProblem}）");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        static string MakeStaging(string root, string name, string[] catalogVersions, string hashVersion)
        {
            string folder = Path.Combine(root, name);
            Directory.CreateDirectory(folder);
            foreach (string version in catalogVersions)
                File.WriteAllText(Path.Combine(folder, "catalog_" + version + ".json"), "{\"m_InternalIds\":[]}");
            if (!string.IsNullOrEmpty(hashVersion))
                File.WriteAllText(Path.Combine(folder, "catalog_" + hashVersion + ".hash"), "hash-" + hashVersion);
            File.WriteAllText(Path.Combine(folder, "app_version.json"), "{}");
            File.WriteAllText(Path.Combine(folder, "patch_manifest.json"), "{\"bundles\":[]}");
            return folder;
        }

        static void InvokeCollect(MethodInfo collect, bool withVersion, string staging, string version,
            out bool ok, out string catalogName, out string catalogHashName, out string catalogHash, out string problem)
        {
            object[] args = withVersion
                ? new object[] { staging, version, null, null, null, null, null }
                : new object[] { staging, null, null, null, null, null };
            ok = (bool)collect.Invoke(null, args);
            int firstOut = withVersion ? 2 : 1;
            catalogName = args[firstOut + 1] as string;
            catalogHashName = args[firstOut + 2] as string;
            catalogHash = args[firstOut + 3] as string;
            problem = args[firstOut + 4] as string;
        }

        static void ExpectConfigRejected(string what, string json, string keyword)
        {
            bool ok = !ContentSigningBuild.TryParseConfig(json, out _, out string problem);
            Check(ok && problem != null && problem.Contains(keyword),
                $"配置反例：{what}（期望拒绝含 '{keyword}'）");
        }

        static string ConfigJson(string developmentKeyId, string productionKeyId, string keys) =>
            "{\"schemaVersion\":1,\"developmentKeyId\":\"" + developmentKeyId + "\"," +
            "\"productionKeyId\":\"" + productionKeyId + "\",\"keys\":[" + keys + "]," +
            "\"allowedKinds\":[\"catalog_*.hash\"]}";

        static string KeyJson(string keyId, string modulus, string exponent, bool testOnly) =>
            "{\"keyId\":\"" + keyId + "\",\"modulus\":\"" + modulus + "\",\"exponent\":\"" + exponent + "\"," +
            "\"testOnly\":" + (testOnly ? "true" : "false") + "}";

        static string Describe(string problem) => string.IsNullOrEmpty(problem) ? "" : $"（{problem}）";

        static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS: {what}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: {what}");
            }
        }
    }
}
