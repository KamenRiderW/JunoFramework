using System;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// PQ1003 的“文件夹 → 期望命名空间”表。
    ///
    /// 默认规则：命名空间 = <c>JunoFramework</c> + 从 <c>Assets/Scripts</c> 往下的文件夹路径
    /// （<c>Game/Audio</c> → <c>JunoFramework.Game.Audio</c>，<c>Gameplay/Growth/Service</c> → <c>JunoFramework.Gameplay.Growth.Service</c>）。
    ///
    /// 例外表按 <c>docs/modules/modularity-and-build.md</c> 第 3 节和仓库根目录 10 个 <c>*.csproj.DotSettings</c>：
    /// 只为归类的子文件夹不贡献命名空间段。前缀按最长匹配（<c>Dev/Hot/</c> 优先于 <c>Dev/</c>），
    /// 每条带原因；原因必填，<c>python -I Tools/Roslyn/build.py verify</c> 会断言前缀/期望命名空间/原因非空、前缀不重复。
    ///
    /// 路径按 D-01 归一化（<see cref="GeneratedCodeRegistry.GetScriptsRelativePath"/>）；生成代码由调用方用
    /// <see cref="GeneratedCodeRegistry.IsGeneratedCode"/> 跳过。本表只放例外；新增归类文件夹要同时改这里、
    /// docs/modules/modularity-and-build.md 和第 3 节说的 DotSettings。
    /// </summary>
    internal static class NamespaceRuleRegistry
    {
        /// <summary>一条例外：文件夹前缀（以 <c>/</c> 结尾）+ 期望命名空间 + 原因。</summary>
        internal sealed class Entry
        {
            internal Entry(string folderPrefix, string expectedNamespace, string reason)
            {
                FolderPrefix = folderPrefix;
                ExpectedNamespace = expectedNamespace;
                Reason = reason;
            }

            public string FolderPrefix { get; }

            public string ExpectedNamespace { get; }

            public string Reason { get; }
        }

        /// <summary>归类文件夹的例外表；按最长前缀匹配，顺序不影响结果。</summary>
        internal static readonly Entry[] Entries =
        {
            new Entry(
                "Editor/",
                "JunoFramework.EditorTools",
                "编辑器工具统一用 JunoFramework.EditorTools（叫 JunoFramework.Editor 会和 Unity 的 UnityEditor.Editor 类撞名）；Editor 下的子文件夹只为归类，不再加命名空间段。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Editor.csproj.DotSettings。"),
            new Entry(
                "Gameplay/Editor/",
                "JunoFramework.Gameplay.EditorTools",
                "游戏层的编辑器代码（Gameplay/Editor/）和编辑器工具同样的原因用 JunoFramework.Gameplay.EditorTools，子文件夹只为归类。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Gameplay.Editor.csproj.DotSettings。"),
            new Entry(
                "Shared/Rules/",
                "JunoFramework.Shared",
                "和服务器共用的规则编同一份源码，命名空间保持 JunoFramework.Shared；Shared/Rules 只为归类。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Shared.csproj.DotSettings。"),
            new Entry(
                "Shared/Protocol/",
                "JunoFramework.Protocol",
                "和服务器共用的协议编同一份源码，命名空间保持 JunoFramework.Protocol；Shared/Protocol 只为归类。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Protocol.csproj.DotSettings。"),
            new Entry(
                "Game/AppUpdate/",
                "JunoFramework.Game",
                "Game/AppUpdate 是随包框架按功能归类的子文件夹，类型在 JunoFramework.Game；否则命名空间会挡住同名类型，也见 JunoFramework.Game.csproj.DotSettings。"),
            new Entry(
                "Game/Contracts/Dev/",
                "JunoFramework.Dev",
                "Game/Contracts/Dev 是 Contracts 程序集里开发动作契约的归类子文件夹（DevAction/DevActionRegistry/DevGroup/IDevActionDialog/IDevActionRegistry）：类型保留 JunoFramework.Dev 命名空间，36 个调用点和可选模块不用改类型；最长前缀匹配优先于默认的 Game/Contracts 路径。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Game.Contracts.csproj.DotSettings。"),
            new Entry(
                "Game/Contracts/Ads/",
                "JunoFramework.Game.Ads",
                "Game/Contracts/Ads 是 Contracts 程序集里 Ads 契约的归类子文件夹（IAdService/AdShowResult/NoAdService/AdsProvider）：契约随包，类型保留 JunoFramework.Game.Ads 命名空间，业务调用点不改类型；最长前缀匹配优先于默认的 Game/Contracts 路径。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Game.Contracts.csproj.DotSettings。"),
            new Entry(
                "Game/Contracts/Login/",
                "JunoFramework.Game.Login",
                "Game/Contracts/Login 是 Contracts 程序集里 Login 契约的归类子文件夹（PlayerInfo/PlayerSession/登录事件/ILoginService/ILoginSdk/IPlayerDataFeed/PlayerDataContext/SdkPendingCredentials/SdkRoleReporting/LoginProvider 等）：契约随包，类型保留 JunoFramework.Game.Login 命名空间，Gameplay/Game.Hot 的调用点不改类型；最长前缀匹配优先于默认的 Game/Contracts 路径。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Game.Contracts.csproj.DotSettings。"),
            new Entry(
                "Game/Contracts/Net/",
                "JunoFramework.Game.Net",
                "Game/Contracts/Net 是 Contracts 程序集里 Net 契约的归类子文件夹（ConnectionEvents、NetProvider）：契约随包，类型保留 JunoFramework.Game.Net 命名空间；IProtocolConnection 在 Contracts 根、命名空间 JunoFramework.Game.Contracts，Game.Hot/Gameplay/Login 的调用点和可选模块不改类型；最长前缀匹配优先于默认的 Game/Contracts 路径。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Game.Contracts.csproj.DotSettings。"),
            new Entry(
                "Game/Contracts/Loading/",
                "JunoFramework.Game.Contracts",
                "Game/Contracts/Loading 是 Contracts 程序集里加载界面契约的归类子文件夹（LoadingInterfaceRegistry、LoadingInterfaceDescriptor、LoadingInterfaceState、LoadingInterfaceSwapPolicy、StartupSceneProvider）：契约随包，类型保留 JunoFramework.Game.Contracts 命名空间，宿主/玩法/启动调用点不改命名空间；最长前缀匹配优先于默认的文件夹路径算法（否则会得到 JunoFramework.Game.Contracts.Loading）。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Game.Contracts.csproj.DotSettings。"),
            new Entry(
                "Game/Camera/",
                "JunoFramework.Game",
                "Game/Camera 只为归类（第三人称相机 rig），类型在 JunoFramework.Game；命名空间 JunoFramework.Game.Camera 会挡住 Unity 的 Camera 类（Game 下其他代码用 Camera 类型）。见 docs/modules/modularity-and-build.md 和 JunoFramework.Game.csproj.DotSettings。"),
            new Entry(
                "Game/Flow/",
                "JunoFramework.Game",
                "Game/Flow 是按用途归类的子文件夹（3a-2 的 SceneFlow），类型在 JunoFramework.Game，和其他随包框架类型共用命名空间。见 JunoFramework.Game.csproj.DotSettings。"),
            new Entry(
                "Game/Loading/",
                "JunoFramework.Game",
                "Game/Loading 是按用途归类的子文件夹，类型在 JunoFramework.Game，和其他随包框架类型共用命名空间。见 JunoFramework.Game.csproj.DotSettings。"),
            new Entry(
                "Game/Screen/",
                "JunoFramework.Game",
                "Game/Screen 只为归类，类型在 JunoFramework.Game；命名空间 JunoFramework.Game.Screen 会挡住 Unity 的 Screen 类。见 docs/modules/modularity-and-build.md 和 JunoFramework.Game.csproj.DotSettings。"),
            new Entry(
                "Game/Time/",
                "JunoFramework.Game",
                "Game/Time 只为归类，类型在 JunoFramework.Game；命名空间 JunoFramework.Game.Time 会挡住 Unity 的 Time 类。见 docs/modules/modularity-and-build.md 和 JunoFramework.Game.csproj.DotSettings。"),
            new Entry(
                "Dev/Hot/",
                "JunoFramework.Dev.Hot",
                "开发包的热更开发者按钮统一在 JunoFramework.Dev.Hot，子文件夹（如 Gameplay/）只为归类；最长前缀匹配优先于 Dev/。见 JunoFramework.Dev.Hot.csproj.DotSettings。"),
            new Entry(
                "Dev/",
                "JunoFramework.Dev",
                "只在 Editor 和开发包编译的开发者功能统一在 JunoFramework.Dev，Actions/Benchmarks/Panel 等子文件夹只为归类。见 JunoFramework.Dev.csproj.DotSettings。"),
            new Entry(
                "Tests/",
                "JunoFramework.Tests",
                "测试按用途分子文件夹（Framework/Gameplay/Runner/Sandbox/Doubles/Benchmarks），类型都在 JunoFramework.Tests。见 docs/modules/modularity-and-build.md 第 3 节和 JunoFramework.Tests.Framework.csproj.DotSettings / JunoFramework.Tests.Gameplay.csproj.DotSettings（旧的 JunoFramework.Tests.csproj.DotSettings 随 3a-0 测试程序集拆分删除）。"),
        };

        /// <summary>
        /// 按文件路径算期望命名空间（路径可以带任意分隔符/绝对路径）；不在 <c>Assets/Scripts</c> 下时返回 null。
        /// </summary>
        internal static string GetExpectedNamespace(string filePath)
        {
            var relativePath = GeneratedCodeRegistry.GetScriptsRelativePath(filePath);
            return relativePath == null ? null : GetExpectedNamespaceForRelativePath(relativePath);
        }

        /// <summary>
        /// 按 <c>Assets/Scripts</c> 之后的相对路径算期望命名空间；相对路径为空时返回 null。
        /// 例外表按最长前缀匹配，其余按“JunoFramework + 文件夹路径”。
        /// </summary>
        internal static string GetExpectedNamespaceForRelativePath(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
            {
                return null;
            }

            var normalized = relativePath.Replace('\\', '/');
            var lastSlash = normalized.LastIndexOf('/');
            var folder = lastSlash < 0 ? string.Empty : normalized.Substring(0, lastSlash + 1);

            Entry best = null;
            foreach (var entry in Entries)
            {
                if (folder.StartsWith(entry.FolderPrefix, GeneratedCodeRegistry.PathComparison) &&
                    (best == null || entry.FolderPrefix.Length > best.FolderPrefix.Length))
                {
                    best = entry;
                }
            }

            if (best != null)
            {
                return best.ExpectedNamespace;
            }

            var trimmed = folder.TrimEnd('/');
            return trimmed.Length == 0 ? "JunoFramework" : "JunoFramework." + trimmed.Replace('/', '.');
        }
    }
}
