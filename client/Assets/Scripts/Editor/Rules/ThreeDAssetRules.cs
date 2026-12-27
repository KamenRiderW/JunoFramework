using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 3D 资源规矩：检查 source-manifest 根下的模型、贴图、动画和 shader 的导入设置。
    /// 规则和阈值见 docs/modules/assets-and-hot-update.md；导入时由 ThreeDAssetImportRules 自动套用，构建前检查用菜单 JunoFramework/检查/3D 资源规矩。
    /// 正反例：菜单 JunoFramework/自检工具/正反例：3D 资源规矩（ThreeDAssetRulesCheckTest）。
    /// </summary>
    public static class ThreeDAssetRules
    {
        /// <summary>3D 内容的四个类别；贴图尺寸和是否生成光照 UV 按类别定。</summary>
        public enum ContentCategory
        {
            Environment,
            Character,
            Effects,
            Prop,
        }

        /// <summary>贴图要单独检查的平台（和图集、声音一样四个）。</summary>
        public static readonly string[] TexturePlatforms = { "Android", "iPhone", "Standalone", "WebGL" };

        /// <summary>Cookie 贴图（灯光投影）的固定最大边长：样例 Cookie 是 128，平台不覆盖、不 Crunch。</summary>
        public const int CookieMaxTextureSize = 128;

        // 启发式：在整份 shader 文本里找 SubShader 标签，不解析 shader 结构；注释/字符串里出现同样的文字也会误判
        // （docs/modules/assets-and-hot-update.md 的“限制”节写明了）。
        static readonly Regex UrpTag = new Regex("\"RenderPipeline\"\\s*=\\s*\"UniversalPipeline\"");

        // Unity 2022.3 的 ModelImporter 没有 importMessages（旧版导入器的选项，样例 .meta 里也没有）。
        // 属性存在时（别的 Unity 版本）照样关掉并检查；不存在或只读就不处理。2022.3 上这个分支不会执行。
        static readonly PropertyInfo ImportMessagesProperty = typeof(ModelImporter).GetProperty("importMessages");

        /// <summary>这个模型是不是开着 Import Messages（Unity 2022.3 没有这个开关，返回 false）。</summary>
        public static bool ImportsMessages(ModelImporter importer)
        {
            try
            {
                return ImportMessagesProperty?.GetValue(importer) is bool value && value;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>关掉 Import Messages（Unity 2022.3 没有这个开关；属性只读时也不改）。</summary>
        public static void DisableImportMessages(ModelImporter importer)
        {
            if (ImportMessagesProperty == null || !ImportMessagesProperty.CanWrite) return;
            try
            {
                ImportMessagesProperty.SetValue(importer, false);
            }
            catch (Exception)
            {
                // 只读或版本差异：不改导入设置（Unity 2022.3 走不到这里）。
            }
        }

        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log("[ThreeDAssetRules] " + report);
            else Debug.LogError("[ThreeDAssetRules] " + problem);
        }

        /// <summary>检查整个项目：source-manifest 本身，以及每个根下的模型、贴图、动画和 shader。没问题返回 true。</summary>
        public static bool Check(out string problem, out string report)
        {
            SourceManifests.Invalidate();
            var problems = new List<string>(SourceManifests.Problems);
            int models = 0, textures = 0, animations = 0, shaders = 0;
            foreach (var manifest in SourceManifests.All)
            {
                foreach (string path in FindAssets("t:Model", manifest.Root))
                {
                    models++;
                    if (IsAnimationAsset(path)) animations++;
                    if (AssetImporter.GetAtPath(path) is ModelImporter importer)
                        problems.AddRange(ModelProblems(path, importer));
                }
                foreach (string path in FindAssets("t:Texture2D", manifest.Root))
                {
                    if (!(AssetImporter.GetAtPath(path) is TextureImporter importer)) continue;
                    textures++;
                    problems.AddRange(TextureProblems(path, importer));
                }
                foreach (string path in FindAssets("t:Shader", manifest.Root).Where(p => p.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)))
                {
                    shaders++;
                    string issue = ShaderProblem(path);
                    if (issue != null) problems.Add(issue);
                }
            }
            bool ok = problems.Count == 0;
            problem = ok ? null : RuleHelpers.ProblemList("3D 资源规矩", "docs/modules/assets-and-hot-update.md", problems);
            // 只有通过时才给“检查通过”的 report；失败时为 null，避免日志里“N 个问题”后面跟着“检查通过”（S3）。
            report = ok
                ? $"3D 资源规矩检查通过（{SourceManifests.All.Count} 个 source-manifest、{models} 个模型、{textures} 张贴图、{animations} 个动画、{shaders} 个 shader）"
                : null;
            return ok;
        }

        /// <summary>模型设置的问题（Scale、Read/Write、Mesh Compression、Optimize、材质、光照 UV、动画）。</summary>
        public static IEnumerable<string> ModelProblems(string path, ModelImporter importer)
        {
            if (!Mathf.Approximately(importer.globalScale, 1f))
                yield return $"{path}：Scale 要是 1（现在 {importer.globalScale}）";
            if (importer.isReadable)
                yield return $"{path}：Read/Write 开着（要关掉：运行时只读导入的网格）";
            if (importer.meshCompression != ModelImporterMeshCompression.Off)
                yield return $"{path}：Mesh Compression 要是 Off（现在 {importer.meshCompression}）";
            if (!importer.optimizeMeshPolygons || !importer.optimizeMeshVertices)
                yield return $"{path}：Optimize Mesh 没开";
            if (importer.materialImportMode != ModelImporterMaterialImportMode.None)
                yield return $"{path}：Import Materials 开着（材质用项目里的）";
            bool environment = CategoryOf(path) == ContentCategory.Environment;
            if (environment && !importer.generateSecondaryUV)
                yield return $"{path}：静态环境的 Generate Lightmap UVs 没开";
            if (!environment && importer.generateSecondaryUV)
                yield return $"{path}：Generate Lightmap UVs 开着（只有静态环境开）";
            if (!IsAnimationAsset(path)) yield break;
            if (!importer.importAnimation)
                yield return $"{path}：动画没导入（Import Animation 关着）";
            if (importer.animationType != ModelImporterAnimationType.Generic)
                yield return $"{path}：动画类型不是 Generic（现在 {importer.animationType}）";
            if (importer.animationCompression != ModelImporterAnimationCompression.Optimal)
                yield return $"{path}：动画压缩不是 Optimal（现在 {importer.animationCompression}）";
            if (!importer.optimizeGameObjects)
                yield return $"{path}：Optimize 没开（动画要合并且优化 GameObject 层级）";
            if (ImportsMessages(importer))
                yield return $"{path}：Import Messages 开着";
        }

        /// <summary>贴图设置的问题（最大尺寸、mipmap、Streaming、sRGB、主设置压缩、四个平台的格式/尺寸/Crunch）；Cookie 贴图按单独的规则查。</summary>
        public static IEnumerable<string> TextureProblems(string path, TextureImporter importer)
        {
            if (IsCookie(path, importer))
            {
                foreach (string issue in CookieTextureProblems(path, importer)) yield return issue;
                yield break;
            }
            var category = CategoryOf(path);
            int size = MaxTextureSize(category, null);
            if (importer.maxTextureSize != size)
                yield return $"{path}：最大尺寸 {importer.maxTextureSize}（应为 {size}）";
            if (!importer.mipmapEnabled)
                yield return $"{path}：mipmap 没开";
            bool streaming = category == ContentCategory.Environment;
            if (streaming && !importer.streamingMipmaps)
                yield return $"{path}：Streaming 没开（环境贴图要开）";
            if (!streaming && importer.streamingMipmaps)
                yield return $"{path}：Streaming 开着（只有环境贴图开）";
            bool linear = IsLinearTexture(path, importer);
            if (!linear && !importer.sRGBTexture)
                yield return $"{path}：sRGB 关着（颜色贴图要开）";
            if (linear && importer.sRGBTexture)
                yield return $"{path}：sRGB 开着（法线、数据贴图要关）";
            if (importer.textureCompression != TextureImporterCompression.Compressed)
                yield return $"{path}：Texture Compression 要是 Compressed（现在 {importer.textureCompression}；要压，不然包体和显存变大）";
            foreach (string platform in TexturePlatforms)
            {
                var expected = ExpectedPlatform(path, category, platform);
                var actual = importer.GetPlatformTextureSettings(platform);
                if (!actual.overridden || actual.format != expected.Format || actual.maxTextureSize != expected.Size ||
                    actual.compressionQuality != expected.Quality)
                {
                    yield return $"{path}：{platform} 平台格式/尺寸不对（现在 {(actual.overridden ? actual.format.ToString() : "没单独设置")}" +
                                 $"、{actual.maxTextureSize}；应为 {expected.Format}、{expected.Size}、质量 {expected.Quality}）";
                    continue;
                }
                bool crunch = expected.Format == TextureImporterFormat.DXT5Crunched;
                if (actual.crunchedCompression != crunch)
                    yield return $"{path}：{platform} 平台 Crunch 要{(crunch ? "开" : "关")}" +
                                 $"（现在 {(actual.crunchedCompression ? "开" : "关")}；{expected.Format} 要{(crunch ? "开" : "关")}）";
            }
        }

        /// <summary>Cookie 贴图的问题：128、mipmap 开、Streaming 关、sRGB 开、主压缩 Compressed，四个平台不单独覆盖也不 Crunch。</summary>
        static IEnumerable<string> CookieTextureProblems(string path, TextureImporter importer)
        {
            if (importer.maxTextureSize != CookieMaxTextureSize)
                yield return $"{path}：Cookie 最大尺寸 {importer.maxTextureSize}（应为 {CookieMaxTextureSize}）";
            if (!importer.mipmapEnabled)
                yield return $"{path}：mipmap 没开";
            if (importer.streamingMipmaps)
                yield return $"{path}：Streaming 开着（Cookie 要关）";
            if (!importer.sRGBTexture)
                yield return $"{path}：sRGB 关着（Cookie 是颜色贴图，要开）";
            if (importer.textureCompression != TextureImporterCompression.Compressed)
                yield return $"{path}：Texture Compression 要是 Compressed（现在 {importer.textureCompression}；要压，不然包体和显存变大）";
            var expected = ExpectedCookiePlatform();
            foreach (string platform in TexturePlatforms)
            {
                var actual = importer.GetPlatformTextureSettings(platform);
                if (actual.overridden)
                {
                    yield return $"{path}：{platform} 平台不该单独覆盖（Cookie 用自动格式；现在 {actual.format}、{actual.maxTextureSize}）";
                    continue;
                }
                if ((actual.format != expected.Format &&
                     actual.format.ToString() != "AutomaticCompressed") ||
                    actual.maxTextureSize != expected.Size ||
                    actual.compressionQuality != expected.Quality || actual.crunchedCompression)
                    yield return $"{path}：{platform} 平台 Cookie 设置不对（应为自动格式、{expected.Size}、质量 {expected.Quality}、不 Crunch；" +
                                 $"现在 {actual.format}、{actual.maxTextureSize}、质量 {actual.compressionQuality}、" +
                                 $"Crunch {(actual.crunchedCompression ? "开" : "关")}）";
            }
        }

        /// <summary>shader 是不是 URP shader（SubShader 要声明 RenderPipeline = UniversalPipeline）；是返回 null。</summary>
        public static string ShaderProblem(string path)
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                return $"{path}：读不出来（{e.Message}）";
            }
            if (UrpTag.IsMatch(text)) return null;
            return $"{path}：不是 URP shader（SubShader 没有 \"RenderPipeline\" = \"UniversalPipeline\"；要换成 URP shader，或转换后删掉原文件）";
        }

        /// <summary>3D 内容的类别：路径里有 Characters/Creatures 是角色，Environment/Terrains/Skybox 是环境，Effects 是特效，其余是道具。</summary>
        public static ContentCategory CategoryOf(string assetPath)
        {
            if (HasSegment(assetPath, "/Characters/") || HasSegment(assetPath, "/Creatures/")) return ContentCategory.Character;
            if (HasSegment(assetPath, "/Environment/") || HasSegment(assetPath, "/Terrains/") ||
                HasSegment(assetPath, "/Skybox/") || HasSegment(assetPath, "/Cookies/")) return ContentCategory.Environment;
            if (HasSegment(assetPath, "/Effects/") || HasSegment(assetPath, "/AnimatedSprites/") || HasSegment(assetPath, "/VFX/"))
                return ContentCategory.Effects;
            return ContentCategory.Prop;
        }

        /// <summary>Cookie 贴图：路径在 /Cookies/ 下，或导入类型是 Cookie（灯光投影贴图），两种都算。</summary>
        public static bool IsCookie(string assetPath, TextureImporter importer) =>
            HasSegment(assetPath, "/Cookies/") ||
            (importer != null && importer.textureType == TextureImporterType.Cookie);

        /// <summary>动画 FBX：在 Animations/ 下，或文件名以 @ 开头。</summary>
        public static bool IsAnimationAsset(string assetPath) =>
            HasSegment(assetPath, "/Animations/") || Path.GetFileName(assetPath).StartsWith("@", StringComparison.Ordinal);

        /// <summary>这个类别的贴图在某个平台的最大边长（platform 为 null 时取所有平台里最大的）。</summary>
        public static int MaxTextureSize(ContentCategory category, string platform)
        {
            bool mobile = platform == "Android" || platform == "iPhone" || platform == "WebGL";
            switch (category)
            {
                case ContentCategory.Environment: return mobile ? 1024 : 2048;
                case ContentCategory.Character: return 2048;
                case ContentCategory.Effects: return 512;
                default: return 1024;
            }
        }

        /// <summary>
        /// 法线、粗糙度、遮罩这类数据贴图不按 sRGB 读；颜色贴图（Albedo、Emission 等）按 sRGB。
        /// 后缀对照 3DGameKit 真实内容：smoothness、specgloss、curvature、microdetail 都是数据贴图。
        /// 有导入器时再看类型：NormalMap 一律按线性（见下面的重载）；这里只看文件名。
        /// </summary>
        public static bool IsLinearTexture(string assetPath) => IsLinearTexture(assetPath, null);

        /// <summary>
        /// 和上一个一样，但导入类型是 TextureImporterType.NormalMap 的贴图不管文件名一律按线性：
        /// 真实内容里 ripples.png、Ellen_Hair_Flowmap.tif、Ripple.tif 的名字不带 normal，样例 .meta 是 NormalMap/sRGB 0。
        /// </summary>
        public static bool IsLinearTexture(string assetPath, TextureImporter importer)
        {
            if (importer != null && importer.textureType == TextureImporterType.NormalMap) return true;
            string name = Path.GetFileNameWithoutExtension(assetPath).ToLowerInvariant();
            if (name.Contains("normal") || name.EndsWith("_n") || name.Contains("_n_")) return true;
            if (name.Contains("occlusion") || name.Contains("roughness") || name.Contains("metallic") ||
                name.Contains("height") || name.Contains("specular")) return true;
            if (name.Contains("smoothness") || name.Contains("specgloss") || name.Contains("spec_gloss") ||
                name.Contains("curvature") || name.Contains("microdetail")) return true;
            // mask / detailmask：真实内容里有两张 mask——环境细节遮罩在 /Textures/ 下（数据贴图），
            // UI 的 HealthIconMask 在 /Sprites/ 下（颜色遮罩）。只把 /Textures/ 下的当线性贴图。
            return assetPath.Replace('\\', '/').Contains("/Textures/") && name.Contains("mask");
        }

        /// <summary>某个平台期望的贴图格式、最大尺寸和压缩质量（和图集同一套：安卓/iOS ASTC 6x6、桌面/WebGL DXT5 Crunch）。</summary>
        public static (TextureImporterFormat Format, int Size, int Quality) ExpectedPlatform(string path,
            ContentCategory category, string platform)
        {
            bool astc = platform == "Android" || platform == "iPhone";
            return (astc ? TextureImporterFormat.ASTC_6x6 : TextureImporterFormat.DXT5Crunched,
                MaxTextureSize(category, platform), astc ? 50 : 100);
        }

        /// <summary>Cookie 贴图四个平台的期望：自动格式、128、质量 50，不单独覆盖、不 Crunch（Unity 读回时常显示 AutomaticCompressed）。</summary>
        public static (TextureImporterFormat Format, int Size, int Quality) ExpectedCookiePlatform() =>
            (TextureImporterFormat.Automatic, CookieMaxTextureSize, 50);

        static IEnumerable<string> FindAssets(string filter, string root) =>
            AssetDatabase.FindAssets(filter, new[] { root }).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p);

        static bool HasSegment(string path, string segment) =>
            path.Replace('\\', '/').IndexOf(segment, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
