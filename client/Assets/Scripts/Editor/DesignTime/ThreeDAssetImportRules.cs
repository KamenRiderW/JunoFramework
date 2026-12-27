using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// source-manifest 根下的模型、贴图、动画按 3D 资源规范自动套用导入设置。
    /// 只改声明的根内资产；现有非 3D 内容和其他目录不受影响。规则和阈值见 docs/modules/assets-and-hot-update.md。
    /// </summary>
    public sealed class ThreeDAssetImportRules : AssetPostprocessor
    {
        void OnPreprocessModel()
        {
            if (SourceManifests.IsUnderRoot(assetPath) && assetImporter is ModelImporter importer)
                ApplyModel(importer, assetPath);
        }

        void OnPreprocessAnimation()
        {
            // 只改动画 FBX：静态模型虽然有动画通道，但不该套 Generic / Optimize GameObjects（会改层级）。
            if (SourceManifests.IsUnderRoot(assetPath) && ThreeDAssetRules.IsAnimationAsset(assetPath) &&
                assetImporter is ModelImporter importer)
                ApplyAnimation(importer);
        }

        void OnPreprocessTexture()
        {
            if (SourceManifests.IsUnderRoot(assetPath) && assetImporter is TextureImporter importer)
                ApplyTexture(importer, assetPath);
        }

        /// <summary>模型的设置：Scale 1、Read/Write 关、不压网格、优化网格、不导入材质；静态环境生成光照 UV。</summary>
        public static void ApplyModel(ModelImporter importer, string assetPath)
        {
            importer.globalScale = 1f;
            importer.isReadable = false;
            importer.meshCompression = ModelImporterMeshCompression.Off;
            importer.optimizeMeshPolygons = true;
            importer.optimizeMeshVertices = true;
            importer.materialImportMode = ModelImporterMaterialImportMode.None;
            importer.generateSecondaryUV = ThreeDAssetRules.CategoryOf(assetPath) == ThreeDAssetRules.ContentCategory.Environment;
            if (ThreeDAssetRules.IsAnimationAsset(assetPath)) importer.importAnimation = true;
        }

        /// <summary>动画的设置：Generic、Optimal 压缩、优化 GameObject 层级、不导入消息。</summary>
        public static void ApplyAnimation(ModelImporter importer)
        {
            importer.importAnimation = true;
            importer.animationType = ModelImporterAnimationType.Generic;
            importer.animationCompression = ModelImporterAnimationCompression.Optimal;
            importer.optimizeGameObjects = true;
            ThreeDAssetRules.DisableImportMessages(importer);
        }

        /// <summary>贴图的设置：按类别定尺寸，四个平台各设 ASTC 6x6 / DXT5 Crunch，开 mipmap，环境开 Streaming，sRGB 按用途；Cookie 贴图走单独一套。</summary>
        public static void ApplyTexture(TextureImporter importer, string assetPath)
        {
            // Cookie 贴图不能套环境贴图的平台格式：Unity 不接受给 Cookie 设 RGBA Crunched DXT5|BC3（Console 报错）。
            if (ThreeDAssetRules.IsCookie(assetPath, importer))
            {
                ApplyCookieTexture(importer);
                return;
            }
            var category = ThreeDAssetRules.CategoryOf(assetPath);
            importer.maxTextureSize = ThreeDAssetRules.MaxTextureSize(category, null);
            importer.mipmapEnabled = true;
            importer.streamingMipmaps = category == ThreeDAssetRules.ContentCategory.Environment;
            importer.streamingMipmapsPriority = 0;
            // 导入类型是 NormalMap 的贴图不管文件名一律不按 sRGB（真实内容里 ripples.png 等名字不带 normal）。
            importer.sRGBTexture = !ThreeDAssetRules.IsLinearTexture(assetPath, importer);
            importer.textureCompression = TextureImporterCompression.Compressed;
            foreach (string platform in ThreeDAssetRules.TexturePlatforms)
            {
                var expected = ThreeDAssetRules.ExpectedPlatform(assetPath, category, platform);
                var settings = importer.GetPlatformTextureSettings(platform);
                settings.overridden = true;
                settings.format = expected.Format;
                settings.maxTextureSize = expected.Size;
                settings.compressionQuality = expected.Quality;
                settings.textureCompression = TextureImporterCompression.Compressed;
                settings.crunchedCompression = expected.Format == TextureImporterFormat.DXT5Crunched;
                importer.SetPlatformTextureSettings(settings);
            }
        }

        /// <summary>Cookie 贴图：128、mipmap 开、Streaming 关、sRGB 开、主压缩 Compressed；四个平台不覆盖、自动格式、不 Crunch。</summary>
        static void ApplyCookieTexture(TextureImporter importer)
        {
            importer.maxTextureSize = ThreeDAssetRules.CookieMaxTextureSize;
            importer.mipmapEnabled = true;
            importer.streamingMipmaps = false;
            importer.streamingMipmapsPriority = 0;
            importer.sRGBTexture = true;
            importer.textureCompression = TextureImporterCompression.Compressed;
            var expected = ThreeDAssetRules.ExpectedCookiePlatform();
            foreach (string platform in ThreeDAssetRules.TexturePlatforms)
            {
                var settings = importer.GetPlatformTextureSettings(platform);
                settings.overridden = false;
                settings.format = expected.Format;
                settings.maxTextureSize = expected.Size;
                settings.compressionQuality = expected.Quality;
                settings.textureCompression = TextureImporterCompression.Compressed;
                settings.crunchedCompression = false;
                importer.SetPlatformTextureSettings(settings);
            }
        }
    }
}
