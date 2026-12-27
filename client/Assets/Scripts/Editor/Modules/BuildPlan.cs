using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;

namespace JunoFramework.EditorTools
{
    /// <summary>BuildPlan：配置解析后的确定性构建输入，canonical 排序集合，hotOrder 保持显式顺序。</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlan
    {
        public const int CurrentSchemaVersion = 2;
        public const string ProductKind = "product";
        public const string EditorAllKind = "editor-all";

        [JsonProperty("schemaVersion", Order = 0)]
        public int SchemaVersion = CurrentSchemaVersion;

        [JsonProperty("planKind", Order = 1)]
        public string PlanKind = ProductKind;

        [JsonProperty("product", Order = 2, NullValueHandling = NullValueHandling.Ignore)]
        public BuildPlanProduct Product;

        [JsonProperty("modules", Order = 3)]
        public BuildPlanModules Modules = new BuildPlanModules();

        [JsonProperty("assemblies", Order = 4)]
        public BuildPlanAssemblies Assemblies = new BuildPlanAssemblies();

        [JsonProperty("groups", Order = 5)]
        public BuildPlanGroups Groups = new BuildPlanGroups();

        [JsonProperty("nativePlugins", Order = 6)]
        public List<BuildPlanNativePlugin> NativePlugins = new List<BuildPlanNativePlugin>();

        [JsonProperty("defines", Order = 7)]
        public List<string> Defines = new List<string>();

        [JsonProperty("hotUpdate", Order = 8)]
        public BuildPlanHotUpdate HotUpdate = new BuildPlanHotUpdate();

        [JsonProperty("tests", Order = 9)]
        public BuildPlanTests Tests = new BuildPlanTests();

        [JsonProperty("distributionSource", Order = 10, NullValueHandling = NullValueHandling.Ignore)]
        public string DistributionSource;

        [JsonProperty("codeRules", Order = 11)]
        public BuildPlanCodeRules CodeRules = new BuildPlanCodeRules();

        /// <summary>常驻类型探针清单（plan §4.3）：模块 JSON 的 probeAssemblies/probeNamespaces/probeTypes 原样进计划，Player 只认这份。</summary>
        [JsonProperty("probe", Order = 12)]
        public List<BuildPlanProbeModule> Probe = new List<BuildPlanProbeModule>();

        /// <summary>
        /// 允许 development 构建的产品 id（plan §4.11）：BuildPlanScope 据此 fail-closed；不在列表里的产品只能 release。
        /// 来源是 JunoFrameworkModules.json 顶层 <c>developmentProducts</c>；缺字段时为空列表。
        /// </summary>
        [JsonProperty("developmentProducts", Order = 13)]
        public List<string> DevelopmentProducts = new List<string>();

        /// <summary>
        /// 所有模块（含未启用）声明的原生插件清单（plan §4.4）：Enabled 来自 plan.Modules.Enabled。
        /// 供单所有者作用域和 jslib 审计使用；<see cref="NativePlugins"/> 仍只列本次启用的插件供日志。
        /// </summary>
        [JsonProperty("nativePluginInventory", Order = 14)]
        public List<BuildPlanNativePluginInventory> NativePluginInventory =
            new List<BuildPlanNativePluginInventory>();

        public bool IsProduct => PlanKind == ProductKind;

        /// <summary>深拷贝，用来从 raw 生成 canonical，不共享列表。</summary>
        public BuildPlan Clone()
        {
            var settings = new JsonSerializerSettings
            {
                Culture = CultureInfo.InvariantCulture,
                DateParseHandling = DateParseHandling.None,
            };
            return JsonConvert.DeserializeObject<BuildPlan>(ToJson(), settings);
        }

        /// <summary>确定性 JSON；换行统一为 LF，同一输入两次输出逐字节相同。</summary>
        public string ToJson()
        {
            var settings = new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                NullValueHandling = NullValueHandling.Ignore,
                Culture = CultureInfo.InvariantCulture,
                DateParseHandling = DateParseHandling.None,
            };
            string json = JsonConvert.SerializeObject(this, settings);
            return json.Replace("\r\n", "\n") + "\n";
        }
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanProduct
    {
        [JsonProperty("id", Order = 0)] public string Id = "";
        [JsonProperty("platform", Order = 1)] public string Platform = "";
        [JsonProperty("scriptingBackend", Order = 2)] public string ScriptingBackend = "Mono";
        [JsonProperty("distribution", Order = 3)] public string Distribution = "Standalone";
        [JsonProperty("update", Order = 4)] public string Update = "None";
        [JsonProperty("offlineGameplay", Order = 5)] public bool OfflineGameplay;
        [JsonProperty("testProfile", Order = 6)] public string TestProfile = JunoFrameworkModuleCatalog.TestProfileFull;

        /// <summary>内容/加载器格式代际；产品配置可覆盖，默认 1。</summary>
        [JsonProperty("contentGeneration", Order = 7)] public long ContentGeneration = 1;

        /// <summary>minimumLoaderVersion；空表示用构建时的 Application.version（PlayerSettings.bundleVersion）。</summary>
        [JsonProperty("minimumLoaderVersion", Order = 8)] public string MinimumLoaderVersion = "";
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanModules
    {
        [JsonProperty("enabled", Order = 0)] public List<string> Enabled = new List<string>();
        [JsonProperty("closure", Order = 1)] public List<string> Closure = new List<string>();
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanAssemblies
    {
        [JsonProperty("compile", Order = 0)] public List<string> Compile = new List<string>();
        [JsonProperty("optional", Order = 1)] public List<string> Optional = new List<string>();
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanGroups
    {
        [JsonProperty("local", Order = 0)] public List<string> Local = new List<string>();
        [JsonProperty("resident", Order = 1)] public List<string> Resident = new List<string>();
        [JsonProperty("onDemand", Order = 2)] public List<string> OnDemand = new List<string>();
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanNativePlugin
    {
        [JsonProperty("path", Order = 0)] public string Path = "";
        [JsonProperty("platforms", Order = 1)] public List<string> Platforms = new List<string>();
        [JsonProperty("owner", Order = 2)] public string Owner = "";
    }

    /// <summary>
    /// 一个模块原生插件的完整清单条目（plan §4.4）：含未启用模块的声明，Enabled 从 plan.Modules.Enabled 推导；
    /// path/platforms 是模块 JSON 的原样声明，不按本次构建平台过滤。
    /// </summary>
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanNativePluginInventory
    {
        [JsonProperty("owner", Order = 0)] public string Owner = "";
        [JsonProperty("path", Order = 1)] public string Path = "";
        [JsonProperty("platforms", Order = 2)] public List<string> Platforms = new List<string>();
        [JsonProperty("enabled", Order = 3)] public bool Enabled;
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanHotUpdate
    {
        [JsonProperty("hotOrder", Order = 0)] public List<BuildPlanHotEntry> HotOrder = new List<BuildPlanHotEntry>();

        [JsonProperty("mode", Order = 1, NullValueHandling = NullValueHandling.Ignore)]
        public string Mode;
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanHotEntry
    {
        [JsonProperty("name", Order = 0)] public string Name = "";
        [JsonProperty("devOnly", Order = 1)] public bool DevOnly;
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanTests
    {
        [JsonProperty("profile", Order = 0)] public string Profile = JunoFrameworkModuleCatalog.TestProfileFull;
        [JsonProperty("capabilities", Order = 1)] public List<string> Capabilities = new List<string>();
        [JsonProperty("expectedSuites", Order = 2)] public List<string> ExpectedSuites = new List<string>();

        [JsonProperty("expectedPass", Order = 3, NullValueHandling = NullValueHandling.Ignore)]
        public int? ExpectedPass;

        [JsonProperty("expectedExtra", Order = 4, NullValueHandling = NullValueHandling.Ignore)]
        public int? ExpectedExtra;

        [JsonProperty("expectedSkip", Order = 5)] public List<string> ExpectedSkip = new List<string>();
    }

    /// <summary>
    /// 一个模块的探针清单（plan §4.3）：Enabled 来自 plan.Modules.Enabled；Player 里的 L2Probe 据此要求
    /// 关闭模块的私有命名空间/类型不存在、开启模块的程序集能加载且关键类型存在。
    /// </summary>
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanProbeModule
    {
        [JsonProperty("id", Order = 0)] public string Id = "";
        [JsonProperty("enabled", Order = 1)] public bool Enabled;
        [JsonProperty("assemblies", Order = 2)] public List<string> Assemblies = new List<string>();
        [JsonProperty("namespaces", Order = 3)] public List<string> Namespaces = new List<string>();
        [JsonProperty("types", Order = 4)] public List<string> Types = new List<string>();
    }

    /// <summary>
    /// 代码规矩里跟具体游戏有关的值（plan §4.1 唯一来源表）：<c>ProjectSettings/JunoFrameworkModules.json</c> 的 codeRules 块。
    /// 框架默认是三个空值；游戏项目在 JSON 里填自己的人工层程序集和文件夹，CodeRules 不再写死游戏名。
    /// </summary>
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class BuildPlanCodeRules
    {
        [JsonProperty("protocolFreeAssemblies", Order = 0)]
        public List<string> ProtocolFreeAssemblies = new List<string>();

        [JsonProperty("gameLayerFolder", Order = 1)]
        public string GameLayerFolder = "";

        [JsonProperty("gameLayerUntilSplit", Order = 2)]
        public List<string> GameLayerUntilSplit = new List<string>();
    }
}
