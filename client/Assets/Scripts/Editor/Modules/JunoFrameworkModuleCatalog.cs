using System;
using System.Collections.Generic;

namespace JunoFramework.EditorTools
{
    /// <summary>框架默认模块目录：框架自己的模块、常驻分组和热更顺序，游戏条目不写在这里。</summary>
    public static class JunoFrameworkModuleCatalog
    {
        public const int SchemaVersion = 2;
        public const string ModulesPath = "ProjectSettings/JunoFrameworkModules.json";
        public const string CoreModuleId = "core";
        public const string EditorAllId = "editor-all";
        public const string TestProfileFull = "Full";
        public const string TestProfileFrameworkOnly = "FrameworkOnly";

        public static readonly string[] TestProfiles = { TestProfileFrameworkOnly, TestProfileFull };

        /// <summary>启动层分组固定由框架持有；游戏配置只能声明常驻层和按需层。</summary>
        public static IReadOnlyList<string> LocalGroups => AssetConventions.LocalGroups;

        /// <summary>
        /// 测试能力 → 提供它的模块不在这里写（A10）：由游戏 JSON 的模块字段 <c>providesCapabilities</c> 声明，
        /// Resolver 汇总；框架源码只保留框架自己的模块。一个能力可以有多个提供模块，全部被 L3 剥掉时才滤掉该能力。
        /// </summary>

        public static List<ModuleDefinition> CreateFrameworkModules()
        {
            return new List<ModuleDefinition>
            {
                new ModuleDefinition
                {
                    Id = CoreModuleId,
                    DisplayName = "框架核心",
                    IsCore = true,
                    IsFramework = true,
                    Assemblies = new List<string>
                    {
                        "JunoFramework.Core.Diagnostics",
                        "JunoFramework.Core.Events",
                        "JunoFramework.Core.Pooling",
                        "JunoFramework.Core.Assets",
                        "JunoFramework.Shared",
                        "JunoFramework.Game.Contracts",
                        "JunoFramework.Game",
                    },
                    HotAssemblies = new List<string> { "JunoFramework.Game.Hot" },
                    ResidentGroups = new List<string>
                    {
                        "Common",
                        "UI_Common",
                        "UI_Loading",
                        "UI_FontCjk",
                        "Shared_Shaders",
                        "Default Local Group",
                        "Config",
                    },
                },
                new ModuleDefinition
                {
                    Id = "protocol",
                    DisplayName = "协议",
                    IsFramework = true,
                    Assemblies = new List<string> { "JunoFramework.Protocol" },
                    Requires = new List<string> { CoreModuleId },
                },
                new ModuleDefinition
                {
                    Id = "tables",
                    DisplayName = "配置表",
                    IsFramework = true,
                    Requires = new List<string> { CoreModuleId },
                },
                new ModuleDefinition
                {
                    Id = "dev",
                    DisplayName = "开发者工具",
                    IsFramework = true,
                    Optional = true,
                    Assemblies = new List<string> { "JunoFramework.Dev" },
                    HotAssemblies = new List<string> { "JunoFramework.Dev.Hot" },
                    Requires = new List<string> { CoreModuleId },
                },
                new ModuleDefinition
                {
                    Id = "tests-framework",
                    DisplayName = "框架测试",
                    IsFramework = true,
                    Optional = true,
                    TestOnly = true,
                    Assemblies = new List<string> { "JunoFramework.Tests.Framework" },
                    HotAssemblies = new List<string> { "JunoFramework.Tests.Framework" },
                    Tests = new List<string> { "JunoFramework.Tests.Framework" },
                    // 框架测试的场景/资源（Test 组，含 Test/SampleScene）归框架测试模块持有。
                    // 只听 tests-framework 的产品（offline-windows）也要能跑完整框架冒烟；
                    // game-tests 不再重复声明这个组（online 产品仍通过 tests-framework 得到 Test 组）。
                    OnDemandGroups = new List<string> { AssetConventions.TestGroup },
                    Requires = new List<string> { CoreModuleId, "dev", "protocol" },
                },
            };
        }

        public static List<HotAssemblyDefinition> CreateFrameworkHotOrder()
        {
            return new List<HotAssemblyDefinition>
            {
                new HotAssemblyDefinition("JunoFramework.Game.Hot", false),
                new HotAssemblyDefinition("JunoFramework.Dev.Hot", true),
                new HotAssemblyDefinition("JunoFramework.Tests.Framework", true),
            };
        }
    }
}
