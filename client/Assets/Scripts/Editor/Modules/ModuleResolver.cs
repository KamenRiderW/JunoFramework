using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using DistributionMode = JunoFramework.EditorTools.AssetConventions.DistributionMode;

namespace JunoFramework.EditorTools
{
    /// <summary>把框架默认目录和游戏 JSON 解析成 BuildPlan，并给出带规则 ID 的阻断或警告报告。</summary>
    public static class ModuleResolver
    {
        public static ResolutionResult ResolveProduct(string productId) =>
            ResolveProduct(productId, new ModuleResolveOptions());

        public static ResolutionResult ResolveProduct(string productId, ModuleResolveOptions options)
        {
            options = options ?? new ModuleResolveOptions();
            Context ctx = Load(options);
            if (ctx.Report.HasErrors) return Failed(ctx);

            JunoFrameworkModulesConfig.ProductConfig product = FindProduct(ctx, productId);
            if (product == null)
            {
                ctx.Report.AddError(ResolutionRules.ProductMissing,
                    $"产品 \"{productId}\" 不存在；已声明：{JoinProductIds(ctx.Products)}。",
                    $"products[{productId}]", "在 ProjectSettings/JunoFrameworkModules.json 的 products 里声明这个产品。");
                return Failed(ctx);
            }

            ValidateProductLists(ctx.Report, product);
            if (ctx.Report.HasErrors) return Failed(ctx);

            BuildTarget platform;
            string backend;
            string update;
            string testProfile;
            bool offlineGameplay;
            if (!ReadProductFields(ctx, product, out platform, out backend, out update, out testProfile,
                    out offlineGameplay))
                return Failed(ctx);

            if (options.ExpectedBuildTarget.HasValue && options.ExpectedBuildTarget.Value != platform)
            {
                ctx.Report.AddError(ResolutionRules.BuildTarget,
                    $"产品 {product.Id} 的平台是 {platform}，但 -buildTarget 是 {options.ExpectedBuildTarget.Value}；" +
                    "产品平台必须等于活动构建平台。",
                    $"products[{product.Id}].platform",
                    $"用 -buildTarget {platform} 重跑，或把 Unity 切到 {platform} 再构建。");
                return Failed(ctx);
            }

            // 产品字段在 Load/ReadProductFields 里已经校验：distribution 和 update 必填且只能取精确枚举名。
            string distribution = product.Distribution;
            string distributionSource = "product";
            if (ctx.Report.HasErrors) return Failed(ctx);

            if (update == "None" && distribution != "Standalone")
            {
                ctx.Report.AddError(ResolutionRules.Update,
                    $"产品 {product.Id} 的 update=None 只允许 distribution=Standalone，当前是 {distribution}。",
                    $"products[{product.Id}].update",
                    "把 update 改成 Resources/CodeAndResources，或把 distribution 改成 Standalone。");
            }
            if (update == "CodeAndResources" && backend != "IL2CPP")
            {
                ctx.Report.AddError(ResolutionRules.Update,
                    $"产品 {product.Id} 的 update=CodeAndResources 需要 scriptingBackend=IL2CPP，当前是 {backend}。",
                    $"products[{product.Id}].scriptingBackend",
                    "把 scriptingBackend 改成 IL2CPP（代码热更需要）。");
            }
            string unsupportedBackend = UnsupportedBackendProblem(platform, backend);
            if (unsupportedBackend != null)
            {
                // WebGL 的 Player 只能是 IL2CPP；Mono 组合在解析阶段就拒绝，不能等出包时才失败。
                ctx.Report.AddError(ResolutionRules.Backend,
                    $"产品 {product.Id} 的 {unsupportedBackend}",
                    $"products[{product.Id}].scriptingBackend",
                    "把 scriptingBackend 改成 IL2CPP（WebGL 不支持 Mono）。");
            }
            if (ctx.Report.HasErrors) return Failed(ctx);

            List<ModuleDefinition> enabledModules;
            List<string> closure;
            HashSet<string> strippedModules;
            if (!BuildModules(ctx, product, platform, out enabledModules, out closure, out strippedModules))
                return Failed(ctx);

            List<string> capabilities = FilterL3Capabilities(ctx, product.Capabilities, strippedModules,
                $"products[{product.Id}].capabilities");

            var groups = new BuildPlanGroups();
            if (!BuildGroups(ctx, enabledModules, groups)) return Failed(ctx);

            var nativePlugins = new List<BuildPlanNativePlugin>();
            BuildNativePlugins(ctx, enabledModules, platform, true, nativePlugins);
            if (ctx.Report.HasErrors) return Failed(ctx);
            List<BuildPlanNativePluginInventory> nativePluginInventory =
                BuildNativePluginInventory(ctx, enabledModules);

            var raw = new BuildPlan
            {
                PlanKind = BuildPlan.ProductKind,
                Product = new BuildPlanProduct
                {
                    Id = product.Id,
                    Platform = platform.ToString(),
                    ScriptingBackend = backend,
                    Distribution = distribution,
                    Update = update,
                    OfflineGameplay = offlineGameplay,
                    TestProfile = testProfile,
                    ContentGeneration = product.ContentGeneration ?? 1,
                    MinimumLoaderVersion = (product.MinimumLoaderVersion ?? "").Trim(),
                },
                Modules = new BuildPlanModules
                {
                    Enabled = enabledModules.Select(m => m.Id).ToList(),
                    Closure = new List<string>(closure),
                },
                Assemblies = BuildAssemblies(enabledModules),
                Groups = groups,
                NativePlugins = nativePlugins,
                NativePluginInventory = nativePluginInventory,
                DevelopmentProducts = new List<string>(ctx.DevelopmentProducts),
                Defines = BuildDefines(product.Id, true, offlineGameplay, enabledModules, testProfile,
                    capabilities),
                HotUpdate = new BuildPlanHotUpdate
                {
                    HotOrder = BuildHotOrder(ctx, enabledModules),
                    Mode = update,
                },
                Tests = BuildTests(product, testProfile, enabledModules, capabilities),
                DistributionSource = distributionSource,
                CodeRules = BuildCodeRules(ctx),
                Probe = BuildProbe(ctx, enabledModules),
            };

            BuildPlan canonical = raw.Clone();
            Canonicalize(canonical);
            return new ResolutionResult(canonical, raw, ctx.Report);
        }

        public static ResolutionResult ResolveEditorAll() => ResolveEditorAll(new ModuleResolveOptions());

        public static ResolutionResult ResolveEditorAll(ModuleResolveOptions options)
        {
            options = options ?? new ModuleResolveOptions();
            Context ctx = Load(options);
            if (ctx.Report.HasErrors) return FallbackEditorAll(ctx);

            if (ctx.Report.HasErrors) return FallbackEditorAll(ctx);

            BuildPlan raw = BuildEditorAllPlan(ctx);
            if (raw == null) return FallbackEditorAll(ctx);

            BuildPlan canonical = raw.Clone();
            Canonicalize(canonical);
            return new ResolutionResult(canonical, raw, ctx.Report);
        }

        static ResolutionResult Failed(Context ctx) => new ResolutionResult(null, null, ctx.Report);

