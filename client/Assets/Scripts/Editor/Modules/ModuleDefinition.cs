using System.Collections.Generic;

namespace JunoFramework.EditorTools
{
    /// <summary>模块定义：一个可开关的功能单元，带程序集、分组、测试程序集和原生插件清单。</summary>
    public sealed class ModuleDefinition
    {
        public string Id;
        public string DisplayName = "";
        public List<string> Assemblies = new List<string>();
        public List<string> HotAssemblies = new List<string>();
        public List<string> ResidentGroups = new List<string>();
        public List<string> OnDemandGroups = new List<string>();
        public List<string> Tests = new List<string>();
        /// <summary>这个模块提供哪些测试能力（A10：能力→模块映射属于游戏 JSON，框架源码不写游戏模块名）。</summary>
        public List<string> ProvidesCapabilities = new List<string>();
        public List<NativePluginDefinition> NativePlugins = new List<NativePluginDefinition>();
        public List<string> Requires = new List<string>();
        public List<string> Conflicts = new List<string>();
        public List<string> Platforms = new List<string>();
        public bool Optional;
        public bool TestOnly;
        public bool L3Strip;
        public bool IsCore;
        public bool IsFramework;

        public string Source => IsFramework ? "framework" : "game";

        public ModuleDefinition Clone()
        {
            var copy = new ModuleDefinition
            {
                Id = Id,
                DisplayName = DisplayName,
                Optional = Optional,
                TestOnly = TestOnly,
                L3Strip = L3Strip,
                IsCore = IsCore,
                IsFramework = IsFramework,
            };
            copy.Assemblies.AddRange(Assemblies);
            copy.HotAssemblies.AddRange(HotAssemblies);
            copy.ResidentGroups.AddRange(ResidentGroups);
            copy.OnDemandGroups.AddRange(OnDemandGroups);
            copy.Tests.AddRange(Tests);
            copy.ProvidesCapabilities.AddRange(ProvidesCapabilities);
            foreach (var plugin in NativePlugins) copy.NativePlugins.Add(plugin.Clone());
            copy.Requires.AddRange(Requires);
            copy.Conflicts.AddRange(Conflicts);
            copy.Platforms.AddRange(Platforms);
            return copy;
        }
    }

    /// <summary>模块声明的原生插件：资源路径、适用平台和所属模块。</summary>
    public sealed class NativePluginDefinition
    {
        public string Path;
        public List<string> Platforms = new List<string>();
        public string Owner;

        public NativePluginDefinition Clone() =>
            new NativePluginDefinition { Path = Path, Owner = Owner, Platforms = new List<string>(Platforms) };
    }

    /// <summary>热更程序集顺序里的一项：程序集名和是否只在开发包里。</summary>
    public sealed class HotAssemblyDefinition
    {
        public string Name;
        public bool DevOnly;

        public HotAssemblyDefinition(string name, bool devOnly)
        {
            Name = name;
            DevOnly = devOnly;
        }
    }
}
