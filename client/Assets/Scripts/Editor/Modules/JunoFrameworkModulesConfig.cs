using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JunoFramework.EditorTools
{
    /// <summary>游戏模块配置的读取：ProjectSettings/JunoFrameworkModules.json 的 schema、未知字段和重复键检查。</summary>
    public static class JunoFrameworkModulesConfig
    {
        [JsonObject(MemberSerialization.OptIn)]
        public sealed class ModulesFile
        {
            [JsonProperty("schemaVersion")] public int SchemaVersion;
            [JsonProperty("modules")] public List<ModuleConfig> Modules;
            [JsonProperty("products")] public List<ProductConfig> Products;
            /// <summary>
            /// 允许 development 构建的产品 id（plan §4.11）：只有列在这里的“full 产品”能带 -development；
            /// 最小 L2 fixture 只 release，不能出现在这里。缺字段 = 空列表（拷贝走的旧 JSON 行为不变）。
            /// </summary>
            [JsonProperty("developmentProducts")] public List<string> DevelopmentProducts;
            [JsonProperty("hotOrder")] public List<HotConfig> HotOrder;
            [JsonProperty("codeRules")] public CodeRulesConfig CodeRules;
        }

        /// <summary>
        /// 代码规矩里跟具体游戏有关的值（plan §4.1）。缺块 = 框架默认（三个空值），不报错：
        /// 拷走框架的项目还没填之前，CodeRules 只查框架自己的部分。
        /// </summary>
        [JsonObject(MemberSerialization.OptIn)]
        public sealed class CodeRulesConfig
        {
            [JsonProperty("protocolFreeAssemblies")] public List<string> ProtocolFreeAssemblies;
            [JsonProperty("gameLayerFolder")] public string GameLayerFolder;
            [JsonProperty("gameLayerUntilSplit")] public List<string> GameLayerUntilSplit;
        }

        [JsonObject(MemberSerialization.OptIn)]
        public sealed class ModuleConfig
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("displayName")] public string DisplayName;
            [JsonProperty("assemblies")] public List<string> Assemblies;
            [JsonProperty("hotAssemblies")] public List<string> HotAssemblies;
            /// <summary>模块归属/缺席审计要看的程序集（plan §4.5/§4.7）；由审计工具消费，构建计划不直接用。</summary>
            [JsonProperty("probeAssemblies")] public List<string> ProbeAssemblies;
            /// <summary>模块归属/缺席审计要看的命名空间；由审计工具消费。</summary>
            [JsonProperty("probeNamespaces")] public List<string> ProbeNamespaces;
            /// <summary>模块归属/缺席审计要看的类型（完全限定名）；由审计工具消费。</summary>
            [JsonProperty("probeTypes")] public List<string> ProbeTypes;
            [JsonProperty("residentGroups")] public List<string> ResidentGroups;
            [JsonProperty("onDemandGroups")] public List<string> OnDemandGroups;
            [JsonProperty("tests")] public List<string> Tests;
            /// <summary>这个模块提供哪些测试能力（A-4/A10）：L3 剥掉模块时据此过滤产品声明能力。</summary>
            [JsonProperty("providesCapabilities")] public List<string> ProvidesCapabilities;
            [JsonProperty("nativePlugins")] public List<NativePluginConfig> NativePlugins;
            [JsonProperty("requires")] public List<string> Requires;
            [JsonProperty("conflicts")] public List<string> Conflicts;
            [JsonProperty("platforms")] public List<string> Platforms;
            [JsonProperty("optional")] public bool? Optional;
            [JsonProperty("testOnly")] public bool? TestOnly;
            [JsonProperty("l3Strip")] public bool? L3Strip;
        }

        [JsonObject(MemberSerialization.OptIn)]
        public sealed class NativePluginConfig
        {
            [JsonProperty("path")] public string Path;
            [JsonProperty("platforms")] public List<string> Platforms;
        }

        [JsonObject(MemberSerialization.OptIn)]
        public sealed class ProductConfig
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("platform")] public string Platform;
            [JsonProperty("scriptingBackend")] public string ScriptingBackend;
            [JsonProperty("distribution")] public string Distribution;
            [JsonProperty("update")] public string Update;
            [JsonProperty("offlineGameplay")] public bool? OfflineGameplay;
            [JsonProperty("testProfile")] public string TestProfile;
            [JsonProperty("modules")] public List<string> Modules;
            [JsonProperty("capabilities")] public List<string> Capabilities;
            [JsonProperty("expectedSkip")] public List<string> ExpectedSkip;
            [JsonProperty("expectedPass")] public int? ExpectedPass;
            [JsonProperty("expectedExtra")] public int? ExpectedExtra;
            // 内容签名身份：可选；contentGeneration 缺省 1，
            // minimumLoaderVersion 缺省用构建时的 PlayerSettings.bundleVersion。
            [JsonProperty("contentGeneration")] public long? ContentGeneration;
            [JsonProperty("minimumLoaderVersion")] public string MinimumLoaderVersion;
        }

        [JsonObject(MemberSerialization.OptIn)]
        public sealed class HotConfig
        {
            [JsonProperty("name")] public string Name;
            [JsonProperty("devOnly")] public bool? DevOnly;
        }

        public static bool TryLoad(string path, ResolutionReport report, out ModulesFile file)
        {
            file = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                report.AddError(ResolutionRules.JsonMissing,
                    $"找不到模块配置 {path}；请创建 ProjectSettings/JunoFrameworkModules.json，或检查 -modulesPath。",
                    null, "按 docs/modules/modularity-and-build.md 的 schema 建文件。");
                return false;
            }

            string json;
            try
            {
                json = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                report.AddError(ResolutionRules.Schema, $"{path} 读不了：{e.Message}", null, "检查文件权限和编码。");
                return false;
            }

            JObject root;
            try
            {
                root = JObject.Parse(json, new JsonLoadSettings
                {
                    CommentHandling = CommentHandling.Ignore,
                    DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                    LineInfoHandling = LineInfoHandling.Ignore,
                });
            }
            catch (JsonException e)
            {
                string rule = LooksLikeDuplicate(e.Message) ? ResolutionRules.Duplicate : ResolutionRules.Schema;
                report.AddError(rule, $"{path} 不是合法的模块配置：{e.Message}", null,
                    "删掉重复键或修正 JSON 语法。");
                return false;
            }

            var versionToken = root["schemaVersion"];
            if (versionToken == null || versionToken.Type != JTokenType.Integer)
            {
                report.AddError(ResolutionRules.Schema, $"{path} 缺少整数 schemaVersion。", null,
                    $"当前支持的 schemaVersion 是 {JunoFrameworkModuleCatalog.SchemaVersion}。");
                return false;
            }

            long version = versionToken.Value<long>();
            if (version != JunoFrameworkModuleCatalog.SchemaVersion)
            {
                string suggestion = version == 1
                    ? "按 docs/modules/modularity-and-build.md 的 schemaVersion 2 迁移说明改：删除 defaultProducts，"
                      + "把 schemaVersion 改成 2，并给每个产品显式写 distribution/update。"
                    : "升级构建工具或把配置改成支持的版本。";
                report.AddError(ResolutionRules.Schema,
                    $"{path} 的 schemaVersion={version} 不支持，当前只支持 {JunoFrameworkModuleCatalog.SchemaVersion}。",
                    "schemaVersion", suggestion);
                return false;
            }

            if (root["defaultProducts"] != null)
            {
                report.AddError(ResolutionRules.Schema,
                    $"{path} 还有已停用的 defaultProducts；schemaVersion 2 不再有默认产品映射。",
                    "defaultProducts",
                    "删除 defaultProducts，并给每个产品显式写 distribution/update；"
                    + "迁移说明见 docs/modules/modularity-and-build.md 的 schemaVersion 2 迁移。");
                return false;
            }

            var serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                Culture = CultureInfo.InvariantCulture,
                DateParseHandling = DateParseHandling.None,
                MissingMemberHandling = MissingMemberHandling.Error,
            });
            try
            {
                file = root.ToObject<ModulesFile>(serializer);
            }
            catch (JsonException e)
            {
                report.AddError(ResolutionRules.Schema, $"{path} 的字段不符合 schema：{e.Message}", null,
                    "删掉不认识的字段，或按 schema 修正类型。");
                return false;
            }

            if (file == null)
            {
                report.AddError(ResolutionRules.Schema, $"{path} 的内容是 null。", null, "写一个对象，至少带 schemaVersion/modules/products。");
                return false;
            }

            return true;
        }

        static bool LooksLikeDuplicate(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            return message.IndexOf("duplicate", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("same name", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("已存在", StringComparison.Ordinal) >= 0;
        }
    }
}