        static ResolutionResult FallbackEditorAll(Context failed)
        {
            var fallback = CreateFrameworkContext(failed.Options, failed.StripL3);
            BuildPlan raw = BuildEditorAllPlan(fallback);
            if (raw == null)
            {
                raw = new BuildPlan { PlanKind = BuildPlan.EditorAllKind };
                foreach (ModuleDefinition module in fallback.Modules)
                {
                    raw.Modules.Enabled.Add(module.Id);
                    raw.Modules.Closure.Add(module.Id);
                }
                raw.Assemblies = BuildAssemblies(fallback.Modules);
                raw.Groups.Local.AddRange(JunoFrameworkModuleCatalog.LocalGroups);
                raw.Tests.Profile = JunoFrameworkModuleCatalog.TestProfileFull;
            }
            BuildPlan canonical = raw.Clone();
            Canonicalize(canonical);
            return new ResolutionResult(canonical, raw, failed.Report);
        }

        // ---- 加载 ----

        sealed class Context
        {
            public ModuleResolveOptions Options;
            public ResolutionReport Report = new ResolutionReport();
            public bool StripL3;
            public string ConfigPath;
            public List<ModuleDefinition> Modules = new List<ModuleDefinition>();
            public Dictionary<string, ModuleDefinition> ById =
                new Dictionary<string, ModuleDefinition>(StringComparer.Ordinal);
            public List<HotAssemblyDefinition> HotOrder = new List<HotAssemblyDefinition>();
            public Dictionary<string, HotAssemblyDefinition> HotByName =
                new Dictionary<string, HotAssemblyDefinition>(StringComparer.Ordinal);
            public List<JunoFrameworkModulesConfig.ProductConfig> Products =
                new List<JunoFrameworkModulesConfig.ProductConfig>();
            public JunoFrameworkModulesConfig.CodeRulesConfig CodeRules;
            /// <summary>JSON 顶层 developmentProducts（plan §4.11）：只允许列表里的产品做 development 构建。</summary>
            public List<string> DevelopmentProducts = new List<string>();
            /// <summary>游戏 JSON 里通过校验的模块条目（合并后的 ModuleDefinition 不带 probe 字段，探针清单从这里生成）。</summary>
            public List<JunoFrameworkModulesConfig.ModuleConfig> GameConfigs =
                new List<JunoFrameworkModulesConfig.ModuleConfig>();
        }

        static Context Load(ModuleResolveOptions options)
        {
            Context ctx = CreateFrameworkContext(options, options.StripL3OrDefault);
            JunoFrameworkModulesConfig.ModulesFile file;
            if (!JunoFrameworkModulesConfig.TryLoad(ctx.ConfigPath, ctx.Report, out file)) return ctx;

            if (file.Modules == null)
            {
                ctx.Report.AddError(ResolutionRules.Schema, $"{ctx.ConfigPath} 缺少 modules 数组。", "modules",
                    "至少写一个空数组；框架模块由 JunoFrameworkModuleCatalog 提供。");
            }
            else
            {
                MergeGameModules(ctx, file.Modules);
            }

            if (file.Products == null)
            {
                ctx.Report.AddError(ResolutionRules.Schema, $"{ctx.ConfigPath} 缺少 products 数组。", "products",
                    "写出 offline-windows/online-windows/online-android/online-webgl 等产品。");
            }
            else
            {
                ctx.Products = file.Products;
                ValidateProducts(ctx);
            }

            ValidateDevelopmentProducts(ctx, file.DevelopmentProducts);

            LoadCodeRules(ctx, file.CodeRules);
            MergeGameHotOrder(ctx, file.HotOrder);
            ValidateModuleDefinitions(ctx);
            ValidateHotConfiguration(ctx);
            return ctx;
        }

        static void LoadCodeRules(Context ctx, JunoFrameworkModulesConfig.CodeRulesConfig config)
        {
            if (config == null) return;
            ctx.CodeRules = config;
            ValidateStringList(ctx.Report, config.ProtocolFreeAssemblies, "codeRules.protocolFreeAssemblies", false);
            ValidateStringList(ctx.Report, config.GameLayerUntilSplit, "codeRules.gameLayerUntilSplit", false);
            if (config.GameLayerFolder != null && config.GameLayerFolder.Length > 0)
            {
                string folder = config.GameLayerFolder.Trim();
                if (folder.Length == 0)
                {
                    ctx.Report.AddError(ResolutionRules.Schema,
                        "codeRules.gameLayerFolder 是空白字符串；不填就删掉这个字段。",
                        "codeRules.gameLayerFolder", "写成 Assets/... 结尾带 / 的文件夹，或删掉。");
                }
                else if (!folder.StartsWith("Assets/", StringComparison.Ordinal) ||
                         !folder.EndsWith("/", StringComparison.Ordinal))
                {
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"codeRules.gameLayerFolder \"{config.GameLayerFolder}\" 不是 Assets/ 开头、/ 结尾的工程内文件夹。",
                        "codeRules.gameLayerFolder", "写成 Assets/Scripts/Gameplay/ 这样的路径。");
                }
                else
                {
                    // A-4：前后空白不算内容；规范化后再进计划，免得同一路径两种写法。
                    config.GameLayerFolder = folder;
                }
            }
        }

        static Context CreateFrameworkContext(ModuleResolveOptions options, bool stripL3)
        {
            var ctx = new Context
            {
                Options = options,
                StripL3 = stripL3,
                ConfigPath = options.FullModulesPath,
            };
            foreach (ModuleDefinition module in JunoFrameworkModuleCatalog.CreateFrameworkModules())
                AddModule(ctx, module);
            foreach (HotAssemblyDefinition hot in JunoFrameworkModuleCatalog.CreateFrameworkHotOrder())
                AddHot(ctx, hot);
            return ctx;
        }

        static void AddModule(Context ctx, ModuleDefinition module)
        {
            ctx.Modules.Add(module);
            ctx.ById[module.Id] = module;
        }

        static void AddHot(Context ctx, HotAssemblyDefinition hot)
        {
            ctx.HotOrder.Add(hot);
            ctx.HotByName[hot.Name] = hot;
        }

