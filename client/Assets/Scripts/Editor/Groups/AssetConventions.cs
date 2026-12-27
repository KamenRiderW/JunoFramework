using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 资源 key/分组/文件夹/导入格式规范和分发常量的静态定义；热更、常驻/按需层和分发以 BuildPlan 为准，只有无计划的旧入口/测试才回退框架默认值。
    /// 规范全文见 docs/modules/assets-and-hot-update.md（分组、key、label）、docs/decisions/asset-groups-distribution-hot-update.md（分层和分发方式）等；构建在开发者手册 docs/modules/modularity-and-build.md。
    /// </summary>
    public static class AssetConventions
    {
        /// <summary>
        /// key 的第一段。新增类别：在这里加一项，并在 docs/modules/assets-and-hot-update.md 的"类别"一节补一行说明；生成器不需要改。
        /// </summary>
        public static readonly string[] KeyCategories =
        {
            "UI", "Char", "FX", "Env", "Prop", "Anim", "Timeline", "Audio", "Input", "Scene", "Config", "Shader", "Test", "Code",
        };

        /// <summary>固定名字的分组。</summary>
        public static readonly string[] FixedGroups = { "Boot", "Common", "UI", "Config", "Test", "Code" };

        /// <summary>带后缀的分组前缀，形如 Scene_Forest。</summary>
        public static readonly string[] GroupPrefixes = { "UI", "Scene", "Battle", "Shared" };

        /// <summary>
        /// 生产 Addressables 设置资产。AssetKeysGenerator 只从这份设置生成常量；临时夹具把默认设置切成别的资产时，
        /// 生成器跳过，免得把夹具的 key 写进业务常量。别的项目拷走框架后如果移动了这份资产，改这里。
        /// </summary>
        public const string AddressableSettingsPath = "Assets/AddressableAssetsData/AddressableAssetSettings.asset";

        /// <summary>Addressables 自带的分组，不检查名字，也不参与 key 生成。</summary>
        public const string BuiltInGroup = "Built In Data";

        /// <summary>新资源默认会落进这里，规范要求它保持为空。</summary>
        public const string DefaultGroup = "Default Local Group";

        public const string TestGroup = "Test";
        public const string TestCategory = "Test";

        // ---- 代码热更新（docs/modules/assets-and-hot-update.md）----

        /// <summary>
        /// 代码分组：代码清单、热更 DLL、补充元数据用的随包 DLL。启动层（永远进包），项目里是空的，出包、完整构建、热更构建时由 CodeBuild 生成文件、临时登记进来。
        /// 变了（热更构建）走进包内容的补丁。
        /// </summary>
        public const string CodeGroup = "Code";

        /// <summary>Code 分组里的 key 都是 Code/ 开头（JunoFramework.Game.FrameworkKeys.CodePrefix）。</summary>
        public const string CodeCategory = "Code";

        /// <summary>
        /// 热更程序集的读取口（A-4 facade）：产品构建期间读 BuildPlanScope 持有的产品计划，Editor 里读 EditorAllSnapshot
        /// 的 editor-all 计划；两人都没有时才用下面的框架默认名单。游戏名单不再写在这个文件里，只写 ProjectSettings/JunoFrameworkModules.json。
        /// 按加载顺序（被引用的在前）；DevOnly 的只在开发包里（编译开关 UNITY_EDITOR || DEVELOPMENT_BUILD）。
        /// 协议（JunoFramework.Protocol）和共用规则（JunoFramework.Shared）随包：协议改动一律发新版本、不走热更（docs/decisions/protocol-tables-and-server.md）。
        /// 旧入口兼容说明：数据来源见 docs/modules/modularity-and-build.md 的「模块与产品」；加游戏热更程序集改 JSON，不改这里。
        /// </summary>
        public static (string Name, bool DevOnly)[] HotAssemblies
        {
            get
            {
                BuildPlan plan = ActivePlan;
                List<BuildPlanHotEntry> hotOrder = plan?.HotUpdate?.HotOrder;
                if (hotOrder == null) return FrameworkHotAssemblies;
                var result = new (string Name, bool DevOnly)[hotOrder.Count];
                for (int i = 0; i < hotOrder.Count; i++)
                    result[i] = (hotOrder[i].Name, hotOrder[i].DevOnly);
                return result;
            }
        }

        /// <summary>框架默认热更名单（只在没有任何 BuildPlan 快照时使用；项目里不再加游戏程序集）。</summary>
        static readonly (string Name, bool DevOnly)[] FrameworkHotAssemblies =
        {
            ("JunoFramework.Game.Hot", false),
            ("JunoFramework.Dev.Hot", true),
            ("JunoFramework.Tests.Framework", true),
        };

        /// <summary>当前生效的 BuildPlan：产品构建读 scope，Editor 里读 editor-all 快照（A-4 单所有者）。</summary>
        internal static BuildPlan ActivePlan => BuildPlanScope.Current?.Plan ?? EditorAllSnapshot.Plan;

        public static bool IsHotAssembly(string name)
        {
            (string Name, bool DevOnly)[] hot = HotAssemblies;
            for (int i = 0; i < hot.Length; i++)
            {
                if (string.Equals(hot[i].Name, name, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        // ---- 场景 ----

        /// <summary>唯一留在 Build Settings 里的场景（随包，带着 Loading 界面），不能是 Addressable。其余场景都走 Addressables。</summary>
        public const string BootScenePath = "Assets/Scenes/Boot.unity";

        /// <summary>业务场景的 key 类别（Scene/Main），放 Scene_ 开头的分组；测试场景用 Test/ 开头的 key，放 Test 组。</summary>
        public const string SceneCategory = "Scene";
        public const string SceneGroupPrefix = "Scene_";
        public const string SceneFileExtension = ".unity";

        public static bool IsSceneFile(string assetPath) => assetPath != null && assetPath.EndsWith(SceneFileExtension, StringComparison.OrdinalIgnoreCase);

        // ---- 动画和 Timeline（4a/P3）----

        /// <summary>动画片段的 key 类别（Anim/…）。只给动画本身：.anim 文件，或带 AnimationClip 的模型文件（GameKit 的动画在 FBX 里）。</summary>
        public const string AnimCategory = "Anim";

        /// <summary>Timeline 资产的 key 类别（Timeline/…）。只给 .playable 文件（TimelineAsset）。</summary>
        public const string TimelineCategory = "Timeline";

        public const string AnimationClipFileExtension = ".anim";
        public const string TimelineFileExtension = ".playable";

        /// <summary>是不是 .anim 动画片段文件（模型文件里的 AnimationClip 另按模型导入器判断）。</summary>
        public static bool IsAnimationClipFile(string assetPath) =>
            assetPath != null && assetPath.EndsWith(AnimationClipFileExtension, StringComparison.OrdinalIgnoreCase);

        /// <summary>是不是 .playable Timeline 资产文件。</summary>
        public static bool IsTimelineFile(string assetPath) =>
            assetPath != null && assetPath.EndsWith(TimelineFileExtension, StringComparison.OrdinalIgnoreCase);

        // ---- 本地 / 远程（第 10 项）----

        /// <summary>
        /// 启动层（第 13 项）：永远随包的分组（用 Local 模板，Cannot Change Post Release；发版后变了的走进包内容的补丁）。
        /// 项目里的分组设置是基准：这些进包，其余分组都放远程、可热更（用 Remote 模板），和网页式一样；
        /// 其他分发方式在构建时临时切换（ContentDistribution），不改项目里的设置。
        /// </summary>
        public static readonly string[] LocalGroups = { "Boot", CodeGroup };

        public const string LocalTemplate = "Local";
        public const string RemoteTemplate = "Remote";

        public const string LocalBuildPath = "Local.BuildPath";
        public const string LocalLoadPath = "Local.LoadPath";
        public const string RemoteBuildPath = "Remote.BuildPath";
        public const string RemoteLoadPath = "Remote.LoadPath";

        /// <summary>远程组里 Addressables 自带的单个请求重试次数和超时（秒）。整个下载操作上的重试在游戏层（RemoteContent）。</summary>
        public const int RemoteRetryCount = 3;
        public const int RemoteTimeoutSeconds = 30;

        /// <summary>开发用 profile（Addressables 自带的 Default，远程地址指向 Editor 内置的 Hosting Service）。</summary>
        public const string DevelopmentProfile = "Default";

        /// <summary>
        /// 开发 profile 的远程地址用回环地址：Editor、本机的 Windows 包和浏览器直接连；安卓测试机用 adb reverse tcp:端口 tcp:端口 经 USB 转发。
        /// 不用 Addressables 默认的 [PrivateIpAddress]：这台机器上它取到的是代理软件的虚拟网卡地址，手机连不上（第 11 项）。
        /// </summary>
        public const string DevelopmentRemoteLoadPath = "http://127.0.0.1:[HostingServicePort]";

        /// <summary>正式发布用 profile。CDN 地址还没定，先用占位地址；占位地址没替换时完整构建会中止。</summary>
        public const string ProductionProfile = "Production";

        /// <summary>.invalid 是保留域名，一定解析不了，漏换也不会误连到别人的服务器。</summary>
        public const string CdnPlaceholderHost = "cdn.invalid";
        public const string ProductionRemoteLoadPath = "https://" + CdnPlaceholderHost + "/[BuildTarget]";
        public const string ProductionRemoteBuildPath = "ServerData/Production/[BuildTarget]";

        /// <summary>Editor 内置 Hosting Service 的名字（开发 profile 的远程地址指向它）。</summary>
        public const string HostingServiceName = "Local Hosting";

        /// <summary>
        /// 每次完整构建后，内容状态文件（addressables_content_state.bin）按 [BuildTarget]/[profile]/[分发方式]/[版本号] 存档到这里
        /// （项目根目录下；Production 的进 git，开发用的 Default 不进），
        /// 热更构建以它为依据。Addressables 自己写出的那份放在 Library 里（ContentStateBuildPath），只是中间产物。
        /// </summary>
        public const string ContentStateArchiveFolder = "ContentState";
        public const string ContentStateWorkingPath = "Library/JunoFramework/ContentState/[BuildTarget]";
        public const string ContentStateFileName = "addressables_content_state.bin";

        /// <summary>发版信息（ReleaseInfo）：Boot 场景的 hash、进包内容的大小、表格的结构 hash、协议版本和每个 .proto 的 hash，和内容状态存档放在一起。</summary>
        public const string ReleaseInfoFileName = "release_info.json";

        // ---- 进包内容的补丁热更（ContentPatch）----

        /// <summary>热更构建时临时建的补丁分组：Patch_ + 原分组名（构建完删掉）。正式分组不能用这个前缀。</summary>
        public const string PatchGroupPrefix = "Patch_";

        /// <summary>补丁总量超过进包内容的这个比例时醒目警告（这时发新版本通常更合适），不中止。</summary>
        public const double PatchWarnRatio = 0.3;

        // ---- 界面图、图集、字体（docs/modules/ui-system.md）----

        /// <summary>常驻共享的分组：公共图集、主字体、文字样式表、全局音效表、输入配置放这里。图集、字体不打 Preload_ label（界面资源规矩），跟着引用它们的资源一起下载、加载。</summary>
        public const string CommonGroup = "Common";

        /// <summary>界面用的图（面板、按钮、图标）。被正式内容用到的必须在一个图集里（UiAssetRules）。</summary>
        public const string UiTexturesFolder = "Assets/Textures/UI/";

        /// <summary>图集文件放这里，每个分组一个（AtlasPathFor），由 UiAtlasOrganizer 按界面实际用到的图自动整理。</summary>
        public const string UiAtlasFolder = "Assets/Textures/UI/Atlases/";

        /// <summary>
        /// 大插画、背景图：不进图集，单独进包；平台格式同 AtlasFormats（整理图集时一起设好），用到的图边长要是 4 的倍数
        /// （DXT / Crunch 的要求，否则在 Windows、WebGL 上不压缩）。两个以上分组用同一张大图时由重复打包检查拦下。
        /// </summary>
        public const string UiLargeFolder = "Assets/Textures/UI/Large/";

        public const string AtlasExtension = ".spriteatlasv2";

        static readonly string[] AtlasExtensions = { ".spriteatlas", AtlasExtension };
        static readonly string[] TextureExtensions = { ".png", ".jpg", ".jpeg", ".psd", ".tga", ".tif", ".tiff", ".exr", ".hdr" };

        public static bool IsAtlasFile(string assetPath) => HasExtension(assetPath, AtlasExtensions);

        public static bool IsTextureFile(string assetPath) => HasExtension(assetPath, TextureExtensions);

        /// <summary>要进图集的界面图：Assets/Textures/UI/ 下的图片文件（Large/ 下的大图除外）。</summary>
        public static bool IsAtlasSprite(string assetPath) =>
            assetPath.StartsWith(UiTexturesFolder) && !assetPath.StartsWith(UiLargeFolder) && !assetPath.StartsWith(UiAtlasFolder) && IsTextureFile(assetPath);

        /// <summary>
        /// 一个分组的图集：文件 Atlases/&lt;分组名&gt;.spriteatlasv2，key UI/Atlas/&lt;分组名去掉下划线&gt，放在这个分组里、不打 label。
        /// 公共图集就是 Common 分组的图集（UI/Atlas/Common）。代码不按 key 加载图集（它是界面的依赖），所以图集的 key 不生成常量。
        /// </summary>
        public static string AtlasPathFor(string group) => UiAtlasFolder + group + AtlasExtension;

        public static string AtlasKeyFor(string group) => "UI/Atlas/" + group.Replace("_", "");

        public static string CommonAtlasPath => AtlasPathFor(CommonGroup);

        static bool HasExtension(string path, string[] extensions)
        {
            foreach (var e in extensions)
                if (path.EndsWith(e, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>界面字体（由 Tools/make_font.py 生成）、TextMeshPro 字体资源、文字材质、样式表。被正式内容用到的只能从 FontGroups 进包。</summary>
        public const string FontsFolder = "Assets/Fonts/";

        /// <summary>文字样式表（只有一份，界面预制体都引用它；docs/modules/ui-system.md）。</summary>
        public const string UiTextStyleSheetPath = FontsFolder + "UiTextStyles.asset";

        /// <summary>中文补充字体的分组：登录界面出来后在后台下载，不在第一次进登录场景的下载里。</summary>
        public const string CjkFontGroup = "UI_FontCjk";

        /// <summary>字体相关资源可以进的分组：主字体和样式表在 Common（常驻、进登录场景前下载），中文补充字体在 UI_FontCjk。</summary>
        public static readonly string[] FontGroups = { CommonGroup, CjkFontGroup };

        /// <summary>远程 Loading 表现的分组：启动时在字体下载之前就要显示，和随包内容一样用旧版 Text + Unity 内置字体（UiTextRules 第 2 条的例外）。</summary>
        public const string LoadingGroup = "UI_Loading";

        /// <summary>界面固定文字用到的 ASCII 以外的字（UiTextRules 的收集菜单写，Tools/make_font.py 读进主字体）。</summary>
        public const string UiCharsFile = "Tools/font_ui_chars.txt";

        /// <summary>
        /// 图集尺寸上限（每个图集只能一页）。公共图集更低：它在每个场景都占内存、叠在场景图集上面，又在进登录场景前下载；
        /// 这个数按现有界面的用量估的，是报警线，超了先看是不是混进了只在一个场景用的图。2048 是所有目标平台都稳妥支持的贴图尺寸。
        /// </summary>
        public const int CommonAtlasMaxSize = 1024;
        public const int AtlasMaxSize = 2048;

        /// <summary>这个分组里的图集的尺寸上限（Common 分组是公共图集；不是 Addressable 的按普通图集算）。</summary>
        public static int AtlasMaxSizeFor(string group) => group == CommonGroup ? CommonAtlasMaxSize : AtlasMaxSize;

        /// <summary>一个平台上图集的压缩设置。Platform 是图集导入器的平台名；Quality 是 compressionQuality（ASTC 的 50 = Normal，Crunch 是 0–100）。</summary>
        public readonly struct AtlasFormat
        {
            public readonly string Platform;
            public readonly TextureImporterFormat Format;
            public readonly int Quality;

            public AtlasFormat(string platform, TextureImporterFormat format, int quality)
            {
                Platform = platform;
                Format = format;
                Quality = quality;
            }
        }

        /// <summary>
        /// 图集各平台的压缩格式（docs/modules/ui-system.md"图集设置"）。统一策略：画质不低于 DXT5（约 38 dB），
        /// 在这个前提下选下载最小、GPU 能直接用的格式——手机 ASTC 6×6（下载和内存都是 ASTC 4×4 的 45%），Windows 和 WebGL 用 DXT5 Crunch
        /// （下载是 DXT5 的十分之一，进内存后还原成 DXT5）。每个平台都显式设置（iOS 还不出包也设上），最大尺寸 = 这个图集的上限。
        /// UiAssetRules 检查每个图集、每张用到的大图（UiLargeFolder）都这样设；整理图集（UiAtlasOrganizer，构建前自动跑）按这里改。
        /// </summary>
        public static readonly AtlasFormat[] AtlasFormats =
        {
            new AtlasFormat("Android", TextureImporterFormat.ASTC_6x6, 50),
            new AtlasFormat("iPhone", TextureImporterFormat.ASTC_6x6, 50),
            new AtlasFormat("Standalone", TextureImporterFormat.DXT5Crunched, 100),
            new AtlasFormat("WebGL", TextureImporterFormat.DXT5Crunched, 100),
        };

        // ---- 声音（docs/modules/audio.md）----

        /// <summary>声音文件都放这下面：Sfx/Short/、Sfx/Long/（界面音效、玩法音效，按时长分）、Ambience/（环境声）、Music/（音乐）。</summary>
        public const string AudioFolder = "Assets/Audio/";

        /// <summary>音效按时长分两个文件夹：SfxShortFolder 里 SfxShortMaxSeconds 以内、SfxLongFolder 里超过；直接放在 SfxFolder 下的不行。</summary>
        public const string SfxFolder = "Assets/Audio/Sfx/";

        public const string SfxShortFolder = "Assets/Audio/Sfx/Short/";
        public const string SfxLongFolder = "Assets/Audio/Sfx/Long/";

        /// <summary>环境声（长的、要立体声的循环声音）单独一个文件夹。</summary>
        public const string AmbienceFolder = "Assets/Audio/Ambience/";

        public const string MusicFolder = "Assets/Audio/Music/";

        /// <summary>短音效的上限（秒）：5 秒以内放 Sfx/Short/（加载时解压），超过放 Sfx/Long/（压缩着放内存）。</summary>
        public const float SfxShortMaxSeconds = 5f;

        /// <summary>一类声音文件的导入设置（所有平台同一套，不设平台覆盖；WebGL 上 Unity 自己转成 AAC）。</summary>
        public readonly struct AudioFormat
        {
            public readonly string Folder;
            public readonly bool ForceToMono;
            public readonly bool LoadInBackground;
            public readonly AudioClipLoadType LoadType;
            public readonly AudioCompressionFormat Compression;
            public readonly float Quality;

            public AudioFormat(string folder, bool forceToMono, bool loadInBackground, AudioClipLoadType loadType, AudioCompressionFormat compression, float quality)
            {
                Folder = folder;
                ForceToMono = forceToMono;
                LoadInBackground = loadInBackground;
                LoadType = loadType;
                Compression = compression;
                Quality = quality;
            }
        }

        /// <summary>
        /// 声音文件的导入设置（docs/modules/audio.md）。统一策略：下载小（Vorbis），播放时不卡：
        /// - 音效：单声道（手机外放、界面音效不需要立体声，大小减半），加载时解压（播放时不用再解码，短音效解压后也不大），Vorbis 质量 70%。
        /// - 音乐：保留声道，压缩着放在内存里、播放时解码（一次只放一两首；WebGL 不支持流式，所以各平台都不用流式），后台加载，Vorbis 质量 50%。
        /// 导入时自动套用（AudioImportRules），出包前检查（AudioRules）。WebGL 上 Unity 统一转成 AAC（Unity 手册 "Audio in WebGL"）。
        /// </summary>
        public static readonly AudioFormat[] AudioFormats =
        {
            new AudioFormat(SfxShortFolder, true, false, AudioClipLoadType.DecompressOnLoad, AudioCompressionFormat.Vorbis, 0.7f),
            new AudioFormat(SfxLongFolder, true, true, AudioClipLoadType.CompressedInMemory, AudioCompressionFormat.Vorbis, 0.5f),
            new AudioFormat(AmbienceFolder, false, true, AudioClipLoadType.CompressedInMemory, AudioCompressionFormat.Vorbis, 0.5f),
            new AudioFormat(MusicFolder, false, true, AudioClipLoadType.CompressedInMemory, AudioCompressionFormat.Vorbis, 0.5f),
        };

        /// <summary>这个声音文件的时长放在这个位置对不对（只管 Sfx/Short/、Sfx/Long/）：对返回 null，不对返回要挪去哪。</summary>
        public static string AudioDurationProblem(string assetPath, float seconds)
        {
            var format = AudioFormatFor(assetPath);
            if (format == null) return null;
            if (format.Value.Folder.EndsWith("/Sfx/Short/", StringComparison.Ordinal) && seconds > SfxShortMaxSeconds)
                return $"时长 {seconds:F1} 秒超过 {SfxShortMaxSeconds:0} 秒，要挪到 {AudioFolderPathFor(assetPath, "Audio/Sfx/Long", SfxLongFolder)}（加载时解压放不下这么长的声音：内存按解开后的算，手机上多十几 MB、网页上多上百 MB）";
            if (format.Value.Folder.EndsWith("/Sfx/Long/", StringComparison.Ordinal) && seconds <= SfxShortMaxSeconds)
                return $"时长 {seconds:F1} 秒不超过 {SfxShortMaxSeconds:0} 秒，要挪到 {AudioFolderPathFor(assetPath, "Audio/Sfx/Short", SfxShortFolder)}（短音效加载时解压，同时放很多个时最省 CPU）";
            return null;
        }

        /// <summary>这个声音文件该用哪一套设置（不在 Sfx/、Music/ 下，或不在 source-manifest 声明的音频文件夹下的返回 null）。</summary>
        public static AudioFormat? AudioFormatFor(string assetPath)
        {
            foreach (var format in AudioFormats)
                if (assetPath.StartsWith(format.Folder, StringComparison.Ordinal)) return format;
            string relative = SourceManifests.AudioFolderOf(assetPath);
            if (relative == null) return null;
            string suffix = relative.Substring("Audio/".Length);
            foreach (var format in AudioFormats)
                if (format.Folder.EndsWith("/" + suffix + "/", StringComparison.Ordinal)) return format;
            return null;
        }

        /// <summary>内容根里的音频文件夹用根下的路径（和 AudioFormats 的文件夹同名），普通声音仍用 Assets/Audio/ 下的路径。</summary>
        public static string AudioFolderPathFor(string assetPath, string relativeFolder, string fallback) =>
            SourceManifests.AudioFolderPath(assetPath, relativeFolder) ?? fallback;

        /// <summary>要显式检查"没有平台覆盖"的平台（和图集一样的四个）。</summary>
        public static readonly string[] AudioPlatforms = { "Android", "iPhone", "Standalone", "WebGL" };

        /// <summary>
        /// 声音的测量资源（AudioBenchContent）：样本按候选设置生成的副本，Test 组、只在开发包里，不进 git、用完删除。
        /// 导入设置按文件名套用候选（不按 AudioFormats），声音规矩不查、不生成 key 常量。
        /// </summary>
        public const string AudioBenchFolder = "Assets/Data/Test/AudioBench/";

        public const string AudioBenchKeyPrefix = "Test/AudioBench/";

        public static bool IsAudioBenchFile(string assetPath) => assetPath != null && assetPath.StartsWith(AudioBenchFolder, StringComparison.Ordinal);

        // ---- 表格（docs/modules/tables-text-and-localization.md）----

        /// <summary>表格数据的分组（常驻层）：所有表一个包，改一个数只换这个小包。</summary>
        public const string ConfigGroup = "Config";

        /// <summary>表格的源文件（xlsx、luban.conf），在仓库根目录，Unity 不导入。</summary>
        public const string TablesFolder = "Tables";

        /// <summary>我们改过的 Luban 生成模板（每张表单独读、Get 找不到不抛异常）。</summary>
        public const string TableTemplatesFolder = "Tables/Templates";

        /// <summary>固定版本的 Luban（Tools/Luban/README.md）。</summary>
        public const string LubanDll = "Tools/Luban/Luban.dll";

        /// <summary>生成的读表代码（转换工具同步进来，不能手改）。</summary>
        public const string TableCodeFolder = "Assets/Scripts/Game/Generated/Tables";

        /// <summary>表格数据（带 8 字节文件头的 .bytes，Config 分组）。</summary>
        public const string TableDataFolder = "Assets/Data/Tables";

        /// <summary>转换的临时目录（Luban 会清空输出目录，所以不直接输出到 Assets）。</summary>
        public const string TableWorkFolder = "Library/JunoFramework/Tables";

        /// <summary>
        /// 表格的服务器导出：Luban 的 server 目标转出来的读表代码（Code）和数据（Data，不加文件头），
        /// 服务器仓库的同步脚本从这里拷。Unity 不导入（不在 Assets/ 下）。
        /// </summary>
        public const string ServerExportTablesFolder = "ServerExport/Tables";

        public const string TableKeyPrefix = "Config/Table/";

        /// <summary>
        /// 表格里的 datetime 按这个时区换成时间戳（北京时间；以后服务器的时区定了再对齐）。Luban 用 .NET 的 invariant 模式跑（数字解析不跟系统区域走），
        /// 这个模式下 Windows 只认 Windows 的时区名，macOS / Linux 读系统的时区数据库、认 IANA 的名字。
        /// </summary>
        public static string TableTimeZone => Application.platform == RuntimePlatform.WindowsEditor ? "China Standard Time" : "Asia/Shanghai";

        /// <summary>表的 Addressables key：Luban 的全名把点换成斜杠（Growth.TbLevelExp → Config/Table/Growth/TbLevelExp）。</summary>
        public static string TableKey(string fullName) => TableKeyPrefix + fullName.Replace('.', '/');

        /// <summary>是不是表格数据（Assets/Data/Tables/ 下的 .bytes）。</summary>
        public static bool IsTableDataFile(string assetPath) =>
            assetPath != null && assetPath.StartsWith(TableDataFolder + "/") && assetPath.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase);

        // ---- 文本（多语言，docs/modules/tables-text-and-localization.md）----

        /// <summary>文本表的全名（Tables/Datas/Text.xlsx）。GameText 读它，不能删。</summary>
        public const string TextTableName = "Text.TbText";

        /// <summary>只给检查用的列（用途、最大长度）所在的 Luban 分组：不进游戏数据，转换时另跑一次 Luban 的 editor 目标导出来查。</summary>
        public const string TextCheckGroup = "e";

        /// <summary>启动阶段用的文字（key 以 Boot. 开头）另存的随包文件，Bootstrap 直接引用（不进 Addressables）。</summary>
        public const string BootTextsPath = "Assets/Data/Text/BootTexts.json";

        /// <summary>随包的启动阶段字体（Tools/make_font.py --target boot 生成）：Loading、"请旋转设备"的旧版 Text 用它，随 Boot 场景进安装包。</summary>
        public const string BootFontPath = FontsFolder + "JunoFrameworkSans-Boot.ttf";

        /// <summary>"最大长度"按半角字符算时，每个占位符（{name}）算几个（够放 6 位数）。</summary>
        public const int TextPlaceholderWidth = 6;

        /// <summary>名为 Test 的文件夹：测试资源和不用的素材。正式内容（Test 组以外的 Addressables 条目、Build Settings 里的场景）不能引用。</summary>
        public const string TestFolderName = "Test";

        /// <summary>路径里有没有名为 Test 的文件夹（只看文件夹，不看文件名；Tests 不算）。</summary>
        public static bool IsInTestFolder(string assetPath)
        {
            var parts = assetPath.Split('/');
            for (int i = 0; i < parts.Length - 1; i++)
                if (parts[i] == TestFolderName) return true;
            return false;
        }

        public static bool IsLocalGroup(string name) => Array.IndexOf(LocalGroups, name) >= 0;

        // ---- 分层和分发方式（第 13 项，docs/modules/assets-and-hot-update.md）----

        /// <summary>分组属于哪一层，决定它在各分发方式下进不进包。</summary>
        public enum ContentLayer
        {
            /// <summary>启动层（LocalGroups）：永远进包。</summary>
            Boot,
            /// <summary>常驻层（ResidentGroups）：进登录、主界面要用的内容，移动式、单机式下进包。</summary>
            Resident,
            /// <summary>按需层：其余分组（玩法场景、大内容、Test 组，以及新建的分组），只有单机式下进包。</summary>
            OnDemand,
        }

        /// <summary>分发方式：每个产品选一种（产品配置的 distribution），出包、完整构建、热更构建都按当前产品的方式。</summary>
        public enum DistributionMode
        {
            /// <summary>A 网页式：启动层以外全部远程，用到时下载。WebGL 默认。</summary>
            Web,
            /// <summary>B 移动式：启动层、常驻层进包，按需层远程。安卓、iOS 默认。</summary>
            Mobile,
            /// <summary>C 单机式：全部进包。Windows 默认。</summary>
            Standalone,
        }

        /// <summary>
        /// 常驻层的分组（A-4 facade）：读当前 BuildPlan 的 groups.resident（游戏配置的 residentGroups 解析结果）；
        /// 没有任何计划时用下面的框架默认名单。新建的分组默认是按需层，要常驻就在 JSON 的模块里声明（docs/modules/assets-and-hot-update.md）。
        /// 名单里的分组必须存在（构建时检查）。游戏的分组写在 ProjectSettings/JunoFrameworkModules.json，不写在这里。
        /// </summary>
        public static string[] ResidentGroups
        {
            get
            {
                BuildPlan plan = ActivePlan;
                List<string> resident = plan?.Groups?.Resident;
                return resident != null ? resident.ToArray() : FrameworkResidentGroups;
            }
        }

        /// <summary>框架默认常驻名单（只在没有任何 BuildPlan 快照时使用）。</summary>
        static readonly string[] FrameworkResidentGroups =
        {
            CommonGroup, "UI_Common", LoadingGroup, CjkFontGroup, "Shared_Shaders", DefaultGroup, ConfigGroup,
        };

        public static ContentLayer LayerOf(string group)
        {
            if (IsLocalGroup(group)) return ContentLayer.Boot;
            BuildPlan plan = ActivePlan;
            BuildPlanGroups groups = plan?.Groups;
            if (groups == null)
                return Array.IndexOf(FrameworkResidentGroups, group) >= 0 ? ContentLayer.Resident : ContentLayer.OnDemand;
            if (groups.Resident != null && groups.Resident.Contains(group)) return ContentLayer.Resident;
            // 计划只列这次启用的分组；不在计划里的分组按按需层算（和旧口径一致：没声明常驻的分组都是按需层）。
            return ContentLayer.OnDemand;
        }

        /// <summary>这一层在这种方式下进不进包。进包的分组发版后不可改（Cannot Change Post Release），远程的可以热更。</summary>
        public static bool IsInPackage(ContentLayer layer, DistributionMode mode) =>
            layer == ContentLayer.Boot || mode == DistributionMode.Standalone || (mode == DistributionMode.Mobile && layer == ContentLayer.Resident);

        public static DistributionMode DefaultDistributionFor(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.WebGL: return DistributionMode.Web;
                case BuildTarget.Android:
                case BuildTarget.iOS: return DistributionMode.Mobile;
                default: return DistributionMode.Standalone;
            }
        }

        /// <summary>给人看的名字，例如"单机式（C，全部进包）"。</summary>
        public static string DistributionName(DistributionMode mode)
        {
            switch (mode)
            {
                case DistributionMode.Web: return "网页式（A，全部远程）";
                case DistributionMode.Mobile: return "移动式（B，常驻进包、其余远程）";
                default: return "单机式（C，全部进包）";
            }
        }

        /// <summary>至少两段：类别/名字。每段 PascalCase，纯 ASCII，无扩展名、无空格。</summary>
        public static readonly Regex KeyPattern = new Regex(@"^[A-Z][A-Za-z0-9]*(/[A-Z][A-Za-z0-9]*)+$");

        /// <summary>Addressables 自带的 label，不检查、不生成常量。</summary>
        public const string BuiltInLabel = "default";

        /// <summary>启动时必须就绪的资源（Bootstrap 预加载进常驻作用域）。</summary>
        public const string BootLabel = "Boot";

        /// <summary>某个场景 / 战斗的预加载集合，形如 Preload_Forest。</summary>
        public const string PreloadLabelPrefix = "Preload_";

        /// <summary>label 只能是 Boot，或 Preload_ + PascalCase。名字本身就是合法的 C# 标识符，常量名直接用它。</summary>
        public static readonly Regex LabelPattern = new Regex(@"^(Boot|Preload_[A-Z][A-Za-z0-9]*)$");

        static readonly Regex GroupSuffixPattern = new Regex(@"^[A-Z][A-Za-z0-9]*$");

        public static string GetCategory(string key) => key.Substring(0, key.IndexOf('/'));

        public static bool IsValidGroupName(string name)
        {
            if (Array.IndexOf(FixedGroups, name) >= 0) return true;
            int underscore = name.IndexOf('_');
            if (underscore <= 0) return false;
            return Array.IndexOf(GroupPrefixes, name.Substring(0, underscore)) >= 0
                && GroupSuffixPattern.IsMatch(name.Substring(underscore + 1));
        }
    }
}
