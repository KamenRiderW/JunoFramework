using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using JunoFramework.Core.Assets.Editor;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 工具清单：JunoFramework 菜单下每个工具的菜单路径、说明和执行前的确认都只在这里定义。
    /// JunoFramework 菜单下每个工具的菜单路径、说明、分类、会改什么、怎么撤销、
    /// 执行方法都只在这里定义，菜单和工具面板（ToolWindow）都从这里取。
    /// - 执行前确认：只读、本机状态以外的工具先弹确认框（做什么、会改 / 覆盖哪些文件和目录、能不能撤销和怎么撤销、大概多久；
    ///   会改的文件本来就有没提交的改动时单独提醒）；这次难以挽回的（Hazard）确认两次，第二次默认按钮是"取消"。
    ///   不能执行的（Blocker，比如平台不对）只提示、不执行。
    /// - 执行放到下一次编辑器 update 里：不在菜单、面板的界面事件里跑长时间的操作（出包在 OnGUI 里跑会弄乱界面布局）。
    /// - 编辑器自动化（batch mode 等非交互调用）：确认框是模态的，会挡住自动化，所以用 Run(id, confirm: false)；batch mode 下也不弹框。
    ///   自动化调用请直接走 Run(id, confirm: false)，不要模拟点击菜单。
    /// - 工具的说明只写在这里：工具面板显示它，工具一览 TestOutput/tool-list.md 由它生成（ToolListExport）；
    ///  "用在哪个流程的哪一步"不在这里写，从流程文档读（ToolFlows）。说明按手册的写法写给人看
    ///  先说它做什么，什么时候用、点之前、做完会看到什么、会被拦下分开写。
    /// 新加工具：在 CreateTools 里加一项、在下面加一个 [MenuItem]，写进流程文档（或者写 When）。
    /// </summary>
    public static class JunoFrameworkTools
    {
        public enum Kind
        {
            /// <summary>不改任何东西。直接执行。</summary>
            ReadOnly,
            /// <summary>只影响本机的状态（资源服务器、游戏服务器、编辑器开关），随时能改回来。直接执行。</summary>
            LocalState,
            /// <summary>耗时（切平台要重新编译）。确认。</summary>
            Slow,
            /// <summary>改项目里进 git 的文件，能用 git 还原。确认，并提醒已有的未提交改动。</summary>
            ModifiesProject,
            /// <summary>覆盖不进 git 的构建产物（安装包、远程内容），能重新出；安装包的上一版留在 Backups/。确认。</summary>
            OverwritesOutput,
            /// <summary>难以挽回（正式发布的内容和存档）。确认两次。</summary>
            Irreversible,
        }

        public sealed class Tool
        {
            public string Id;
            public string Menu;

            /// <summary>出包菜单显式绑定的产品 id（JunoFrameworkModules.json 的 products）；非出包工具为 null。</summary>
            public string ProductId;
            public string Group;
            public string Description;
            public Kind Kind;
            public string Duration;
            public string Changes;
            public string Undo;

            /// <summary>什么时候用。写进了流程文档的工具可以不写（"用在"从流程来）。</summary>
            public string When;

            /// <summary>点之前要满足什么。</summary>
            public string Before;

            /// <summary>做完会看到什么（怎么算成功、产物在哪）。</summary>
            public string Result;

            /// <summary>什么情况会被拦下、拦下了怎么办。</summary>
            public string Stops;

            /// <summary>细讲它的手册页（文档里的文件名）；那一页还没写时工具一览里不显示。</summary>
            public string Doc;

            /// <summary>这些路径（文件或文件夹）本来就有没提交的改动时，确认框里提醒。</summary>
            public string[] GitPaths;

            public Action Action;

            /// <summary>返回非 null：现在不能执行（比如平台不对），只提示这句话。</summary>
            public Func<string> Blocker;

            /// <summary>返回非 null：这次难以挽回，确认两次（比如 active profile 是 Production）。</summary>
            public Func<string> Hazard;

            /// <summary>确认框里的动态信息（当前平台、profile 等）。</summary>
            public Func<string> Details;

            /// <summary>开关类（Play 时从 Boot 开始）：当前是否打开。菜单的勾选在它自己的类里。</summary>
            public Func<bool> IsOn;

            /// <summary>标题和菜单最后一段不一样时用（比如"切换平台/Windows"的标题是"切换平台到 Windows"）。</summary>
            public string TitleOverride;

            public string Title => TitleOverride ?? Menu.Substring(Menu.LastIndexOf('/') + 1);

            public bool NeedsConfirm => Kind == Kind.Slow || Kind == Kind.ModifiesProject || Kind == Kind.OverwritesOutput || Kind == Kind.Irreversible;
        }

        public static string KindLabel(Kind kind)
        {
            switch (kind)
            {
                case Kind.ReadOnly: return "只读";
                case Kind.LocalState: return "本机状态";
                case Kind.Slow: return "耗时";
                case Kind.ModifiesProject: return "改项目文件";
                case Kind.OverwritesOutput: return "覆盖产物";
                case Kind.Irreversible: return "难以挽回";
                default: return kind.ToString();
            }
        }

        // ---- 菜单路径（菜单、工具面板、各工具的日志和报错都引用这里） ----

        public const string Root = "JunoFramework/";
        public const string MenuPanel = Root + "工具面板";

        public const string MenuBuildWindowsDev = Root + "出包/Windows 开发包";
        public const string MenuBuildWindowsDevOffline = Root + "出包/Windows 离线开发包";
        public const string MenuBuildAndroidDev = Root + "出包/安卓开发包";
        public const string MenuBuildWebGLDev = Root + "出包/WebGL 开发包";
        public const string MenuBuildWindowsLocal = Root + "出包/Windows 本地测试正式包";
        public const string MenuBuildWindowsLocalOffline = Root + "出包/Windows 离线本地测试正式包";
        public const string MenuBuildAndroidLocal = Root + "出包/安卓本地测试正式包";
        public const string MenuBuildWebGLLocal = Root + "出包/WebGL 本地测试正式包";
        public const string MenuBuildWindowsRelease = Root + "出包/Windows 正式包";
        public const string MenuBuildAndroidRelease = Root + "出包/安卓正式包";
        public const string MenuBuildWebGLRelease = Root + "出包/WebGL 正式包";
        public const string MenuSwitchWindows = Root + "出包/切换平台/Windows";
        public const string MenuSwitchAndroid = Root + "出包/切换平台/安卓";
        public const string MenuSwitchWebGL = Root + "出包/切换平台/WebGL";
        public const string MenuApplyOrientation = Root + "出包/屏幕方向套用到 Player Settings";

        public const string MenuContentFullBuild = Root + "远程内容/完整构建（当前平台）";
        public const string MenuContentUpdate = Root + "远程内容/热更构建（当前平台）";
        public const string MenuApplyRemoteSettings = Root + "远程内容/分组套用本地远程模板";
        public const string MenuAppUpdate = Root + "远程内容/版本要求…";

        public const string MenuServerStartDev = Root + "测包/启动资源服务器（开发包内容）";
        public const string MenuServerStartRelease = Root + "测包/启动资源服务器（本地测试正式包内容）";
        public const string MenuServerStop = Root + "测包/停止资源服务器";
        public const string MenuServerStatus = Root + "测包/资源服务器状态";
        public const string MenuPlayFromBoot = Root + "测包/Play 时从 Boot 场景开始";

        public const string MenuConvertProtocol = Root + "服务器/转换协议";
        public const string MenuGameServerStart = Root + "服务器/启动游戏服务器";
        public const string MenuGameServerStop = Root + "服务器/停止游戏服务器";
        public const string MenuGameServerStatus = Root + "服务器/游戏服务器状态";
        public const string MenuGameServerAutoStart = Root + "服务器/进 Play 时自动启动游戏服务器";

        public const string MenuCheckRelease = Root + "检查/正式包内容检查（先整理图集）";
        public const string MenuCheckCode = Root + "检查/代码规矩";
        public const string MenuCheckDuplicates = Root + "检查/重复打包";
        public const string MenuCheckUiAssets = Root + "检查/界面资源规矩";
        public const string MenuCheckUiText = Root + "检查/界面文字规矩";
        public const string MenuCheckKeys = Root + "检查/Key 和分组校验";
        public const string MenuCheckUiLayout = Root + "检查/界面适配规矩";
        public const string MenuUiLayoutSheets = Root + "检查/界面适配截图";
        public const string MenuCheckAudio = Root + "检查/声音规矩";
        public const string MenuCheck3DAssets = Root + "检查/3D 资源规矩";
        public const string MenuCheckTables = Root + "检查/表格规矩";
        public const string MenuCheckProtocol = Root + "检查/协议规矩";
        public const string MenuCheckAndroidSdk = Root + "检查/SDK 的 Java 代码";
        public const string MenuCheckInput = Root + "检查/输入规矩";
        public const string MenuCheckQuality = Root + "检查/画质规矩";
        public const string MenuCheckDependencies = Root + "检查/依赖报告（组级近似）";
        public const string MenuCheckDependenciesAll = Root + "检查/依赖报告（--all 全部）";
        public const string MenuCheckDependenciesBuild = Root + "检查/依赖报告（构建产物）";
        public const string MenuCheckResourceMatrix = Root + "检查/资源完备矩阵";
        public const string MenuCheckResourceMatrixFull = Root + "检查/资源完备矩阵（full）";
        public const string MenuCheckResourcePaths = Root + "检查/稳定资源路径清单";

        public const string MenuOrganizeAtlases = Root + "资源/整理图集清单";
        public const string MenuRestoreAtlasOvershoot = Root + "资源/恢复图集整理越界改动";
        public const string MenuPreviewAtlases = Root + "资源/预览图集整理（只看不改）";
        public const string MenuCollectChars = Root + "资源/收集界面用到的字";
        public const string MenuClearFontData = Root + "资源/清掉字体里 Editor 生成的字形";
        public const string MenuGenerateKeys = Root + "资源/重新生成 Key 常量";
        public const string MenuGenerateResourcePaths = Root + "资源/生成稳定资源路径清单";
        public const string MenuOrganizeScreenFit = Root + "资源/整理屏幕适配设置";
        public const string MenuOrganizeAudio = Root + "资源/整理声音导入设置";
        public const string MenuOrganizeButtonSounds = Root + "资源/整理按钮音效";
        public const string MenuConvertTables = Root + "资源/转换表格";
        public const string MenuLoadedAssets = AssetDebugWindow.MenuPath;

        public const string MenuTestCodeRules = Root + "自检工具/正反例：代码规矩";
        public const string MenuTestSceneCamera = Root + "自检工具/正反例：场景相机";
        public const string MenuTestUiAssets = Root + "自检工具/正反例：界面资源规矩";
        public const string MenuTestAtlasOrganizer = Root + "自检工具/正反例：图集整理";
        public const string MenuTestUiText = Root + "自检工具/正反例：界面文字规矩";
        public const string MenuTestDistribution = Root + "自检工具/正反例：分发方式";
        public const string MenuTestPatch = Root + "自检工具/正反例：补丁热更";
        public const string MenuTestPatchManifest = Root + "自检工具/正反例：补丁清单";
        public const string MenuTestUiLayout = Root + "自检工具/正反例：界面适配规矩";
        public const string MenuTestAudio = Root + "自检工具/正反例：声音规矩";
        public const string MenuTest3DAssets = Root + "自检工具/正反例：3D 资源规矩";
        public const string MenuTestLayerPhysics = Root + "自检工具/正反例：层和物理映射";
        public const string MenuTestTables = Root + "自检工具/正反例：表格规矩";
        public const string MenuTestProtocol = Root + "自检工具/正反例：协议规矩";
        public const string MenuTestInput = Root + "自检工具/正反例：输入规矩";
        public const string MenuTestQuality = Root + "自检工具/正反例：画质规矩";
        public const string MenuTestUiBuilder = Root + "自检工具/正反例：按布局描述生成界面";
        public const string MenuTestUiCompare = Root + "自检工具/正反例：对图";
        public const string MenuTestToolList = Root + "自检工具/检查：工具清单和菜单一致";
        public const string MenuTestBuildCheckTable = Root + "自检工具/检查：出包检查表";
        public const string MenuTestModuleResolver = Root + "自检工具/检查：模块解析";
        public const string MenuTestBuildIntegration = Root + "自检工具/检查：构建接入";
        public const string MenuTestBoundaryConsumer = Root + "自检工具/检查：边界消费者";
        public const string MenuTestFacadeScope = Root + "自检工具/检查：Facade 产品 scope";
        public const string MenuTestBuildRestore = Root + "自检工具/检查：构建恢复";
        public const string MenuTestCapabilityConsistency = Root + "自检工具/检查：测试能力映射";
        public const string MenuTestRunWithOptionsState = Root + "自检工具/检查：RunWithOptions 状态";
        public const string MenuTestResourceMatrix = Root + "自检工具/正反例：资源完备矩阵";
        public const string MenuTestResourceMatrixFull = Root + "自检工具/正反例：资源完备矩阵（full）";
        public const string MenuTestResourcePaths = Root + "自检工具/正反例：稳定资源路径清单";
        public const string MenuTestEvidenceOverrides = Root + "自检工具/检查：证据输出覆盖";
        public const string MenuCreateLargeAsset = Root + "自检工具/创建大下载测试资源（60 MB）";
        public const string MenuRemoveLargeAsset = Root + "自检工具/删除大下载测试资源";
        public const string MenuCreateAudioBench = Root + "自检工具/创建声音测量资源";
        public const string MenuRemoveAudioBench = Root + "自检工具/删除声音测量资源";

        // ---- 工具清单 ----

        static List<Tool> _all;

        public static IReadOnlyList<Tool> All => _all ?? (_all = CreateTools());

        public static Tool Get(string id) => All.FirstOrDefault(t => t.Id == id)
                                             ?? throw new ArgumentException($"没有这个工具：{id}");

        static readonly string[] OrganizerPaths = { "Assets/Textures/UI", "Assets/AddressableAssetsData/AssetGroups" };

        static List<Tool> CreateTools()
        {
            var tools = new List<Tool>();

            void Build(string id, string menu, string productId, BuildTarget target, bool development, bool localTest, string duration, bool offline = false)
            {
                string type = development ? (offline ? "DevelopmentOffline" : "Development")
                    : localTest ? (offline ? "ReleaseLocalOffline" : "ReleaseLocal")
                    : (offline ? "ReleaseOffline" : "Release");
                string platform = PlatformName(target);
                string sp = IsLatin(platform) ? " " : "";
                string output = $"Builds/{target}/{type}/";
                string content = development ? $"ServerData/{target}/" : $"ServerData/Production/{target}/";
                string kindName = development ? (offline ? "离线开发包" : "开发包")
                    : localTest ? (offline ? "离线正式包（本地测试）" : "正式包（本地测试）")
                    : (offline ? "离线正式包" : "正式包");
                string offlineText = offline
                    ? "离线包：用 JUNOFRAMEWORK_OFFLINE 编译（不写进 Player Settings），不连服务器、不热更、不查远程内容，启动直接进 Boot.unity 里配的离线首场景（打靶）。"
                    : "";
                bool il2cpp = target != BuildTarget.StandaloneWindows64;
                tools.Add(new Tool
                {
                    Id = id,
                    Menu = menu,
                    ProductId = productId,
                    Group = "出包",
                    Kind = development || localTest ? Kind.OverwritesOutput : Kind.Irreversible,
                    Duration = duration,
                    Description = offlineText + (development
                        ? offline
                            ? $"出一个{sp}{platform}{sp}开发包：给自己测的安装包，带开发者面板（右上角 DEV）和冒烟测试；远程内容仍会完整构建到 ServerData，但离线包启动不连服务器、不热更。"
                            : $"出一个{sp}{platform}{sp}开发包：给自己测的安装包，带开发者面板（右上角 DEV）和冒烟测试，连你电脑上的资源服务器和游戏服务器。会顺带把远程内容完整构建一遍。"
                        : localTest
                            ? offline
                                ? $"出一个{sp}{platform}{sp}本地测试正式包：正式包的样子（没有开发者面板，日志只有警告和错误）；内容按 Production 构建到 ServerData，启动不查远程内容，只能自己测、不能发布。"
                                : $"出一个{sp}{platform}{sp}本地测试正式包：正式包的样子（没有开发者面板，日志只有警告和错误），但内容地址指向你的电脑，只能自己测、不能发布。"
                            : $"出{sp}{platform}{sp}正式包，给玩家的。现在会被拦下：正式的 CDN 地址还是占位的。"),
                    Before = $"编辑器的当前平台是{sp}{platform}（工具面板顶部看；不是的话先点「切换平台到{sp}{platform}」）；退出 Play、场景都保存了；改了表格、文字的先点「转换表格」。" +
                             (il2cpp ? "这台电脑装过一次 HybridCLR（菜单 HybridCLR/Installer...）。" : ""),
                    Result = (localTest
                                 ? $"Console 里「[Build] 出{kindName}完成：…」写着包多大，后面一条「[Build] 本地测试正式包：已还原…」：出包时为了指向你的电脑临时改的几处正式设置，出完自己改回去，不在项目里留改动。"
                                 : $"Console 最后一条「[Build] 出{kindName}完成：…」，写着包多大。") +
                             $"安装包在 {output}，远程内容在 {content}。" +
                             (!development && !localTest ? $"存档在 ContentState/{target}/Production/<分发方式>/<版本号>/，要提交进 git（以后热更的依据）。" : ""),
                    Stops = $"检查没通过时中止：Console 里红字「[Build] 出{kindName}中止：原因」，照原因改完再点。" +
                            (!development && !localTest ? "正式的 CDN 地址、游戏服务器地址（要 wss://）、安卓的账号 SDK 服务器地址（要 https://）还是占位或本机时一定会被拦下。" : ""),
                    Doc = "docs/modules/modularity-and-build.md",
                    When = offline ? "要做不联网、不热更的离线包时用（验证离线入口、最高分与离线构建）；平时出包用上面的联网开发包/正式包。" : null,
                    Changes = $"安装包 {output}（上一版先挪到 Backups/{output}）；远程内容 {content}" +
                              (development ? "" : $"（先备份到 Backups/{content}）") +
                              (!development && !localTest ? $"；存档 ContentState/{target}/Production/<分发方式>/<版本号>/（先备份）" : "") +
                              "；构建前会自动整理图集（可能改动图集、分组文件、碎图设置，这些改动要一起提交）",
                    Undo = development
                        ? $"上一版安装包在 Backups/{output}；开发用的远程内容随时能重建；图集的改动用 git 还原"
                        : $"上一版安装包和 Production 内容在 Backups/ 下；图集的改动用 git 还原",
                    GitPaths = OrganizerPaths,
                    Blocker = () => PlatformBlocker(target),
                    Hazard = development || localTest ? null : () =>
                        "正式包会覆盖 Production 的远程内容和内容状态存档（这个版本已经发布的话，之后的热更依据就变了）。上一版会先备份到 Backups/，但已经上传到 CDN 的内容不会跟着变。",
                    Details = () =>
                        $"当前平台：{PlatformName(EditorUserBuildSettings.activeBuildTarget)}；版本号：{PlayerSettings.bundleVersion}；" +
                        $"产品：{productId}",
                    // 出包菜单显式绑定产品 id，直接走产品构建；没有平台级默认映射。
                    Action = () => ProductBuildRunner.BuildFromMenu(productId, target, development, localTest),
                });
            }

            Build("build.windows.dev", MenuBuildWindowsDev, "online-windows", BuildTarget.StandaloneWindows64, true, false, "10 秒到 1 分钟（第一次几分钟）");
            Build("build.windows.dev.offline", MenuBuildWindowsDevOffline, "offline-windows", BuildTarget.StandaloneWindows64, true, false,
                "10 秒到 1 分钟（第一次几分钟）", offline: true);
            Build("build.android.dev", MenuBuildAndroidDev, "online-android", BuildTarget.Android, true, false, "1 到 3 分钟");
            Build("build.webgl.dev", MenuBuildWebGLDev, "online-webgl", BuildTarget.WebGL, true, false, "2 到 4 分钟（第一次更久）");
            Build("build.windows.local", MenuBuildWindowsLocal, "online-windows", BuildTarget.StandaloneWindows64, false, true, "10 秒到 1 分钟（第一次几分钟）");
            Build("build.windows.local.offline", MenuBuildWindowsLocalOffline, "offline-windows", BuildTarget.StandaloneWindows64, false, true,
                "10 秒到 1 分钟（第一次几分钟）", offline: true);
            Build("build.android.local", MenuBuildAndroidLocal, "online-android", BuildTarget.Android, false, true, "1 到 3 分钟");
            Build("build.webgl.local", MenuBuildWebGLLocal, "online-webgl", BuildTarget.WebGL, false, true, "1 到几分钟");
            Build("build.windows.release", MenuBuildWindowsRelease, "online-windows", BuildTarget.StandaloneWindows64, false, false, "10 秒到 1 分钟");
            Build("build.android.release", MenuBuildAndroidRelease, "online-android", BuildTarget.Android, false, false, "1 到 3 分钟");
            Build("build.webgl.release", MenuBuildWebGLRelease, "online-webgl", BuildTarget.WebGL, false, false, "1 到几分钟");

            void Switch(string id, string menu, BuildTarget target)
            {
                tools.Add(new Tool
                {
                    Id = id,
                    Menu = menu,
                    TitleOverride = $"切换平台到{(IsLatin(PlatformName(target)) ? " " : "")}{PlatformName(target)}",
                    Group = "出包",
                    Kind = Kind.Slow,
                    Duration = "几秒（各平台的资源都有缓存；第一次切到某个平台要几分钟）",
                    Description = $"把编辑器的当前平台切到{(IsLatin(PlatformName(target)) ? " " : "")}{PlatformName(target)}。出这个平台的包、做这个平台的构建之前都要先切：出包不会自动切平台。",
                    Result = $"编辑器右下角的转圈（导入、编译）停下来以后，工具面板顶部的当前平台变成{(IsLatin(PlatformName(target)) ? " " : "")}{PlatformName(target)}。等转圈停了再出包。",
                    Changes = "编辑器的当前平台（Library 里，不进 git）；会重新编译脚本",
                    Undo = "再切回原来的平台",
                    Blocker = () => EditorUserBuildSettings.activeBuildTarget == target ? $"当前平台已经是 {PlatformName(target)}。" : null,
                    Details = () => $"当前平台：{PlatformName(EditorUserBuildSettings.activeBuildTarget)}",
                    Action = () => PlayerBuild.Switch(target),
                });
            }

            Switch("switch.windows", MenuSwitchWindows, BuildTarget.StandaloneWindows64);
            Switch("switch.android", MenuSwitchAndroid, BuildTarget.Android);
            Switch("switch.webgl", MenuSwitchWebGL, BuildTarget.WebGL);

            tools.Add(new Tool
            {
                Id = "screen.orientation",
                Menu = MenuApplyOrientation,
                Group = "出包",
                Kind = Kind.ModifiesProject,
                Duration = "立刻",
                Description = "按屏幕模式（横屏或竖屏，在 Assets/Data/System/SystemSettings.asset 里设）改 Player Settings 里允许的屏幕方向。",
                When = "只在换了屏幕模式以后用一次，先点「整理屏幕适配设置」再点它。不做的话，出包前的检查会拦下并提醒。",
                Result = "Player Settings 的方向改好：横屏模式只允许两个横向；竖屏模式允许竖屏和两个横向（平板、电脑上锁成横的）；不允许倒过来的竖屏；Windows 包的窗口不能拖动改大小。",
                Changes = "ProjectSettings/ProjectSettings.asset",
                Undo = "用 git 还原",
                GitPaths = new[] { "ProjectSettings/ProjectSettings.asset" },
                Details = () => $"屏幕模式：{ScreenFitSetup.ProjectMode}",
                Action = ScreenFitSetup.ApplyOrientationMenu,
            });

            tools.Add(new Tool
            {
                Id = "content.full",
                Menu = MenuContentFullBuild,
                Group = "远程内容",
                Kind = Kind.OverwritesOutput,
                Duration = "Windows 十几秒；安卓、WebGL 要先生成热更代码，1 到 4 分钟",
                Description = "从头打包所有 Addressables 内容（不出安装包），存下这一版的存档。出包时会自动做，一般不用单独点。",
                When = "想在 Unity 里用真的资源包测之前（Addressables Groups 窗口的 Play Mode Script 选 Use Existing Build；平时用的 Use Asset Database 直接读工程里的文件，不用构建）。" +
                       "注意：它会换掉开发用的存档（热更的\"上一版\"），出包以后单独点过它，要重新出包、重新装上，热更才对得上装着的包。",
                Before = "工具面板顶部的当前平台、active profile 是你要的；退出 Play、场景都保存了。",
                Result = "Console 里「[Build] 完整构建完成（…）」。远程内容在 ServerData/<平台>/（Production 时在 ServerData/Production/<平台>/）；" +
                         "进包的内容在 Library/ 里，下次出包时带进去；存档在 ContentState/<平台>/<profile>/<分发方式>/<版本号>/。",
                Stops = "构建前的检查没通过时中止，Console 里红字写着原因。active profile 是 Production、这个版本已经有存档时会再问一次要不要覆盖：已经发布过的版本不要覆盖，否则以后的热更就对不上玩家手里的版本。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Changes = "远程内容 ServerData/<平台>/（Production 时是 ServerData/Production/<平台>/，先备份到 Backups/）；存档 ContentState/<平台>/<profile>/<分发方式>/<版本号>/；构建前会自动整理图集",
                Undo = "开发用的内容随时能重建；Production 的上一版在 Backups/ 下；图集的改动用 git 还原",
                GitPaths = OrganizerPaths,
                Hazard = ProductionHazard,
                Details = ProfileDetails,
                Action = AddressablesBuild.FullBuildMenu,
            });
            tools.Add(new Tool
            {
                Id = "content.update",
                Menu = MenuContentUpdate,
                Group = "远程内容",
                Kind = Kind.OverwritesOutput,
                Duration = "半分钟左右（含构建前检查）",
                Description = "把改过的资源打成更新包：和存档里的上一版比，只打包变了的部分。已经装了游戏的人下次启动只下载这些，不用重装。",
                Before = "同一个平台、profile、分发方式、版本号做过一次完整构建（出包时会自动做），热更构建拿那次的存档当上一版；工具面板顶部的当前平台、active profile 是你要热更的。",
                Result = "Console 里「[Build] 热更构建完成（…）」，列出每个进更新包的资源、为什么进、多大；超过安装包内容的 30% 时醒目提醒（这时发新版本通常更合适）。" +
                         "新的资源目录（catalog）和新的包在 ServerData/<平台>/；安装包里的资源变了的，打成补丁包 Patch_<原分组名>。",
                Stops = "改了热更换不了的东西会中止并写明原因，要出新安装包：Boot 场景；随包代码（Windows 上任何代码都算，只改注释、空行不算）；协议；表格的结构（加列、改类型：只在 Windows 上拦，因为 Windows 的读表代码装在包里；安卓、WebGL 上读表代码跟着热更，结构改了也能热更）。" +
                        "找不到存档（没做过完整构建、换了分发方式或版本号）也会中止。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Changes = "ServerData/<平台>/ 里的资源目录（catalog）和新的包（Production 时是 ServerData/Production/<平台>/，先备份到 Backups/）；构建前会自动整理图集",
                Undo = "开发用的内容随时能重建；Production 的上一版在 Backups/ 下",
                GitPaths = OrganizerPaths,
                Hazard = ProductionHazard,
                Details = ProfileDetails,
                Action = AddressablesBuild.ContentUpdateMenu,
            });
            tools.Add(new Tool
            {
                Id = "content.apply-remote",
                Menu = MenuApplyRemoteSettings,
                Group = "远程内容",
                Kind = Kind.ModifiesProject,
                Duration = "一两秒",
                Description = "按分组表给每个 Addressables 分组套上对的模板（进安装包的套本地模板、放服务器的套远程模板），再把远程资源目录、profile 的下载地址、Hosting Service 设好。已经对的不动，可以重复点。",
                When = "新建了 Addressables 分组以后；构建中途崩溃、分组设置没还原时（工作区里 Assets/AddressableAssetsData/AssetGroups/Schemas/ 下的文件变了）。",
                Result = "Console 里写着改了什么；Assets/AddressableAssetsData/ 下的文件改成规定的样子，用 git 看差别。",
                Changes = "Assets/AddressableAssetsData/ 下的分组、模板、设置文件",
                Undo = "用 git 还原",
                GitPaths = new[] { "Assets/AddressableAssetsData" },
                Action = RemoteContentSetup.Apply,
            });

            tools.Add(new Tool
            {
                Id = "server.start.dev",
                Menu = MenuServerStartDev,
                Group = "测包",
                Kind = Kind.LocalState,
                Duration = "一两秒",
                Description = "把你的电脑开成资源服务器，提供当前平台开发包的远程内容（ServerData/<平台>/）。开发包启动时从这里检查更新、下载内容。",
                When = "出完开发包、装上测之前；发了热更、要看效果时；在 Unity 里用真的资源包测时（Addressables Groups 窗口的 Play Mode Script 选 Use Existing Build）。" +
                       "换了平台、重启了 Unity、后插上安卓手机，都要再点一次（开着时再点会先停再开）。",
                Before = "当前平台出过开发包（Windows、安卓做过完整构建也行；WebGL 一定要出过开发包，游戏的网页也由它提供）。" +
                         "安卓：先用 USB 连上手机、打开 USB 调试。WebGL：电脑上装了 Python 3。",
                Result = "Console 里「[LocalServer] 已启动：…」，下面写着「catalog 和本地一致」就对了：服务器上的内容和你这次构建出来的是同一份。" +
                         "地址是 http://127.0.0.1:59338/（WebGL 的游戏网页也是这个地址），工具面板顶部显示资源服务器开着。" +
                         "安卓会顺带把手机的端口转到电脑上（adb reverse），写着是哪台手机；没连手机时提示连上以后再点一次。",
                Stops = "启动不了时是红字「[LocalServer] 启动中止：原因」：内容不存在（先出包）；端口 59338 被别的程序占着（关掉它，常见的是在命令行里手动开的 serve_webgl.py）；找不到 Python（WebGL 要装 Python 3）。" +
                        "启动了、但红字写着 catalog「不一致」或「取不到」：服务器提供的不是这次出包的内容，或者没起来，照红字的提示处理。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Action = () => LocalServer.Start(false),
            });
            tools.Add(new Tool
            {
                Id = "server.start.release",
                Menu = MenuServerStartRelease,
                Group = "测包",
                Kind = Kind.LocalState,
                Duration = "一两秒",
                Description = "同上，提供本地测试正式包的远程内容（ServerData/Production/<平台>/）。测本地测试正式包时开这一个，不要开「开发包内容」那个。",
                When = "出完本地测试正式包、装上测之前。换了平台、重启了 Unity、后插上安卓手机，都要再点一次。",
                Before = "当前平台出过本地测试正式包。安卓：先用 USB 连上手机。WebGL：电脑上装了 Python 3。",
                Result = "Console 里「[LocalServer] 已启动：…，本地测试正式包的内容…」，下面写着「catalog 和本地一致」就对了。地址同样是 http://127.0.0.1:59338/。",
                Stops = "和「启动资源服务器（开发包内容）」一样：红字「[LocalServer] 启动中止：原因」，常见的是还没出过本地测试正式包、端口被占、找不到 Python，照原因处理完再点。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Action = () => LocalServer.Start(true),
            });
            tools.Add(new Tool
            {
                Id = "server.stop",
                Menu = MenuServerStop,
                Group = "测包",
                Kind = Kind.LocalState,
                Duration = "一两秒",
                Description = "停掉资源服务器，并把开它时临时改的东西改回去：去掉手机的端口转发，还原 Hosting Service 的设置，不在项目文件里留改动。",
                When = "测完包时。提交前在 git 里看到 Assets/AddressableAssetsData/AddressableAssetSettings.asset 里 Hosting Service 的目录或「在运行」那一处变了，也先点一次它再看。Unity 退出时会自动停。",
                Result = "Console 里「[LocalServer] 已停止：…」写着停了什么、还原了什么；本来就没开时是「[LocalServer] 没有在运行的资源服务器。」。工具面板顶部显示没在运行。端口还被别的程序占着时会提醒你手动关掉。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Action = () => LocalServer.Stop(quiet: false),
            });
            tools.Add(new Tool
            {
                Id = "server.status",
                Menu = MenuServerStatus,
                Group = "测包",
                Kind = Kind.ReadOnly,
                Duration = "一两秒",
                Description = "看资源服务器开没开、提供的是哪个平台哪种包的内容，再拿服务器上的资源目录和你电脑上的比一次。",
                When = "游戏里一直下载失败、出现「Network error」，或者发了热更没看到变化时，先用它确认服务器开着、内容对得上。",
                Result = "Console 里一条「[LocalServer] 状态：…」：当前平台、Hosting Service 开没开和它的目录、什么时候启动的、内容目录、手机的端口转发；最后一行是比对结果，「catalog 和本地一致」才对。平台已经切走时会提醒你重新启动。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Action = LocalServer.StatusMenu,
            });
            tools.Add(new Tool
            {
                Id = "play-from-boot",
                Menu = MenuPlayFromBoot,
                Group = "测包",
                Kind = Kind.LocalState,
                Duration = "立刻",
                Description = "开关（默认开）：开着时，不管 Unity 里打开的是哪个场景，按 Play 都从 Boot 场景开始，和真机一样先走一遍启动流程。",
                When = "一般一直开着：资源、界面、声音这些框架的服务都在启动流程里准备好，不从 Boot 开始的话它们没准备好，多数场景跑不起来。只在要直接 Play 某个不依赖启动流程的场景时才关。",
                Result = "菜单里这一项打勾或去掉勾，工具面板上的开关跟着变。只记在这台电脑的 Unity 里，不改项目文件。",
                Doc = "docs/modules/startup-and-scenes.md",
                IsOn = () => PlayFromBoot.Enabled,
                Action = PlayFromBoot.Toggle,
            });

            tools.Add(new Tool
            {
                Id = "proto.convert",
                Menu = MenuConvertProtocol,
                Group = "服务器",
                Kind = Kind.ModifiesProject,
                Duration = "一两秒（代码变了还要重新编译）",
                Description = "把 Protocol/ 下的协议文件（.proto，写着客户端和游戏服务器之间传的消息）转成 C# 代码，客户端和服务器共用。用的是固定版本的 protoc。",
                When = "改了 Protocol/ 下的 .proto 以后（加消息、加字段），出包之前。出包、构建不会自动转换，忘了转换会被协议规矩拦下。",
                Before = "退出 Play。",
                Result = "Console 里「[Protocol] 转换完成（…）：…」，写着几个协议文件、几条消息、协议版本；代码有变化时列出改了哪些文件，Unity 接着重新编译。" +
                         $"生成的代码在 {ProtocolPipeline.CodeFolder}/，不要手改。" +
                         "接下来：停掉再启动游戏服务器，启动时会把新代码同步到 server/shared/（server/ 会多出要提交的改动，与 client/ 在同一仓库一起提交）。" +
                         "改协议就要和服务器一起发新版本：Protocol/VERSION 里的数字也要加一，没加的话出新版本时会被拦下。",
                Stops = "协议有问题（编号重复、编号不在这个文件的编号段里、消息名和 Unity 的类同名、语法错）时什么都不写，红字「[Protocol] 转换没做（工程里的文件没动）：协议有 N 个问题…」逐条列出，改好再点。",
                Doc = "docs/modules/network-and-login.md",
                Changes = $"{ProtocolPipeline.CodeFolder}/ 下生成的代码（只写有变化的文件）",
                Undo = "用 git 还原",
                GitPaths = new[] { ProtocolPipeline.CodeFolder },
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = ProtocolConverter.ConvertMenu,
            });

            tools.Add(new Tool
            {
                Id = "gameserver.start",
                Menu = MenuGameServerStart,
                Group = "服务器",
                Kind = Kind.LocalState,
                Duration = "几秒（第一次要编译十几秒，不挡编辑器）",
                Description = "在你的电脑上后台启动游戏服务器（管登录、成长、签到这些），开发包和 Unity 里的游戏都连它。服务器的代码在同一个仓库的 server/ 目录。",
                When = "测包之前，和资源服务器一起开；改了服务器的代码、表格、协议以后，先停再启动（启动时会重新同步、重新编译）。" +
                       "在 Unity 里按 Play 一般不用手动开：「进 Play 时自动启动游戏服务器」开着时会自己开。",
                Before = "电脑上装了 .NET 10 SDK；服务器代码在同仓库的 server/（相对 client/ 是 ../server）。安卓：先用 USB 连上手机，它会顺带把手机的端口转到电脑上。",
                Result = "Console 里先是「[GameServer] 正在启动：…」，起来以后再打一条「[GameServer] 游戏服务器起来了：ws://127.0.0.1:59339/ws…」，第一次要编译十几秒，不挡编辑器。" +
                         "两边共用的代码和 server/shared/ 的不一样时先同步，另打一条「[GameServer] 共用代码和 server/shared/ 的不一样，先同步了…」：server/ 会多出要提交的改动。" +
                         $"已经开着时只说「已经开着」，并给后插上的手机补上端口转发。服务器的输出在 {GameServer.LogPath}。",
                Stops = "红字「[GameServer] 启动中止：原因」：运行不了 dotnet（装 .NET 10 SDK）；找不到 server/ 目录（确认同仓库的 server/ 在 ../server，或者设环境变量 JUNOFRAMEWORK_SERVER_DIR 再重启 Unity）；" +
                        "端口被别的程序占着；SystemSettings 里的服务器地址不是本机（这时游戏连的是别的服务器，不用开本机的）；同步共用代码失败。" +
                        "等了 120 秒还没起来、或者服务器进程自己退出了，也是红字，后面附着服务器最后 30 行输出。",
                Doc = "docs/modules/network-and-login.md",
                Action = GameServer.StartMenu,
            });
            tools.Add(new Tool
            {
                Id = "gameserver.stop",
                Menu = MenuGameServerStop,
                Group = "服务器",
                Kind = Kind.LocalState,
                Duration = "一两秒",
                Description = "停掉这个菜单启动的游戏服务器（连同它带起来的进程），去掉手机的端口转发。",
                When = "改了服务器的代码、表格、协议，要停了再启动时。平时不用停：Unity 退出时会自动停。",
                Result = "Console 里「[GameServer] 已停止：结束了进程 …」；本来没开时是「[GameServer] 这个菜单没有启动过游戏服务器（或者已经停了）。」，端口上还有别人开的服务器在跑时会提醒。",
                Doc = "docs/modules/network-and-login.md",
                Action = GameServer.StopMenu,
            });
            var gameServerStatus = ReadOnly("gameserver.status", MenuGameServerStatus, "服务器", "几秒（要比对一次共用代码）",
                "看游戏服务器开没开：进程、健康检查通不通、server/ 目录在哪、两边共用的代码一不一样、自动启动开没开。", GameServer.StatusMenu);
            gameServerStatus.When = "登录报「连不上服务器」，或者冒烟测试里连服务器的几组（Login、Growth、Net 这些）没过时，先用它看服务器开着没有。";
            gameServerStatus.Result = "Console 里一条「[GameServer] 状态：…」逐行列出；「健康检查 …：通过」就是服务器能用。共用代码「不一样」不要紧，下次启动时会自动同步。";
            gameServerStatus.Doc = "docs/modules/network-and-login.md";
            tools.Add(gameServerStatus);
            tools.Add(new Tool
            {
                Id = "gameserver.auto-start",
                Menu = MenuGameServerAutoStart,
                Group = "服务器",
                Kind = Kind.LocalState,
                Duration = "立刻",
                Description = "开关（默认开）：在 Unity 里按 Play 时，如果服务器地址是本机、游戏服务器又没开，就自动把它启动起来。",
                When = "一般一直开着：在 Unity 里试登录、成长这些要连服务器的功能时，不用先手动开服务器。不想让 Unity 自己开服务器时才关。",
                Result = "菜单里这一项打勾或去掉勾，工具面板上的开关跟着变；只记在这台电脑的 Unity 里，不改项目文件。" +
                         "自动启动时 Console 里有「[GameServer] 进 Play：本机的游戏服务器没开，自动启动…」；它不等服务器起来，第一次登录会多等一会儿。",
                Doc = "docs/modules/network-and-login.md",
                IsOn = () => GameServer.AutoStart,
                Action = GameServer.ToggleAutoStart,
            });

            tools.Add(new Tool
            {
                Id = "check.release",
                Menu = MenuCheckRelease,
                Group = "检查",
                Kind = Kind.ModifiesProject,
                Duration = "10 到 30 秒（要按正式包、开发包各编译一遍脚本）",
                Description = "不出包，按正式包把出包前的检查全跑一遍，看现在的项目能不能出当前平台的正式包。和出包时一样，会先整理图集清单（会改文件，所以要确认）。",
                When = "想知道现在出正式包会不会被拦下、又不想真的出包时；做了大的改动以后（加了场景、改了程序集、换了屏幕模式）。",
                Before = "退出 Play、场景都保存了（有几项要打开场景查）；工具面板顶部的当前平台是你要查的平台。",
                Result = "Console 里一条「[Build] 正式包内容检查（<平台>）：符合预期」，有问题时是黄字「…：有问题」；下面每项一行，写着结果或问题。" +
                         "查的有四类：安装包的结构（包里只有 Boot 场景、第一个场景、每个场景的主相机、屏幕方向）；代码（代码规矩，正式包里不含测试和开发者功能的代码）；" +
                         "内容的各项规矩（表格、协议和协议版本、Key 和分组、界面文字、界面适配、界面资源、声音、输入、画质、重复打包）；版本号和版本要求。" +
                         "最后列出正式配置下参与构建的分组、这个平台的分发方式下哪些进安装包。不在这里查的四项：安卓 SDK 的 Java 代码（有单项检查）、WebGL 模板（出 WebGL 包时查）、正式的 CDN 地址和服务器地址（只在真出正式包时查）。",
                Doc = "docs/modules/modularity-and-build.md",
                Changes = "图集清单可能被整理：Assets/Textures/UI/Atlases/ 下的图集、Addressables 的分组文件、图的导入设置（.meta）。和出包前自动整理的一样，改了要一起提交",
                Undo = "用 git 还原",
                GitPaths = OrganizerPaths,
                Action = () => PlayerBuild.CheckReleaseContents(EditorUserBuildSettings.activeBuildTarget),
            });
            var checkCode = ReadOnly("check.code", MenuCheckCode, "检查", "一两秒",
                "查代码有没有破坏框架的约定。防的是几类问题：绕开框架的统一入口，直接改时间、帧率、屏幕、声音、输入、画质（几处各改各的，状态就乱了）；" +
                "只给测试、开发用的代码漏进正式包；程序集之间乱引用、热更代码直接调原生代码；业务代码里写死颜色、文字的 key。", CodeRules.CheckMenu);
            checkCode.When = "改了代码、提交之前。出开发包、正式包时也会自动查，不过就中止；单独点它不用等出包。";
            checkCode.Result = "Console 里「[CodeRules] 代码规矩检查通过：…」；不通过是红字，按规矩分段列出每一处（文件、行号和那一行代码）。";
            checkCode.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(checkCode);
            var checkDuplicates = ReadOnly("check.duplicates", MenuCheckDuplicates, "检查", "几秒（要做一次不写文件的构建计算；会清空 Console，因为本机开着 Clear on Build）",
                "查有没有资源被复制进两个以上的资源包。一个资源被几个分组的东西用到、自己又不在任何分组里时，会每个包各带一份，下载和内存都白白多一份。", BundleDuplicateCheck.CheckMenu);
            checkDuplicates.When = "加了资源、改了界面或场景引用的图、模型以后，想提前看一眼时。完整构建、热更构建、出包前都会自动查。";
            checkDuplicates.Result = "Console 里「[BundleDuplicateCheck] 重复打包检查通过（…）」；不通过是红字，列出每个被复制的资源。" +
                                     "改法：把它设为 Addressable、放进共用的分组（Common 或 Shared_ 开头的分组）；界面图放进图集。Test 组里的重复不算。" +
                                     "注意：它会清空 Console（本机开着 Clear on Build）。";
            checkDuplicates.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(checkDuplicates);
            var checkUiAssets = ReadOnly("check.ui-assets", MenuCheckUiAssets, "检查", "几秒",
                "查界面用的图、图集、字体打包得对不对：界面图都进了图集、每个图集只给该用的分组用、字体只从字体分组进包、图集不超过尺寸上限、各平台的压缩格式对。" +
                "防的是同一张图、同一个字体打进好几个包，和图集大到拖累内存。", UiAssetRules.CheckMenu);
            checkUiAssets.When = "加了界面图、做了新界面以后，想看图集有没有超尺寸时。先点「整理图集清单」，否则报的可能是构建时会自动修好的问题。完整构建、热更构建、出包前会先整理图集再查。";
            checkUiAssets.Result = "Console 里「[UiAssetRules] 界面资源规矩检查通过（…）」，后面列出每个图集的尺寸和各平台估算的内存；不通过是红字逐条列出。";
            checkUiAssets.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(checkUiAssets);
            var checkUiText = ReadOnly("check.ui-text", MenuCheckUiText, "检查", "几秒（要打开各个预制体和场景）",
                "查界面上的文字设置得对不对：用了项目的文字样式、挂了多语言组件、用到的文本 key 都在文本表里、用到的字都在字体里。" +
                "防的是换语言时有的字不跟着换、文字显示成方框（字体里没有这个字）。", UiTextRules.CheckMenu);
            checkUiText.When = "做了新界面、改了文字（文本表或预制体里的文字）以后。完整构建、热更构建、出包前都会自动查。";
            checkUiText.Before = "退出 Play、场景都保存了（要打开场景查，查的是存盘的内容）；改了文本表的先点「转换表格」。";
            checkUiText.Result = "Console 里「[UiTextRules] 界面文字规矩检查通过（…）」；不通过是红字逐条列出。" +
                                 "报缺字的，先点「收集界面用到的字」，再在项目根目录运行 python Tools/make_font.py --target main。";
            checkUiText.Doc = "docs/modules/ui-system.md";
            tools.Add(checkUiText);
            var checkUiLayout = ReadOnly("check.ui-layout", MenuCheckUiLayout, "检查", "十几秒（要打开各个预制体和场景，两种模式 × 设备表逐个排布）",
                "把每个界面在横屏、竖屏两种模式、十来种屏幕（刘海屏、平板、折叠屏、浏览器……）和每种语言下离线摆一遍，查按钮和文字有没有出安全区、互相重叠、放不下、被屏幕边缘裁掉；" +
                "也查画布、相机的适配设置。防的是界面在某些设备、某种语言上摆坏了。", UiLayoutRules.CheckMenu);
            checkUiLayout.When = "做了新界面、改了界面布局或文字（包括翻译）以后。完整构建、热更构建、出包前都会自动查。";
            checkUiLayout.Before = "退出 Play、场景都保存了（要打开场景查）。";
            checkUiLayout.Result = "Console 里「[UiLayoutRules] 界面适配规矩检查通过（…）」；不通过是红字，每条写着哪种模式、哪个界面、哪种语言、哪台设备上出了什么问题，用「界面适配截图」看那台设备的图。" +
                                   "画布、相机的设置不对的，点「整理屏幕适配设置」改好。";
            checkUiLayout.Doc = "docs/modules/ui-system.md";
            tools.Add(checkUiLayout);
            tools.Add(new Tool
            {
                Id = "check.ui-layout-sheets",
                Menu = MenuUiLayoutSheets,
                Group = "检查",
                Kind = Kind.LocalState,
                Duration = "半分钟左右",
                Description = $"把每个界面在横屏、竖屏两种模式、各台设备、每种语言下离线摆出来截成图，用眼睛看摆得好不好。图存到 {UiLayoutRules.SheetsFolder}/，不进 git，每次覆盖。",
                When = "改了界面、改了文字（包括翻译）以后看一眼；界面适配规矩报了问题，要看那台设备上是什么样时。",
                Before = "退出 Play、场景都保存了。",
                Result = $"Console 里「[UiLayoutRules] 界面适配截图：N 张总览，在 {UiLayoutRules.SheetsFolder}/…」。每种模式、每种语言、每台设备一张总览图，单张的在子文件夹里。",
                Stops = "没退出 Play、有没保存的场景时不截，红字「[UiLayoutRules] 截图没做：原因」。",
                Doc = "docs/modules/ui-system.md",
                Action = UiLayoutRules.SheetsMenu,
            });
            var checkInput = ReadOnly("check.input", MenuCheckInput, "检查", "不到一秒",
                "查玩法输入的配置：Addressables 里有输入配置、代码里用的动作名在配置里都有（大小写一样）、框架约定的几个动作（移动、视角、跳、攻击、互动、暂停）类型对；" +
                "镜头没用 Cinemachine 自带的输入组件（要用框架的 GameInputAxisController）。防的是配置缺了、动作名写错了，玩法读不到输入。", InputRules.CheckMenu);
            checkInput.When = "改了输入动作的配置（Input Actions 资源）或代码里的动作名以后；场景里加了 Cinemachine 镜头以后。完整构建、热更构建、出包前都会自动查。";
            checkInput.Result = "通过时 Console 里「[InputRules] 输入：N 个动作名…都在…一组里…」；不通过是红字「[InputRules] 输入规矩有 N 处不对…」逐条列出。";
            checkInput.Doc = "docs/modules/input-camera-rendering-quality.md";
            tools.Add(checkInput);
            var checkQuality = ReadOnly("check.quality", MenuCheckQuality, "检查", "不到一秒",
                "查画质分档的设置：画质档位和 Unity 的 Quality 等级一一对应、每档都有 URP 资源、每档的界面渲染器设对。" +
                "防的是只在部分平台、部分画质档才看得出的画面问题（比如横屏时整块变黑、少了抗锯齿）。", QualityRules.CheckMenu);
            checkQuality.When = "改了 Quality 设置、URP 资源、画质档位以后。出开发包、正式包时也会自动查：画质设置装在安装包里，不走热更。";
            checkQuality.Result = "Console 里「[QualityRules] 画质规矩检查通过：…」；不通过是红字逐条列出。";
            checkQuality.Doc = "docs/modules/input-camera-rendering-quality.md";
            tools.Add(checkQuality);
            var checkDependencies = ReadOnly("check.dependencies", MenuCheckDependencies, "检查", "一两秒（组级近似；同批有缓存时立刻）",
                "查 Addressables 的分组和资源依赖，找出可能被重复打进多个资源包的非 Addressable 资源（潜在散落）和跨组依赖环。" +
                "组级近似：构建前就能看，不需要等构建；结论按分组打包方式判断，不完全等于构建后的真实 bundle 边界。", DependencyReportMenus.CheckMenu);
            checkDependencies.When = "加了资源、改了分组或界面/场景引用以后，想知道有没有资源会被每个包各带一份时；正式包检查里的依赖信息行报出可疑计数时。";
            checkDependencies.Before = "不用退出 Play；默认过滤 .cs、Editor-only、Test、Built-in、图集、字体等 near-miss。";
            checkDependencies.Result = "Console 里一条「[AddressablesDeps] 依赖报告（组级近似，构建前）：…」，后面每条潜在散落/跨组环一行；" +
                                       "默认过滤掉的 near-miss 只给条数。只读，不清 Console；同一批 Addressables 变化已经自动扫过时直接用缓存。";
            checkDependencies.Stops = "找不到 Addressables 设置时黄字说明并返回空报告。";
            checkDependencies.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(checkDependencies);
            var checkDependenciesAll = ReadOnly("check.dependencies-all", MenuCheckDependenciesAll, "检查", "一两秒（组级近似；不过滤）",
                "和「依赖报告（组级近似）」同一份组级扫描，但用 --all：显示被默认过滤挡下的全部生产依赖（near-miss），供排查误报/漏报。",
                DependencyReportMenus.CheckAllMenu);
            checkDependenciesAll.When = "默认报告看起来漏了某个资源，或要确认某个 near-miss 为什么不报时。平时用默认报告。";
            checkDependenciesAll.Result = "Console 里「依赖报告（--all 全部生产依赖；默认过滤不生效）：…」，逐条列出候选。只读，不清 Console。";
            checkDependenciesAll.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(checkDependenciesAll);
            var checkDependenciesBuild = ReadOnly("check.dependencies-build", MenuCheckDependenciesBuild, "检查", "两三秒（读最新 BuildLayout）",
                "读最近一次构建生成的 BuildLayout，按真实 bundle 边界列依赖：bundle 总数、显式/隐式资产、重复资源、bundle 边/环、预算。" +
                "缺、坏、过期或别的平台的 layout 会明确提示并回退组级近似，不会冒充构建产物。", DependencyReportMenus.CheckBuildMenu);
            checkDependenciesBuild.When = "刚完整构建或运行过 BuildLayout Probe，想确认 bundle 边界和预算时；正式包检查里的依赖信息行只有摘要，这里看每条。";
            checkDependenciesBuild.Before = "先完整构建当前平台（菜单 JunoFramework/远程内容/完整构建）或运行 BuildLayout Probe，并确保当前平台就是构建平台。";
            checkDependenciesBuild.Result = "Console 里「依赖报告（构建产物，BuildLayout）：…」；layout 之后 Addressables 又改过时先给一条黄字过期提醒。" +
                                            "预算行显示阈值、监视 bundle、超阈值数量和配置状态，另有一行 Patch_ 组预算口径。只读，不清 Console。";
            checkDependenciesBuild.Stops = "没有/损坏/过期/别平台的 layout：黄字写状态和原因，回退组级摘要；先重新构建当前平台。";
            checkDependenciesBuild.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(checkDependenciesBuild);
            var checkResourceMatrix = ReadOnly("check.resource-matrix", MenuCheckResourceMatrix, "检查",
                "几秒（扫 2,158 个内容文件、跑引用图、打开 6 个场景查默认材质；本机当前内容约 6 秒）",
                "把全项目的 Addressables 分组/条目、3D 内容根、场景/预制体引用、known-missing 注册表和 expected 声明合成一张资源完备矩阵：" +
                "每个资源或 GUID 落到 7 个主状态之一（排除、孤儿、未登记、登记但没引用、正常、已知缺失、未知缺失），另列 5 类正交发现（默认材质、导入错误、expected 漂移、预算、重复候选）。" +
                "红色项是孤儿、未登记、未知缺失、非空默认材质、导入错误和 expected 漂移；known-missing、登记但没引用、排除项、预算和重复候选只报告。", ResourceMatrixScanner.CheckMenu);
            checkResourceMatrix.When = "想知道当前资源有没有漏登记、引用断没断、场景里有没有默认材质、expected 声明和实际分组是否一致时；导入 3D 内容或改 Addressables 分组之后。" +
                                       "完整构建、热更构建、正式包内容检查会自动跑同一个复合检查（只读矩阵 + 稳定路径清单校验）；full 不自动跑。";
            checkResourceMatrix.Before = "退出 Play、场景都保存了（要叠加打开显式场景集）；Addressables 设置要能加载。";
            checkResourceMatrix.Result = "Console 里「[ResourceMatrix] 资源完备矩阵：PASS/FAIL …」，同时写 TestOutput/4c-a/matrix/resource-matrix.md、.json、.log（不进 git）。" +
                                         "Markdown 里按全局 7 主状态、5 发现、内容根状态（含排除原因和类别）、资产类别聚合、覆盖分母、未解析对账、注册表明细分节，" +
                                         "分组表每组带 7 主状态和类别两列；JSON 是同样内容的稳定机器可读版本，同一输入两次字节一致。" +
                                         "本工具只报告不修；当前内容的红色项按矩阵口径如实列出。preflight 不重跑 UI/音频检查（标 not-run; see preflight.ui-assets/preflight.audio），" +
                                         "导入错误在 full 菜单里由 full 的真实重导入结果填入，preflight 里仍是 not-run。" +
                                         "Preflight order 205 / Release order 195 的 preflight.resource-matrix 跑同一个复合检查：矩阵 + JunoFrameworkResourcePaths.json 校验（清单漂移按 EXPD-* 红）；不跑 full、不重导入、不写 Library。";
            checkResourceMatrix.Stops = "退出 Play、有未保存场景、内容根或 registries 读不到、扫描异常时写日志并报 FAIL；" +
                                        "清单缺失/读不出、Addressables 设置缺失或损坏、多内容根或与 live 漂移按 EXPD-* / CONTENT-ROOT-MULTI 报 FAIL，不按 N/A 假绿（只报不改）；不会改 Assets/Addressables。";
            checkResourceMatrix.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(checkResourceMatrix);
            var checkResourceMatrixFull = new Tool
            {
                Id = "check.resource-matrix-full",
                Menu = MenuCheckResourceMatrixFull,
                Group = "检查",
                Kind = Kind.Slow,
                TitleOverride = "资源完备矩阵（完整，重导入）",
                Duration = "约 10–15 分钟（受控重导入 2,160 个文件（内容根 2,158 + 2 个项目 shader），再真实跑 UI/音频规矩；本机当前内容两次实测 11 分 31 秒 / 13 分 15 秒，其中导入扫描 11 分 24 秒 / 13 分 8 秒）",
                Description = "完整矩阵会受控重导入内容根，约 10–15 分钟；只读快速检查用不带 full 的菜单。" +
                              "在只读资源完备矩阵之上做 full 检查：按 source-manifest 内容根受控重导入全部文件和项目 shader，采 Console 日志与 ShaderUtil 的 shader error/导入失败；" +
                              "known-shader-errors.json 里 3 个 shader/4 条已知最大化变体错误按 shaderName + 归一化 shader 路径 + messagePattern 过滤，只报告不红。再真实调用 UiAssetRules/AudioRules 把 PASS/FAIL 填进 validator-issues。" +
                              "红色是新增/不匹配的 shader error、导入失败、孤儿、未登记、未知缺失、非空默认材质和 expected 漂移；known、预算、重复候选只报告。" +
                              "effects 是 OpensScenes|WritesLibraryFiles（打开场景集、受控重导入写 Library）；只从菜单跑，不进 preflight/Release 自动入口。",
                When = "想知道当前内容导入会不会报错、shader 有没有新错误，或要证明 only-report 的导入项没有新红时；改了内容根、shader 或 known-shader-errors.json 之后。",
                Before = "退出 Play、场景都保存了（UI/音频规矩要打开场景集）；Addressables 设置要能加载。会写 Library（重导入、图集）但不清 Console、不改 Assets。",
                Result = "Console 里「[ResourceMatrixFull] 资源完备矩阵 full PASS/FAIL：…」，同时写 TestOutput/4c-a/matrix/resource-matrix-full.md、.json、.log（不进 git，不覆盖只读矩阵的 resource-matrix.*）。" +
                         "日志列出重导入范围/耗时、shader error 红与 known 命中、导入失败、UI/音频校验器状态、场景前后和恢复结果。",
                Stops = "退出 Play、场景不能安全打开/恢复、内容根读不到、known-shader-errors.json 缺失读不出（KNOWN-SHADER-MISSING）、单个 shader 的 ShaderUtil 查不了（SHADER-MESSAGES-FAILED）、无法归因的导入期 error 日志（IMPORT-UNATTRIBUTED）都写 FAIL 类 problem；受控重导入不可用时写 not-run 并说明原因；不会改 Assets/Addressables，也不进 preflight/Release 自动链路。",
                Doc = "docs/modules/modularity-and-build.md",
                Changes = "Library（受控重导入的导入产物、图集打包）和 TestOutput/4c-a/matrix/resource-matrix-full.{json,md,log}；不覆盖只读矩阵的 resource-matrix.*，不改 Assets/Addressables。",
                Undo = "不用撤销：Library 删掉会自动重建；报告在 TestOutput/（不进 git），删了即可。",
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = ResourceMatrixFullCheck.CheckMenu,
            };
            tools.Add(checkResourceMatrixFull);
            var checkResourcePaths = ReadOnly("check.resource-paths", MenuCheckResourcePaths, "检查", "不到一秒",
                "只读校验 ProjectSettings/JunoFrameworkResourcePaths.json 和当前 live 是否一致：expected 的组数/条目数（从 expected 和 live 推导，不写死）、AssetKeys/AssetLabels 文件哈希、每个分组的规范化哈希和 key 数、" +
                "内容根列表、known-missing/generated 段。有 Addressables 组但清单缺失、Addressables 设置缺失/损坏或声明了多内容根时按 EXPD-MANIFEST / CONTENT-ROOT-MULTI 红，不按 N/A 假绿；没有任何组且采集成功时 N/A，不写任何文件。", ResourcePathManifest.CheckMenu);
            checkResourcePaths.When = "只带框架层建新项目、拉到别人的清单改动、或改了内容根/Addressables 分组/expected 以后；preflight 的 preflight.resource-matrix 复合检查走同一个 ResourcePathManifestCore.Validate。";
            checkResourcePaths.Result = "Console 里「[ResourcePathManifest] 稳定资源路径清单：PASS（N 个分组，M 个 key；expected N 组 / M 条；…；sha256 …）」，expected 计数按实际声明和 live 推导；" +
                                        "不通过是红字 FAIL 逐条列，前缀标出维度：EXPD-EXPECTED、EXPD-KEYS、EXPD-LABELS、EXPD-GROUP、EXPD-MANIFEST（多内容根另有 CONTENT-ROOT-MULTI）。";
            checkResourcePaths.Stops = "清单缺失或读不出来、Addressables 设置缺失/损坏、多内容根、内容根/expected/注册表读不出来时红字给路径和原因，不按 0 组 N/A；不会自动补清单，先跑生成菜单。";
            checkResourcePaths.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(checkResourcePaths);
            var checkAudio = ReadOnly("check.audio", MenuCheckAudio, "检查", "几秒（要打开各个预制体和场景）",
                "查声音放得对不对：声音文件在规定的文件夹里、导入设置对；场景和预制体里没有自己加的声音组件（声音都要经框架播放）；音效表里的名字不重复、用到的声音名字都在表里。" +
                "防的是声音占的内存、下载量太大，和名字写错了放不出声。", AudioRules.CheckMenu);
            checkAudio.When = "加了声音文件、改了音效表、用到了新的声音以后。完整构建、热更构建、出包前都会自动查。";
            checkAudio.Before = "退出 Play、场景都保存了（要打开场景查）。";
            checkAudio.Result = "Console 里「[AudioRules] 声音规矩检查通过（…）」；不通过是红字逐条列出。" +
                                "游戏界面里有按钮没挂按钮音效只是黄字提醒，不算不通过：点「整理按钮音效」补上。";
            checkAudio.Doc = "docs/modules/audio.md";
            tools.Add(checkAudio);
            var check3DAssets = ReadOnly("check.3d-assets", MenuCheck3DAssets, "检查", "几秒",
                "查 source-manifest 声明的 3D 内容根：模型（Scale、Read/Write、网格压缩、Optimize、不导入材质、静态环境的光照 UV、动画类型/压缩）、" +
                "贴图（按类别的尺寸、mipmap、环境 Streaming、sRGB、四个平台的 ASTC/DXT5 格式）、shader 必须是 URP。" +
                "导入时自动套用设置，这里查导入结果对不对；manifest 本身写坏了（schema、根重叠、不认识的豁免/音频文件夹）也报。", ThreeDAssetRules.CheckMenu);
            check3DAssets.When = "导入或移动了 3D 模型、贴图、动画、shader，或改了 source-manifest 以后。完整构建、热更构建、出包前都会自动查。";
            check3DAssets.Result = "Console 里「[ThreeDAssetRules] 3D 资源规矩检查通过（…）」；不通过是红字逐条列出文件和要改的设置。";
            check3DAssets.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(check3DAssets);
            var checkTables = ReadOnly("check.tables", MenuCheckTables, "检查", "一两秒（要跑一遍 Luban）",
                "在临时目录把 Tables/ 下的表格重新转一遍，查表格本身有没有错（类型不对、主键重复、引用的记录不存在、超出范围、填的资源名或声音名不存在），再看转出来的和工程里的一不一样。" +
                "防的是改了表格忘了转换，或者有人手改了生成的代码和数据。", TableRules.CheckMenu);
            checkTables.When = "转换之后想再确认一次时；出包前被表格规矩拦下、改完以后。完整构建、热更构建、出包前都会自动查。";
            checkTables.Before = "电脑上装了 .NET 8。";
            checkTables.Result = "Console 里「[Tables] 表格规矩检查通过（…）」；不通过是红字逐条列出。写着「和表格转出来的不一样」「缺表格数据」这类的，是表格改了还没转换：点「转换表格」。";
            checkTables.Doc = "docs/modules/tables-text-and-localization.md";
            tools.Add(checkTables);
            var checkProtocol = ReadOnly("check.protocol", MenuCheckProtocol, "检查", "一两秒（要跑一遍 protoc）",
                "在临时目录把 Protocol/ 下的协议文件重新转一遍，查协议写得对不对（编号段、编号不重复、消息名不和 Unity 的类同名等），再看转出来的代码和工程里的一不一样。" +
                "防的是改了协议忘了转换，或者手改了生成的代码，客户端和服务器对不上。", ProtocolRules.CheckMenu);
            checkProtocol.When = "改了协议、转换以后想确认时。完整构建、热更构建、出包前都会自动查。";
            checkProtocol.Result = "Console 里「[Protocol] 协议规矩检查通过（…）」；不通过是红字逐条列出。写着生成的代码不一样的，点「转换协议」。";
            checkProtocol.Doc = "docs/modules/network-and-login.md";
            tools.Add(checkProtocol);
            var checkAndroidSdk = ReadOnly("check.android-sdk", MenuCheckAndroidSdk, "检查", "几秒（要跑一遍 javac）",
                "用 Unity 自带的 Java 编译器把项目自己的安卓 SDK（Assets/Plugins/Android/ 下登录、广告的 Java 代码）编一遍，几秒就知道有没有错，不用等几分钟的出包。",
                AndroidSdkCheck.CheckMenu);
            checkAndroidSdk.When = "改了 SDK 的 Java 代码以后。出安卓包前也会自动查，编不过就中止。";
            checkAndroidSdk.Before = "装了 Unity 的安卓模块（自带 Java）。";
            checkAndroidSdk.Result = "Console 里「[AndroidSdkCheck] SDK 的 Java 代码检查通过：…」；不通过是红字，带着编译器的报错（英文、带行号）。" +
                                     "Java 文件不在 src/main/java/ 下也会报出来：放在别处不会编进安装包，也不报错。";
            checkAndroidSdk.Doc = "docs/modules/network-and-login.md";
            tools.Add(checkAndroidSdk);
            var checkKeys = ReadOnly("check.keys", MenuCheckKeys, "检查", "几秒（要打开命中的场景和预制体）",
                "查 Addressables 的分组名、资源名字（key）、标签（label）和分组设置合不合规范：名字的格式对、不重复，测试资源只在 Test 组，进安装包和放服务器的分组各用对设置，配置里填的 key 真的存在。" +
                "还查进包的场景/预制体组件和项目配置 SO 里标了 [AddressableKey] 的字段：key 要在 Addressables 里存在，标了 Required 的字段不能空（空串、空列表、列表里的空元素都算）。" +
                "防的是代码按名字加载时找不到资源，或者资源打进了不该去的地方。", AssetKeysGenerator.ValidateMenu);
            checkKeys.When = "新加了资源、新建了分组、改了资源名字以后；改了场景/预制体上的 key 字段或配置 SO 以后。Addressables 一改就会在后台自动校验（同一批问题只报一次；只跑原规则、不打开场景，场景/预制体的内容扫描要点这个菜单或出包前检查）；完整构建、热更构建、出包前也会查。";
            checkKeys.Before = "退出 Play、场景都保存了（内容检查要叠加打开命中的场景和预制体，查的是存盘的内容）。";
            checkKeys.Result = "Console 里「[AssetKeys] 校验通过，没有问题。」；有问题时每条一行，错误是红字、提醒是黄字，内容扫描的错误带着资产路径、组件/字段和当前值。" +
                               "分组设置不对的，点「分组套用本地远程模板」。";
            checkKeys.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(checkKeys);

            tools.Add(new Tool
            {
                Id = "res.organize-atlases",
                Menu = MenuOrganizeAtlases,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "几秒",
                Description = "按界面实际用到的图，把图分进图集：两个以上分组用的进公共图集，只有一个分组用的进那个分组自己的图集，没人用的去掉；顺带把图集和图的设置改成规定的。" +
                              "整理前后会对比 git 状态：发现整理计划之外被改写的文件（比如 Unity 重导入顺手改了别的材质/字体缓存）会红字报出并留下清单和恢复依据，不中止、不当场改；之后用「恢复图集整理越界改动」处理。",
                When = "加了界面图、想在 Unity 里马上看到进图集以后的样子时；想看图集尺寸有没有超时（整理完再点「界面资源规矩」）。平时不用点：完整构建、热更构建、出包前都会自动整理。",
                Before = "退出 Play；项目要是 git 仓库（没有 git 时守卫只打警告、整理照常，但不会检测计划外改写）。",
                Result = "Console 里「[UiAtlasOrganizer] 图集清单改了 N 个图集：…」，逐个写着新建、加入、去掉了什么；本来就整理好时是「[UiAtlasOrganizer] 图集清单已经是整理好的（…）」。" +
                         "有整理计划外的改动时多一段红字「[UiAtlasOrganizer] 图集整理发现 N 个整理计划外的改动…」，并写清单 TestOutput/atlas-organize-guard/runs/<runId>/manifest.json；" +
                         "没有计划外改写时不产生持久文件。改动留在工作区，和别的改动一起提交。",
                Stops = "没有 git 或取不到 git 状态时只打黄字说明守卫未生效，整理照常跑；守卫自身失败不打断整理。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Changes = "Assets/Textures/UI/Atlases/ 下的图集（可能新建、删除）、Addressables 的分组文件、图的导入设置（.meta）；整理时发现计划外改动只报告不改，恢复由「恢复图集整理越界改动」执行",
                Undo = "用 git 还原；整理计划外的改动按「恢复图集整理越界改动」分类恢复",
                GitPaths = OrganizerPaths,
                Action = UiAtlasOrganizer.OrganizeMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.restore-atlas-overshoot",
                Menu = MenuRestoreAtlasOvershoot,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "几秒",
                Description = "处理「整理图集清单」留下的整理计划外改动（记录在 TestOutput/atlas-organize-guard/runs/）：把自整理后快照以来没再被改过的文件恢复回整理前内容（含整理前没提交的改动，不是 HEAD）；" +
                              "被其它任务再改过的文件不恢复，留整理前、整理后、当前三方材料和两段差异，供像版本库冲突一样分析合并；意外新建的未跟踪文件只列出、不删除；不自动合并。",
                When = "整理图集后 Console 出现红字「[UiAtlasOrganizer] 图集整理发现…计划外的改动」，并确认所有其它任务都已结束或暂停后，手动运行。",
                Before = "退出 Play；确认相关任务都已结束或暂停，冲突文件先不要继续改。",
                Result = "Console 里「[UiAtlasOrganizer] 恢复图集整理越界改动：已恢复 N / 已存在（幂等）K / 冲突未恢复 M / 未自动删除 J / 错误 E」，逐条列出已恢复、已存在、冲突和未删的新文件；" +
                         "冲突文件的三方材料和两段差异在 TestOutput/atlas-organize-guard/runs/<runId>/conflicts/<序号>-<文件名>/，合并修复后把整个 run 目录移到 TestOutput/atlas-organize-guard/archive/<runId>/ 或记录后删除，再跑一次确认没有待处理。",
                Stops = "Play 中拒绝执行；坏清单、缺基线、哈希不符、路径非法的条目报错不写；当前既不等于整理前基线也不等于整理后快照的文件绝不覆盖，只写冲突材料。",
                Doc = "docs/decisions/atlas-format.md",
                Changes = "TestOutput/atlas-organize-guard/runs/<runId>/（manifest.json、result.txt、conflicts/ 三方材料）；并把整理计划外、未被其它任务再改过的文件恢复回整理前内容（Assets/、ProjectSettings/、Packages/ 内）",
                Undo = "恢复前的内容保留在 run 目录 before/ 与 manifest 记录里（另有 git 与三方材料）；恢复写回只改磁盘字节，不触发重导入",
                GitPaths = new[] { "Assets", "ProjectSettings", "Packages" },
                Action = UiAtlasOrganizeGuard.RestoreMenu,
            });
            var previewAtlases = ReadOnly("res.preview-atlases", MenuPreviewAtlases, "资源", "一两秒",
                "列出「整理图集清单」会怎么改，只看不改文件。", UiAtlasOrganizer.PreviewMenu);
            previewAtlases.When = "加了界面图，想先看它会被分进哪个图集时。";
            previewAtlases.Result = "Console 里「[UiAtlasOrganizer] 预览（没有改文件）：…」，列出每个要新建、改动、删除的图集和要加入、去掉的图。";
            previewAtlases.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(previewAtlases);
            tools.Add(new Tool
            {
                Id = "res.collect-chars",
                Menu = MenuCollectChars,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "几秒（要打开各个预制体和场景）",
                Description = "把界面固定文字（文本表里所有语言的文字、预制体和场景里的文字）用到的中文这类字收集进 Tools/font_ui_chars.txt，生成主字体时按它收字。英文字母、数字、符号本来就在字体里，不收。",
                When = "文字用到了新的字以后（加了中文文字、加了一种语言）；出包前被界面文字规矩报「界面固定文字用到的字不在主字体里」时。",
                Before = "退出 Play、场景都保存了；改了文本表的先点「转换表格」：它读的是转换后的文字。",
                Result = "Console 里「[UiTextRules] 界面固定文字用到 N 个 ASCII 以外的字（…）」，写着清单改了没有、主字体里缺几个。" +
                         "接下来：在项目根目录运行 python Tools/make_font.py --target main 重新生成主字体（要先 pip install fonttools），再把清单和新字体一起提交。",
                Stops = "没退出 Play、有没保存的场景时不收，红字「[UiTextRules] 收集中止：原因」。",
                Doc = "docs/modules/tables-text-and-localization.md",
                Changes = "Tools/font_ui_chars.txt（内容没变就不写）",
                Undo = "用 git 还原",
                GitPaths = new[] { AssetConventions.UiCharsFile },
                Action = UiTextRules.CollectMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.clear-font-data",
                Menu = MenuClearFontData,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "一两秒",
                Description = "清掉字体资源里 Unity 在编辑器里显示文字时临时生成的字形。这些字形不该提交，也不该打进包。",
                When = "提交前在 git 里看到 Assets/Fonts/ 下的字体资源（比如 JunoFrameworkSans-Main SDF.asset）有改动、而你没改过字体时。平时不用点：退出 Play、出包和构建前都会自动清。",
                Result = "Console 里「[UiFontTools] 清空了 N 个动态字体资源里 Editor 生成的字形（…）」，之后 git 里字体资源的改动应该没了。",
                Doc = "docs/modules/ui-system.md",
                Changes = "Assets/Fonts/ 下的动态字体资源（.asset）",
                Undo = "用 git 还原",
                GitPaths = new[] { AssetConventions.FontsFolder.TrimEnd('/') },
                Action = UiFontTools.ClearMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.generate-keys",
                Menu = MenuGenerateKeys,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "一两秒",
                Description = "按 Addressables 里现有的资源名字（key）和标签（label）重新生成代码里用的名字常量（AssetKeys、AssetLabels）。代码按常量加载资源，不手写名字。",
                When = "平时不用点：Addressables 一改就会自动生成。代码里还找不到新加的资源名字常量时手动点一次。",
                Result = "Console 里「[AssetKeys] 已生成 N 个 key → Assets/Scripts/Game/Generated/AssetKeys.cs」（label 另一行）；内容没变时是「[AssetKeys] 已是最新，无需更新。」。" +
                         "文件变了 Unity 会重新编译。顺带报出 Key 和分组校验的问题。",
                Doc = "docs/modules/assets-and-hot-update.md",
                Changes = "Assets/Scripts/Game/Generated/AssetKeys.cs、AssetLabels.cs（内容没变就不写）",
                Undo = "用 git 还原",
                GitPaths = new[] { "Assets/Scripts/Game/Generated" },
                Action = AssetKeysGenerator.GenerateMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.generate-resource-paths",
                Menu = MenuGenerateResourcePaths,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "一两秒",
                Description = "把当前内容根、Addressables 分组/条目/key 计数、各分组的规范化哈希、expected 的规范化哈希、AssetKeys/AssetLabels 文件哈希、known-missing/generated 路径和哈希写成 " +
                              "ProjectSettings/JunoFrameworkResourcePaths.json（逻辑名 resource-path-manifest），供签名和校验流程比对。清单不含时间戳，同一内容两次生成字节一致；" +
                              "只用组名+排序条目+schema 算组哈希，Addressables 重序列化不会造成假漂移。清单格式 schemaVersion 1 只支持单内容根：声明多个内容根时显式拒绝（CONTENT-ROOT-MULTI），不写半成品。",
                When = "内容根、Addressables 分组/条目/label、expected 声明、AssetKeys/AssetLabels 或 known-missing/generated 注册表变了以后；首次接入或只带框架层建新项目时先跑一次。平时用「检查/稳定资源路径清单」只读校验。",
                Result = "Console 里「[ResourcePathManifest] 已生成稳定资源路径清单：ProjectSettings/JunoFrameworkResourcePaths.json（N 个分组，M 个 key；sha256 …）」。" +
                         "临时文件先写到同目录再原子替换，失败会红字说明且不留半成品。",
                Doc = "docs/modules/modularity-and-build.md",
                Changes = "ProjectSettings/JunoFrameworkResourcePaths.json（内容没变时字节相同）",
                Undo = "用 git 还原；或改了内容后重新生成",
                GitPaths = new[] { "ProjectSettings/JunoFrameworkResourcePaths.json" },
                Action = ResourcePathManifest.GenerateMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.screen-fit",
                Menu = MenuOrganizeScreenFit,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "几秒（要打开各个预制体和场景）",
                Description = "按项目的屏幕模式（横屏或竖屏，在 Assets/Data/System/SystemSettings.asset 里设），把所有界面和场景的适配设置改成规定的：" +
                              "界面画布按设计区缩放、挂上适配组件，相机挂上 CameraFit，横竖两套摆法的节点摆成当前模式的样子。",
                When = "换了屏幕模式以后：先点它，再点「屏幕方向套用到 Player Settings」。界面适配规矩报画布、相机的设置不对时也用它改好。",
                Before = "退出 Play、场景都保存了。",
                Result = "Console 里「[Screen] 整理了 N 处（模式 …，设计区 …）：…」逐个列出；本来就对时是「[Screen] 屏幕适配设置已经是整理好的（…）」。改了什么用 git 看。",
                Stops = "有没保存的场景时不做，红字「[Screen] 整理屏幕适配设置没跑：原因」。",
                Doc = "docs/modules/ui-system.md",
                Changes = "Assets/Prefabs/ 下的预制体、Assets/Scenes/ 下的场景",
                Undo = "用 git 还原",
                GitPaths = new[] { "Assets/Prefabs", "Assets/Scenes" },
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = ScreenFitSetup.OrganizeMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.organize-audio",
                Menu = MenuOrganizeAudio,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "几秒（要重新导入设置不对的声音文件）",
                Description = "把 Assets/Audio/ 下导入设置不对的声音文件按规矩改好、重新导入。短音效、长音效、环境声、音乐各有一套设置，按所在的文件夹定。",
                When = "声音规矩报导入设置不对时（有人手动改过某个声音的设置）。平时不用点：声音文件放进对应的文件夹时就自动设好。",
                Result = "Console 里「[AudioRules] 整理声音导入设置：改了 N 个声音文件…」。",
                Doc = "docs/modules/audio.md",
                Changes = "Assets/Audio/ 下声音文件的 .meta（导入设置）",
                Undo = "用 git 还原",
                GitPaths = new[] { AssetConventions.AudioFolder.TrimEnd('/') },
                Action = AudioImportRules.OrganizeMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.button-sounds",
                Menu = MenuOrganizeButtonSounds,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "几秒（要打开各个预制体和场景）",
                Description = "给游戏界面里还没挂按钮音效的按钮（Button、Toggle）挂上按钮音效 UiButtonSound，默认是点击声 UiClick。已经挂了的不动，有意选了「(不出声)」的也不动；测试界面不管。",
                When = "声音规矩提醒有按钮没挂按钮音效时；一次加了很多按钮以后。平时在编辑器里新加按钮时会自动挂上。",
                Before = "退出 Play、场景都保存了。",
                Result = "Console 里「[AudioRules] 挂上了 N 个按钮音效（默认 UiClick）：…」逐个列出；都挂了时是「[AudioRules] 游戏界面里的按钮都挂了按钮音效。」。" +
                         "有意不出声的按钮，挂上以后在 Inspector 里选「(不出声)」。",
                Stops = "有没保存的场景时不做，红字「[AudioRules] 整理按钮音效没跑：原因」。",
                Doc = "docs/modules/audio.md",
                Changes = "Assets/Prefabs/ 下的预制体、Assets/Scenes/ 下的场景",
                Undo = "用 git 还原",
                GitPaths = new[] { "Assets/Prefabs", "Assets/Scenes" },
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = ButtonSoundSetup.OrganizeMenu,
            });
            tools.Add(new Tool
            {
                Id = "res.convert-tables",
                Menu = MenuConvertTables,
                Group = "资源",
                Kind = Kind.ModifiesProject,
                Duration = "一两秒（代码变了还要重新编译）",
                Description = "把 Tables/ 下的 Excel 表格（数值表、文本表）转成游戏读的数据和读表代码，用的是固定版本的 Luban。表格有错时什么都不写、列出每一处。",
                When = "改了 Tables/ 下的表格以后（包括改文字的文本表 Text.xlsx），出包、热更构建之前。出包、构建不会自动转换，没转换会被表格规矩拦下。",
                Before = "退出 Play；电脑上装了 .NET 8；Excel 里改完的表格已经保存。",
                Result = "Console 里「[Tables] 转换完成（…）：N 张表；…」，写着代码、数据有没有变化；代码变了 Unity 会重新编译，等编译完再出包。超过最大长度的文字只是黄字提醒。" +
                         "给服务器的那份变了时会写「服务器代码需要重新同步」：停掉再启动游戏服务器就会同步。",
                Stops = "表格有错（某格类型不对、主键重复、引用的记录不存在、填的资源名或声音名不存在、文本表有一行空着……）时什么都不写，" +
                        "红字「[Tables] 转换没做（工程里的文件没动）：表格有 N 个问题…」逐条列出，改好再点。",
                Doc = "docs/modules/tables-text-and-localization.md",
                Changes = $"读表代码 {AssetConventions.TableCodeFolder}/、数据 {AssetConventions.TableDataFolder}/、启动阶段的文字 {AssetConventions.BootTextsPath}、" +
                          $"给服务器的 {AssetConventions.ServerExportTablesFolder}/、Config 分组文件（只写有变化的）",
                Undo = "用 git 还原",
                GitPaths = new[] { AssetConventions.TableCodeFolder, AssetConventions.TableDataFolder, AssetConventions.BootTextsPath, AssetConventions.ServerExportTablesFolder, "Assets/AddressableAssetsData/AssetGroups" },
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = TableConverter.ConvertMenu,
            });
            var appUpdate = ReadOnly("content.app-update", MenuAppUpdate, "远程内容", "立刻",
                "打开版本要求窗口：按平台改强更检查的最低版本（低于它必须去更新）、最新版本（低于它提示一次）和商店地址。窗口里保存时再确认。", AppUpdateWindow.Open);
            appUpdate.When = "新版本在所有商店都上架以后，要强更或提示更新时。不要提前改：商店还没有新版本时就要求更新，老玩家会被逼去一个更新不了的商店。";
            appUpdate.Result = $"保存后改 {AppUpdateSettings.FilePath}，并写进已经构建过的远程内容里的 app_version.json（和资源目录在一起）；正式发布时把这个文件传到 CDN。";
            appUpdate.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(appUpdate);
            var loadedAssets = ReadOnly("res.loaded-assets", MenuLoadedAssets, "资源", "立刻",
                "打开已加载资源窗口：Play 时看现在加载着哪些资源、每个被引用了几次。", AssetDebugWindow.Open);
            loadedAssets.When = "怀疑资源没释放时（内存一直涨、离开场景以后资源还在），Play 里打开看。";
            loadedAssets.Result = "打开标题是 Loaded Assets 的窗口：按资源管理器分开，列出每个资源的名字、类型、引用数，Play 时自动刷新；可以按名字筛选、按引用数排序。不在 Play 时是空的。";
            loadedAssets.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(loadedAssets);

            // 正反例：每项检查一组故意写对、写错的例子，确认检查工具本身没坏。平时不用点，改了对应的检查以后点。
            var testCodeRules = ReadOnly("test.code-rules", MenuTestCodeRules, "自检工具", "一两秒",
                "「代码规矩」检查的正反例：一组故意写对、写错的代码片段，看检查能不能一一认出来，用来确认检查工具本身没坏。最后一例查整个项目。", CodeRulesCheckTest.Run);
            testCodeRules.When = "平时不用点，它是给改检查工具的人用的：改了「代码规矩」这项检查以后点，全过才算没改坏。";
            testCodeRules.Result = "Console 里最后一行「[CodeRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行看是哪一例。" +
                                   "最后一例查的是整个项目：项目里本来就有不合规矩的代码时，那一例也会 FAIL。";
            testCodeRules.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testCodeRules);
            var testSceneCamera = ReadOnly("test.scene-camera", MenuTestSceneCamera, "自检工具", "几秒",
                "出包前「每个场景的主相机」那项检查的正反例：每个场景要有且只有一个主相机，带 URP 的相机数据、是基础相机、挂了 CameraFit。用故意做对、做错的临时场景看检查认不认得出。", SceneCameraCheckTest.Run);
            testSceneCamera.When = "平时不用点：改了出包前查场景主相机的那部分以后点，全过才算没改坏。";
            testSceneCamera.Before = "退出 Play。";
            testSceneCamera.Result = "Console 里最后一行「[SceneCameraCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                     "临时建的场景、预制体测完就删，不动你打开着的场景。";
            testSceneCamera.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testSceneCamera);
            var testUiAssets = ReadOnly("test.ui-assets", MenuTestUiAssets, "自检工具", "几秒（先跑整个项目的重复打包检查，会清空 Console）",
                "「界面资源规矩」和「重复打包」两项检查的正反例：一组故意做对、做错的图、图集、字体的例子，看检查认不认得出。前两例对整个项目跑一遍这两项检查。", UiAssetRulesCheckTest.Run);
            testUiAssets.When = "平时不用点：改了「界面资源规矩」或「重复打包」检查以后点，全过才算没改坏。";
            testUiAssets.Result = "Console 里最后一行「[UiAssetRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                  "前两例查的是整个项目，项目本身不合规矩时它们也会 FAIL。";
            testUiAssets.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(testUiAssets);
            var testAtlasOrganizer = ReadOnly("test.atlas-organizer", MenuTestAtlasOrganizer, "自检工具", "一两秒",
                "「整理图集清单」的正反例：用内存里的例子看整理工具分得对不对（几个分组共用的进公共图集、只有一个分组用的进那个分组的图集、没人用的去掉）。第一例看整个项目是不是已经整理好，只算不改。",
                UiAtlasOrganizerCheckTest.Run);
            testAtlasOrganizer.When = "平时不用点：改了图集整理工具以后点，全过才算没改坏。";
            testAtlasOrganizer.Result = "Console 里最后一行「[UiAtlasOrganizerCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                        "只有第一例没过时，多半是项目还没整理：点「整理图集清单」再试。";
            testAtlasOrganizer.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(testAtlasOrganizer);
            var testUiText = ReadOnly("test.ui-text", MenuTestUiText, "自检工具", "几秒",
                "「界面文字规矩」检查的正反例：用内存里假的字体、文本表和文字，看检查能不能认出每种写错的情况。第一例对整个项目跑一遍这项检查。", UiTextRulesCheckTest.Run);
            testUiText.When = "平时不用点：改了「界面文字规矩」检查以后点，全过才算没改坏。";
            testUiText.Before = "退出 Play、场景都保存了（第一例要打开场景查）。";
            testUiText.Result = "Console 里最后一行「[UiTextRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                "第一例查的是整个项目，项目本身不合规矩时它也会 FAIL。";
            testUiText.Doc = "docs/modules/ui-system.md";
            tools.Add(testUiText);
            var testDistribution = ReadOnly("test.distribution", MenuTestDistribution, "自检工具", "一两秒",
                "分发方式的正反例：每个分组属于哪一层、三种方式下各分组进不进安装包、构建时按方式临时切换分组设置以后能不能原样还原（出错时也要还原）、设置文件里认不出的方式会不会被拦下。",
                DistributionCheckTest.Run);
            testDistribution.When = "平时不用点：改了分发方式的代码（构建时怎么切换分组）以后点，全过才算没改坏。";
            testDistribution.Result = "Console 里最后一行「[DistributionCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                      "它会在项目真实的分组上临时切换再还原，测完逐字节比对分组文件，不留改动。";
            testDistribution.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(testDistribution);
            var testPatch = ReadOnly("test.patch", MenuTestPatch, "自检工具", "几秒",
                "补丁包的正反例：热更时按原分组临时建补丁分组、把改过的资源挪进去再还原（出错时也要还原）、构建中途崩溃留下的补丁分组能自动挪回去、发版信息的读写和 Boot 场景的比对。",
                ContentPatchCheckTest.Run);
            testPatch.When = "平时不用点：改了热更构建里打补丁包的代码以后点，全过才算没改坏。";
            testPatch.Result = "Console 里最后一行「[ContentPatchCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                               "它在项目真实的分组上临时建补丁分组再还原，测完检查分组和文件都和之前一样，不留改动。";
            testPatch.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(testPatch);
            var testPatchManifest = ReadOnly("test.patch-manifest", MenuTestPatchManifest, "自检工具", "几秒",
                "补丁清单的正反例：格式和字段校验、contentHash 的确定性、热更构建的 diff 来源（新目录远程包 − 发版存档）、清单和产物的不一致能不能查出来。",
                PatchManifestCheckTest.Run);
            testPatchManifest.When = "平时不用点：改了补丁清单的生成或校验以后点，全过才算没改坏。最后一例查项目自己的远程产物，还没有清单时提示先做完整构建。";
            testPatchManifest.Result = "Console 里最后一行「[PatchManifestCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                       "例子都在 Temp/ 下，不留改动。";
            testPatchManifest.Doc = "docs/modules/assets-and-hot-update.md";
            tools.Add(testPatchManifest);
            var testUiLayout = ReadOnly("test.ui-layout", MenuTestUiLayout, "自检工具", "十几秒（最后一例检查整个项目）",
                "「界面适配规矩」检查的正反例：排布的规则（出安全区、重叠、文字放不下、框被裁掉）、画布设置、能点的控件在安全区节点里、横竖两套摆法、Player Settings 的屏幕方向，" +
                "各用对的、错的例子看检查认不认得出。最后一例对整个项目跑一遍。", UiLayoutRulesCheckTest.Run);
            testUiLayout.When = "平时不用点：改了「界面适配规矩」检查或「整理屏幕适配设置」以后点，全过才算没改坏。";
            testUiLayout.Before = "退出 Play、场景都保存了（最后一例要打开场景查）。";
            testUiLayout.Result = "Console 里最后一行「[UiLayoutRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                  "最后一例查的是整个项目，项目本身不合规矩时它也会 FAIL。临时搭的东西测完就销毁，不产生文件。";
            testUiLayout.Doc = "docs/modules/ui-system.md";
            tools.Add(testUiLayout);
            var testInput = ReadOnly("test.input", MenuTestInput, "自检工具", "不到一秒（最后两例看整个项目）",
                "「输入规矩」检查的正反例：动作名在不在配置里、大小写、空的名字、框架动作的类型、缺了玩法那一组、没引用动作资源、不受挡的动作，各用对的、错的例子看检查认不认得出。" +
                "例子都在内存里建，最后两例看整个项目。", InputRulesCheckTest.Run);
            testInput.When = "平时不用点：改了「输入规矩」检查以后点，全过才算没改坏。";
            testInput.Result = "Console 里最后一行「[InputRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                               "最后两例查的是整个项目，项目本身不合规矩时它们也会 FAIL。";
            testInput.Doc = "docs/modules/input-camera-rendering-quality.md";
            tools.Add(testInput);
            var testQuality = ReadOnly("test.quality", MenuTestQuality, "自检工具", "不到一秒（最后一例看整个项目）",
                "「画质规矩」检查的正反例：档位和 Quality 等级对不上、默认档、渲染比例、缺 URP 资源、界面渲染器各种设错的情况，各用对的、错的例子看检查认不认得出。" +
                "例子都在内存里建，最后一例看整个项目。", QualityRulesCheckTest.Run);
            testQuality.When = "平时不用点：改了「画质规矩」检查以后点，全过才算没改坏。";
            testQuality.Result = "Console 里最后一行「[QualityRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                 "最后一例查的是整个项目，项目本身不合规矩时它也会 FAIL。";
            testQuality.Doc = "docs/modules/input-camera-rendering-quality.md";
            tools.Add(testQuality);
            var testUiBuilder = ReadOnly("test.ui-builder", MenuTestUiBuilder, "自检工具", "几秒",
                "「按布局描述生成界面」这个工具（UiPrefabBuilder：按一份文字写的布局描述自动生成窗口预制体）的正反例：生成出来的结构对不对、没改过的能重新生成、人改过的不覆盖也不删、" +
                "真能放进 Addressables；描述的每种写错各报一条、不留下文件。", UiPrefabBuilderCheckTest.Run);
            testUiBuilder.When = "平时不用点：改了按布局描述生成界面的工具以后点，全过才算没改坏。";
            testUiBuilder.Before = "退出 Play。";
            testUiBuilder.Result = "Console 里最后一行「[UiPrefabBuilderCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                   "中间有一条「Can't add 'RawImage'…」是故意触发的，不用管。生成的东西放在 Assets/Prefabs/Test/UiPrefabBuilderCheck/，测完删掉。";
            testUiBuilder.Doc = "docs/modules/ui-system.md";
            tools.Add(testUiBuilder);
            var testUiCompare = ReadOnly("test.ui-compare", MenuTestUiCompare, "自检工具", "二十几秒",
                "「对图」工具（UiMockupCompare：把生成的窗口渲染出来，和设计给的示例图对齐比较，报出每张图要挪多少）的正反例：先生成一个确认框，渲染后故意改掉一处裁成示例图，" +
                "看报出的偏差对不对、一样的图不认错；缺文件、对不齐各报一条。", UiMockupCompareCheckTest.Run);
            testUiCompare.When = "平时不用点：改了对图工具以后点，全过才算没改坏。";
            testUiCompare.Before = "退出 Play。";
            testUiCompare.Result = "Console 里最后一行「[UiMockupCompareCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                   "生成的东西放在 Assets/Prefabs/Test/UiMockupCompareCheck/，测完删掉。";
            testUiCompare.Doc = "docs/modules/ui-system.md";
            tools.Add(testUiCompare);
            var testAudio = ReadOnly("test.audio", MenuTestAudio, "自检工具", "几秒（最后一例检查整个项目）",
                "「声音规矩」检查的正反例，连同声音导入设置的自动套用、按钮音效的自动挂上：导入设置、场景和预制体里的声音组件、音效表、声音名字的引用、按钮音效的提醒，" +
                "各用对的、错的例子看检查认不认得出。例子都在内存里建，最后一例查整个项目。", AudioRulesCheckTest.Run);
            testAudio.When = "平时不用点：改了「声音规矩」检查、声音导入设置的自动套用或按钮音效的自动挂上以后点，全过才算没改坏。";
            testAudio.Before = "退出 Play、场景都保存了（最后一例要打开场景查）。";
            testAudio.Result = "Console 里最后一行「[AudioRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                               "最后一例查的是整个项目，项目本身不合规矩时它也会 FAIL。";
            testAudio.Doc = "docs/modules/audio.md";
            tools.Add(testAudio);
            var test3DAssets = ReadOnly("test.3d-assets", MenuTest3DAssets, "自检工具", "几秒",
                "「3D 资源规矩」检查和导入设置自动套用的正反例：自己建一套临时 fixture（OBJ、PNG、Cookie、WAV、URP/内置 shader、source-manifest）真导入，" +
                "看导入结果对不对、故意改错的设置报不报、manifest 的根/豁免/音频文件夹写错了认不认得出、音频豁免和导入规则还对不对。整个项目合不合规由构建前检查 preflight.3d-assets 跑，测完删掉临时 fixture。",
                ThreeDAssetRulesCheckTest.Run);
            test3DAssets.When = "平时不用点：改了「3D 资源规矩」检查、3D 导入设置的自动套用或 source-manifest 以后点，全过才算没改坏。";
            test3DAssets.Result = "Console 里最后一行「[ThreeDAssetRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                  "整个项目检查由 preflight.3d-assets 跑，本测试不拿真实项目内容当正例。";
            test3DAssets.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(test3DAssets);
            var testLayerPhysics = ReadOnly("test.layer-physics", MenuTestLayerPhysics, "自检工具", "几秒",
                "「层、标签和碰撞矩阵映射」的正反例：在临时副本上套两遍项目设置（第二遍必须 changed=0），" +
                "再用临时场景/预制体验证 GameObject 层、相机/刚体的 LayerMask 按位翻译；故意改错层名、标签和矩阵，看检查能不能报出来。不动真实项目设置。",
                LayerPhysicsMappingCheckTest.Run);
            testLayerPhysics.When = "平时不用点：改了层/标签/碰撞矩阵映射表或迁移工具以后点，全过才算没改坏；固定测试场景另在 Editor/Windows 跑。";
            testLayerPhysics.Before = "退出 Play、场景都保存了。";
            testLayerPhysics.Result = "Console 里最后一行「[LayerPhysicsMappingCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                      "报告写到 Library/JunoFramework/LayerPhysicsMappingCheckTest/ 或环境变量 JUNOFRAMEWORK_LAYER_MAPPING_REPORT_DIR 指的目录；临时 fixture 测完就删，不动你打开着的场景。";
            testLayerPhysics.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testLayerPhysics);
            var testTables = ReadOnly("test.tables", MenuTestTables, "自检工具", "十几秒（要跑十几遍 Luban；最后一例检查整个项目）",
                "「表格规矩」检查和「转换表格」的正反例：用代码生成的小表格，看 Luban 的检查（类型、主键重复、引用、范围）、填的资源名和声音名、表结构变没变、转换结果和工程里的比对，" +
                "能不能认出对错。每例都真跑一遍 Luban，最后一例查整个项目。", TableRulesCheckTest.Run);
            testTables.When = "平时不用点：改了「表格规矩」检查或「转换表格」以后点，全过才算没改坏。";
            testTables.Before = "电脑上装了 .NET 8。";
            testTables.Result = "Console 里最后一行「[TableRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                "最后一例查的是整个项目，项目本身不合规矩时它也会 FAIL。测试用的表格放在 Library/JunoFramework/TableRulesCheck/，不进 git。";
            testTables.Doc = "docs/modules/tables-text-and-localization.md";
            tools.Add(testTables);
            var testProtocol = ReadOnly("test.protocol", MenuTestProtocol, "自检工具", "几秒（要跑十几遍 protoc；最后一例检查整个项目）",
                "「协议规矩」检查和「转换协议」的正反例：每例写一小套协议文件、真跑一遍 protoc，看版本文件、编号段、编号、和 Unity 的类同名、语法错、转换结果和工程里的比对、" +
                "协议变了版本没加这些情况能不能认出对错。最后一例查整个项目。", ProtocolRulesCheckTest.Run);
            testProtocol.When = "平时不用点：改了「协议规矩」检查或「转换协议」以后点，全过才算没改坏。";
            testProtocol.Result = "Console 里最后一行「[ProtocolRulesCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                  "最后一例查的是整个项目，项目本身不合规矩时它也会 FAIL。测试用的文件放在 Library/JunoFramework/ProtocolRulesCheck/，不进 git。";
            testProtocol.Doc = "docs/modules/network-and-login.md";
            tools.Add(testProtocol);
            var testToolList = ReadOnly("test.tool-list", MenuTestToolList, "自检工具", "立刻",
                "查工具清单本身：JunoFramework 菜单下每个工具都登记了、有说明和分类，要确认的工具写了会改什么、怎么撤销；每个工具写进了手册的某个流程，或者写了什么时候用；" +
                "工具一览 TestOutput/tool-list.md 是最新的。", CheckMenusMenu);
            testToolList.When = "加了、改了、删了 JunoFramework 菜单下的工具以后；改了流程文档以后。";
            testToolList.Result = "Console 里「[Tools] 工具清单和菜单一致：N 个工具，每个都有菜单、说明和分类。」；不一致是红字「[Tools] 工具清单和菜单不一致：…」逐条列出。" +
                                  "只差工具一览不是最新的：打开一次工具面板就会重新生成。";
            tools.Add(testToolList);
            var testBuildCheckTable = ReadOnly("test.build-check-table", MenuTestBuildCheckTable, "自检工具",
                "十几秒（要跑一遍 Luban、protoc，再跑代码、画质、表格、协议、Key 五项检查）",
                "出包检查表的正反例：表配置校验、包型/平台适用条件、三个 runner 的顺序和异常策略；单项检查工具和检查表的对应（同一底层检查）、菜单专用例外，" +
                "以及代码规矩、画质、表格、协议、Key 五项在当前项目状态下菜单结论和检查表结论一致。",
                BuildCheckTableCheckTest.Run);
            testBuildCheckTable.When = "平时不用点：改了出包检查表（BuildCheckTable/BuildCheckRunner/BuildCheckDefinitions）、三个入口的接线或单项检查映射以后点，全过才算没改坏。";
            testBuildCheckTable.Before = "退出 Play。五项一致性用的是当前项目状态：表格、协议、Addressables、画质设置要是正常的。";
            testBuildCheckTable.Result = "Console 里最后一行「[BuildCheckTableCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                         "五项一致性会真跑 Luban、protoc 和代码/画质/Key 检查，会写 Library/JunoFramework/TableSources.json、ProtocolSources.json（不进 git）。";
            testBuildCheckTable.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testBuildCheckTable);
            var testModuleResolver = ReadOnly("test.module-resolver", MenuTestModuleResolver, "自检工具", "十几秒",
                "模块配置的正反例：生产 JSON、所有 MOD-* 规则、editor-all 合成和 CLI 原子写。解析结果、规则 ID 和输入输出都要对上。",
                ModuleResolverCheckTest.Run);
            testModuleResolver.When = "平时不用点：改了模块清单 JunoFrameworkModules.json、模块解析（ModuleResolver/各条 MOD-* 规则）或 ProductBuildCli 以后点，全过才算没改坏。";
            testModuleResolver.Result = "Console 里最后一行「[ModuleResolverCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。";
            testModuleResolver.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testModuleResolver);
            var testBuildIntegration = ReadOnly("test.build-integration", MenuTestBuildIntegration, "自检工具", "十几秒",
                "构建接入的正反例：产品计划的分组是唯一来源、计划外分组临时排除并还原、update 语义、backend/产物审计和设置回滚。",
                () => BuildIntegrationCheckTest.Run());
            testBuildIntegration.When = "平时不用点：改了出包/完整构建的分组、分发、代码清单和设置回滚以后点，全过才算没改坏。";
            testBuildIntegration.Result = "Console 里最后一行「[BuildIntegrationCheckTest] 完成：PASS N / FAIL 0」就是全过；有没过的，最后一行会列出 FAIL 的条目。";
            testBuildIntegration.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testBuildIntegration);
            var testBoundaryConsumer = ReadOnly("test.boundary-consumer", MenuTestBoundaryConsumer, "自检工具", "几秒",
                "边界/消费者的正反例：游戏名单只来自 BuildPlan，facade、旧分发 fallback、热更顺序和源码扫描都不能读回旧来源；故意传旧文本时必须红。",
                BoundaryConsumerCheckTest.Run);
            testBoundaryConsumer.When = "平时不用点：改了 AssetConventions/CodeRules/TableRules 的名单来源、模块清单或消费者扫描以后点，全过才算没改坏。";
            testBoundaryConsumer.Result = "Console 里最后一行「[BoundaryConsumerCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。";
            testBoundaryConsumer.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testBoundaryConsumer);
            var testFacadeScope = ReadOnly("test.facade-scope", MenuTestFacadeScope, "自检工具", "几秒",
                "Facade 的正反例：产品 BuildPlanScope 期间 AssetConventions 的 ActivePlan、热更名单、常驻分组和分层优先读产品计划，scope 释放后回到 editor-all 快照。",
                () => FacadeScopePriorityCheckTest.Run());
            testFacadeScope.When = "平时不用点：改了 AssetConventions.ActivePlan 的优先级、BuildPlanScope 或 facade 消费者以后点，全过才算没改坏。";
            testFacadeScope.Result = "Console 里最后一行「[FacadeScopePriorityCheckTest] PASS N / FAIL 0」就是全过；有没过的，最后一行会列出 FAIL 的条目。";
            testFacadeScope.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testFacadeScope);
            var testBuildRestore = ReadOnly("test.build-restore", MenuTestBuildRestore, "自检工具", "几秒",
                "构建恢复的正反例：构建/补丁的全局状态恢复失败要汇总成 BUILD-RESTORE 并让构建/CLI 失败退出；Hosting 逐服务收集失败、宏/Android/PlayerBuild 状态各有失败注入；CLI 输出相对路径按项目根解析。",
                () => BuildRestoreCheckTest.Run());
            testBuildRestore.When = "平时不用点：改了构建/补丁的状态恢复、ProductBuildRunner 的 scope 释放或 ProductBuildCli 输出路径以后点，全过才算没改坏。";
            testBuildRestore.Result = "Console 里最后一行「[BuildRestoreCheckTest] 完成：PASS N / FAIL 0」就是全过；有没过的，最后一行会列出 FAIL 的条目。";
            testBuildRestore.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testBuildRestore);
            var testCapabilityConsistency = ReadOnly("test.capability-consistency", MenuTestCapabilityConsistency, "自检工具", "几秒",
                "测试能力映射的正反例：生成的 `TestCapabilityTable`、运行时 `TestCapabilities` 和 `JunoFrameworkModules.json` 的 `providesCapabilities` 对账；改名、缺模块、未知能力、生成表过期、单提供者/零提供者、临时 JSON/自定义路径负例都要红。",
                () => TestCapabilityConsistencyCheckTest.Run());
            testCapabilityConsistency.When = "平时不用点：改了模块的 `providesCapabilities`、模块清单或测试能力表生成逻辑以后点；生成表过期也会红，按提示重新生成。";
            testCapabilityConsistency.Result = "Console 里最后一行「[TestCapabilityConsistencyCheckTest] 完成：PASS N / FAIL 0」就是全过；有没过的，最后一行会列出 FAIL 的条目。";
            testCapabilityConsistency.Doc = "docs/modules/modularity-and-build.md";
            tools.Add(testCapabilityConsistency);
            var testRunWithOptionsState = ReadOnly("test.runwithoptions-state", MenuTestRunWithOptionsState, "自检工具", "几秒",
                "RunWithOptions 状态的正反例：产品模拟和负例调试钩子只对本次运行生效，运行结束后正常 Run 回到按程序集/编译宏推断，不沿用模拟的 profile/能力/Skip。",
                () => RunWithOptionsStateCheckTest.Run());
            testRunWithOptionsState.When = "平时不用点：改了 TestSuiteRegistry 的配置生命周期、SmokeTestRunner.Finish/ClearRunOverrides 或 RunWithOptions 以后点，全过才算没改坏。";
            testRunWithOptionsState.Result = "Console 里最后一行「[RunWithOptionsStateCheckTest] 完成：PASS N / FAIL 0」就是全过；有没过的，最后一行会列出 FAIL 的条目。";
            testRunWithOptionsState.Doc = "docs/modules/testing-and-dev-tools.md";
            tools.Add(testRunWithOptionsState);
            var testResourceMatrix = ReadOnly("test.resource-matrix", MenuTestResourceMatrix, "自检工具", "十几秒（含当前内容扫描和内存场景）",
                "资源完备矩阵的正反例：7 主状态和 5 发现逐类用合成数据断言红/报告边界；known/excluded/present-unreferenced/预算/重复候选只报告时总体必须 PASS；" +
                "空报告、覆盖分母对不上、分类丢行、expected 漂移、内存场景里的默认 Lit 必须 FAIL；再对当前内容核对 A1 计数、场景恢复和只读指纹。",
                ResourceMatrixCheckTest.Run);
            testResourceMatrix.When = "平时不用点：改了 ResourceMatrixCore/ResourceMatrixScanner/DefaultMaterialRules，或内容根、Addressables 分组、known-missing 注册表、expected 声明以后点，全过才算没改坏。";
            testResourceMatrix.Before = "退出 Play、场景都保存了（当前内容扫描要打开显式场景集）。";
            testResourceMatrix.Result = "Console 里最后一行「[ResourceMatrixCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                        "raw 日志写 TestOutput/CheckTests/test.resource-matrix.log（不进 git）。测试只在内存场景里注入默认材质，不写 Assets。";
            testResourceMatrix.Stops = "扫描异常、场景不能安全打开时红字记录并继续其余断言；退出 Play 前不跑当前内容扫描。";
            testResourceMatrix.Doc = "docs/modules/testing-and-dev-tools.md";
            tools.Add(testResourceMatrix);
            var testResourceMatrixFull = new Tool
            {
                Id = "test.resource-matrix-full",
                Menu = MenuTestResourceMatrixFull,
                Group = "自检工具",
                Kind = Kind.LocalState,
                Duration = "十秒上下（受控重导入临时夹具 + 真实 UI/音频规矩；本机约 9 秒）",
                Description = "资源完备矩阵 full 的正反例：注入临时坏 shader 和坏材质，确认 full 报红且报告里能定位到临时路径；" +
                              "4a 构建日志里的 4 条已知 shader message 按 shaderName + 归一化 shader 路径 + messagePattern 全部过滤为 known、不红，换消息、换 shader 名或换路径都要红；" +
                              "registry 缺失（KNOWN-SHADER-MISSING）和 ShaderUtil/日志无法归因（SHADER-MESSAGES-FAILED / IMPORT-UNATTRIBUTED）必须是 FAIL 类 problem；" +
                              "UI/音频规则 PASS/FAIL 带真实报告填进 validator-issues；场景恢复、effects 不是只读组合；preflight 的导入错误仍是 not-run。",
                When = "平时不用点：改了 ResourceMatrixFullCheck/known-shader 过滤/受控重导入，或 UiAssetRules/AudioRules 的聚合接线以后点，全过才算没改坏。",
                Before = "退出 Play、场景都保存了（测试会创建/删除临时 Assets 夹具、打开场景真实跑 UI/音频规矩、写 Library 和 raw 证据日志）。",
                Result = "Console 里最后一行「[ResourceMatrixFullCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                         "raw 日志写 TestOutput/CheckTests/test.resource-matrix-full.log（不进 git）。临时夹具和 .meta 测完删除，活动场景恢复，不留在 Assets。",
                Stops = "退出 Play、临时夹具创建/清理失败、场景不能安全恢复时红字记录并继续其余断言。",
                Doc = "docs/modules/testing-and-dev-tools.md",
                Changes = "临时创建并删除 Assets/__TmpResourceMatrixFullTest 下的坏 shader/坏材质（含 .meta）；打开场景跑 UI/音频规则后恢复活动场景；写 Library（重导入）和 TestOutput/CheckTests/test.resource-matrix-full.log；不改 Addressables/内容根/ProjectSettings。",
                Undo = "不用撤销：临时夹具测完自动删除，活动场景恢复；Library 删掉会自动重建；证据日志在 TestOutput/（不进 git），删了即可。",
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = ResourceMatrixFullCheckTest.Run,
            };
            tools.Add(testResourceMatrixFull);
            var testResourcePaths = ReadOnly("test.resource-paths", MenuTestResourcePaths, "自检工具", "一两秒",
                "稳定资源路径清单的正反例：先断言同一输入两次生成字节一致、expected 易变字段不参与规范化哈希、组哈希忽略条目顺序；" +
                "再分别注入 expected 12/707、AssetKeys/AssetLabels、canonical group、manifest-vs-live 四维漂移各一次，确认只有对应 EXPD-* 红；另查没有分组时 N/A、框架-only 副本仍生成 groups 段。",
                ResourcePathManifestCheckTest.Run);
            testResourcePaths.When = "平时不用点：改了 ResourcePathManifestCore/ResourcePathManifest/AssetKeysGenerator 的 key 规则，或内容根、expected、注册表清单格式以后点，全过才算没改坏。";
            testResourcePaths.Result = "Console 里最后一行「[ResourcePathManifestCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                       "raw 日志写 TestOutput/CheckTests/test.resource-path-manifest.log（不进 git）。注入只在内存快照里做，不写 Assets 和内容根。";
            testResourcePaths.Stops = "合成数据断言失败时继续跑其余断言，最后汇总；真实项目清单和 live 不一致会红，先跑生成菜单或查明内容变化。";
            testResourcePaths.Doc = "docs/modules/testing-and-dev-tools.md";
            tools.Add(testResourcePaths);
            var testEvidenceOverrides = ReadOnly("test.evidence-overrides-reset", MenuTestEvidenceOverrides, "自检工具", "二十秒（两次只读矩阵扫描，打开显式场景集）",
                "证据输出覆盖的正反例：静态证据根、环境变量证据根和资源矩阵报告目录的 using 作用域结束后恢复进入前的值；" +
                "菜单/构建入口先清掉遗留覆盖并报出清掉了什么；带覆盖调用只读矩阵入口时报告写到测试指定目录，入口返回后覆盖已清空、canonical 目录不变。",
                EvidenceOutputScopeCheckTest.Run);
            testEvidenceOverrides.When = "平时不用点：改了 CheckTestEvidence 的输出根解析、ResourceMatrixScanner 的报告目录覆盖，或资源矩阵菜单/构建入口的覆盖清理以后点，全过才算没改坏。";
            testEvidenceOverrides.Before = "退出 Play、场景都保存了（只读矩阵要打开显式场景集）；Addressables 设置要能加载。";
            testEvidenceOverrides.Result = "Console 里最后一行「[EvidenceOutputScopeCheckTest] ALL OK: N PASS, 0 FAIL」就是全过；有没过的，最后一行是红字「HAS FAILURES」，往上找 FAIL 那几行。" +
                                           "raw 日志写 TestOutput/CheckTests/test.evidence-overrides-reset.log（不进 git）。测试报告写在 TestOutput/CheckTests/evidence-scope/，不覆盖 canonical 矩阵报告。";
            testEvidenceOverrides.Stops = "扫描异常、场景不能安全打开时红字记录并继续其余断言；退出 Play 前不跑。";
            testEvidenceOverrides.Doc = "docs/modules/testing-and-dev-tools.md";
            tools.Add(testEvidenceOverrides);
            tools.Add(new Tool
            {
                Id = "test.create-large",
                Menu = MenuCreateLargeAsset,
                Group = "自检工具",
                Kind = Kind.ModifiesProject,
                Duration = "几秒",
                Description = "生成一个 60 MB 的测试资源（随机内容，压缩不掉），放进 Test 组、贴上标签 Preload_TestLarge，用来测大量下载：下载进度的显示、用手机流量下载前的询问（超过 50 MB 才问）。",
                When = "要测大量下载时。平时不用。",
                Result = $"Console 里「[Test] 已生成 {LargeTestContent.AssetPath}（60 MB…）…」。" +
                         "接下来：重新出开发包（或者完整构建），在开发包里点开发者面板 DEV → Tests & Scenes → Download Large Test Content 下载它。" +
                         "用完、提交前一定要点「删除大下载测试资源」：文件本身不进 git，但 Test 组的分组文件跟着变了。",
                Doc = "docs/modules/testing-and-dev-tools.md",
                Changes = $"{LargeTestContent.AssetPath}（60 MB，不进 git）和 Test 组里它的条目（分组文件进 git）",
                Undo = "点「删除大下载测试资源」删掉",
                GitPaths = new[] { "Assets/Data", "Assets/AddressableAssetsData/AssetGroups" },
                Action = LargeTestContent.Create,
            });
            tools.Add(new Tool
            {
                Id = "test.remove-large",
                Menu = MenuRemoveLargeAsset,
                Group = "自检工具",
                Kind = Kind.ModifiesProject,
                Duration = "几秒",
                Description = "删掉「创建大下载测试资源」生成的 60 MB 测试资源和它在 Test 组里的条目。标签 Preload_TestLarge 留着：下载时空的标签直接跳过。",
                When = "测完大量下载以后、提交之前。",
                Result = $"Console 里「[Test] 已删除 {LargeTestContent.AssetPath} 和它的 Addressables 条目…」。之后重新出包或完整构建，远程内容里就没有它了。",
                Doc = "docs/modules/testing-and-dev-tools.md",
                Changes = $"删除 {LargeTestContent.AssetPath}，改 Test 组的分组文件",
                Undo = "点「创建大下载测试资源」重新生成（内容和原来一样）",
                GitPaths = new[] { "Assets/Data", "Assets/AddressableAssetsData/AssetGroups" },
                Action = LargeTestContent.Remove,
            });
            tools.Add(new Tool
            {
                Id = "test.create-audio-bench",
                Menu = MenuCreateAudioBench,
                Group = "自检工具",
                Kind = Kind.ModifiesProject,
                Duration = "一两分钟（几十个声音文件按候选设置导入）",
                Description = "给声音选压缩设置时做对比用：把一批样本声音按各种候选设置各生成一份，放进 Test 组、写一份清单，给开发包里的声音测量工具量和听。",
                When = "换了一批声音素材、要重新定声音的压缩设置时。平时不用。",
                Before = "退出 Play；样本放在 TestOutput/AudioBench/samples/（工程里的几个音效和合成音乐之外，另外下载的免费素材；这个文件夹不进 git，换了电脑要重新放）。",
                Result = "Console 里「[AudioBench] 已生成 N 个测量资源（…）…」。接下来：重新出开发包，在开发者面板的 Benchmarks 组里点 Audio Benchmark（量包大小、加载用时、内存、CPU）、" +
                         "Audio Listen（逐个试听）。用完、提交前一定要点「删除声音测量资源」。",
                Stops = "缺样本时中止，红字「[AudioBench] 生成中止：缺样本…」列出缺哪些。",
                Doc = "docs/modules/audio.md",
                Changes = $"{AssetConventions.AudioBenchFolder}（不进 git）和 Test 组的分组文件",
                Undo = "点「删除声音测量资源」删掉",
                GitPaths = new[] { "Assets/AddressableAssetsData/AssetGroups" },
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = AudioBenchContent.Create,
            });
            tools.Add(new Tool
            {
                Id = "test.remove-audio-bench",
                Menu = MenuRemoveAudioBench,
                Group = "自检工具",
                Kind = Kind.ModifiesProject,
                Duration = "几秒",
                Description = "删掉「创建声音测量资源」生成的东西：Test 组里的条目和整个测量资源文件夹。",
                When = "量完、听完以后，提交之前。",
                Before = "退出 Play。",
                Result = "Console 里「[AudioBench] 已删除声音测量资源（…）」。之后重新出包或完整构建，远程内容里就没有它们了。",
                Doc = "docs/modules/audio.md",
                Changes = $"删除 {AssetConventions.AudioBenchFolder}，改 Test 组的分组文件",
                Undo = "点「创建声音测量资源」重新生成",
                GitPaths = new[] { "Assets/AddressableAssetsData/AssetGroups" },
                Blocker = () => EditorApplication.isPlayingOrWillChangePlaymode ? "先退出 Play。" : null,
                Action = AudioBenchContent.Remove,
            });
            return tools;
        }

        static Tool ReadOnly(string id, string menu, string group, string duration, string description, Action action) => new Tool
        {
            Id = id,
            Menu = menu,
            Group = group,
            Kind = Kind.ReadOnly,
            Duration = duration,
            Description = description,
            Action = action,
        };

        /// <summary>平台名是不是拉丁字母开头（中文句子里前后要加空格："出一个 Windows 开发包"、"出一个安卓开发包"）。</summary>
        static bool IsLatin(string name) => name.Length > 0 && name[0] < 0x80;

        public static string PlatformName(BuildTarget target) =>
            target == BuildTarget.StandaloneWindows64 ? "Windows" : target == BuildTarget.Android ? "安卓" : target.ToString();

        /// <summary>切到这个平台的菜单。</summary>
        public static string SwitchMenuFor(BuildTarget target) =>
            target == BuildTarget.StandaloneWindows64 ? MenuSwitchWindows : target == BuildTarget.Android ? MenuSwitchAndroid : MenuSwitchWebGL;

        /// <summary>出这个平台这种包的菜单。</summary>
        public static string BuildMenuFor(BuildTarget target, bool development, bool localTest)
        {
            if (target == BuildTarget.Android) return development ? MenuBuildAndroidDev : localTest ? MenuBuildAndroidLocal : MenuBuildAndroidRelease;
            if (target == BuildTarget.WebGL) return development ? MenuBuildWebGLDev : localTest ? MenuBuildWebGLLocal : MenuBuildWebGLRelease;
            return development ? MenuBuildWindowsDev : localTest ? MenuBuildWindowsLocal : MenuBuildWindowsRelease;
        }

        static string PlatformBlocker(BuildTarget target)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return "先退出 Play 再出包。";
            var current = EditorUserBuildSettings.activeBuildTarget;
            if (current == target) return null;
            return $"当前平台是 {PlatformName(current)}，出这个包要先切换平台：菜单 {SwitchMenuFor(target)}，等导入、编译结束再出包。";
        }

        static string ActiveProfile()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            return settings == null ? "?" : settings.profileSettings.GetProfileName(settings.activeProfileId);
        }

        static string ProfileDetails() =>
            $"当前平台：{PlatformName(EditorUserBuildSettings.activeBuildTarget)}；active profile：{ActiveProfile()}；版本号：{PlayerSettings.bundleVersion}";

        static string ProductionHazard() => ActiveProfile() == AssetConventions.ProductionProfile
            ? "active profile 是 Production：会改正式发布用的远程内容（ServerData/Production/<平台>/）和内容状态存档。上一版会先备份到 Backups/，但已经上传到 CDN 的内容不会跟着变。"
            : null;

        // ---- 执行 ----

        /// <summary>
        /// 执行一个工具。confirm：按分类弹确认框（菜单、工具面板）；自动化传 false（batch mode 下也不弹）。
        /// 真正的执行放到下一次编辑器 update。返回是否排上了执行（被拦下、取消时返回 false）。
        /// </summary>
        public static bool Run(string id, bool confirm = true)
        {
            var tool = Get(id);
            bool interactive = confirm && !Application.isBatchMode;
            string blocker = tool.Blocker?.Invoke();
            if (blocker != null)
            {
                Debug.LogWarning($"[Tools] 没有执行「{tool.Title}」：{blocker}");
                if (interactive) EditorUtility.DisplayDialog(tool.Title, blocker, "知道了");
                return false;
            }
            if (interactive && tool.NeedsConfirm && !Confirm(tool)) return false;

            EditorApplication.CallbackFunction run = null;
            run = () =>
            {
                EditorApplication.update -= run;
                try
                {
                    tool.Action();
                }
                catch (Exception e)
                {
                    Debug.LogError($"[Tools] 「{tool.Title}」出错：{e}");
                }
            };
            EditorApplication.update += run;
            return true;
        }

        static bool Confirm(Tool tool)
        {
            string message = ConfirmMessage(tool, out string title, out string hazard);
            if (!EditorUtility.DisplayDialog(title, message, "执行", "取消")) return false;
            if (hazard == null) return true;
            // 第二次确认：默认按钮是"取消"，回车不会执行。
            return !EditorUtility.DisplayDialog($"再确认一次：{tool.Title}", hazard + "\n\n确定要继续吗？", "取消", "继续执行");
        }

        /// <summary>确认框的标题和内容；hazard 不为 null 时要确认第二次（内容是第二次确认框的说明）。拆出来是为了能不弹框检查文字。</summary>
        public static string ConfirmMessage(Tool tool, out string title, out string hazard)
        {
            var lines = new List<string> { tool.Description, "" };
            if (!string.IsNullOrEmpty(tool.Before)) lines.Add($"点之前要满足：{tool.Before}");
            if (!string.IsNullOrEmpty(tool.Changes)) lines.Add($"会改 / 覆盖：{tool.Changes}");
            if (!string.IsNullOrEmpty(tool.Undo)) lines.Add($"怎么撤销：{tool.Undo}");
            if (!string.IsNullOrEmpty(tool.Duration)) lines.Add($"大概要：{tool.Duration}");
            string details = tool.Details?.Invoke();
            if (!string.IsNullOrEmpty(details)) lines.Add(details);
            if (tool.GitPaths != null)
            {
                var dirty = GitDirty(tool.GitPaths);
                if (dirty.Count > 0)
                    lines.Add($"\n注意：这些文件本来就有没提交的改动，执行后会和新的改动混在一起（建议先提交）：\n{string.Join("\n", dirty.Take(8))}" +
                              (dirty.Count > 8 ? $"\n…（一共 {dirty.Count} 个）" : ""));
            }
            hazard = tool.Hazard?.Invoke();
            if (tool.Kind == Kind.Irreversible && hazard == null) hazard = "这个操作难以挽回。";
            title = $"{tool.Title}（{KindLabel(hazard != null ? Kind.Irreversible : tool.Kind)}）";
            return string.Join("\n", lines);
        }

        /// <summary>
        /// 工具清单和菜单是否一致：清单里每个工具都有菜单、说明、分组（工具面板认识的）和大概多久，要确认的写了会改什么和怎么撤销；
        /// JunoFramework/ 下每个菜单（工具面板除外）都在清单里，id 不重复。新加菜单忘了登记进清单（就没有说明、不走确认）时，这里会报出来。
        /// 有开发者手册时还查：工作流文档读得出来、里面写的菜单都在清单里；每个工具写进了某个流程或写了什么时候用；
        /// 工具一览 TestOutput/tool-list.md 是最新的。
        /// </summary>
        public static List<string> CheckMenusMatchTools()
        {
            var menus = new List<string>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name.StartsWith("JunoFramework")))
            foreach (var type in assembly.GetTypes())
            foreach (var method in type.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
            foreach (MenuItem attribute in method.GetCustomAttributes(typeof(MenuItem), false))
                if (!attribute.validate && attribute.menuItem.StartsWith(Root)) menus.Add(attribute.menuItem);

            var problems = new List<string>();
            var toolMenus = new HashSet<string>(All.Select(t => t.Menu));
            problems.AddRange(menus.Where(m => m != MenuPanel && !toolMenus.Contains(m)).Select(m => $"菜单 {m} 不在工具清单里（JunoFrameworkTools.CreateTools）：没有说明，也不走确认"));
            problems.AddRange(toolMenus.Where(m => !menus.Contains(m)).Select(m => $"工具清单里的 {m} 没有对应的菜单"));
            problems.AddRange(All.GroupBy(t => t.Id).Where(g => g.Count() > 1).Select(g => $"工具 id {g.Key} 重复"));
            problems.AddRange(All.Where(t => string.IsNullOrEmpty(t.Description) || string.IsNullOrEmpty(t.Duration)).Select(t => $"{t.Menu} 没写说明或大概多久"));
            problems.AddRange(All.Where(t => !ToolWindow.GroupOrder.Contains(t.Group)).Select(t => $"{t.Menu} 的分组 {t.Group} 不在工具面板的分组里（ToolWindow.GroupOrder）"));
            problems.AddRange(All.Where(t => t.NeedsConfirm && (string.IsNullOrEmpty(t.Changes) || string.IsNullOrEmpty(t.Undo)))
                .Select(t => $"{t.Menu} 要确认，但没写会改什么或怎么撤销"));
            // 流程文档和工具一览（没有流程文档时不查）
            if (ToolFlows.Files().Length > 0)
            {
                problems.AddRange(ToolFlows.Problems);
                problems.AddRange(All.Where(t => ToolFlows.UsesOf(t).Count == 0 && string.IsNullOrEmpty(t.When))
                    .Select(t => $"{t.Menu} 没写进任何流程（{ToolFlows.ManualFolder}/{ToolFlows.FilePattern}），也没写什么时候用（When）"));
                string listProblem = ToolListExport.Problem();
                if (listProblem != null) problems.Add(listProblem);
            }
            return problems;
        }

        static void CheckMenusMenu()
        {
            var problems = CheckMenusMatchTools();
            if (problems.Count == 0) Debug.Log($"[Tools] 工具清单和菜单一致：{All.Count} 个工具，每个都有菜单、说明和分类。");
            else Debug.LogError("[Tools] 工具清单和菜单不一致：\n- " + string.Join("\n- ", problems));
        }

        /// <summary>这些路径下 git 里没提交的改动（git status --porcelain 的行）。没有 git、出错、5 秒没回来时返回空。</summary>
        public static List<string> GitDirty(IEnumerable<string> paths)
        {
            var result = new List<string>();
            try
            {
                string args = "status --porcelain -- " + string.Join(" ", paths.Select(p => $"\"{p}\""));
                using (var process = Process.Start(new ProcessStartInfo("git", args)
                       {
                           WorkingDirectory = Path.GetDirectoryName(Application.dataPath),
                           UseShellExecute = false,
                           CreateNoWindow = true,
                           RedirectStandardOutput = true,
                           RedirectStandardError = true,
                       }))
                {
                    if (process == null) return result;
                    // 两条流都异步读（只同步读 stdout 的话，git 往 stderr 写满缓冲区时两边互相等），超时就结束它
                    var output = process.StandardOutput.ReadToEndAsync();
                    var errors = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(5000))
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { /* 刚好退出了 */ }
                        return result;
                    }
                    process.WaitForExit();
                    _ = errors.Result;
                    result.AddRange(output.Result.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0));
                }
            }
            catch (Exception)
            {
                // 没装 git 就不提醒
            }
            return result;
        }

        // ---- 菜单（路径和顺序；执行都走 Run，按分类确认） ----
        // priority 相差 11 以上时 Unity 在两项之间加分隔线。

        [MenuItem(MenuPanel, false, 0)] static void MenuOpenPanel() => ToolWindow.Open();

        [MenuItem(MenuBuildWindowsDev, false, 100)] static void BuildWindowsDevMenu() => Run("build.windows.dev");
        [MenuItem(MenuBuildWindowsDevOffline, false, 103)] static void M74() => Run("build.windows.dev.offline");
        [MenuItem(MenuBuildAndroidDev, false, 101)] static void M2() => Run("build.android.dev");
        [MenuItem(MenuBuildWebGLDev, false, 102)] static void M3() => Run("build.webgl.dev");
        [MenuItem(MenuBuildWindowsLocal, false, 120)] static void M4() => Run("build.windows.local");
        [MenuItem(MenuBuildWindowsLocalOffline, false, 123)] static void M75() => Run("build.windows.local.offline");
        [MenuItem(MenuBuildAndroidLocal, false, 121)] static void M5() => Run("build.android.local");
        [MenuItem(MenuBuildWebGLLocal, false, 122)] static void M6() => Run("build.webgl.local");
        [MenuItem(MenuBuildWindowsRelease, false, 140)] static void M7() => Run("build.windows.release");
        [MenuItem(MenuBuildAndroidRelease, false, 141)] static void M8() => Run("build.android.release");
        [MenuItem(MenuBuildWebGLRelease, false, 142)] static void M9() => Run("build.webgl.release");
        [MenuItem(MenuSwitchWindows, false, 160)] static void M10() => Run("switch.windows");
        [MenuItem(MenuSwitchAndroid, false, 161)] static void M11() => Run("switch.android");
        [MenuItem(MenuSwitchWebGL, false, 162)] static void M12() => Run("switch.webgl");
        [MenuItem(MenuApplyOrientation, false, 190)] static void M44() => Run("screen.orientation");

        [MenuItem(MenuContentFullBuild, false, 200)] static void M13() => Run("content.full");
        [MenuItem(MenuContentUpdate, false, 201)] static void M14() => Run("content.update");
        [MenuItem(MenuApplyRemoteSettings, false, 220)] static void M15() => Run("content.apply-remote");
        [MenuItem(MenuAppUpdate, false, 230)] static void M62() => Run("content.app-update");

        [MenuItem(MenuServerStartDev, false, 300)] static void M16() => Run("server.start.dev");
        [MenuItem(MenuServerStartRelease, false, 301)] static void M17() => Run("server.start.release");
        [MenuItem(MenuServerStop, false, 302)] static void M18() => Run("server.stop");
        [MenuItem(MenuServerStatus, false, 303)] static void M19() => Run("server.status");
        // "Play 时从 Boot 场景开始"的菜单在 PlayFromBoot 里（要显示勾选），priority 320。

        [MenuItem(MenuConvertProtocol, false, 350)] static void M56() => Run("proto.convert");
        [MenuItem(MenuGameServerStart, false, 360)] static void M59() => Run("gameserver.start");
        [MenuItem(MenuGameServerStop, false, 361)] static void M60() => Run("gameserver.stop");
        [MenuItem(MenuGameServerStatus, false, 362)] static void M61() => Run("gameserver.status");
        // "进 Play 时自动启动游戏服务器"的菜单在 GameServer 里（要显示勾选），priority 363。

        [MenuItem(MenuCheckRelease, false, 400)] static void M20() => Run("check.release");
        [MenuItem(MenuCheckCode, false, 420)] static void M21() => Run("check.code");
        [MenuItem(MenuCheckDuplicates, false, 421)] static void M22() => Run("check.duplicates");
        [MenuItem(MenuCheckUiAssets, false, 422)] static void M23() => Run("check.ui-assets");
        [MenuItem(MenuCheckUiText, false, 423)] static void M24() => Run("check.ui-text");
        [MenuItem(MenuCheckKeys, false, 424)] static void M25() => Run("check.keys");
        [MenuItem(MenuCheckUiLayout, false, 425)] static void M46() => Run("check.ui-layout");
        [MenuItem(MenuUiLayoutSheets, false, 426)] static void M47() => Run("check.ui-layout-sheets");
        [MenuItem(MenuCheckAudio, false, 427)] static void M49() => Run("check.audio");
        [MenuItem(MenuCheck3DAssets, false, 433)] static void M83() => Run("check.3d-assets");
        [MenuItem(MenuCheckTables, false, 428)] static void M54() => Run("check.tables");
        [MenuItem(MenuCheckProtocol, false, 429)] static void M57() => Run("check.protocol");
        [MenuItem(MenuCheckAndroidSdk, false, 430)] static void M65() => Run("check.android-sdk");
        [MenuItem(MenuCheckInput, false, 431)] static void M66() => Run("check.input");
        [MenuItem(MenuCheckQuality, false, 432)] static void M68() => Run("check.quality");
        [MenuItem(MenuCheckDependencies, false, 434)] static void M86() => Run("check.dependencies");
        [MenuItem(MenuCheckDependenciesAll, false, 435)] static void M87() => Run("check.dependencies-all");
        [MenuItem(MenuCheckDependenciesBuild, false, 436)] static void M88() => Run("check.dependencies-build");
        [MenuItem(MenuCheckResourceMatrix, false, 437)] static void M89() => Run("check.resource-matrix");
        [MenuItem(MenuCheckResourceMatrixFull, false, 439)] static void M94() => Run("check.resource-matrix-full");
        [MenuItem(MenuCheckResourcePaths, false, 438)] static void M91() => Run("check.resource-paths");

        [MenuItem(MenuOrganizeAtlases, false, 500)] static void M26() => Run("res.organize-atlases");
        [MenuItem(MenuRestoreAtlasOvershoot, false, 502)] static void M98() => Run("res.restore-atlas-overshoot");
        [MenuItem(MenuPreviewAtlases, false, 501)] static void M27() => Run("res.preview-atlases");
        [MenuItem(MenuCollectChars, false, 520)] static void M28() => Run("res.collect-chars");
        [MenuItem(MenuClearFontData, false, 521)] static void M29() => Run("res.clear-font-data");
        [MenuItem(MenuGenerateKeys, false, 540)] static void M30() => Run("res.generate-keys");
        [MenuItem(MenuGenerateResourcePaths, false, 541)] static void M92() => Run("res.generate-resource-paths");
        [MenuItem(MenuOrganizeScreenFit, false, 545)] static void M45() => Run("res.screen-fit");
        [MenuItem(MenuOrganizeAudio, false, 550)] static void M50() => Run("res.organize-audio");
        [MenuItem(MenuOrganizeButtonSounds, false, 551)] static void M51() => Run("res.button-sounds");
        [MenuItem(MenuConvertTables, false, 552)] static void M53() => Run("res.convert-tables");
        // "已加载资源窗口"的菜单在 AssetDebugWindow 里（它在另一个程序集），priority 560。

        [MenuItem(MenuTestCodeRules, false, 900)] static void M31() => Run("test.code-rules");
        [MenuItem(MenuTestSceneCamera, false, 901)] static void M32() => Run("test.scene-camera");
        [MenuItem(MenuTestUiAssets, false, 902)] static void M33() => Run("test.ui-assets");
        [MenuItem(MenuTestAtlasOrganizer, false, 903)] static void M34() => Run("test.atlas-organizer");
        [MenuItem(MenuTestUiText, false, 904)] static void M35() => Run("test.ui-text");
        [MenuItem(MenuTestDistribution, false, 905)] static void M42() => Run("test.distribution");
        [MenuItem(MenuTestPatch, false, 906)] static void M43() => Run("test.patch");
        [MenuItem(MenuTestPatchManifest, false, 916)] static void M72() => Run("test.patch-manifest");
        [MenuItem(MenuTestUiLayout, false, 907)] static void M48() => Run("test.ui-layout");
        [MenuItem(MenuTestAudio, false, 908)] static void M52() => Run("test.audio");
        [MenuItem(MenuTest3DAssets, false, 927)] static void M84() => Run("test.3d-assets");
        [MenuItem(MenuTestLayerPhysics, false, 932)] static void M85() => Run("test.layer-physics");
        [MenuItem(MenuTestResourceMatrix, false, 933)] static void M90() => Run("test.resource-matrix");
        [MenuItem(MenuTestResourcePaths, false, 934)] static void M93() => Run("test.resource-paths");
        [MenuItem(MenuTestResourceMatrixFull, false, 935)] static void M95() => Run("test.resource-matrix-full");
        [MenuItem(MenuTestEvidenceOverrides, false, 936)] static void M96() => Run("test.evidence-overrides-reset");
        [MenuItem(MenuTestTables, false, 909)] static void M55() => Run("test.tables");
        [MenuItem(MenuTestProtocol, false, 910)] static void M58() => Run("test.protocol");
        [MenuItem(MenuTestInput, false, 912)] static void M67() => Run("test.input");
        [MenuItem(MenuTestQuality, false, 913)] static void M69() => Run("test.quality");
        [MenuItem(MenuTestUiBuilder, false, 914)] static void M70() => Run("test.ui-builder");
        [MenuItem(MenuTestUiCompare, false, 915)] static void M71() => Run("test.ui-compare");
        [MenuItem(MenuTestToolList, false, 911)] static void M38() => Run("test.tool-list");
        [MenuItem(MenuTestBuildCheckTable, false, 917)] static void M73() => Run("test.build-check-table");
        [MenuItem(MenuTestModuleResolver, false, 918)] static void M76() => Run("test.module-resolver");
        [MenuItem(MenuTestBuildIntegration, false, 919)] static void M77() => Run("test.build-integration");
        [MenuItem(MenuTestBoundaryConsumer, false, 922)] static void M78() => Run("test.boundary-consumer");
        [MenuItem(MenuTestFacadeScope, false, 923)] static void M79() => Run("test.facade-scope");
        [MenuItem(MenuTestBuildRestore, false, 924)] static void M80() => Run("test.build-restore");
        [MenuItem(MenuTestCapabilityConsistency, false, 925)] static void M81() => Run("test.capability-consistency");
        [MenuItem(MenuTestRunWithOptionsState, false, 926)] static void M82() => Run("test.runwithoptions-state");
        [MenuItem(MenuCreateLargeAsset, false, 920)] static void M36() => Run("test.create-large");
        [MenuItem(MenuRemoveLargeAsset, false, 921)] static void M37() => Run("test.remove-large");
        [MenuItem(MenuCreateAudioBench, false, 930)] static void M63() => Run("test.create-audio-bench");
        [MenuItem(MenuRemoveAudioBench, false, 931)] static void M64() => Run("test.remove-audio-bench");
    }
}