        static void MergeGameModules(Context ctx, List<JunoFrameworkModulesConfig.ModuleConfig> configs)
        {
            var gameIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (JunoFrameworkModulesConfig.ModuleConfig config in configs)
            {
                if (config == null)
                {
                    ctx.Report.AddError(ResolutionRules.Schema, "modules 里有 null 项。", "modules");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(config.Id) || !IsValidId(config.Id))
                {
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"模块 id \"{config.Id}\" 不合法；只能用小写字母、数字和连字符，且以字母开头。",
                        $"modules[{config.Id}]");
                    continue;
                }
                if (!gameIds.Add(config.Id))
                {
                    ctx.Report.AddError(ResolutionRules.Duplicate, $"模块 {config.Id} 在 modules 里重复声明。",
                        $"modules[{config.Id}]", "同名模块只保留一条。");
                    continue;
                }

                ValidateStringList(ctx.Report, config.ProvidesCapabilities,
                    $"modules[{config.Id}].providesCapabilities", false);
                ValidateStringList(ctx.Report, config.ProbeAssemblies,
                    $"modules[{config.Id}].probeAssemblies", false);
                ValidateStringList(ctx.Report, config.ProbeNamespaces,
                    $"modules[{config.Id}].probeNamespaces", false);
                ValidateStringList(ctx.Report, config.ProbeTypes,
                    $"modules[{config.Id}].probeTypes", false);
                ModuleDefinition merged;
                ctx.ById.TryGetValue(config.Id, out ModuleDefinition framework);
                merged = MergeModule(config, framework);
                if (framework != null)
                {
                    int index = ctx.Modules.FindIndex(m => m.Id == config.Id);
                    ctx.Modules[index] = merged;
                    ctx.ById[config.Id] = merged;
                }
                else
                {
                    AddModule(ctx, merged);
                }
                ctx.GameConfigs.Add(config);
            }
        }

        static ModuleDefinition MergeModule(JunoFrameworkModulesConfig.ModuleConfig config, ModuleDefinition framework)
        {
            ModuleDefinition module = framework != null ? framework.Clone() : new ModuleDefinition();
            module.Id = config.Id;
            module.IsFramework = framework != null && framework.IsFramework;
            module.IsCore = config.Id == JunoFrameworkModuleCatalog.CoreModuleId;
            if (!string.IsNullOrWhiteSpace(config.DisplayName)) module.DisplayName = config.DisplayName;
            if (config.Assemblies != null) module.Assemblies = new List<string>(config.Assemblies);
            if (config.HotAssemblies != null) module.HotAssemblies = new List<string>(config.HotAssemblies);
            if (config.ResidentGroups != null) module.ResidentGroups = new List<string>(config.ResidentGroups);
            if (config.OnDemandGroups != null) module.OnDemandGroups = new List<string>(config.OnDemandGroups);
            if (config.Tests != null) module.Tests = new List<string>(config.Tests);
            if (config.ProvidesCapabilities != null)
                module.ProvidesCapabilities = new List<string>(config.ProvidesCapabilities);
            if (config.Requires != null) module.Requires = new List<string>(config.Requires);
            if (config.Conflicts != null) module.Conflicts = new List<string>(config.Conflicts);
            if (config.Platforms != null) module.Platforms = new List<string>(config.Platforms);
            if (config.Optional.HasValue) module.Optional = config.Optional.Value;
            if (config.TestOnly.HasValue) module.TestOnly = config.TestOnly.Value;
            if (config.L3Strip.HasValue) module.L3Strip = config.L3Strip.Value;
            if (config.NativePlugins != null)
            {
                module.NativePlugins = new List<NativePluginDefinition>();
                foreach (JunoFrameworkModulesConfig.NativePluginConfig plugin in config.NativePlugins)
                {
                    module.NativePlugins.Add(new NativePluginDefinition
                    {
                        Path = plugin?.Path,
                        Platforms = plugin?.Platforms != null ? new List<string>(plugin.Platforms) : new List<string>(),
                        Owner = config.Id,
                    });
                }
            }
            return module;
        }

        static void MergeGameHotOrder(Context ctx, List<JunoFrameworkModulesConfig.HotConfig> hotOrder)
        {
            if (hotOrder == null)
            {
                ctx.Report.AddError(ResolutionRules.Schema, $"{ctx.ConfigPath} 缺少 hotOrder 数组。", "hotOrder",
                    "按加载顺序列出所有热更程序集（包括框架的 Game.Hot）。");
                return;
            }
            foreach (JunoFrameworkModulesConfig.HotConfig config in hotOrder)
            {
                if (config == null || string.IsNullOrWhiteSpace(config.Name))
                {
                    ctx.Report.AddError(ResolutionRules.Schema, "hotOrder 里有空项或空 name。", "hotOrder");
                    continue;
                }
                if (!config.DevOnly.HasValue)
                {
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"hotOrder 的 {config.Name} 缺少 devOnly。", $"hotOrder[{config.Name}]",
                        "显式写 true 或 false。");
                }
                if (ctx.HotByName.ContainsKey(config.Name))
                {
                    ctx.Report.AddError(ResolutionRules.Duplicate,
                        $"热更程序集 {config.Name} 重复声明。", $"hotOrder[{config.Name}]");
                    continue;
                }
                AddHot(ctx, new HotAssemblyDefinition(config.Name, config.DevOnly ?? false));
            }
        }

        static void ValidateProducts(Context ctx)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (JunoFrameworkModulesConfig.ProductConfig product in ctx.Products)
            {
                if (product == null)
                {
                    ctx.Report.AddError(ResolutionRules.Schema, "products 里有 null 项。", "products");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(product.Id) || !IsValidId(product.Id))
                {
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"产品 id \"{product.Id}\" 不合法；只能用小写字母、数字和连字符，且以字母开头。",
                        $"products[{product.Id}]");
                    continue;
                }
                if (!ids.Add(product.Id))
                {
                    ctx.Report.AddError(ResolutionRules.Duplicate, $"产品 {product.Id} 重复声明。",
                        $"products[{product.Id}]");
                }
                if (string.IsNullOrWhiteSpace(product.Platform) || !TryParsePlatform(product.Platform, out _))
                {
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"产品 {product.Id} 的 platform \"{product.Platform}\" 不是有效的 BuildTarget。",
                        $"products[{product.Id}].platform");
                }
                if (string.IsNullOrWhiteSpace(product.Distribution))
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"产品 {product.Id} 缺少 distribution；每个产品必须显式写 distribution（Web / Mobile / Standalone）。",
                        $"products[{product.Id}].distribution",
                        "按 docs/modules/modularity-and-build.md 的 products 字段表补 distribution；没有默认回退。");
                if (string.IsNullOrWhiteSpace(product.Update))
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"产品 {product.Id} 缺少 update；每个产品必须显式写 update（None / Resources / CodeAndResources）。",
                        $"products[{product.Id}].update",
                        "按 docs/modules/modularity-and-build.md 的 products 字段表补 update；没有默认回退。");
                if (product.Modules == null)
                {
                    ctx.Report.AddError(ResolutionRules.Schema, $"产品 {product.Id} 缺少 modules 数组。",
                        $"products[{product.Id}].modules");
                }
                else
                {
                    ValidateStringList(ctx.Report, product.Modules, $"products[{product.Id}].modules", true);
                }
                ValidateStringList(ctx.Report, product.Capabilities, $"products[{product.Id}].capabilities", false);
                ValidateStringList(ctx.Report, product.ExpectedSkip, $"products[{product.Id}].expectedSkip", false);
                if (product.ExpectedPass.HasValue && product.ExpectedPass.Value < 0)
                    ctx.Report.AddError(ResolutionRules.Schema, $"产品 {product.Id} 的 expectedPass 不能是负数。",
                        $"products[{product.Id}].expectedPass");
                if (product.ExpectedExtra.HasValue && product.ExpectedExtra.Value < 0)
                    ctx.Report.AddError(ResolutionRules.Schema, $"产品 {product.Id} 的 expectedExtra 不能是负数。",
                        $"products[{product.Id}].expectedExtra");
            }
        }

        static void ValidateProductLists(ResolutionReport report, JunoFrameworkModulesConfig.ProductConfig product)
        {
            ValidateStringList(report, product.Modules, $"products[{product.Id}].modules", true);
            ValidateStringList(report, product.Capabilities, $"products[{product.Id}].capabilities", false);
            ValidateStringList(report, product.ExpectedSkip, $"products[{product.Id}].expectedSkip", false);
        }

        /// <summary>
        /// developmentProducts（plan §4.11）：允许 development 构建的产品 id；未知 id 报 MOD-UNKNOWN。
        /// 缺字段 = 空列表：拷走框架的项目不改就只出 release，要 development 得在 JSON 里补自己的 full 产品。
        /// </summary>
        static void ValidateDevelopmentProducts(Context ctx, List<string> values)
        {
            if (values == null) return;
            ValidateStringList(ctx.Report, values, "developmentProducts", false);
            foreach (string id in values)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (FindProduct(ctx, id) == null)
                    ctx.Report.AddError(ResolutionRules.Unknown,
                        $"developmentProducts 里的 \"{id}\" 不是已声明的产品。", $"developmentProducts[{id}]",
                        "删掉这一项，或在 products 里声明这个产品（development 只允许 full 产品）。");
            }
            ctx.DevelopmentProducts = new List<string>(values);
        }

        static void ValidateModuleDefinitions(Context ctx)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in ctx.Modules)
            {
                if (!ids.Add(module.Id))
                {
                    ctx.Report.AddError(ResolutionRules.Duplicate, $"模块 {module.Id} 在合并后重复。", $"modules[{module.Id}]");
                    continue;
                }
                string path = $"modules[{module.Id}]";
                ValidateStringList(ctx.Report, module.Assemblies, path + ".assemblies", false);
                ValidateStringList(ctx.Report, module.HotAssemblies, path + ".hotAssemblies", false);
                ValidateStringList(ctx.Report, module.ResidentGroups, path + ".residentGroups", false);
                ValidateStringList(ctx.Report, module.OnDemandGroups, path + ".onDemandGroups", false);
                ValidateStringList(ctx.Report, module.Tests, path + ".tests", false);
                ValidateStringList(ctx.Report, module.Requires, path + ".requires", false);
                ValidateStringList(ctx.Report, module.Conflicts, path + ".conflicts", false);
                ValidateStringList(ctx.Report, module.Platforms, path + ".platforms", false);

                var platforms = new HashSet<string>(StringComparer.Ordinal);
                foreach (string platform in module.Platforms)
                {
                    if (!IsValidPlatformName(platform))
                        ctx.Report.AddError(ResolutionRules.Schema,
                            $"模块 {module.Id} 的 platform \"{platform}\" 不是有效的 BuildTarget。",
                            path + ".platforms");
                    else if (!platforms.Add(platform))
                        ctx.Report.AddError(ResolutionRules.Duplicate,
                            $"模块 {module.Id} 的 platform {platform} 重复。", path + ".platforms");
                }

                var pluginPaths = new HashSet<string>(StringComparer.Ordinal);
                foreach (NativePluginDefinition plugin in module.NativePlugins)
                {
                    if (plugin == null || string.IsNullOrWhiteSpace(plugin.Path))
                    {
                        ctx.Report.AddError(ResolutionRules.Schema, $"模块 {module.Id} 有空的原生插件 path。",
                            path + ".nativePlugins");
                        continue;
                    }
                    if (!pluginPaths.Add(plugin.Path))
                        ctx.Report.AddError(ResolutionRules.Duplicate,
                            $"模块 {module.Id} 重复声明原生插件 {plugin.Path}。", path + ".nativePlugins");
                    ValidateStringList(ctx.Report, plugin.Platforms, path + ".nativePlugins[" + plugin.Path + "].platforms", false);
                    foreach (string platform in plugin.Platforms)
                    {
                        if (!IsValidPlatformName(platform))
                            ctx.Report.AddError(ResolutionRules.Schema,
                                $"模块 {module.Id} 的原生插件 {plugin.Path} 平台 \"{platform}\" 不合法。",
                                path + ".nativePlugins");
                    }
                }
            }
        }

        static void ValidateHotConfiguration(Context ctx)
        {
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in ctx.Modules)
            {
                foreach (string hot in module.HotAssemblies)
                {
                    if (string.IsNullOrWhiteSpace(hot)) continue;
                    if (owners.ContainsKey(hot))
                    {
                        ctx.Report.AddError(ResolutionRules.Duplicate,
                            $"热更程序集 {hot} 同时被模块 {owners[hot]} 和 {module.Id} 声明。",
                            $"modules[{module.Id}].hotAssemblies");
                        continue;
                    }
                    owners[hot] = module.Id;
                }
            }

            foreach (HotAssemblyDefinition hot in ctx.HotOrder)
            {
                if (!owners.ContainsKey(hot.Name))
                    ctx.Report.AddError(ResolutionRules.Unknown,
                        $"hotOrder 里的 {hot.Name} 没有模块声明。", $"hotOrder[{hot.Name}]",
                        "删掉这一项，或把它加到对应模块的 hotAssemblies。");
            }

            foreach (KeyValuePair<string, string> pair in owners)
            {
                if (!ctx.HotByName.ContainsKey(pair.Key))
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"模块 {pair.Value} 的热更程序集 {pair.Key} 没有出现在 hotOrder 里。",
                        $"modules[{pair.Value}].hotAssemblies", "在 hotOrder 里按加载顺序补上。");
            }
        }

        // ---- 产品字段 ----

        static bool ReadProductFields(Context ctx, JunoFrameworkModulesConfig.ProductConfig product,
            out BuildTarget platform, out string backend, out string update, out string testProfile,
            out bool offlineGameplay)
        {
            platform = default;
            backend = string.IsNullOrWhiteSpace(product.ScriptingBackend) ? "Mono" : product.ScriptingBackend;
            update = product.Update;
            testProfile = string.IsNullOrWhiteSpace(product.TestProfile)
                ? JunoFrameworkModuleCatalog.TestProfileFull
                : product.TestProfile;
            offlineGameplay = product.OfflineGameplay ?? false;

            if (!TryParsePlatform(product.Platform, out platform))
                ctx.Report.AddError(ResolutionRules.Schema,
                    $"产品 {product.Id} 的 platform \"{product.Platform}\" 不是有效的 BuildTarget。",
                    $"products[{product.Id}].platform");
            if (backend != "Mono" && backend != "IL2CPP")
                ctx.Report.AddError(ResolutionRules.Schema,
                    $"产品 {product.Id} 的 scriptingBackend \"{backend}\" 不认识；只能是 Mono 或 IL2CPP。",
                    $"products[{product.Id}].scriptingBackend");
            if (update != "None" && update != "Resources" && update != "CodeAndResources")
                ctx.Report.AddError(ResolutionRules.Schema,
                    $"产品 {product.Id} 的 update \"{update}\" 不认识；只能是 None / Resources / CodeAndResources。",
                    $"products[{product.Id}].update");
            if (testProfile != JunoFrameworkModuleCatalog.TestProfileFull &&
                testProfile != JunoFrameworkModuleCatalog.TestProfileFrameworkOnly)
                ctx.Report.AddError(ResolutionRules.Schema,
                    $"产品 {product.Id} 的 testProfile \"{testProfile}\" 不认识；只能是 Full 或 FrameworkOnly。",
                    $"products[{product.Id}].testProfile");
            if (!string.IsNullOrWhiteSpace(product.Distribution))
            {
                DistributionMode parsed;
                if (!Enum.TryParse(product.Distribution, out parsed) ||
                    !Enum.IsDefined(typeof(DistributionMode), parsed) ||
                    !string.Equals(parsed.ToString(), product.Distribution, StringComparison.Ordinal))
                    ctx.Report.AddError(ResolutionRules.Schema,
                        $"产品 {product.Id} 的 distribution \"{product.Distribution}\" 不认识；只能是 Web / Mobile / Standalone（不接受数字别名、组合值或带空格）。",
                        $"products[{product.Id}].distribution");
            }
            // 内容签名身份：contentGeneration 非负；显式 minimumLoaderVersion 必须是 System.Version。
            if (product.ContentGeneration.HasValue && product.ContentGeneration.Value < 0)
                ctx.Report.AddError(ResolutionRules.Schema,
                    $"产品 {product.Id} 的 contentGeneration 不能为负（{product.ContentGeneration.Value}）。",
                    $"products[{product.Id}].contentGeneration");
            string minimumLoaderVersion = (product.MinimumLoaderVersion ?? "").Trim();
            if (minimumLoaderVersion.Length > 0 && !Version.TryParse(minimumLoaderVersion, out _))
                ctx.Report.AddError(ResolutionRules.Schema,
                    $"产品 {product.Id} 的 minimumLoaderVersion \"{minimumLoaderVersion}\" 不是 System.Version（客户端按数值比较）。",
                    $"products[{product.Id}].minimumLoaderVersion");

            return !ctx.Report.HasErrors;
        }

        /// <summary>平台/后端组合的解析期规则（正反例直接测这里）：WebGL 只支持 IL2CPP。通过返回 null。</summary>
        internal static string UnsupportedBackendProblem(BuildTarget platform, string backend) =>
            platform == BuildTarget.WebGL && backend != "IL2CPP"
                ? $"platform=WebGL 需要 scriptingBackend=IL2CPP，当前是 {backend}（WebGL 不支持 Mono）。"
                : null;

        static bool TryParsePlatform(string text, out BuildTarget target)
        {
            target = default;
            return !string.IsNullOrWhiteSpace(text)
                && Enum.TryParse(text, out target)
                && Enum.IsDefined(typeof(BuildTarget), target)
                && target.ToString() == text; // 只接受精确枚举名，不接受数字别名（和 BuildPlanScope/CLI 一致，R11）
        }

        static bool IsValidPlatformName(string text) => TryParsePlatform(text, out _);

        // ---- 模块闭包/规则 ----

        static bool BuildModules(Context ctx, JunoFrameworkModulesConfig.ProductConfig product, BuildTarget platform,
            out List<ModuleDefinition> modules, out List<string> closure, out HashSet<string> strippedModules)
        {
            modules = new List<ModuleDefinition>();
            closure = new List<string>();
            strippedModules = new HashSet<string>(StringComparer.Ordinal);
            int errorsBefore = ctx.Report.Errors.Count;
            var enabledIds = new HashSet<string>(StringComparer.Ordinal);
            var requested = new List<string> { JunoFrameworkModuleCatalog.CoreModuleId };
            foreach (string id in product.Modules)
            {
                if (id == JunoFrameworkModuleCatalog.CoreModuleId) continue;
                requested.Add(id);
            }

            foreach (string id in requested)
            {
                if (!ctx.ById.TryGetValue(id, out ModuleDefinition module))
                {
                    ctx.Report.AddError(ResolutionRules.Unknown,
                        $"产品 {product.Id} 引用了未定义模块 \"{id}\"。", $"products[{product.Id}].modules",
                        "在 modules 里声明这个模块，或从产品里删掉。");
                    continue;
                }
                if (enabledIds.Contains(id)) continue;
                if (ctx.StripL3 && module.L3Strip)
                {
                    strippedModules.Add(id);
                    ctx.Report.AddWarning(ResolutionRules.L3Strip,
                        $"L3 过滤：产品 {product.Id} 显式启用的模块 {id} 标记了 l3Strip，已从计划里去掉。",
                        $"products[{product.Id}].modules", "正常 Full 构建不要定义 JUNOFRAMEWORK_L3_STRIP。");
                    continue;
                }
                enabledIds.Add(id);
                modules.Add(module);
                if (module.Platforms.Count > 0 &&
                    !module.Platforms.Contains(platform.ToString(), StringComparer.Ordinal))
                    ctx.Report.AddError(ResolutionRules.Platform,
                        $"产品 {product.Id} 的平台是 {platform}，模块 {id} 只支持 " +
                        string.Join(" / ", module.Platforms) + "。",
                        $"products[{product.Id}].modules",
                        "换产品平台，或把模块从产品里去掉。");
            }

            var state = new Dictionary<string, int>(StringComparer.Ordinal);
            var stack = new List<string>();
            foreach (ModuleDefinition module in modules)
                Visit(ctx, module.Id, enabledIds, state, stack, closure);

            var conflicts = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules)
            {
                foreach (string other in module.Conflicts)
                {
                    if (!enabledIds.Contains(other)) continue;
                    string a = string.CompareOrdinal(module.Id, other) <= 0 ? module.Id : other;
                    string b = a == module.Id ? other : module.Id;
                    if (conflicts.Add(a + "\0" + b))
                        ctx.Report.AddError(ResolutionRules.Conflict,
                            $"模块 {module.Id} 与 {other} 冲突，不能同时启用。",
                            $"products[{product.Id}].modules", "二选一，或调整模块的 conflicts 声明。");
                }
            }

            return ctx.Report.Errors.Count == errorsBefore;
        }

        static bool Visit(Context ctx, string id, HashSet<string> enabledIds, Dictionary<string, int> state,
            List<string> stack, List<string> closure)
        {
            if (state.TryGetValue(id, out int current))
            {
                if (current == 1)
                {
                    int start = stack.IndexOf(id);
                    string path = start >= 0 ? string.Join(" -> ", stack.Skip(start).Concat(new[] { id })) : id;
                    ctx.Report.AddError(ResolutionRules.Cycle,
                        $"模块依赖成环：{path}。", $"modules[{id}].requires", "去掉环上的某一条 requires。");
                    return false;
                }
                return current == 2;
            }

            if (!ctx.ById.TryGetValue(id, out ModuleDefinition module)) return false;
            state[id] = 1;
            stack.Add(id);
            bool ok = true;
            foreach (string dependency in module.Requires)
            {
                if (!ctx.ById.ContainsKey(dependency))
                {
                    ctx.Report.AddError(ResolutionRules.Unknown,
                        $"模块 {id} 依赖未定义模块 \"{dependency}\"。", $"modules[{id}].requires");
                    ok = false;
                    continue;
                }
                if (!enabledIds.Contains(dependency))
                {
                    ctx.Report.AddError(ResolutionRules.MissingDependency,
                        $"模块 {id} 需要 {dependency}，但产品没有启用它。", $"modules[{id}].requires",
                        $"把 {dependency} 加进产品的 modules。");
                    ok = false;
                    continue;
                }
                if (!Visit(ctx, dependency, enabledIds, state, stack, closure)) ok = false;
            }
            stack.RemoveAt(stack.Count - 1);
            state[id] = 2;
            closure.Add(id);
            return ok;
        }

        // ---- 计划内容 ----

        static BuildPlanAssemblies BuildAssemblies(List<ModuleDefinition> modules)
        {
            var assemblies = new BuildPlanAssemblies();
            var compile = new HashSet<string>(StringComparer.Ordinal);
            var optional = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules)
            {
                foreach (string assembly in module.Assemblies)
                {
                    if (module.TestOnly)
                        AddUnique(assemblies.Optional, optional, assembly);
                    else
                        AddUnique(assemblies.Compile, compile, assembly);
                }
                foreach (string test in module.Tests)
                    AddUnique(assemblies.Optional, optional, test);
            }
            return assemblies;
        }

        static bool BuildGroups(Context ctx, List<ModuleDefinition> modules, BuildPlanGroups groups)
        {
            int errorsBefore = ctx.Report.Errors.Count;
            var local = new HashSet<string>(StringComparer.Ordinal);
            var resident = new HashSet<string>(StringComparer.Ordinal);
            var onDemand = new HashSet<string>(StringComparer.Ordinal);
            foreach (string group in JunoFrameworkModuleCatalog.LocalGroups)
            {
                local.Add(group);
                groups.Local.Add(group);
            }
            foreach (ModuleDefinition module in modules)
            {
                foreach (string group in module.ResidentGroups)
                {
                    if (local.Contains(group))
                    {
                        ctx.Report.AddError(ResolutionRules.Conflict,
                            $"模块 {module.Id} 把启动层分组 {group} 声明成常驻层。",
                            $"modules[{module.Id}].residentGroups");
                        continue;
                    }
                    if (onDemand.Contains(group))
                    {
                        ctx.Report.AddError(ResolutionRules.Conflict,
                            $"分组 {group} 同时被声明成常驻层和按需层。",
                            $"modules[{module.Id}].residentGroups");
                        continue;
                    }
                    if (resident.Add(group)) groups.Resident.Add(group);
                }
                foreach (string group in module.OnDemandGroups)
                {
                    if (local.Contains(group))
                    {
                        ctx.Report.AddError(ResolutionRules.Conflict,
                            $"模块 {module.Id} 把启动层分组 {group} 声明成按需层。",
                            $"modules[{module.Id}].onDemandGroups");
                        continue;
                    }
                    if (resident.Contains(group))
                    {
                        ctx.Report.AddError(ResolutionRules.Conflict,
                            $"分组 {group} 同时被声明成常驻层和按需层。",
                            $"modules[{module.Id}].onDemandGroups");
                        continue;
                    }
                    if (onDemand.Add(group)) groups.OnDemand.Add(group);
                }
            }
            return ctx.Report.Errors.Count == errorsBefore;
        }

        static void BuildNativePlugins(Context ctx, List<ModuleDefinition> modules, BuildTarget? platform,
            bool validateFiles, List<BuildPlanNativePlugin> result)
        {
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules)
            {
                foreach (NativePluginDefinition plugin in module.NativePlugins)
                {
                    if (plugin == null || string.IsNullOrWhiteSpace(plugin.Path)) continue;
                    if (platform.HasValue && plugin.Platforms.Count > 0 &&
                        !plugin.Platforms.Contains(platform.Value.ToString(), StringComparer.Ordinal))
                        continue;

                    if (owners.TryGetValue(plugin.Path, out string owner) && owner != module.Id)
                        ctx.Report.AddError(ResolutionRules.Conflict,
                            $"原生插件 {plugin.Path} 同时被模块 {owner} 和 {module.Id} 声明。",
                            $"modules[{module.Id}].nativePlugins");
                    else
                        owners[plugin.Path] = module.Id;

                    if (validateFiles)
                    {
                        string fullPath = Path.Combine(ctx.Options.FullProjectRoot, plugin.Path);
                        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                            ctx.Report.AddError(ResolutionRules.Native,
                                $"模块 {module.Id} 声明的原生插件 {plugin.Path} 不存在。",
                                $"modules[{module.Id}].nativePlugins", "恢复插件文件或修正 path。");
                    }

                    result.Add(new BuildPlanNativePlugin
                    {
                        Path = plugin.Path,
                        Platforms = new List<string>(plugin.Platforms),
                        Owner = module.Id,
                    });
                }
            }
        }

        /// <summary>
        /// 原生插件完整清单（plan §4.4）：所有模块（含未启用）的声明都进计划，Enabled 由本次启用模块集合推导。
        /// 不按构建平台过滤——Windows 计划也要能看到 WebGL jslib 的启用状态；文件存在性仍只校验启用模块（BuildNativePlugins）。
        /// </summary>
        static List<BuildPlanNativePluginInventory> BuildNativePluginInventory(Context ctx,
            List<ModuleDefinition> enabledModules)
        {
            var enabled = new HashSet<string>(enabledModules.Select(module => module.Id), StringComparer.Ordinal);
            var result = new List<BuildPlanNativePluginInventory>();
            foreach (ModuleDefinition module in ctx.Modules)
            {
                foreach (NativePluginDefinition plugin in module.NativePlugins)
                {
                    if (plugin == null || string.IsNullOrWhiteSpace(plugin.Path)) continue;
                    result.Add(new BuildPlanNativePluginInventory
                    {
                        Owner = module.Id,
                        Path = plugin.Path,
                        Platforms = new List<string>(plugin.Platforms),
                        Enabled = enabled.Contains(module.Id),
                    });
                }
            }
            return result;
        }

        static List<BuildPlanHotEntry> BuildHotOrder(Context ctx, List<ModuleDefinition> modules)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules)
            {
                foreach (string hot in module.HotAssemblies)
                    names.Add(hot);
            }
            var result = new List<BuildPlanHotEntry>();
            foreach (HotAssemblyDefinition hot in ctx.HotOrder)
            {
                if (!names.Contains(hot.Name)) continue;
                result.Add(new BuildPlanHotEntry { Name = hot.Name, DevOnly = hot.DevOnly });
            }
            return result;
        }

        static List<string> BuildDefines(string productId, bool includeProduct, bool offlineGameplay,
            List<ModuleDefinition> modules, string testProfile, List<string> capabilities)
        {
            var defines = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (includeProduct && !string.IsNullOrWhiteSpace(productId))
                AddUnique(defines, seen, "JUNOFRAMEWORK_PRODUCT_" + UpperToken(productId));
            if (offlineGameplay) AddUnique(defines, seen, "JUNOFRAMEWORK_OFFLINE");
            foreach (ModuleDefinition module in modules)
                AddUnique(defines, seen, ModuleMacro(module.Id));
            if (!string.IsNullOrWhiteSpace(testProfile))
                AddUnique(defines, seen, "JUNOFRAMEWORK_TEST_PROFILE_" + UpperToken(testProfile));
            if (capabilities != null)
            {
                foreach (string capability in capabilities)
                {
                    if (!string.IsNullOrWhiteSpace(capability))
                        AddUnique(defines, seen, "JUNOFRAMEWORK_TEST_CAP_" + UpperToken(capability));
                }
            }
            return defines;
        }

        static BuildPlanTests BuildTests(JunoFrameworkModulesConfig.ProductConfig product, string testProfile,
            List<ModuleDefinition> modules, List<string> capabilities)
        {
            var tests = new BuildPlanTests
            {
                Profile = testProfile,
                Capabilities = capabilities != null
                    ? new List<string>(capabilities)
                    : new List<string>(),
                ExpectedPass = product.ExpectedPass,
                ExpectedExtra = product.ExpectedExtra,
                ExpectedSkip = product.ExpectedSkip != null
                    ? new List<string>(product.ExpectedSkip)
                    : new List<string>(),
            };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules)
            {
                foreach (string suite in module.Tests)
                    AddUnique(tests.ExpectedSuites, seen, suite);
            }
            return tests;
        }

        /// <summary>
        /// 探针清单（plan §4.3）：只取在模块 JSON 里声明了任一 probe* 字段的模块；Enabled 来自这次计划的启用模块。
        /// 关闭的模块也要进清单（Player 要检查它的类型/程序集不存在），所以不按启用列表过滤条目。
        /// </summary>
        static List<BuildPlanProbeModule> BuildProbe(Context ctx, List<ModuleDefinition> enabledModules)
        {
            var enabled = new HashSet<string>(enabledModules.Select(module => module.Id), StringComparer.Ordinal);
            var result = new List<BuildPlanProbeModule>();
            foreach (JunoFrameworkModulesConfig.ModuleConfig config in ctx.GameConfigs)
            {
                if (config == null) continue;
                bool hasProbe = (config.ProbeAssemblies != null && config.ProbeAssemblies.Count > 0) ||
                                (config.ProbeNamespaces != null && config.ProbeNamespaces.Count > 0) ||
                                (config.ProbeTypes != null && config.ProbeTypes.Count > 0);
                if (!hasProbe) continue;
                result.Add(new BuildPlanProbeModule
                {
                    Id = config.Id,
                    Enabled = enabled.Contains(config.Id),
                    Assemblies = CopyList(config.ProbeAssemblies),
                    Namespaces = CopyList(config.ProbeNamespaces),
                    Types = CopyList(config.ProbeTypes),
                });
            }
            return result;
        }

        static List<string> CopyList(List<string> values) =>
            values != null ? new List<string>(values) : new List<string>();

        /// <summary>codeRules 块进计划（A-4）：缺块/缺字段 = 空值，框架默认，不报错。</summary>
        static BuildPlanCodeRules BuildCodeRules(Context ctx)
        {
            var rules = new BuildPlanCodeRules();
            JunoFrameworkModulesConfig.CodeRulesConfig config = ctx.CodeRules;
            if (config == null) return rules;
            if (config.ProtocolFreeAssemblies != null)
                rules.ProtocolFreeAssemblies = new List<string>(config.ProtocolFreeAssemblies);
            if (!string.IsNullOrWhiteSpace(config.GameLayerFolder))
                rules.GameLayerFolder = config.GameLayerFolder;
            if (config.GameLayerUntilSplit != null)
                rules.GameLayerUntilSplit = new List<string>(config.GameLayerUntilSplit);
            return rules;
        }

        /// <summary>
        /// L3 能力过滤（A-4；A-3 交接）：只有 <c>JUNOFRAMEWORK_L3_STRIP</c> 剥掉模块时才滤掉它提供的能力。
        /// 能力→模块由模块自己的 <c>providesCapabilities</c> 声明（游戏 JSON），框架源码不写游戏模块名（A10）；
        /// 一个能力的提供模块全部被剥掉才滤（部分还在时能力仍然成立）；没有任何模块声明的能力原样保留。
        /// 过滤同时作用于 Tests.Capabilities 和 JUNOFRAMEWORK_TEST_CAP_* 宏，避免 Player 声明能力但模块不存在。
        /// </summary>
        static List<string> FilterL3Capabilities(Context ctx, List<string> capabilities,
            HashSet<string> strippedModules, string path)
        {
            var result = new List<string>();
            if (capabilities == null) return result;
            Dictionary<string, List<string>> providersByCapability = CapabilityProviders(ctx.Modules);
            foreach (string capability in capabilities)
            {
                if (string.IsNullOrWhiteSpace(capability)) continue;
                if (ctx.StripL3 && strippedModules != null && strippedModules.Count > 0 &&
                    providersByCapability.TryGetValue(capability, out List<string> providers) &&
                    providers.Count > 0 && providers.All(strippedModules.Contains))
                {
                    ctx.Report.AddWarning(ResolutionRules.L3Strip,
                        $"L3 过滤：能力 {capability} 的提供模块（{string.Join(" / ", providers)}）都被 l3Strip 剥掉了，能力已从计划去掉。",
                        path, "正常 Full 构建不要定义 JUNOFRAMEWORK_L3_STRIP。");
                    continue;
                }
                result.Add(capability);
            }
            return result;
        }

        /// <summary>能力 → 提供它的模块 id（来自模块的 providesCapabilities；同一模块重复声明只算一次）。</summary>
        static Dictionary<string, List<string>> CapabilityProviders(List<ModuleDefinition> modules)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules ?? new List<ModuleDefinition>())
            {
                foreach (string capability in module.ProvidesCapabilities ?? new List<string>())
                {
                    if (string.IsNullOrWhiteSpace(capability)) continue;
                    if (!map.TryGetValue(capability, out List<string> providers))
                    {
                        providers = new List<string>();
                        map[capability] = providers;
                    }
                    if (!providers.Contains(module.Id)) providers.Add(module.Id);
                }
            }
            return map;
        }

        // ---- editor-all ----

        static BuildPlan BuildEditorAllPlan(Context ctx)
        {
            int errorsBefore = ctx.Report.Errors.Count;
            var modules = new List<ModuleDefinition>();
            var enabledIds = new HashSet<string>(StringComparer.Ordinal);
            var strippedModules = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in ctx.Modules)
            {
                if (ctx.StripL3 && module.L3Strip)
                {
                    strippedModules.Add(module.Id);
                    continue;
                }
                modules.Add(module);
                enabledIds.Add(module.Id);
            }

            var state = new Dictionary<string, int>(StringComparer.Ordinal);
            var stack = new List<string>();
            var closure = new List<string>();
            foreach (ModuleDefinition module in modules)
                Visit(ctx, module.Id, enabledIds, state, stack, closure);

            var conflicts = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules)
            {
                foreach (string other in module.Conflicts)
                {
                    if (!enabledIds.Contains(other)) continue;
                    string a = string.CompareOrdinal(module.Id, other) <= 0 ? module.Id : other;
                    string b = a == module.Id ? other : module.Id;
                    if (conflicts.Add(a + "\0" + b))
                        ctx.Report.AddError(ResolutionRules.Conflict,
                            $"模块 {module.Id} 与 {other} 冲突，不能同时出现在 editor-all。",
                            $"modules[{module.Id}].conflicts");
                }
            }

            var groups = new BuildPlanGroups();
            if (!BuildGroups(ctx, modules, groups)) return null;

            var nativePlugins = new List<BuildPlanNativePlugin>();
            BuildNativePlugins(ctx, modules, null, false, nativePlugins);
            if (ctx.Report.Errors.Count != errorsBefore) return null;
            List<BuildPlanNativePluginInventory> nativePluginInventory =
                BuildNativePluginInventory(ctx, modules);

            var capabilities = new List<string>();
            var seenCapabilities = new HashSet<string>(StringComparer.Ordinal);
            foreach (JunoFrameworkModulesConfig.ProductConfig product in ctx.Products)
            {
                if (product?.Capabilities == null) continue;
                foreach (string capability in product.Capabilities)
                    AddUnique(capabilities, seenCapabilities, capability);
            }
            capabilities = FilterL3Capabilities(ctx, capabilities, strippedModules, "capabilities");

            var tests = new BuildPlanTests
            {
                Profile = JunoFrameworkModuleCatalog.TestProfileFull,
                Capabilities = capabilities,
            };
            var seenSuites = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in modules)
            {
                foreach (string suite in module.Tests)
                    AddUnique(tests.ExpectedSuites, seenSuites, suite);
            }

            return new BuildPlan
            {
                PlanKind = BuildPlan.EditorAllKind,
                Modules = new BuildPlanModules
                {
                    Enabled = modules.Select(m => m.Id).ToList(),
                    Closure = closure,
                },
                Assemblies = BuildAssemblies(modules),
                Groups = groups,
                NativePlugins = nativePlugins,
                NativePluginInventory = nativePluginInventory,
                DevelopmentProducts = new List<string>(ctx.DevelopmentProducts),
                Defines = BuildDefines(null, false, false, modules, JunoFrameworkModuleCatalog.TestProfileFull, capabilities),
                HotUpdate = new BuildPlanHotUpdate
                {
                    HotOrder = BuildHotOrder(ctx, modules),
                    Mode = null,
                },
                Tests = tests,
                CodeRules = BuildCodeRules(ctx),
                Probe = BuildProbe(ctx, modules),
            };
        }

        /// <summary>
        /// 框架默认的 editor-all 计划（A-4 EditorAllSnapshot 的递归守卫/解析失败兜底）：不读游戏 JSON，
        /// 只用 JunoFrameworkModuleCatalog 的框架模块/分组/热更顺序，保证 facade 在解析期间也有稳定的只读快照。
        /// </summary>
        public static BuildPlan CreateFrameworkEditorAllPlan()
        {
            var options = new ModuleResolveOptions();
            Context ctx = CreateFrameworkContext(options, options.StripL3OrDefault);
            BuildPlan raw = BuildEditorAllPlan(ctx);
            if (raw == null)
            {
                raw = new BuildPlan { PlanKind = BuildPlan.EditorAllKind };
                foreach (ModuleDefinition module in ctx.Modules)
                {
                    raw.Modules.Enabled.Add(module.Id);
                    raw.Modules.Closure.Add(module.Id);
                }
                raw.Assemblies = BuildAssemblies(ctx.Modules);
                raw.Groups.Local.AddRange(JunoFrameworkModuleCatalog.LocalGroups);
                raw.Tests.Profile = JunoFrameworkModuleCatalog.TestProfileFull;
            }
            BuildPlan canonical = raw.Clone();
            Canonicalize(canonical);
            return canonical;
        }

        // ---- canonical ----

        static void Canonicalize(BuildPlan plan)
        {
            Sort(plan.Modules.Enabled);
            Sort(plan.Assemblies.Compile);
            Sort(plan.Assemblies.Optional);
            Sort(plan.Groups.Local);
            Sort(plan.Groups.Resident);
            Sort(plan.Groups.OnDemand);
            Sort(plan.Defines);
            Sort(plan.Tests.Capabilities);
            Sort(plan.Tests.ExpectedSuites);
            Sort(plan.Tests.ExpectedSkip);
            if (plan.CodeRules != null)
            {
                Sort(plan.CodeRules.ProtocolFreeAssemblies);
                Sort(plan.CodeRules.GameLayerUntilSplit);
            }
            if (plan.Probe != null)
            {
                foreach (BuildPlanProbeModule probe in plan.Probe)
                {
                    Sort(probe.Assemblies);
                    Sort(probe.Namespaces);
                    Sort(probe.Types);
                }
                plan.Probe.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            }
            Sort(plan.DevelopmentProducts);
            if (plan.NativePluginInventory != null)
            {
                foreach (BuildPlanNativePluginInventory plugin in plan.NativePluginInventory)
                    Sort(plugin.Platforms);
                plan.NativePluginInventory.Sort((a, b) =>
                {
                    int path = string.CompareOrdinal(a.Path, b.Path);
                    return path != 0 ? path : string.CompareOrdinal(a.Owner, b.Owner);
                });
            }
            foreach (BuildPlanNativePlugin plugin in plan.NativePlugins)
                Sort(plugin.Platforms);
            plan.NativePlugins.Sort((a, b) =>
            {
                int path = string.CompareOrdinal(a.Path, b.Path);
                return path != 0 ? path : string.CompareOrdinal(a.Owner, b.Owner);
            });
            // hotOrder 是显式加载顺序，故意不排序。
        }

        static void Sort(List<string> values)
        {
            if (values != null) values.Sort(StringComparer.Ordinal);
        }

        // ---- 小工具 ----

        static JunoFrameworkModulesConfig.ProductConfig FindProduct(Context ctx, string productId)
        {
            foreach (JunoFrameworkModulesConfig.ProductConfig product in ctx.Products)
            {
                if (product != null && product.Id == productId) return product;
            }
            return null;
        }

        static string JoinProductIds(List<JunoFrameworkModulesConfig.ProductConfig> products)
        {
            var ids = new List<string>();
            foreach (JunoFrameworkModulesConfig.ProductConfig product in products)
            {
                if (product != null && !string.IsNullOrWhiteSpace(product.Id)) ids.Add(product.Id);
            }
            return ids.Count == 0 ? "（没有产品）" : string.Join(" / ", ids);
        }

        static void ValidateStringList(ResolutionReport report, List<string> values, string path, bool required)
        {
            if (values == null)
            {
                if (required) report.AddError(ResolutionRules.Schema, $"{path} 缺失。", path);
                return;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string value in values)
            {
                if (string.IsNullOrWhiteSpace(value))
                    report.AddError(ResolutionRules.Schema, $"{path} 里有空字符串。", path);
                else if (!seen.Add(value))
                    report.AddError(ResolutionRules.Duplicate, $"{path} 里重复：{value}。", path);
            }
        }

        static bool IsValidId(string id)
        {
            if (string.IsNullOrEmpty(id) || id[0] < 'a' || id[0] > 'z') return false;
            foreach (char c in id)
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-') continue;
                return false;
            }
            return true;
        }

        static void AddUnique(List<string> list, HashSet<string> seen, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (seen.Add(value)) list.Add(value);
        }

        static string UpperToken(string value)
        {
            var chars = new char[value.Length];
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                chars[i] = char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_';
            }
            return new string(chars);
        }

        /// <summary>模块的编译宏名（归属 CheckTest 复用同一算法，避免两边写死字符串）。</summary>
        internal static string ModuleMacro(string moduleId) => "JUNOFRAMEWORK_MODULE_" + UpperToken(moduleId);
    }
}
