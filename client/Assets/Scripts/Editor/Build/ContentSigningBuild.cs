using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using JunoFramework.Core.Assets;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 内容签名的构建侧：公钥配置、构建身份注入、按产品发布根和构建清单。
    /// 细节：
    /// - 读 <c>ProjectSettings/JunoFrameworkContentSigning.json</c>（进 git，只有公钥）：schema 1、
    ///   developmentKeyId/productionKeyId、keys[]（keyId/modulus/exponent/testOnly）、allowedKinds；
    /// - 开发包/ReleaseLocal 选 developmentKeyId（必须 testOnly=true）；正式发布选 productionKeyId（必须 testOnly=false）；
    ///   缺键、指向的键不存在、测试/生产混用都由构建检查 SIGN-KEY 拦住；
    /// - PlayerBuild 在 BuildPlayer 前把选中的公钥和构建身份写到 Assets/Resources/，构建后删除；update=None 不注入；
    /// - 产品构建成功后把 Addressables 的远程产物复制到按产品的发布根
    ///   <c>ServerData/Release/&lt;product&gt;/&lt;platform&gt;/</c>，并写 <see cref="BuildManifestFileName"/> 给发布 CLI 交叉核对。
    ///   ServerData/Production/&lt;platform&gt;/ 仍是 Addressables 的构建暂存区，不是发布根。
    /// 生产私钥从不进入这里；签名只由 Tools/content_sign.py 在发布端执行。
    /// </summary>
    public static class ContentSigningBuild
    {
        public const string ConfigPath = "ProjectSettings/JunoFrameworkContentSigning.json";
        public const string IdentityAssetPath = "Assets/Resources/JunoFrameworkBuildIdentity.json";
        public const string PublicKeyAssetPath = "Assets/Resources/JunoFrameworkContentKey.json";
        public const string BuildManifestFileName = "release-build-manifest.json";
        public const string LedgerFileName = "signing-ledger.jsonl";
        public const int SchemaVersion = 1;

        /// <summary>公钥配置的一项（keys[]）。</summary>
        [Serializable]
        public sealed class SigningKeyConfig
        {
            public string keyId = "";
            public string modulus = "";
            public string exponent = "";
            public bool testOnly;
        }

        /// <summary>公钥配置。私钥不在这个文件里，也不在仓库里。</summary>
        [Serializable]
        public sealed class SigningConfig
        {
            public int schemaVersion = SchemaVersion;
            public string developmentKeyId = "";
            public string productionKeyId = "";
            public List<SigningKeyConfig> keys = new List<SigningKeyConfig>();

            /// <summary>发布审计允许用 kind=other 的文件模式（例如 catalog_*.hash）。</summary>
            public List<string> allowedKinds = new List<string>();
        }

        /// <summary>构建身份资产：product/channel/platform/contentGeneration/minimumLoaderVersion/distribution/keyId。</summary>
        [Serializable]
        public sealed class BuildIdentity
        {
            public int schemaVersion = SchemaVersion;
            public string product = "";
            public string channel = "";
            public string platform = "";
            public long contentGeneration;
            public string minimumLoaderVersion = "";
            public string distribution = "";
            public string keyId = "";
        }

        /// <summary>注入 Player 的公钥资产（ContentPublicKey 的字段；testOnly 只给审计/诊断）。</summary>
        [Serializable]
        public sealed class PublicKeyAsset
        {
            public int schemaVersion = SchemaVersion;
            public string keyId = "";
            public string modulus = "";
            public string exponent = "";
            public bool testOnly;
        }

        [Serializable]
        public sealed class ManifestFile
        {
            public string file = "";
            public long bytes;
            public string sha256 = "";
        }

        [Serializable]
        public sealed class ManifestPackage
        {
            public string file = "";
            public long bytes;
            public string sha256 = "";
        }

        /// <summary>ProductBuildRunner 写进发布根的构建清单；发布 CLI 用它交叉核对身份和内容。</summary>
        [Serializable]
        public sealed class BuildManifest
        {
            public int schemaVersion = SchemaVersion;
            public string product = "";
            public string channel = "";
            public string platform = "";
            public string distribution = "";
            public string update = "";
            /// <summary>Addressables `.hash` token 文本；catalog 的 .hash 文件不发布，token 由清单/索引携带。</summary>
            public string catalogHash = "";
            public string keyId = "";
            public long contentGeneration;
            public string minimumLoaderVersion = "";
            public string installBaseline = "";
            public bool localTest;
            public string buildCommit = "";
            public string releasePath = "";
            public ManifestPackage package = new ManifestPackage();
            public List<ManifestFile> files = new List<ManifestFile>();
        }

        static bool _createdResourcesFolder;

        /// <summary>update=None 的产品没有远程内容，不注入身份/公钥，也不发布/签名。</summary>
        public static bool IsSigningApplicable(BuildPlan plan) =>
            plan != null && plan.IsProduct && plan.Product != null &&
            plan.Product.Update != BuildPlanScope.UpdateNone;

        /// <summary>构建身份里的最低加载器版本：产品显式配置优先，否则用这次 Player 的 Application.version（bundleVersion）。</summary>
        public static string ResolveMinimumLoaderVersion(BuildPlan plan) =>
            !string.IsNullOrWhiteSpace(plan?.Product?.MinimumLoaderVersion)
                ? plan.Product.MinimumLoaderVersion.Trim()
                : (PlayerSettings.bundleVersion ?? "").Trim();

        /// <summary>读仓库里的公钥配置。失败原因带 SIGN-CONFIG 前缀。</summary>
        public static bool TryLoadConfig(out SigningConfig config, out string problem) =>
            TryParseConfigFile(BuildPaths.Resolve(ConfigPath), out config, out problem);

        /// <summary>读指定路径的公钥配置（测试/迁移用；发布只需默认路径）。</summary>
        public static bool TryParseConfigFile(string path, out SigningConfig config, out string problem)
        {
            config = null;
            problem = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                problem = $"SIGN-CONFIG：找不到公钥配置 {ConfigPath}（发布/构建前按约定建好，仓库只放公钥）。";
                return false;
            }
            string json;
            try
            {
                json = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception e)
            {
                problem = $"SIGN-CONFIG：读不了 {path}：{e.Message}";
                return false;
            }
            return TryParseConfig(json, out config, out problem);
        }

        /// <summary>解析并校验公钥配置 JSON（schema/重复 keyId/base64/exponent/testOnly/allowedKinds）。</summary>
        public static bool TryParseConfig(string json, out SigningConfig config, out string problem)
        {
            config = null;
            problem = null;
            JObject root;
            try
            {
                using var reader = new JsonTextReader(new StringReader(json ?? ""))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Decimal,
                };
                JToken token = JToken.ReadFrom(reader, new JsonLoadSettings
                {
                    CommentHandling = CommentHandling.Ignore,
                    DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                    LineInfoHandling = LineInfoHandling.Ignore,
                });
                if (reader.Read())
                    throw new JsonReaderException("配置结束后还有多余内容");
                root = token as JObject;
                if (root == null) throw new JsonReaderException("配置根节点必须是对象");
            }
            catch (Exception e)
            {
                problem = $"SIGN-CONFIG：{ConfigPath} 不是合法的 JSON 对象：{e.Message}";
                return false;
            }

            var parsed = new SigningConfig();
            try
            {
                RequireOnly(root, "SIGN-CONFIG 配置", "schemaVersion", "developmentKeyId", "productionKeyId", "keys", "allowedKinds");
                parsed.schemaVersion = RequireInt(root, "schemaVersion", "SIGN-CONFIG 配置");
                if (parsed.schemaVersion != SchemaVersion)
                    throw new ContractProblem($"SIGN-CONFIG：schemaVersion 必须是 {SchemaVersion}，实际 {parsed.schemaVersion}");
                parsed.developmentKeyId = OptionalString(root, "developmentKeyId", "SIGN-CONFIG 配置");
                parsed.productionKeyId = OptionalString(root, "productionKeyId", "SIGN-CONFIG 配置");

                JToken keysToken = root["keys"];
                if (!(keysToken is JArray keysArray))
                    throw new ContractProblem("SIGN-CONFIG：keys 必须是数组");
                if (keysArray.Count == 0)
                    throw new ContractProblem("SIGN-CONFIG：keys 不能为空（至少要有开发/测试公钥）");

                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (JToken item in keysArray)
                {
                    if (!(item is JObject keyObject))
                        throw new ContractProblem("SIGN-CONFIG：keys[] 的每一项必须是对象");
                    RequireOnly(keyObject, "SIGN-CONFIG keys[]", "keyId", "modulus", "exponent", "testOnly");
                    var key = new SigningKeyConfig
                    {
                        keyId = RequireString(keyObject, "keyId", "SIGN-CONFIG keys[]"),
                        modulus = RequireString(keyObject, "modulus", "SIGN-CONFIG keys[]"),
                        exponent = RequireString(keyObject, "exponent", "SIGN-CONFIG keys[]"),
                    };
                    if (!ids.Add(key.keyId))
                        throw new ContractProblem($"SIGN-CONFIG：keyId '{key.keyId}' 重复");
                    JToken testOnly = keyObject["testOnly"];
                    if (testOnly == null || testOnly.Type != JTokenType.Boolean)
                        throw new ContractProblem($"SIGN-CONFIG：公钥 '{key.keyId}' 缺少布尔字段 testOnly（测试/生产分离要能机械检查）");
                    key.testOnly = testOnly.Value<bool>();
                    ValidatePublicKey(key);
                    parsed.keys.Add(key);
                }

                if (keysArray.Count > 0)
                {
                    SigningKeyConfig development = FindKey(parsed, parsed.developmentKeyId);
                    if (!string.IsNullOrEmpty(parsed.developmentKeyId))
                    {
                        if (development == null)
                            throw new ContractProblem($"SIGN-CONFIG：developmentKeyId '{parsed.developmentKeyId}' 不在 keys[] 里");
                        if (!development.testOnly)
                            throw new ContractProblem($"SIGN-CONFIG：developmentKeyId '{development.keyId}' 的 testOnly 必须是 true（开发/本地测试只用测试键）");
                    }
                    SigningKeyConfig production = FindKey(parsed, parsed.productionKeyId);
                    if (!string.IsNullOrEmpty(parsed.productionKeyId))
                    {
                        if (production == null)
                            throw new ContractProblem($"SIGN-CONFIG：productionKeyId '{parsed.productionKeyId}' 不在 keys[] 里");
                        if (production.testOnly)
                            throw new ContractProblem($"SIGN-CONFIG：productionKeyId '{production.keyId}' 的 testOnly 不能是 true（正式发布不能用测试键）");
                    }
                }

                JToken allowed = root["allowedKinds"];
                if (allowed != null && allowed.Type != JTokenType.Null)
                {
                    if (!(allowed is JArray allowedArray))
                        throw new ContractProblem("SIGN-CONFIG：allowedKinds 必须是字符串数组");
                    foreach (JToken item in allowedArray)
                    {
                        if (item.Type != JTokenType.String || string.IsNullOrWhiteSpace(item.Value<string>()))
                            throw new ContractProblem("SIGN-CONFIG：allowedKinds 里只能是非空字符串（文件模式）");
                        parsed.allowedKinds.Add(item.Value<string>());
                    }
                }
            }
            catch (ContractProblem e)
            {
                problem = e.Message;
                return false;
            }
            config = parsed;
            return true;
        }

        static void ValidatePublicKey(SigningKeyConfig key)
        {
            if (string.IsNullOrWhiteSpace(key.keyId))
                throw new ContractProblem("SIGN-CONFIG：keyId 不能为空");
            byte[] modulus = DecodeBase64(key.modulus, $"公钥 '{key.keyId}' 的 modulus");
            byte[] exponent = DecodeBase64(key.exponent, $"公钥 '{key.keyId}' 的 exponent");
            if (modulus.Length != 256)
                throw new ContractProblem($"SIGN-CONFIG：公钥 '{key.keyId}' 的 modulus 必须是 256 字节（RSA-2048），实际 {modulus.Length}");
            if ((modulus[0] & 0x80) == 0)
                throw new ContractProblem($"SIGN-CONFIG：公钥 '{key.keyId}' 的 modulus 最高位不是 1（不是 2048 位 RSA 公钥）");
            if ((modulus[modulus.Length - 1] & 1) == 0)
                throw new ContractProblem($"SIGN-CONFIG：公钥 '{key.keyId}' 的 modulus 是偶数（不是合法 RSA 公钥）");
            if (exponent.Length == 0 || exponent.Length > 8)
                throw new ContractProblem($"SIGN-CONFIG：公钥 '{key.keyId}' 的 exponent 必须是 1–8 字节，实际 {exponent.Length}");
            ulong value = 0;
            foreach (byte b in exponent) value = (value << 8) | b;
            if (value < 3 || (value & 1) == 0)
                throw new ContractProblem($"SIGN-CONFIG：公钥 '{key.keyId}' 的 exponent 必须是 >=3 的奇数");
        }

        static byte[] DecodeBase64(string value, string what)
        {
            if (string.IsNullOrEmpty(value))
                throw new ContractProblem($"SIGN-CONFIG：{what} 为空");
            try
            {
                return Convert.FromBase64String(value);
            }
            catch (FormatException e)
            {
                throw new ContractProblem($"SIGN-CONFIG：{what} 不是合法 base64：{e.Message}");
            }
        }

        /// <summary>按包型选公钥：开发包/ReleaseLocal → developmentKeyId（testOnly=true）；正式发布 → productionKeyId（testOnly=false）。</summary>
        public static bool TrySelectKey(SigningConfig config, bool useDevelopment, out SigningKeyConfig key, out string problem)
        {
            key = null;
            problem = null;
            if (config == null)
            {
                problem = "SIGN-KEY：没有公钥配置。";
                return false;
            }
            string id = useDevelopment ? config.developmentKeyId : config.productionKeyId;
            string field = useDevelopment ? "developmentKeyId" : "productionKeyId";
            if (string.IsNullOrWhiteSpace(id))
            {
                problem = useDevelopment
                    ? "SIGN-KEY：开发包/本地测试正式包要 developmentKeyId，但 ProjectSettings/JunoFrameworkContentSigning.json 里是空的。"
                    : "SIGN-KEY：正式发布要 productionKeyId，但 ProjectSettings/JunoFrameworkContentSigning.json 里是空的；" +
                      "先在发布环境配置自己的生产公钥（仓库只放公钥），否则正式包不能签名。";
                return false;
            }
            key = FindKey(config, id);
            if (key == null)
            {
                problem = $"SIGN-KEY：{field} '{id}' 不在 keys[] 里。";
                return false;
            }
            if (useDevelopment && !key.testOnly)
            {
                problem = $"SIGN-KEY：开发包/本地测试正式包选的 {key.keyId} 不是测试键（testOnly=false）。";
                return false;
            }
            if (!useDevelopment && key.testOnly)
            {
                problem = $"SIGN-KEY：正式发布选了测试键 {key.keyId}（testOnly=true）；正式发布必须用 testOnly=false 的生产公钥。";
                return false;
            }
            return true;
        }

        static SigningKeyConfig FindKey(SigningConfig config, string keyId) =>
            string.IsNullOrEmpty(keyId)
                ? null
                : config.keys.FirstOrDefault(key => string.Equals(key.keyId, keyId, StringComparison.Ordinal));

        /// <summary>构造并核对构建身份（和产品计划/选中的公钥一致）。</summary>
        public static bool TryBuildIdentity(BuildPlan plan, BuildTarget target, bool useDevelopment,
            SigningKeyConfig key, out BuildIdentity identity, out string problem)
        {
            identity = null;
            problem = null;
            if (plan?.Product == null)
            {
                problem = "SIGN-KEY：构建身份需要产品计划。";
                return false;
            }
            var product = plan.Product;
            if (string.IsNullOrWhiteSpace(product.Id))
            {
                problem = "SIGN-KEY：产品 id 为空，不能生成构建身份。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(product.Distribution))
            {
                problem = $"SIGN-KEY：产品 {product.Id} 的 distribution 为空，不能生成构建身份。";
                return false;
            }
            if (product.ContentGeneration < 0)
            {
                problem = $"SIGN-KEY：产品 {product.Id} 的 contentGeneration 不能为负（{product.ContentGeneration}）。";
                return false;
            }
            string minimum = ResolveMinimumLoaderVersion(plan);
            if (!Version.TryParse(minimum, out _))
            {
                problem = $"SIGN-KEY：minimumLoaderVersion '{minimum}' 不是 System.Version（客户端按数值比较，不可解析即失败）。";
                return false;
            }
            if (key == null || string.IsNullOrWhiteSpace(key.keyId))
            {
                problem = "SIGN-KEY：没有选中的公钥，不能生成构建身份。";
                return false;
            }
            if (!string.Equals(product.Platform, target.ToString(), StringComparison.Ordinal))
            {
                problem = $"SIGN-KEY：产品 {product.Id} 的 platform 是 {product.Platform}，当前构建平台是 {target}。";
                return false;
            }
            if (useDevelopment != key.testOnly)
            {
                // 正常由 TrySelectKey 拦住；这里再兜一层，避免调用方绕过选择直接传 key。
                problem = $"SIGN-KEY：{(useDevelopment ? "开发/本地测试" : "正式发布")} 与键 {key.keyId} 的 testOnly={key.testOnly} 不一致。";
                return false;
            }
            identity = new BuildIdentity
            {
                product = product.Id,
                channel = product.Id, // G0-4：本期 channel = product id
                platform = target.ToString(),
                contentGeneration = product.ContentGeneration,
                minimumLoaderVersion = minimum,
                distribution = product.Distribution,
                keyId = key.keyId,
            };
            return true;
        }

        /// <summary>PlayerBuild 在 BuildPlayer 前调用：写构建身份 + 选中公钥到 Assets/Resources/（导入是同步的）。</summary>
        public static bool TryWritePlayerAssets(BuildPlan plan, BuildTarget target, bool development, bool localTest,
            out string problem)
        {
            problem = null;
            if (!IsSigningApplicable(plan))
            {
                Debug.Log($"[Build] 签名身份：update={plan?.Product?.Update ?? "（无产品计划）"}，不注入公钥/身份。");
                return true;
            }
            if (!TryLoadConfig(out SigningConfig config, out problem)) return false;
            bool useDevelopment = development || localTest;
            if (!TrySelectKey(config, useDevelopment, out SigningKeyConfig key, out problem)) return false;
            if (!TryBuildIdentity(plan, target, useDevelopment, key, out BuildIdentity identity, out problem)) return false;

            try
            {
                WriteAsset(IdentityAssetPath, JsonUtility.ToJson(identity, true));
                var asset = new PublicKeyAsset
                {
                    keyId = key.keyId,
                    modulus = key.modulus,
                    exponent = key.exponent,
                    testOnly = key.testOnly,
                };
                WriteAsset(PublicKeyAssetPath, JsonUtility.ToJson(asset, true));
            }
            catch (Exception e)
            {
                problem = $"SIGN-KEY：写构建身份/公钥资产失败：{e.Message}";
                CleanupPlayerAssets();
                return false;
            }
            Debug.Log($"[Build] 签名身份：product={identity.product} platform={identity.platform} " +
                      $"distribution={identity.distribution} contentGeneration={identity.contentGeneration} " +
                      $"minimumLoaderVersion={identity.minimumLoaderVersion} keyId={identity.keyId} " +
                      $"testOnly={key.testOnly}（构建后删除临时资产）");
            return true;
        }

        static void WriteAsset(string assetPath, string json)
        {
            string full = BuildPaths.Resolve(assetPath);
            string directory = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(directory)) throw new IOException($"资产路径没有目录：{assetPath}");
            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                _createdResourcesFolder = true;
            }
            File.WriteAllText(full, (json ?? "").Replace("\r\n", "\n") + "\n", new UTF8Encoding(false));
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
            if (!File.Exists(full)) throw new IOException($"导入后文件不见了：{full}");
        }

        /// <summary>删除 PlayerBuild 写的构建身份/公钥资产；失败只警告（.gitignore 兜底）。</summary>
        public static void CleanupPlayerAssets()
        {
            foreach (string assetPath in new[] { IdentityAssetPath, PublicKeyAssetPath })
            {
                try
                {
                    AssetDatabase.DeleteAsset(assetPath);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Build] 删除签名临时资产失败（{assetPath}）：{e.Message}");
                }
                try
                {
                    string full = BuildPaths.Resolve(assetPath);
                    if (File.Exists(full)) File.Delete(full);
                    string meta = full + ".meta";
                    if (File.Exists(meta)) File.Delete(meta);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Build] 清理签名临时资产文件失败（{assetPath}）：{e.Message}");
                }
            }
            CleanupCreatedResourcesFolder();
        }

        static void CleanupCreatedResourcesFolder()
        {
            if (!_createdResourcesFolder) return;
            const string folderAsset = "Assets/Resources";
            try
            {
                string full = BuildPaths.Resolve(folderAsset);
                if (Directory.Exists(full) && Directory.GetFileSystemEntries(full).Length == 0)
                {
                    AssetDatabase.DeleteAsset(folderAsset);
                    string meta = full + ".meta";
                    if (File.Exists(meta)) File.Delete(meta);
                    Debug.Log($"[Build] 签名身份：删掉这次新建的 {folderAsset}/（构建前不存在）。");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 清理新建的 {folderAsset}/ 失败：{e.Message}");
            }
            finally
            {
                _createdResourcesFolder = false;
            }
        }

        /// <summary>按产品的发布根：ServerData/Release/&lt;product&gt;/&lt;platform&gt;/。</summary>
        public static string ReleaseRoot(BuildPlan plan, BuildTarget target) =>
            $"ServerData/Release/{plan?.Product?.Id}/{target}";

        /// <summary>
        /// 产品构建成功后调用（正式包/ReleaseLocal，update != None）：把这次 Addressables 远程产物复制到发布根，
        /// 写构建清单（product/platform/distribution/update/keyId/contentGeneration/minimumLoaderVersion/build commit）。
        /// 只复制 catalog 引用的远程文件 + 清单（避免把暂存区里上一次的旧 bundle 带进发布根）；
        /// 旧发布根的签名产物会清掉，只保留 signing-ledger.jsonl（台账不进包/CDN）。
        /// </summary>
        public static bool TryPublishRelease(BuildPlanScope scope, ProductBuildResult result, out string problem)
        {
            problem = null;
            BuildPlan plan = scope?.Plan;
            if (!IsSigningApplicable(plan))
            {
                Debug.Log("[Build] 发布暂存：update=None/无产品计划，不生成发布根。");
                return true;
            }
            if (scope.Development)
            {
                Debug.Log("[Build] 发布暂存：开发包不生成发布根（签名/发布只对正式包/ReleaseLocal）。");
                return true;
            }

            if (!TryLoadConfig(out SigningConfig config, out problem)) return false;
            bool useDevelopment = scope.LocalTest;
            if (!TrySelectKey(config, useDevelopment, out SigningKeyConfig key, out problem)) return false;
            if (!TryBuildIdentity(plan, scope.Target, useDevelopment, key, out BuildIdentity identity, out problem)) return false;

            string staging;
            string playerBuildVersion;
            try
            {
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                string profileId = settings?.profileSettings.GetProfileId(AssetConventions.ProductionProfile);
                if (settings == null || string.IsNullOrEmpty(profileId))
                {
                    problem = "BUILD-RELEASE：找不到 Addressables 的 Production profile，无法定位远程产物暂存区。";
                    return false;
                }
                string buildPath = settings.profileSettings.GetValueByName(profileId, AssetConventions.RemoteBuildPath);
                staging = BuildPaths.Resolve(settings.profileSettings.EvaluateString(profileId, buildPath));
                playerBuildVersion = settings.PlayerBuildVersion;
            }
            catch (Exception e)
            {
                problem = $"BUILD-RELEASE：定位远程产物暂存区失败：{e.Message}";
                return false;
            }
            if (!Directory.Exists(staging))
            {
                problem = $"BUILD-RELEASE：远程产物暂存区不存在：{staging}（Addressables 完整构建没有写远程产物？）";
                return false;
            }

            if (!TryCollectReleaseFiles(staging, playerBuildVersion, out List<ManifestFile> files, out string catalogName,
                    out string catalogHashName, out string catalogHash, out problem))
                return false;

            string packageFile = "";
            long packageBytes = 0;
            string packageSha = "";
            var package = result?.Artifacts?.FirstOrDefault(a =>
                a.Kind == "player" || a.Kind == "apk" || a.Kind == "webgl");
            if (package == null)
            {
                problem = "BUILD-RELEASE：构建产物清单里找不到安装包（player/apk/webgl），发布台账会缺 packageSha。";
                return false;
            }
            packageFile = BuildPaths.Relative(package.Path);
            packageBytes = package.Size;
            packageSha = package.Sha256;

            string installBaseline = (PlayerSettings.bundleVersion ?? "").Trim();
            if (!Version.TryParse(installBaseline, out _))
            {
                problem = $"BUILD-RELEASE：PlayerSettings.bundleVersion '{installBaseline}' 不是 System.Version，不能写安装基线。";
                return false;
            }

            string releaseRoot = BuildPaths.Resolve(ReleaseRoot(plan, scope.Target));
            string temp = releaseRoot + ".tmp";
            string oldLedger = Path.Combine(releaseRoot, LedgerFileName);
            try
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
                Directory.CreateDirectory(temp);
                foreach (ManifestFile file in files)
                {
                    string source = Path.Combine(staging, file.file);
                    string target = Path.Combine(temp, file.file);
                    Directory.CreateDirectory(Path.GetDirectoryName(target) ?? temp);
                    File.Copy(source, target, true);
                }
                // 台账是 CLI 写的、不进包/CDN；重建发布根时保留，不删历史。
                if (File.Exists(oldLedger))
                    File.Copy(oldLedger, Path.Combine(temp, LedgerFileName), true);

                var manifest = new BuildManifest
                {
                    product = identity.product,
                    channel = identity.channel,
                    platform = identity.platform,
                    distribution = identity.distribution,
                    update = plan.Product.Update,
                    catalogHash = catalogHash,
                    keyId = identity.keyId,
                    contentGeneration = identity.contentGeneration,
                    minimumLoaderVersion = identity.minimumLoaderVersion,
                    installBaseline = installBaseline,
                    localTest = scope.LocalTest,
                    buildCommit = BuildInfo.CommitHash,
                    releasePath = BuildPaths.Relative(releaseRoot),
                    package = new ManifestPackage { file = packageFile, bytes = packageBytes, sha256 = packageSha },
                    files = files,
                };
                string manifestPath = Path.Combine(temp, BuildManifestFileName);
                File.WriteAllText(manifestPath, BuildManifestJson(manifest), new UTF8Encoding(false));

                if (Directory.Exists(releaseRoot)) Directory.Delete(releaseRoot, true);
                Directory.Move(temp, releaseRoot);
                Debug.Log($"[Build] 发布暂存：{BuildPaths.Relative(releaseRoot)}/（{files.Count} 个文件，" +
                          $"catalog {catalogName} / {catalogHashName} {catalogHash}）；" +
                          $"构建清单 {BuildManifestFileName}，keyId={identity.keyId} testOnly={key.testOnly}，" +
                          $"localTest={scope.LocalTest}。未签名：签名由 Tools/content_sign.py 在发布端执行。");
                return true;
            }
            catch (Exception e)
            {
                try
                {
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                }
                catch
                {
                    // 清理失败只影响暂存目录，报告原始错误。
                }
                problem = $"BUILD-RELEASE：写发布根 {BuildPaths.Relative(releaseRoot)}/ 失败：{e.Message}";
                return false;
            }
        }

        /// <summary>
        /// 暂存区里这次构建的 catalog：只认当前 PlayerBuildVersion 的 catalog_&lt;版本&gt;.json（和 PatchManifestBuild 的 catalog 口径一致），
        /// 暂存区里留着的旧版本 catalog 不影响。找不到时返回 false，problem 写原因。
        /// </summary>
        internal static bool TryFindCurrentCatalog(string staging, string playerBuildVersion, out string catalogPath, out string problem)
        {
            catalogPath = null;
            problem = null;
            if (string.IsNullOrEmpty(playerBuildVersion))
            {
                problem = $"当前版本号为空，找不到这次构建对应的 catalog（暂存区 {staging}）。";
                return false;
            }
            string name = "catalog_" + playerBuildVersion + ".json";
            string path = Path.Combine(BuildPaths.Resolve(staging), name).Replace('\\', '/');
            if (!File.Exists(path))
            {
                problem = $"暂存区 {staging} 里找不到当前版本 {playerBuildVersion} 的 {name}。";
                return false;
            }
            catalogPath = path;
            return true;
        }

        /// <summary>
        /// 从 Addressables 暂存区收集发布根应该有的文件：catalog 里 http(s) 引用的 bundle + catalog/.hash +
        /// app_version + patch_manifest + patch_manifest 里列的包。找不到/重名/路径非法都失败。
        /// </summary>
        static bool TryCollectReleaseFiles(string staging, string playerBuildVersion, out List<ManifestFile> files, out string catalogName,
            out string catalogHashName, out string catalogHash, out string problem)
        {
            files = new List<ManifestFile>();
            catalogName = null;
            catalogHashName = null;
            catalogHash = null;
            problem = null;
            try
            {
                if (!TryFindCurrentCatalog(staging, playerBuildVersion, out string catalogPath, out problem))
                {
                    problem = "BUILD-RELEASE：" + problem;
                    return false;
                }
                catalogName = Path.GetFileName(catalogPath);
                catalogHashName = Path.GetFileNameWithoutExtension(catalogName) + ".hash";
                string hashPath = Path.Combine(staging, catalogHashName);
                if (!File.Exists(BuildPaths.Resolve(hashPath)))
                {
                    problem = $"BUILD-RELEASE：找不到 catalog 的 .hash：{hashPath}";
                    return false;
                }
                catalogHash = File.ReadAllText(BuildPaths.Resolve(hashPath), Encoding.UTF8).Trim();

                // .hash 不发布：catalogHash 已在构建清单/签名索引里，客户端可先用已验证 catalog JSON
                // 计算 Hash128 比对；把 .hash 放进 files[] 只能用 kind=other，而运行时解析默认不接受 other。
                var names = new HashSet<string>(StringComparer.Ordinal) { catalogName };
                foreach (string required in new[] { "app_version.json", "patch_manifest.json" })
                {
                    if (!File.Exists(BuildPaths.Resolve(Path.Combine(staging, required))))
                    {
                        problem = $"BUILD-RELEASE：暂存区缺 {required}：{staging}";
                        return false;
                    }
                    names.Add(required);
                }

                var catalog = JObject.Parse(File.ReadAllText(BuildPaths.Resolve(catalogPath), Encoding.UTF8));
                if (!(catalog["m_InternalIds"] is JArray internalIds))
                {
                    problem = $"BUILD-RELEASE：catalog 里没有 m_InternalIds 数组：{catalogPath}";
                    return false;
                }
                foreach (JToken token in internalIds)
                {
                    string value = token.Type == JTokenType.String ? token.Value<string>() : null;
                    if (string.IsNullOrEmpty(value)) continue;
                    if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri))
                    {
                        problem = $"BUILD-RELEASE：catalog 里的远程地址不是合法 URL：{value}";
                        return false;
                    }
                    string name = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
                    if (!IsSafeFlatName(name))
                    {
                        problem = $"BUILD-RELEASE：catalog 远程文件不是扁平安全文件名：{value}";
                        return false;
                    }
                    names.Add(name);
                }

                var patch = JObject.Parse(File.ReadAllText(BuildPaths.Resolve(Path.Combine(staging, "patch_manifest.json")), Encoding.UTF8));
                if (patch["bundles"] is JArray bundles)
                {
                    foreach (JToken bundle in bundles)
                    {
                        string name = bundle is JObject obj && obj["file"]?.Type == JTokenType.String
                            ? obj["file"].Value<string>()
                            : null;
                        if (string.IsNullOrEmpty(name)) continue;
                        if (!IsSafeFlatName(name))
                        {
                            problem = $"BUILD-RELEASE：patch_manifest 里的包名不是扁平安全文件名：{name}";
                            return false;
                        }
                        names.Add(name);
                    }
                }

                var missing = names.Where(name => !File.Exists(BuildPaths.Resolve(Path.Combine(staging, name))))
                    .OrderBy(name => name, StringComparer.Ordinal).ToList();
                if (missing.Count > 0)
                {
                    problem = "BUILD-RELEASE：暂存区缺少 catalog/patch_manifest 引用的文件：" + string.Join("、", missing);
                    return false;
                }
                foreach (string name in names.OrderBy(value => value, StringComparer.Ordinal))
                {
                    string path = BuildPaths.Resolve(Path.Combine(staging, name));
                    files.Add(new ManifestFile
                    {
                        file = name,
                        bytes = new FileInfo(path).Length,
                        sha256 = BuildArtifactAudit.HashFile(path),
                    });
                }
                return true;
            }
            catch (Exception e)
            {
                problem = $"BUILD-RELEASE：收集发布文件失败（{staging}）：{e.Message}";
                return false;
            }
        }

        static bool IsSafeFlatName(string name) =>
            !string.IsNullOrEmpty(name) && name.Length <= 512 && name.IndexOf('/') < 0 &&
            name.IndexOf('\\') < 0 && name != "." && name != ".." &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

        static string BuildManifestJson(BuildManifest manifest)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"schemaVersion\": ").Append(manifest.schemaVersion).Append(",\n");
            sb.Append("  \"product\": ").Append(Quote(manifest.product)).Append(",\n");
            sb.Append("  \"channel\": ").Append(Quote(manifest.channel)).Append(",\n");
            sb.Append("  \"platform\": ").Append(Quote(manifest.platform)).Append(",\n");
            sb.Append("  \"distribution\": ").Append(Quote(manifest.distribution)).Append(",\n");
            sb.Append("  \"update\": ").Append(Quote(manifest.update)).Append(",\n");
            sb.Append("  \"catalogHash\": ").Append(Quote(manifest.catalogHash)).Append(",\n");
            sb.Append("  \"keyId\": ").Append(Quote(manifest.keyId)).Append(",\n");
            sb.Append("  \"contentGeneration\": ").Append(manifest.contentGeneration).Append(",\n");
            sb.Append("  \"minimumLoaderVersion\": ").Append(Quote(manifest.minimumLoaderVersion)).Append(",\n");
            sb.Append("  \"installBaseline\": ").Append(Quote(manifest.installBaseline)).Append(",\n");
            sb.Append("  \"localTest\": ").Append(manifest.localTest ? "true" : "false").Append(",\n");
            sb.Append("  \"buildCommit\": ").Append(Quote(manifest.buildCommit)).Append(",\n");
            sb.Append("  \"releasePath\": ").Append(Quote(manifest.releasePath)).Append(",\n");
            sb.Append("  \"package\": {");
            sb.Append("\"file\": ").Append(Quote(manifest.package.file));
            sb.Append(", \"bytes\": ").Append(manifest.package.bytes);
            sb.Append(", \"sha256\": ").Append(Quote(manifest.package.sha256)).Append("},\n");
            sb.Append("  \"files\": [\n");
            for (int i = 0; i < manifest.files.Count; i++)
            {
                ManifestFile file = manifest.files[i];
                sb.Append("    {");
                sb.Append("\"file\": ").Append(Quote(file.file));
                sb.Append(", \"bytes\": ").Append(file.bytes);
                sb.Append(", \"sha256\": ").Append(Quote(file.sha256)).Append("}");
                sb.Append(i + 1 < manifest.files.Count ? ",\n" : "\n");
            }
            sb.Append("  ]\n}\n");
            return sb.ToString();
        }

        static string Quote(string value) =>
            "\"" + (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        // ---- 构建检查：SIGN-CONFIG / SIGN-KEY ----

        /// <summary>构建检查 SIGN-CONFIG：schemaVersion/重复 keyId/base64/modulus/exponent/testOnly/allowedKinds。</summary>
        public static BuildCheckOutcome CheckConfig(BuildCheckContext context)
        {
            if (!TryLoadConfig(out SigningConfig config, out string problem))
                return BuildCheckOutcome.Failure(problem);
            int testKeys = config.keys.Count(key => key.testOnly);
            return BuildCheckOutcome.Success(
                $"SIGN-CONFIG：schema 1，{config.keys.Count} 把公钥（testOnly {testKeys}），" +
                $"developmentKeyId={(string.IsNullOrEmpty(config.developmentKeyId) ? "（空）" : config.developmentKeyId)}，" +
                $"productionKeyId={(string.IsNullOrEmpty(config.productionKeyId) ? "（空，正式发布会被 SIGN-KEY 拦）" : config.productionKeyId)}，" +
                $"allowedKinds {config.allowedKinds.Count} 条");
        }

        /// <summary>
        /// 构建检查 SIGN-KEY：按包型选开发/生产键并核对 testOnly 分离；再用产品计划生成构建身份，
        /// 核对 product/channel/platform/distribution/contentGeneration/minimumLoaderVersion/keyId 一致。
        /// update=None 不注入/不签名；旧入口没有产品计划时跳过。
        /// </summary>
        public static BuildCheckOutcome CheckKey(BuildCheckContext context)
        {
            BuildPlan plan = context.BuildPlan;
            if (plan?.Product == null)
                return BuildCheckOutcome.Success("SIGN-KEY：旧入口没有产品计划，跳过（签名身份只从产品构建注入）");
            if (!IsSigningApplicable(plan))
                return BuildCheckOutcome.Success($"SIGN-KEY：update={plan.Product.Update} 不注入公钥/身份、不发布签名");
            if (!TryLoadConfig(out SigningConfig config, out string problem))
                return BuildCheckOutcome.Failure(problem);
            bool useDevelopment = context.Development || context.LocalTest;
            if (!TrySelectKey(config, useDevelopment, out SigningKeyConfig key, out problem))
                return BuildCheckOutcome.Failure(problem);
            if (!TryBuildIdentity(plan, context.Target, useDevelopment, key, out BuildIdentity identity, out problem))
                return BuildCheckOutcome.Failure(problem);
            return BuildCheckOutcome.Success(
                $"SIGN-KEY：{(useDevelopment ? "开发包/本地测试正式包" : "正式发布")}选 {key.keyId}（testOnly={key.testOnly}）；" +
                $"身份 product={identity.product} channel={identity.channel} platform={identity.platform} " +
                $"distribution={identity.distribution} contentGeneration={identity.contentGeneration} " +
                $"minimumLoaderVersion={identity.minimumLoaderVersion}");
        }

        // ---- 构建后检查：SIGN-PROVIDER / SIGN-CATALOG ----

        internal readonly struct ProviderLocation
        {
            public ProviderLocation(string internalId, string providerId)
            {
                InternalId = internalId;
                ProviderId = providerId;
            }

            public string InternalId { get; }
            public string ProviderId { get; }
        }

        internal readonly struct ProviderSnapshotResult
        {
            public ProviderSnapshotResult(int remote, int remoteVerified, int local, int localDefault, int localVerified,
                int unknown, IReadOnlyList<string> providerIds)
            {
                Remote = remote;
                RemoteVerified = remoteVerified;
                Local = local;
                LocalDefault = localDefault;
                LocalVerified = localVerified;
                Unknown = unknown;
                ProviderIds = providerIds;
            }

            public int Remote { get; }
            public int RemoteVerified { get; }
            public int Local { get; }
            public int LocalDefault { get; }
            public int LocalVerified { get; }
            public int Unknown { get; }
            public IReadOnlyList<string> ProviderIds { get; }
        }

        /// <summary>
        /// 构建后读 built `catalog_*.json`/`ContentCatalogData`：每个远程 bundle location 必须是 VerifiedAssetBundleProvider
        /// （含 Code/补丁组），本地 location 是默认 provider 或 verified provider 的 pass-through；同时检查
        /// `DisableCatalogUpdateOnStartup` 和安装包内 bundle 覆盖（SIGN-CATALOG）。不只看分组 schema。
        /// </summary>
        public static bool VerifyBuiltProviderCatalog(AddressableAssetSettings settings, out string report, out string problem)
        {
            report = null;
            problem = null;
            if (settings == null)
            {
                problem = "SIGN-PROVIDER：找不到 Addressables 设置。";
                return false;
            }
            if (!settings.DisableCatalogUpdateOnStartup)
            {
                problem = "SIGN-CATALOG：DisableCatalogUpdateOnStartup 必须是 true（生产路径不自动查远程目录）。";
                return false;
            }

            string staging;
            try
            {
                staging = BuildPaths.Resolve(settings.profileSettings.EvaluateString(settings.activeProfileId,
                    settings.profileSettings.GetValueByName(settings.activeProfileId, AssetConventions.RemoteBuildPath)));
            }
            catch (Exception e)
            {
                problem = $"SIGN-PROVIDER：定位 Addressables 远程产物失败：{e.Message}";
                return false;
            }
            if (!Directory.Exists(staging))
            {
                problem = $"SIGN-PROVIDER：远程产物目录 {staging} 不存在。";
                return false;
            }
            if (!TryFindCurrentCatalog(staging, settings.PlayerBuildVersion, out string catalogPath, out problem))
            {
                problem = "SIGN-PROVIDER：" + problem;
                return false;
            }

            if (!TryReadProviderSnapshot(catalogPath, out List<ProviderLocation> locations, out problem)) return false;
            var snapshot = Summarize(locations);
            if (!CheckProviderSnapshot(locations, out problem)) return false;
            report = $"SIGN-PROVIDER：{Path.GetFileName(catalogPath)} 远程 {snapshot.Remote} 个 bundle（verified {snapshot.RemoteVerified}）、" +
                     $"本地 {snapshot.Local} 个（默认 pass-through {snapshot.LocalDefault}、verified pass-through {snapshot.LocalVerified}）、" +
                     $"未知 {snapshot.Unknown}；providers=[{string.Join(", ", snapshot.ProviderIds)}]。" +
                     $"SIGN-CATALOG：DisableCatalogUpdateOnStartup=true，安装包 bundle {snapshot.Local} 个。";
            return true;
        }

        /// <summary>读一个 built catalog 的 bundle locations（按 InternalId 去重）；解析失败返回 false。</summary>
        internal static bool TryReadProviderSnapshot(string catalogPath, out List<ProviderLocation> locations, out string problem)
        {
            locations = new List<ProviderLocation>();
            problem = null;
            try
            {
                ContentCatalogData data = JsonUtility.FromJson<ContentCatalogData>(File.ReadAllText(catalogPath));
                if (data == null)
                {
                    problem = $"SIGN-PROVIDER：{catalogPath} 解析成 null。";
                    return false;
                }
                IResourceLocator locator = data.CreateLocator();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (object key in locator.Keys)
                {
                    if (!locator.Locate(key, typeof(IAssetBundleResource), out IList<IResourceLocation> found)) continue;
                    foreach (IResourceLocation location in found)
                    {
                        if (location == null || !seen.Add(location.InternalId)) continue;
                        locations.Add(new ProviderLocation(location.InternalId, location.ProviderId));
                    }
                }
                // 没有内容的框架产品（例如空模块的离线 l2 产品）可以没有 bundle location；有内容时再断言 provider。
                return true;
            }
            catch (Exception e)
            {
                problem = $"SIGN-PROVIDER：读取 built catalog {catalogPath} 失败：{e.Message}";
                return false;
            }
        }

        internal static ProviderSnapshotResult Summarize(IReadOnlyList<ProviderLocation> locations)
        {
            int remote = 0, remoteVerified = 0, local = 0, localDefault = 0, localVerified = 0, unknown = 0;
            string verified = typeof(VerifiedAssetBundleProvider).FullName;
            string def = typeof(AssetBundleProvider).FullName;
            var providers = new HashSet<string>(StringComparer.Ordinal);
            foreach (ProviderLocation location in locations)
            {
                providers.Add(location.ProviderId ?? "");
                switch (VerifiedContentRuntime.ClassifyLocation(location.InternalId, location.InternalId))
                {
                    case VerifiedLocationKind.Remote:
                        remote++;
                        if (string.Equals(location.ProviderId, verified, StringComparison.Ordinal)) remoteVerified++;
                        break;
                    case VerifiedLocationKind.Builtin:
                        local++;
                        if (string.Equals(location.ProviderId, def, StringComparison.Ordinal)) localDefault++;
                        else if (string.Equals(location.ProviderId, verified, StringComparison.Ordinal)) localVerified++;
                        break;
                    default:
                        unknown++;
                        break;
                }
            }
            var sorted = providers.OrderBy(value => value, StringComparer.Ordinal).ToList();
            return new ProviderSnapshotResult(remote, remoteVerified, local, localDefault, localVerified, unknown, sorted);
        }

        /// <summary>
        /// 纯断言（可供 Editor 正反例注入）：远程必须 verified、本地必须默认/verified pass-through、不得有未知 location
        /// 或 TEMP provider（P0-11 的临时 provider 已被生产实现替换）。
        /// 内置/远程用 <see cref="VerifiedContentRuntime.ClassifyLocation"/> 的本构建前缀判定：远程 URL 即使路径里含
        /// `/StreamingAssets/` 也按远程要求 verified provider，不能被当成安装包内 pass-through。
        /// </summary>
        internal static bool CheckProviderSnapshot(IReadOnlyList<ProviderLocation> locations, out string problem)
        {
            problem = null;
            // 空 catalog（没有内容的产品）没有可检查的 bundle；不把“没有内容”误报成 provider 配错。
            if (locations == null || locations.Count == 0) return true;
            string verified = typeof(VerifiedAssetBundleProvider).FullName;
            string def = typeof(AssetBundleProvider).FullName;
            var problems = new List<string>();
            int remote = 0, local = 0;
            foreach (ProviderLocation location in locations)
            {
                string provider = location.ProviderId ?? "";
                if (provider.IndexOf("P0PatchBundleProvider", StringComparison.Ordinal) >= 0 ||
                    provider.IndexOf("P0VerifiedAssetBundleProvider", StringComparison.Ordinal) >= 0)
                    problems.Add($"TEMP provider 仍在 catalog 里：'{provider}'（{location.InternalId}）");
                switch (VerifiedContentRuntime.ClassifyLocation(location.InternalId, location.InternalId))
                {
                    case VerifiedLocationKind.Remote:
                        remote++;
                        if (!string.Equals(provider, verified, StringComparison.Ordinal))
                            problems.Add($"远程 bundle 的 provider 是 '{provider}'，应为 '{verified}'（{location.InternalId}）");
                        break;
                    case VerifiedLocationKind.Builtin:
                        local++;
                        if (!string.Equals(provider, def, StringComparison.Ordinal) &&
                            !string.Equals(provider, verified, StringComparison.Ordinal))
                            problems.Add($"本地 bundle 的 provider 是 '{provider}'，应为默认 '{def}' 或 verified pass-through '{verified}'（{location.InternalId}）");
                        break;
                    default:
                        problems.Add($"无法判断 location 是内置还是远程：'{location.InternalId}'");
                        break;
                }
            }
            if (local == 0)
                problems.Add("SIGN-CATALOG：catalog 里没有安装包内 bundle（安装基线应随包）。");
            if (problems.Count == 0) return true;
            problem = "SIGN-PROVIDER：built catalog 的 provider 不符合要求：\n- " + string.Join("\n- ", problems);
            return false;
        }

        sealed class ContractProblem : Exception
        {
            public ContractProblem(string message) : base(message)
            {
            }
        }

        static void RequireOnly(JObject obj, string what, params string[] allowed)
        {
            var set = new HashSet<string>(allowed, StringComparer.Ordinal);
            foreach (JProperty property in obj.Properties())
            {
                if (!set.Contains(property.Name))
                    throw new ContractProblem($"{what}：不认识的字段 '{property.Name}'");
            }
        }

        static int RequireInt(JObject obj, string name, string what)
        {
            JToken token = obj[name];
            if (token == null || token.Type != JTokenType.Integer)
                throw new ContractProblem($"{what}：{name} 必须是整数");
            long value = token.Value<long>();
            if (value < int.MinValue || value > int.MaxValue)
                throw new ContractProblem($"{what}：{name} 超出 int 范围：{value}");
            return (int)value;
        }

        static string RequireString(JObject obj, string name, string what)
        {
            JToken token = obj[name];
            if (token == null || token.Type != JTokenType.String || string.IsNullOrWhiteSpace(token.Value<string>()))
                throw new ContractProblem($"{what}：{name} 必须是非空字符串");
            return token.Value<string>();
        }

        static string OptionalString(JObject obj, string name, string what)
        {
            JToken token = obj[name];
            if (token == null || token.Type == JTokenType.Null) return "";
            if (token.Type != JTokenType.String)
                throw new ContractProblem($"{what}：{name} 必须是字符串");
            return token.Value<string>() ?? "";
        }

        /// <summary>测试/诊断用：公钥摘要（和 CLI 的 publicKeySha256 同口径：SHA-256(keyId\0modulus\0exponent)）。</summary>
        public static string PublicKeyDigest(SigningKeyConfig key)
        {
            byte[] modulus = Convert.FromBase64String(key.modulus);
            byte[] exponent = Convert.FromBase64String(key.exponent);
            using var sha = System.Security.Cryptography.SHA256.Create();
            var data = new List<byte>(Encoding.UTF8.GetBytes(key.keyId ?? ""));
            data.Add(0);
            data.AddRange(modulus);
            data.Add(0);
            data.AddRange(exponent);
            return BitConverter.ToString(sha.ComputeHash(data.ToArray())).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>构建清单里 files[] 的稳定排序口径（文件名 ordinal；和索引一致）。</summary>
        internal static List<ManifestFile> SortFiles(IEnumerable<ManifestFile> files) =>
            (files ?? Enumerable.Empty<ManifestFile>())
            .OrderBy(file => file.file, StringComparer.Ordinal)
            .ToList();
    }
}
