using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.U2D;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 界面资源规矩：构建前检查界面图、字体和图集怎么打包，防止同一份资源被复制进几个资源包。
    /// 界面资源的打包规矩，docs/modules/ui-system.md。防止同一份图、字体被复制进好几个包，防止图集太大。
    /// Addressables 完整构建和热更构建前都会跑（AddressablesBuild），也可以用菜单 JunoFramework/检查/界面资源规矩。
    /// 检查的是"正式内容"：Test 组以外的 Addressables 条目，和 Build Settings 里的场景（随包），连同它们引用的所有资源：
    /// 1. 不能引用 Test 文件夹里的东西（测试资源、不用的素材）。
    /// 2. 用到的界面图（AssetConventions.IsAtlasSprite：Assets/Textures/UI/ 下，Large/ 除外）必须在（且只在）一个图集里；图集必须是 Addressable，
    ///    在 Common 分组（公共图集，谁都能用）或者和用它的内容同一个分组（分组图集只给自己的分组用）；随包的场景不能用；
    ///    远程 Loading 表现（UI_Loading）不能用公共图集（它要在公共内容下载之前显示，第 9 项）。
    /// 3. 用到的 Assets/Fonts/ 下的东西（字体文件、TextMeshPro 字体资源、材质、样式表）只能从字体分组（AssetConventions.FontGroups：
    ///    Common、UI_FontCjk）进包：是那里的条目，或者是那里条目的依赖（第 8 项）；随包的场景只能用随包字体 JunoFrameworkSans-Boot.ttf
    ///   （Loading 界面、"请旋转设备"），随包字体也只给随包的内容用（远程内容用了会每个包各带一份）。
    /// 4. 每个图集只能一页，公共图集不超过 CommonAtlasMaxSize，其他不超过 AtlasMaxSize（按当前平台打包后量）。
    /// 5. 图集和 Assets/Fonts/ 下的资源（字体、样式表）不打 label：它们是界面的依赖，下载、加载界面时自动带上；打了 Preload_ label 的话，预加载会按 catalog 里的
    ///    每一种类型加载（图集还有一条 Texture2D，按贴图加载图集文件会失败，第 7 项实测）。
    /// 6. 每个图集在各平台的设置都按 AssetConventions.AtlasFormats：显式覆盖、格式和质量一致、最大尺寸 = 这个图集的上限。
    /// 7. 图集里的界面图都要有正式内容在用；公共图集里的图要有两个以上分组用（或者只有 Common 自己用），只有一个分组用的在那个分组的图集里；
    ///    图集里的图导入设置不压缩（打图集用的是碎图导入后的像素，压缩过就压了两遍）（第 9 项）。
    /// 8. 正式内容用到的 Sprite 类型的图必须在 Assets/Textures/UI/ 下；Large/ 下的大图不进图集，各平台设置按 AtlasFormats（最大 AtlasMaxSize），
    ///    边长是 4 的倍数（第 9 项）。source-manifest 声明了 ui-assets 的内容根内的 Sprite 只跳过这一条的位置检查；根外仍查，
    ///    图集、字体、格式等其它规则也照常套用（第三个 UI 规则出现时停止加豁免，评估拆 third-party-ui）。
    /// 图集清单、图集和大图的各平台设置由 UiAtlasOrganizer 在构建前自动整理（菜单 JunoFramework/资源/整理图集清单），这里兜底手动改坏的情况。
    /// 规则本身（Evaluate、EvaluateAtlasContents、EvaluateLargeImages）不碰 Unity 资源，正反例见 UiAssetRulesCheckTest。
    /// </summary>
    public static class UiAssetRules
    {
        /// <summary>正式内容的一个入口和它（递归）引用的资源。Group 为 null 表示 Build Settings 里的场景（随包）。</summary>
        public readonly struct ContentRoot
        {
            public readonly string Path;
            public readonly string Group;
            public readonly string[] Dependencies;

            public ContentRoot(string path, string group, string[] dependencies)
            {
                Path = path;
                Group = group;
                Dependencies = dependencies;
            }
        }

        /// <summary>一个图集打包后的情况。Group 为 null 表示不是 Addressable。</summary>
        public readonly struct AtlasRecord
        {
            public readonly string Path;
            public readonly string Group;
            public readonly int Pages;
            public readonly int Width;
            public readonly int Height;

            /// <summary>AssetConventions.AtlasFormats 里每个平台的设置（平台名 → 设置）。null 表示不查第 6 条。</summary>
            public readonly IReadOnlyDictionary<string, AtlasPlatformSetting> Platforms;

            public AtlasRecord(string path, string group, int pages, int width, int height,
                IReadOnlyDictionary<string, AtlasPlatformSetting> platforms = null)
            {
                Path = path;
                Group = group;
                Pages = pages;
                Width = width;
                Height = height;
                Platforms = platforms;
            }
        }

        /// <summary>一张用到的大图（AssetConventions.UiLargeFolder）：导入后的尺寸和 AtlasFormats 里每个平台的设置（null 表示不查平台设置）。</summary>
        public readonly struct LargeImageRecord
        {
            public readonly string Path;
            public readonly int Width;
            public readonly int Height;
            public readonly IReadOnlyDictionary<string, AtlasPlatformSetting> Platforms;

            public LargeImageRecord(string path, int width, int height, IReadOnlyDictionary<string, AtlasPlatformSetting> platforms = null)
            {
                Path = path;
                Width = width;
                Height = height;
                Platforms = platforms;
            }
        }

        /// <summary>图集或大图在一个平台上的设置（导入器的平台设置里和第 6、8 条有关的几项）。</summary>
        public readonly struct AtlasPlatformSetting
        {
            public readonly bool Overridden;
            public readonly TextureImporterFormat Format;
            public readonly int Quality;
            public readonly int MaxSize;

            public AtlasPlatformSetting(bool overridden, TextureImporterFormat format, int quality, int maxSize)
            {
                Overridden = overridden;
                Format = format;
                Quality = quality;
                MaxSize = maxSize;
            }

            public bool Matches(AssetConventions.AtlasFormat expected, int maxSize) =>
                Overridden && Format == expected.Format && Quality == expected.Quality && MaxSize == maxSize;

            public override string ToString() => Overridden ? $"{Format}、质量 {Quality}、最大 {MaxSize}" : "没有单独设置（用默认）";
        }

        const string OrganizeHint = "（构建前会自动整理，也可以用菜单 " + JunoFrameworkTools.MenuOrganizeAtlases + "）";

        static readonly string[] IgnoredExtensions = { ".cs", ".dll", ".asmdef" };

        /// <summary>估算内存时列出的平台（项目的目标平台 + Windows 开发包）。</summary>
        static readonly BuildTarget[] ReportTargets = { BuildTarget.Android, BuildTarget.WebGL, BuildTarget.StandaloneWindows64 };

        internal static void CheckMenu()
        {
            if (Check(AddressableAssetSettingsDefaultObject.Settings, out string problem, out string report)) Debug.Log("[UiAssetRules] " + report);
            else Debug.LogError("[UiAssetRules] " + problem);
        }

        /// <summary>正式内容的入口：Test 组以外的 Addressables 条目和 Build Settings 里的场景。groupOf：条目的路径 → 分组；labeled：打了 label 的条目。</summary>
        public static List<ContentRoot> CollectRoots(AddressableAssetSettings settings, out Dictionary<string, string> groupOf, out HashSet<string> labeled)
        {
            groupOf = new Dictionary<string, string>();
            labeled = new HashSet<string>();
            var roots = new List<ContentRoot>();
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup) continue;
                foreach (var entry in group.entries)
                {
                    groupOf[entry.AssetPath] = group.Name;
                    if (entry.labels.Count > 0) labeled.Add(entry.AssetPath);
                    if (group.Name != AssetConventions.TestGroup)
                        roots.Add(new ContentRoot(entry.AssetPath, group.Name, AssetDatabase.GetDependencies(entry.AssetPath, true)));
                }
            }
            foreach (var scene in EditorBuildSettings.scenes.Where(s => s.enabled))
                roots.Add(new ContentRoot(scene.path, null, AssetDatabase.GetDependencies(scene.path, true)));
            return roots;
        }

        /// <summary>图集在 AssetConventions.AtlasFormats 各平台上的设置（V2 读导入器，V1 读图集本身）。</summary>
        static Dictionary<string, AtlasPlatformSetting> ReadPlatformSettings(SpriteAtlas atlas)
        {
            var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(atlas)) as SpriteAtlasImporter;
            var result = new Dictionary<string, AtlasPlatformSetting>();
            foreach (var expected in AssetConventions.AtlasFormats)
            {
                var s = importer != null ? importer.GetPlatformSettings(expected.Platform) : atlas.GetPlatformSettings(expected.Platform);
                result[expected.Platform] = new AtlasPlatformSetting(s.overridden, s.format, s.compressionQuality, s.maxTextureSize);
            }
            return result;
        }

        static LargeImageRecord ReadLargeImage(string path)
        {
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            Dictionary<string, AtlasPlatformSetting> platforms = null;
            if (importer != null)
            {
                platforms = new Dictionary<string, AtlasPlatformSetting>();
                foreach (var expected in AssetConventions.AtlasFormats)
                {
                    var s = importer.GetPlatformTextureSettings(expected.Platform);
                    platforms[expected.Platform] = new AtlasPlatformSetting(s.overridden, s.format, s.compressionQuality, s.maxTextureSize);
                }
            }
            return new LargeImageRecord(path, texture != null ? texture.width : 0, texture != null ? texture.height : 0, platforms);
        }

        /// <summary>检查整个项目。没问题返回 true，report 是图集尺寸和估算内存；有问题时 problem 列出每一处。</summary>
        public static bool Check(AddressableAssetSettings settings, out string problem, out string report)
        {
            var roots = CollectRoots(settings, out var groupOf, out var labeled);

            var atlases = new List<AtlasRecord>();
            var atlasesOfTexture = new Dictionary<string, List<string>>();
            var memory = new StringBuilder();
            var atlasPaths = AssetDatabase.FindAssets("t:SpriteAtlas").Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p).ToList();
            var atlasObjects = atlasPaths.Select(AssetDatabase.LoadAssetAtPath<SpriteAtlas>).Where(a => a != null).ToArray();
            if (atlasObjects.Length > 0)
                SpriteAtlasUtility.PackAtlases(atlasObjects, EditorUserBuildSettings.activeBuildTarget, false);
            foreach (var atlas in atlasObjects)
            {
                string path = AssetDatabase.GetAssetPath(atlas);
                foreach (var texture in PackedTextures(atlas))
                {
                    if (!atlasesOfTexture.TryGetValue(texture, out var list)) atlasesOfTexture[texture] = list = new List<string>();
                    list.Add(path);
                }
                var pages = PreviewTextures(atlas);
                int width = pages.Length == 0 ? 0 : pages.Max(p => p.width);
                int height = pages.Length == 0 ? 0 : pages.Max(p => p.height);
                groupOf.TryGetValue(path, out string atlasGroup);
                atlases.Add(new AtlasRecord(path, atlasGroup, pages.Length, width, height, ReadPlatformSettings(atlas)));
                memory.Append($"\n- {System.IO.Path.GetFileNameWithoutExtension(path)}（{atlasGroup ?? "不是 Addressable"}）：{width}×{height}，{pages.Length} 页，" +
                              $"{atlas.spriteCount} 张图；内存 {DescribeMemory(atlas, width, height)}");
            }

            // 第 8 条要知道哪些用到的图是 Sprite 类型（只看 Assets/Textures/UI/ 以外的），和用到的大图的尺寸、平台设置。
            var used = new HashSet<string>(roots.SelectMany(r => r.Dependencies));
            var sprites = new HashSet<string>(used.Where(p => AssetConventions.IsTextureFile(p) && !p.StartsWith(AssetConventions.UiTexturesFolder)
                && AssetImporter.GetAtPath(p) is TextureImporter importer && importer.textureType == TextureImporterType.Sprite));
            var largeImages = used.Where(p => p.StartsWith(AssetConventions.UiLargeFolder) && AssetConventions.IsTextureFile(p))
                .OrderBy(p => p).Select(ReadLargeImage).ToList();

            var owners = atlasesOfTexture.ToDictionary(p => p.Key, p => p.Value.ToArray());
            var compressedSources = new HashSet<string>(owners.Keys.Where(p => AssetConventions.IsAtlasSprite(p) && !UiAtlasOrganizer.HasUncompressedSource(p)));
            var problems = Evaluate(roots, owners, groupOf, atlases, labeled, sprites, SourceManifests.ExemptsUiAssets);
            problems.AddRange(EvaluateAtlasContents(roots, owners, groupOf, compressedSources).Where(p => !problems.Contains(p)));
            problems.AddRange(EvaluateLargeImages(largeImages));
            problem = problems.Count == 0 ? null : RuleHelpers.ProblemList("界面资源规矩", "docs/modules/ui-system.md", problems);
            report = $"界面资源规矩检查通过（{roots.Count} 个正式内容入口，{atlases.Count} 个图集，{largeImages.Count} 张大图）" + memory;
            return problems.Count == 0;
        }

        /// <summary>
        /// 规则本身。atlasesOfTexture：图的路径 → 包含它的图集路径；groupOf：Addressables 条目的路径 → 分组；
        /// labeled：打了 label 的 Addressables 条目的路径（null 表示不查第 5 条）；sprites：用到的图里 Sprite 类型的（null 表示不查第 8 条的位置）；
        /// spritePathExempt：这些 Sprite 不查第 8 条的位置（内容根声明了 ui-assets；null 表示不豁免，其它规则仍照常查）。
        /// 返回每个问题的说明。
        /// </summary>
        public static List<string> Evaluate(IEnumerable<ContentRoot> roots, IReadOnlyDictionary<string, string[]> atlasesOfTexture,
            IReadOnlyDictionary<string, string> groupOf, IEnumerable<AtlasRecord> atlases, ICollection<string> labeled = null,
            ICollection<string> sprites = null, Func<string, bool> spritePathExempt = null)
        {
            var problems = new List<string>();
            var seen = new HashSet<string>();
            void Add(string message)
            {
                if (seen.Add(message)) problems.Add(message);
            }

            // 字体相关的资源（字体文件、TextMeshPro 字体资源、材质、样式表）只能从字体分组（Common、UI_FontCjk）的条目进包：
            // 本身是这些分组的条目，或者是它们的依赖（第 8 项：字体文件、材质不单独登记，跟着字体资源和样式表走）。
            var fontOwned = new HashSet<string>(roots.Where(r => r.Group != null && Array.IndexOf(AssetConventions.FontGroups, r.Group) >= 0)
                .SelectMany(r => r.Dependencies));

            foreach (var root in roots)
            {
                string who = root.Group == null ? $"随包的 {root.Path}" : $"{root.Path}（{root.Group}）";
                foreach (var dep in root.Dependencies)
                {
                    if (dep == root.Path || HasExtension(dep, IgnoredExtensions)) continue;

                    if (AssetConventions.IsInTestFolder(dep))
                    {
                        Add($"{who} 引用了 {AssetConventions.TestFolderName} 文件夹里的 {dep}：测试资源和不用的素材不能进正式内容");
                        continue;
                    }

                    if (dep.StartsWith(AssetConventions.UiLargeFolder) && AssetConventions.IsTextureFile(dep))
                    {
                        atlasesOfTexture.TryGetValue(dep, out var largeOwners);
                        if (largeOwners != null && largeOwners.Length > 0)
                            Add($"大图 {dep} 在图集 {string.Join("、", largeOwners)} 里：{AssetConventions.UiLargeFolder} 下的大插画、背景图不进图集" +
                                "（会把图集撑大，图集里任何一张图被用到都要把它一起加载）" + OrganizeHint);
                        continue;
                    }

                    if (AssetConventions.IsAtlasSprite(dep))
                    {
                        atlasesOfTexture.TryGetValue(dep, out var owners);
                        if (owners == null || owners.Length == 0)
                        {
                            Add($"{who} 用了 {dep}，但它不在任何图集里：界面用的图都要放进图集（公共图集或这个分组的图集），否则会在每个用到它的包里各复制一份" + OrganizeHint);
                            continue;
                        }
                        if (owners.Length > 1)
                        {
                            Add($"{dep} 同时在 {owners.Length} 个图集里（{string.Join("、", owners)}）：一张图只能在一个图集里" + OrganizeHint);
                            continue;
                        }
                        string atlas = owners[0];
                        groupOf.TryGetValue(atlas, out string atlasGroup);
                        if (atlasGroup == null)
                            Add($"图集 {atlas} 不是 Addressable：没标记的图集会整张复制进每个用到它的包。放进 {AssetConventions.CommonGroup} 分组（公共图集）或用它的分组" + OrganizeHint);
                        else if (root.Group == null)
                            Add($"{who} 用了远程图集 {atlas} 里的 {dep}：随包的内容不能依赖远程资源");
                        else if (root.Group == AssetConventions.LoadingGroup && atlasGroup == AssetConventions.CommonGroup)
                            Add($"{who} 用了公共图集里的 {dep}：远程 Loading 表现要在公共内容下载之前显示，不能依赖公共图集。Loading 表现用的图不要和别的界面共用（复制一份）");
                        else if (atlasGroup != AssetConventions.CommonGroup && atlasGroup != root.Group)
                            Add($"{who} 用了 {dep}，它在 {atlasGroup} 分组的图集 {atlas} 里：一个分组的图集只给这个分组用（否则会把整个图集拖进别的场景的内存），跨分组用的图要放进公共图集（{AssetConventions.CommonGroup} 分组）" + OrganizeHint);
                        continue;
                    }

                    if (sprites != null && sprites.Contains(dep) && (spritePathExempt == null || !spritePathExempt(dep)))
                    {
                        Add($"{who} 用了 {dep}：界面用的 Sprite 图要放在 {AssetConventions.UiTexturesFolder} 下（进图集；大插画、背景图放 {AssetConventions.UiLargeFolder}），" +
                            "放在别处不会进图集，每个用到它的包会各带一份");
                        continue;
                    }

                    if (dep == AssetConventions.BootFontPath)
                    {
                        if (root.Group != null)
                            Add($"{who} 用了随包字体 {dep}：它只给随包的内容（Loading、\"请旋转设备\"）用，界面文字用 TextMeshPro + UiTextStyle（主字体）");
                    }
                    else if (dep.StartsWith(AssetConventions.FontsFolder))
                    {
                        if (root.Group == null)
                            Add($"{who} 用了 {dep}：随包的内容不能依赖远程的字体资源（Loading 界面用随包字体 {AssetConventions.BootFontPath}，开发者界面用 Unity 内置字体）");
                        else if (!fontOwned.Contains(dep))
                        {
                            groupOf.TryGetValue(dep, out string fontGroup);
                            Add($"{dep} 要从字体分组（{string.Join("、", AssetConventions.FontGroups)}）进包：设为那里的条目，或者由那里的字体资源、样式表引用" +
                                $"（当前 {fontGroup ?? "不是 Addressable"}），否则每个用到它的包各带一份（被 {who} 用到）");
                        }
                    }
                }
            }

            foreach (var atlas in atlases)
            {
                int max = AssetConventions.AtlasMaxSizeFor(atlas.Group);
                if (atlas.Pages > 1)
                    Add($"图集 {atlas.Path} 打包后有 {atlas.Pages} 页：每个图集只能一页（几页会一起加载）。把图缩小，或者拆出只在一个分组用的图");
                if (atlas.Width > max || atlas.Height > max)
                    Add($"图集 {atlas.Path} 打包后是 {atlas.Width}×{atlas.Height}，超过上限 {max}×{max}" +
                        (atlas.Group == AssetConventions.CommonGroup ? "（公共图集每个场景都占内存）：先看有没有只在一个分组用的图混进来" : "：把图缩小，或者拆成几个图集"));

                if (atlas.Platforms == null) continue;
                foreach (var expected in AssetConventions.AtlasFormats)
                {
                    atlas.Platforms.TryGetValue(expected.Platform, out var actual);
                    if (!actual.Matches(expected, max))
                        Add($"图集 {atlas.Path} 的 {expected.Platform} 设置是 {actual}，应为 {expected.Format}、质量 {expected.Quality}、最大 {max}：" +
                            "各平台的图集格式统一按 AssetConventions.AtlasFormats（docs/modules/ui-system.md）" + OrganizeHint);
                }
            }

            if (labeled != null)
            {
                foreach (var path in labeled.OrderBy(p => p))
                {
                    if (AssetConventions.IsAtlasFile(path) || path.StartsWith(AssetConventions.FontsFolder))
                        Add($"{path} 打了 label：图集和字体资源（含样式表）不打 label，它们是界面的依赖，下载、加载界面时自动带上" +
                            "（打了 Preload_ label 会按 catalog 里的每一种类型预加载，图集按 Texture2D 加载会失败）");
                }
            }
            return problems;
        }

        /// <summary>
        /// 第 7 条：图集里的界面图都要有正式内容在用；公共图集里的图要有两个以上分组用（或者只有 Common 自己用），
        /// 只有一个分组用的应该在那个分组的图集里（离开那个分组的场景时随它释放）；图集里的图导入设置要不压缩
        /// （compressedSources：导入设置是压缩的那些，null 表示不查）。用法同 Evaluate。
        /// </summary>
        public static List<string> EvaluateAtlasContents(IEnumerable<ContentRoot> roots, IReadOnlyDictionary<string, string[]> atlasesOfTexture,
            IReadOnlyDictionary<string, string> groupOf, ICollection<string> compressedSources = null)
        {
            var usage = UiAtlasOrganizer.CountUsage(roots);
            var problems = new List<string>();
            foreach (var pair in atlasesOfTexture.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!AssetConventions.IsAtlasSprite(pair.Key)) continue;
                if (compressedSources != null && compressedSources.Contains(pair.Key))
                    problems.Add($"图集里的 {pair.Key} 导入设置是压缩的：打图集用的是它压缩后的像素，图集再压一次就是压了两遍（Unity 会报 \"is using compressed format\"）。" +
                                 "进图集的图导入成不压缩、各平台不单独设置（它不单独进包，不占下载和内存）" + OrganizeHint);
                usage.TryGetValue(pair.Key, out var users);
                var remote = users == null ? new List<string>() : users.Where(g => g != null).ToList();
                foreach (var atlas in pair.Value)
                {
                    groupOf.TryGetValue(atlas, out string atlasGroup);
                    if (remote.Count == 0)
                        problems.Add($"图集 {atlas} 里的 {pair.Key} 没有正式内容在用：不用的图要从清单里去掉，否则一直占着图集的位置" + OrganizeHint);
                    else if (atlasGroup == AssetConventions.CommonGroup && remote.Count == 1 && remote[0] != AssetConventions.CommonGroup)
                        problems.Add($"{pair.Key} 只有 {remote[0]} 分组在用，却在公共图集里：只有一个分组用的图放那个分组的图集" +
                                     "（公共图集在每个场景都占内存、又在进登录场景前下载）" + OrganizeHint);
                }
            }
            return problems;
        }

        /// <summary>第 8 条的大图部分：边长是 4 的倍数；各平台设置按 AtlasFormats，最大尺寸 AtlasMaxSize（Platforms 为 null 时不查）。</summary>
        public static List<string> EvaluateLargeImages(IEnumerable<LargeImageRecord> images)
        {
            var problems = new List<string>();
            foreach (var image in images)
            {
                if (image.Width % 4 != 0 || image.Height % 4 != 0)
                    problems.Add($"大图 {image.Path} 是 {image.Width}×{image.Height}：边长要是 4 的倍数（DXT / Crunch 的要求），否则在 Windows、WebGL 上压缩不了、按原样进包");
                if (image.Platforms == null) continue;
                foreach (var expected in AssetConventions.AtlasFormats)
                {
                    image.Platforms.TryGetValue(expected.Platform, out var actual);
                    if (!actual.Matches(expected, AssetConventions.AtlasMaxSize))
                        problems.Add($"大图 {image.Path} 的 {expected.Platform} 设置是 {actual}，应为 {expected.Format}、质量 {expected.Quality}、最大 {AssetConventions.AtlasMaxSize}：" +
                                     "大图的格式和图集一样按 AssetConventions.AtlasFormats" + OrganizeHint);
                }
            }
            return problems;
        }

        static bool HasExtension(string path, string[] extensions)
            => extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

        /// <summary>图集里的图（贴图文件路径）。文件夹展开成里面的所有图。</summary>
        static IEnumerable<string> PackedTextures(SpriteAtlas atlas)
        {
            foreach (var packable in atlas.GetPackables())
            {
                if (packable == null) continue;
                string path = AssetDatabase.GetAssetPath(packable);
                if (AssetDatabase.IsValidFolder(path))
                {
                    foreach (var guid in AssetDatabase.FindAssets("t:Texture2D", new[] { path }))
                        yield return AssetDatabase.GUIDToAssetPath(guid);
                }
                else if (!string.IsNullOrEmpty(path))
                {
                    yield return path;
                }
            }
        }

        // 打包后的每一页。Unity 没有公开的接口（图集的 Inspector 用的是这个内部方法）。
        static readonly MethodInfo GetPreviewTexturesMethod =
            typeof(SpriteAtlasExtensions).GetMethod("GetPreviewTextures", BindingFlags.Static | BindingFlags.NonPublic);

        static readonly MethodInfo GetTextureFormatMethod =
            typeof(SpriteAtlasExtensions).GetMethod("GetTextureFormat", BindingFlags.Static | BindingFlags.NonPublic);

        static Texture2D[] PreviewTextures(SpriteAtlas atlas)
        {
            if (GetPreviewTexturesMethod == null) throw new InvalidOperationException("找不到 SpriteAtlasExtensions.GetPreviewTextures（Unity 版本变了？）");
            return (GetPreviewTexturesMethod.Invoke(null, new object[] { atlas }) as Texture2D[]) ?? Array.Empty<Texture2D>();
        }

        /// <summary>各平台上这个图集占的显存（按这个平台最终用的压缩格式算，不含 mipmap；界面图不生成 mipmap）。</summary>
        static string DescribeMemory(SpriteAtlas atlas, int width, int height)
        {
            var parts = new List<string> { $"不压缩 {Megabytes(width * (long)height * 4)}" };
            foreach (var target in ReportTargets)
            {
                string text = "?";
                if (GetTextureFormatMethod != null && GetTextureFormatMethod.Invoke(null, new object[] { atlas, target }) is TextureFormat format)
                {
                    var graphics = GraphicsFormatUtility.GetGraphicsFormat(format, true);
                    double bytesPerPixel = (double)GraphicsFormatUtility.GetBlockSize(graphics) /
                                           (GraphicsFormatUtility.GetBlockWidth(graphics) * GraphicsFormatUtility.GetBlockHeight(graphics));
                    text = $"{format} {Megabytes((long)(width * (long)height * bytesPerPixel))}";
                }
                parts.Add($"{target} {text}");
            }
            return string.Join("，", parts);
        }

        static string Megabytes(long bytes) => $"{bytes / 1024.0 / 1024.0:F2} MB";
    }
}
