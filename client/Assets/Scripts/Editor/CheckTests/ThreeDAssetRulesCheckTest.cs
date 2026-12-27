using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JunoFramework.Game.Audio;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：3D 资源规矩、导入设置的自动套用、source-manifest 的音频豁免和检查。
    /// 自己建一套临时 fixture（OBJ、PNG、Cookie PNG、WAV、URP/内置 shader、manifest）真导入，各用对的、错的例子看认不认得出；
    /// 测完把临时 fixture 删掉。整个项目检查不作为正例跑（F1 导入真实内容后、F2 转换 shader 前会预期红），
    /// 只有 S3 的“失败时不生成 report”断言会故意让它失败；其余由 preflight.3d-assets 和 G5 证据单独跑。菜单 JunoFramework/自检工具/正反例：3D 资源规矩，
    /// 结果看 [ThreeDAssetRulesCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// 动画没有真实动画 FBX fixture：ApplyAnimation 直接测 helper，真实导入证据来自 TEMP fixture/F1 的 87 个动画。
    /// </summary>
    public static class ThreeDAssetRulesCheckTest
    {
        const string Tag = "[ThreeDAssetRulesCheckTest]";
        const string Parent = "Assets/ThirdParty/JunoFrameworkThreeDCheckTest";
        const string Root = Parent + "/__Fixture__";
        const string ManifestPath = Root + "/source-manifest.json";
        const string ModelPath = Root + "/Art/Models/Environment/Fixture.obj";
        const string TexturePath = Root + "/Art/Textures/Environment/Color.png";
        const string NormalPath = Root + "/Art/Textures/Dropship/Normal.png";
        const string UrpShaderPath = Root + "/Art/Shaders/Urp.shader";
        const string BuiltInShaderPath = Root + "/Art/Shaders/BuiltIn.shader";
        const string ClipPath = Root + "/Audio/Sfx/Short/Click.wav";
        const string AmbiencePath = Root + "/Audio/Ambience/Loop.wav";
        const string LooseAudioPath = Root + "/Art/Audio/Loose.wav";
        const string SmoothnessPath = Root + "/Art/Textures/Effects/Acid_Smoothness.png";
        const string SpecGlossPath = Root + "/Art/Textures/Environment/Fungus_SpecGloss.png";
        const string CurvaturePath = Root + "/Art/Textures/Environment/Rock/RockDetail_Curvature.png";
        const string MicrodetailPath = Root + "/Art/Textures/Characters/Ellen/Ellen_Head_Microdetail.png";
        // 文件名不带 normal，但导入类型改成 NormalMap：真实内容里 ripples.png、Ellen_Hair_Flowmap.tif、Ripple.tif 就是这种。
        const string NormalMapTypePath = Root + "/Art/Textures/Effects/RippleFx.png";
        // Cookie 贴图：路径在 /Cookies/ 下；Unity 不接受给 Cookie 设 DXT5 Crunch 的平台覆盖（Console 报错）。
        const string CookiePath = Root + "/Art/Textures/Cookies/Cookie.png";
        const string CanonicalAudioFolders = "\"Audio/Sfx/Short\",\"Audio/Sfx/Long\",\"Audio/Ambience\",\"Audio/Music\"";

        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            try
            {
                CreateFixture();
                Manifest();
                Models();
                Textures();
                Shaders();
                Audio();
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }
            finally
            {
                AssetDatabase.DeleteAsset(Root);
                AssetDatabase.DeleteAsset(Parent);
                AssetDatabase.Refresh();
                SourceManifests.Invalidate();
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void CreateFixture()
        {
            AssetDatabase.DeleteAsset(Parent);
            WriteManifest(CanonicalAudioFolders);
            Write(ModelPath, "o Fixture\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            WritePng(TexturePath, Color.white);
            WritePng(NormalPath, new Color(0.5f, 0.5f, 1f));
            WritePng(SmoothnessPath, Color.gray);
            WritePng(SpecGlossPath, Color.gray);
            WritePng(CurvaturePath, Color.gray);
            WritePng(MicrodetailPath, Color.gray);
            WritePng(NormalMapTypePath, new Color(0.5f, 0.5f, 1f));
            WritePng(CookiePath, Color.white);
            WriteBytes(ClipPath, Wav(0.25f));
            WriteBytes(AmbiencePath, Wav(0.25f));
            WriteBytes(LooseAudioPath, Wav(0.25f));
            Write(UrpShaderPath, UrpShader);
            AssetDatabase.ImportAsset(ManifestPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(ModelPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(TexturePath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(NormalPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(SmoothnessPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(SpecGlossPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(CurvaturePath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(MicrodetailPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(NormalMapTypePath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(CookiePath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(ClipPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(AmbiencePath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(LooseAudioPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(UrpShaderPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.Refresh();
            SourceManifests.Invalidate();
        }

        // ---- manifest 本身 ----
        static void Manifest()
        {
            // 只断言 fixture 自己的 manifest：项目里以后会有真实 source-manifest（F1），不能写死全局只有 1 个。
            var fixture = SourceManifests.ForAsset(ModelPath);
            int fixtureManifests = FixtureManifestCount();
            Check(fixture != null && fixture.Root == Root && fixtureManifests == 1 && SourceManifests.Problems.Count == 0,
                $"manifest / 合法的 manifest 认出 fixture 一个、没有问题（{fixtureManifests} 个、{SourceManifests.Problems.Count} 个问题）");
            Check(fixture != null && fixture.Exempts(SourceManifests.AudioComponentsRule) &&
                  fixture.Exempts(SourceManifests.UiTextRule),
                "manifest / 根内资产找得到自己的 manifest，audio-components、ui-text 豁免开着");
            Check(SourceManifests.ExemptsUiText(ModelPath) && !SourceManifests.ExemptsUiText("Assets/Other/Test.prefab"),
                "manifest / ui-text 按根范围认：根内是、根外不是");
            Check(SourceManifests.AudioFolderOf(ClipPath) == "Audio/Sfx/Short" &&
                  SourceManifests.AudioFolderOf(AmbiencePath) == "Audio/Ambience",
                "manifest / 声音文件认得在哪个声明的音频文件夹");
            Check(SourceManifests.ForAsset("Assets/Other/Test.ogg") == null, "manifest / 根外的资产不归任何 manifest");
            // Windows 上目录不区分大小写；manifest 的 root 大小写写错也要照常认根。
            Check(SourceManifests.ForAsset(ModelPath.ToLowerInvariant())?.Root == Root,
                "manifest / 根路径比较不区分大小写");

            // 音频文件夹同样不区分大小写；认出的文件夹要用规范大小写（后面按 /Sfx/Short 这类后缀判格式）。
            WriteManifest("\"audio/sfx/short\",\"AUDIO/AMBIENCE\",\"Audio/Music\"");
            AssetDatabase.ImportAsset(ManifestPath, ImportAssetOptions.ForceUpdate);
            SourceManifests.Invalidate();
            Check(SourceManifests.Problems.Count == 0 &&
                  SourceManifests.AudioFolderOf(ClipPath) == "Audio/Sfx/Short" &&
                  SourceManifests.AudioFolderOf(AmbiencePath) == "Audio/Ambience",
                $"manifest / 音频文件夹比较不区分大小写、用规范大小写（{SourceManifests.Problems.Count} 个问题）");
            WriteManifest(CanonicalAudioFolders);
            AssetDatabase.ImportAsset(ManifestPath, ImportAssetOptions.ForceUpdate);
            SourceManifests.Invalidate();
            Check(SourceManifests.Problems.Count == 0, "manifest / 恢复规范大小写后 fixture 干净");

            string badRoot = Root + "/Bad";
            string badManifest = badRoot + "/source-manifest.json";
            Write(badManifest, "{\"schemaVersion\":2,\"root\":\"" + badRoot + "\",\"exemptRules\":[\"code\"],\"audioFolders\":[\"Audio/Other\"]}");
            AssetDatabase.ImportAsset(badManifest, ImportAssetOptions.ForceUpdate);
            SourceManifests.Invalidate();
            string bad = string.Join("\n", SourceManifests.Problems);
            Check(bad.Contains("schemaVersion"), $"manifest / schemaVersion 不对报出来：{bad}");
            Check(bad.Contains("豁免规则"), $"manifest / 不认识的 exemptRules 报出来：{bad}");
            Check(bad.Contains("音频文件夹"), $"manifest / 不认识的 audioFolders 报出来：{bad}");

            string nestedRoot = Root + "/Nested";
            string nestedManifest = nestedRoot + "/source-manifest.json";
            Write(nestedManifest,
                "{\"schemaVersion\":1,\"root\":\"" + nestedRoot + "\",\"exemptRules\":[\"audio-components\"]," +
                "\"audioFolders\":[\"Audio/Sfx/Short\"]}");
            AssetDatabase.ImportAsset(nestedManifest, ImportAssetOptions.ForceUpdate);
            SourceManifests.Invalidate();
            string overlap = string.Join("\n", SourceManifests.Problems);
            Check(overlap.Contains("重叠"), $"manifest / 根重叠报出来：{overlap}");
            AssetDatabase.DeleteAsset(badRoot);
            AssetDatabase.DeleteAsset(nestedRoot);
            AssetDatabase.Refresh();
            SourceManifests.Invalidate();
            Check(FixtureManifestCount() == 1 && SourceManifests.Problems.Count == 0, "manifest / 删掉坏的 manifest 以后 fixture 恢复干净");
        }

        /// <summary>只数 fixture 自己的 manifest（F1 的真实 manifest 不算）。</summary>
        static int FixtureManifestCount() =>
            SourceManifests.All.Count(m => m.Root == Root || m.Root.StartsWith(Root + "/", StringComparison.Ordinal));

        // ---- 模型和动画 ----
        static void Models()
        {
            var importer = AssetImporter.GetAtPath(ModelPath) as ModelImporter;
            if (importer == null)
            {
                Check(false, "模型 / 临时 OBJ 没导入");
                return;
            }
            Check(importer.globalScale == 1f && !importer.isReadable &&
                  importer.meshCompression == ModelImporterMeshCompression.Off &&
                  importer.optimizeMeshPolygons && importer.optimizeMeshVertices &&
                  importer.materialImportMode == ModelImporterMaterialImportMode.None &&
                  importer.generateSecondaryUV,
                "模型 / 自动套用：Scale 1、Read/Write 关、网格不压、Optimize、不导入材质、静态环境生成光照 UV");
            Check(ThreeDAssetRules.CategoryOf(ModelPath) == ThreeDAssetRules.ContentCategory.Environment &&
                  ThreeDAssetRules.CategoryOf("Assets/X/Art/Models/Characters/Hero.fbx") == ThreeDAssetRules.ContentCategory.Character &&
                  ThreeDAssetRules.CategoryOf("Assets/X/Art/Models/Effects/Burst.fbx") == ThreeDAssetRules.ContentCategory.Effects &&
                  ThreeDAssetRules.CategoryOf("Assets/X/Art/Models/Props/Crate.fbx") == ThreeDAssetRules.ContentCategory.Prop,
                "模型 / 按路径分类：环境、角色、特效、道具");
            Check(ThreeDAssetRules.IsAnimationAsset(Root + "/Art/Animations/AnimationClips/@Clip.fbx") &&
                  ThreeDAssetRules.IsAnimationAsset("Assets/X/@Idle.fbx") &&
                  !ThreeDAssetRules.IsAnimationAsset(ModelPath),
                "模型 / 动画 FBX 的识别：Animations/ 下或以 @ 开头");
            Check(!ThreeDAssetRules.ModelProblems(ModelPath, importer).Any(), "模型 / 自动套用后没有模型问题");

            bool readable = importer.isReadable;
            importer.isReadable = true;
            Expect("模型 / Read/Write 开着报出来", ThreeDAssetRules.ModelProblems(ModelPath, importer), "Read/Write");
            importer.isReadable = readable;

            var compression = importer.animationCompression;
            var type = importer.animationType;
            bool optimize = importer.optimizeGameObjects;
            bool animation = importer.importAnimation;
            // 永久 fixture 没有动画 FBX：这里只测 helper 本身。真实动画 FBX 的自动套用证据来自 TEMP fixture /
            // F1 导入的 87 个动画；不要把这句当成“真实导入动画”的证据。
            ThreeDAssetImportRules.ApplyAnimation(importer);
            Check(importer.importAnimation && importer.animationType == ModelImporterAnimationType.Generic &&
                  importer.animationCompression == ModelImporterAnimationCompression.Optimal &&
                  importer.optimizeGameObjects && !ThreeDAssetRules.ImportsMessages(importer),
                "动画 / helper 套用：导入动画、Generic、Optimal、Optimize GameObjects、Import Messages 关");
            importer.importAnimation = animation;
            importer.animationType = type;
            importer.animationCompression = compression;
            importer.optimizeGameObjects = optimize;

            importer.animationCompression = ModelImporterAnimationCompression.KeyframeReduction;
            Expect("动画 / 压缩不是 Optimal 报出来", ThreeDAssetRules.ModelProblems(Root + "/Art/Animations/AnimationClips/@Clip.fbx", importer),
                "动画压缩不是 Optimal");
            importer.animationCompression = compression;
            importer.SaveAndReimport();
        }

        // ---- 贴图 ----
        static void Textures()
        {
            var environment = AssetImporter.GetAtPath(TexturePath) as TextureImporter;
            var normal = AssetImporter.GetAtPath(NormalPath) as TextureImporter;
            if (environment == null || normal == null)
            {
                Check(false, "贴图 / 临时 PNG 没导入");
                return;
            }
            Check(environment.maxTextureSize == 2048 && environment.mipmapEnabled && environment.streamingMipmaps &&
                  environment.sRGBTexture, "贴图 / 环境颜色贴图：2048、mipmap、Streaming、sRGB");
            Check(normal.maxTextureSize == 1024 && normal.mipmapEnabled && !normal.streamingMipmaps && !normal.sRGBTexture,
                "贴图 / 法线（道具）：1024、mipmap、不开 Streaming、不按 sRGB");
            var android = environment.GetPlatformTextureSettings("Android");
            var standalone = environment.GetPlatformTextureSettings("Standalone");
            Check(android.overridden && android.format == TextureImporterFormat.ASTC_6x6 && android.maxTextureSize == 1024 &&
                  android.compressionQuality == 50,
                "贴图 / Android：ASTC 6x6、1024、质量 50");
            Check(standalone.overridden && standalone.format == TextureImporterFormat.DXT5Crunched &&
                  standalone.maxTextureSize == 2048 && standalone.compressionQuality == 100,
                "贴图 / Standalone：DXT5 Crunch、2048、质量 100");
            Check(environment.textureCompression == TextureImporterCompression.Compressed &&
                  android.textureCompression == TextureImporterCompression.Compressed && !android.crunchedCompression &&
                  standalone.textureCompression == TextureImporterCompression.Compressed && standalone.crunchedCompression,
                "贴图 / 压缩：主设置 Compressed，ASTC 不 Crunch，DXT5 Crunch");
            var dataTextures = new[] { SmoothnessPath, SpecGlossPath, CurvaturePath, MicrodetailPath }
                .Select(p => (Path: p, Importer: AssetImporter.GetAtPath(p) as TextureImporter)).ToArray();
            Check(dataTextures.All(t => t.Importer != null && !t.Importer.sRGBTexture &&
                                        !ThreeDAssetRules.TextureProblems(t.Path, t.Importer).Any()),
                "贴图 / smoothness、specgloss、curvature、microdetail 按数据贴图：sRGB 关、没有贴图问题");
            Check(ThreeDAssetRules.IsLinearTexture("Assets/ThirdParty/X/Art/Textures/Environment/Rock/DistantTerrain_DetailMask.tif") &&
                  !ThreeDAssetRules.IsLinearTexture("Assets/ThirdParty/X/Art/Sprites/UI/HUD/HealthIconMask.png"),
                "贴图 / 遮罩只在 /Textures/ 下按数据贴图；UI 的 Mask 图不误判");
            Check(ThreeDAssetRules.MaxTextureSize(ThreeDAssetRules.ContentCategory.Environment, "Android") == 1024 &&
                  ThreeDAssetRules.MaxTextureSize(ThreeDAssetRules.ContentCategory.Environment, "Standalone") == 2048 &&
                  ThreeDAssetRules.MaxTextureSize(ThreeDAssetRules.ContentCategory.Character, "Android") == 2048 &&
                  ThreeDAssetRules.MaxTextureSize(ThreeDAssetRules.ContentCategory.Effects, "Standalone") == 512,
                "贴图 / 分类尺寸：环境手机 1024、桌面 2048；角色 2048；特效 512");
            Check(!ThreeDAssetRules.TextureProblems(TexturePath, environment).Any() &&
                  !ThreeDAssetRules.TextureProblems(NormalPath, normal).Any(), "贴图 / 自动套用后没有贴图问题");

            bool streaming = environment.streamingMipmaps;
            environment.streamingMipmaps = false;
            Expect("贴图 / 环境 Streaming 没开报出来", ThreeDAssetRules.TextureProblems(TexturePath, environment), "Streaming 没开");
            environment.streamingMipmaps = streaming;

            var wrong = android;
            wrong.overridden = false;
            // TextureImporterPlatformSettings 是 struct：wrong 是拷贝，改它不会改 android。
            environment.SetPlatformTextureSettings(wrong);
            Expect("贴图 / 平台设置不对报出来", ThreeDAssetRules.TextureProblems(TexturePath, environment), "Android 平台格式");
            // 2022.3 里直接用保存的拷贝 SetPlatformTextureSettings 恢复平台覆盖不可靠（实测 Android 还显示“没单独设置”）：
            // 重新导入让 OnPreprocessTexture 把平台设置套回来，再重新取导入器（顺带验证自动套用能修回来）。
            environment.SaveAndReimport();
            environment = (TextureImporter)AssetImporter.GetAtPath(TexturePath);
            android = environment.GetPlatformTextureSettings("Android");

            bool srgb = normal.sRGBTexture;
            normal.sRGBTexture = true;
            Expect("贴图 / 法线按 sRGB 报出来", ThreeDAssetRules.TextureProblems(NormalPath, normal), "sRGB 开着");
            normal.sRGBTexture = srgb;

            var compression = environment.textureCompression;
            environment.textureCompression = TextureImporterCompression.Uncompressed;
            Expect("贴图 / Texture Compression 不是 Compressed 报出来", ThreeDAssetRules.TextureProblems(TexturePath, environment),
                "Texture Compression");
            environment.textureCompression = compression;

            var noCrunch = standalone;
            noCrunch.crunchedCompression = false;
            environment.SetPlatformTextureSettings(noCrunch);
            Expect("贴图 / 平台 Crunch 不对报出来", ThreeDAssetRules.TextureProblems(TexturePath, environment), "Standalone 平台");
            environment.SetPlatformTextureSettings(standalone);

            // 文件名不带 normal、导入类型是 NormalMap：一律按数据贴图。
            var normalType = AssetImporter.GetAtPath(NormalMapTypePath) as TextureImporter;
            if (normalType == null)
            {
                Check(false, "贴图 / NormalMap 类型的临时 PNG 没导入");
                return;
            }
            normalType.textureType = TextureImporterType.NormalMap;
            normalType.SaveAndReimport();
            normalType = (TextureImporter)AssetImporter.GetAtPath(NormalMapTypePath);
            Check(normalType.textureType == TextureImporterType.NormalMap && !normalType.sRGBTexture &&
                  !ThreeDAssetRules.TextureProblems(NormalMapTypePath, normalType).Any(),
                $"贴图 / 文件名不带 normal、导入类型是 NormalMap：sRGB 关、没有贴图问题（sRGB={normalType.sRGBTexture}）");
            bool normalTypeSrgb = normalType.sRGBTexture;
            normalType.sRGBTexture = true;
            Expect("贴图 / 导入类型 NormalMap 的贴图 sRGB 开着也报出来",
                ThreeDAssetRules.TextureProblems(NormalMapTypePath, normalType), "sRGB 开着");
            normalType.sRGBTexture = normalTypeSrgb;
            normalType.SaveAndReimport();

            // Cookie 贴图走单独规则：128、mipmap、不开 Streaming、sRGB、Compressed，四个平台不覆盖也不 Crunch。
            // Unity 不接受给 Cookie 设 DXT5 Crunch 的平台覆盖（真实内容导入时 Console 报的错），套用不能再设成那样。
            var cookie = AssetImporter.GetAtPath(CookiePath) as TextureImporter;
            if (cookie == null)
            {
                Check(false, "贴图 / Cookie 的临时 PNG 没导入");
                return;
            }
            cookie.textureType = TextureImporterType.Cookie;
            cookie.SaveAndReimport();
            cookie = (TextureImporter)AssetImporter.GetAtPath(CookiePath);
            Check(ThreeDAssetRules.IsCookie(CookiePath, cookie) &&
                  ThreeDAssetRules.IsCookie(Root + "/Art/Textures/Cookies/Any.png", null) &&
                  !ThreeDAssetRules.IsCookie(TexturePath, environment),
                "贴图 / Cookie 识别：/Cookies/ 路径或导入类型 Cookie 都算，别的贴图不算");
            Check(cookie.maxTextureSize == 128 && cookie.mipmapEnabled && !cookie.streamingMipmaps &&
                  cookie.sRGBTexture && cookie.textureCompression == TextureImporterCompression.Compressed,
                $"贴图 / Cookie：128、mipmap、不开 Streaming、sRGB、Compressed（{cookie.maxTextureSize}、" +
                $"mipmap={cookie.mipmapEnabled}、Streaming={cookie.streamingMipmaps}、sRGB={cookie.sRGBTexture}、" +
                $"压缩={cookie.textureCompression}）");
            var cookiePlatforms = ThreeDAssetRules.TexturePlatforms
                .Select(p => (Platform: p, Settings: cookie.GetPlatformTextureSettings(p))).ToArray();
            Check(cookiePlatforms.All(t => !t.Settings.overridden &&
                                           (t.Settings.format == TextureImporterFormat.Automatic ||
                                            t.Settings.format.ToString() == "AutomaticCompressed") &&
                                           t.Settings.maxTextureSize == 128 &&
                                           t.Settings.compressionQuality == 50 &&
                                           !t.Settings.crunchedCompression),
                "贴图 / Cookie 四个平台：不覆盖、自动格式、128、质量 50、不 Crunch");
            Check(!ThreeDAssetRules.TextureProblems(CookiePath, cookie).Any(), "贴图 / Cookie 自动套用后没有贴图问题");

            var cookieOverride = cookie.GetPlatformTextureSettings("Standalone");
            cookieOverride.overridden = true;
            cookieOverride.format = TextureImporterFormat.DXT5Crunched;
            cookieOverride.crunchedCompression = true;
            cookie.SetPlatformTextureSettings(cookieOverride);
            Expect("贴图 / Cookie 平台单独覆盖报出来", ThreeDAssetRules.TextureProblems(CookiePath, cookie), "不该单独覆盖");
            cookie.SaveAndReimport();
            cookie = (TextureImporter)AssetImporter.GetAtPath(CookiePath);
            Check(!ThreeDAssetRules.TextureProblems(CookiePath, cookie).Any(), "贴图 / Cookie 重新导入后被自动套用修回来");

            // 平台覆盖和 sRGB 的改动要存回 .meta；否则整个项目检查拿到的是改坏的状态。
            environment.SaveAndReimport();
            normal.SaveAndReimport();
            cookie.SaveAndReimport();
        }

        // ---- shader ----
        static void Shaders()
        {
            Check(ThreeDAssetRules.ShaderProblem(UrpShaderPath) == null, "shader / 声明 UniversalPipeline 的 URP shader 通过");
            File.WriteAllText(Full(BuiltInShaderPath), BuiltInShader);
            AssetDatabase.ImportAsset(BuiltInShaderPath, ImportAssetOptions.ForceUpdate);
            string problem = ThreeDAssetRules.ShaderProblem(BuiltInShaderPath);
            Check(problem != null && problem.Contains("不是 URP shader"), $"shader / 内置管线 shader 报出来：{problem}");
            // 检查失败时不能同时生成“检查通过”的 report：这里 fixture 里有一个内置 shader，Check 必然失败。
            // 不能只看全项目 Check 的成败（F1 后真实内置 shader 也会让它红、掩盖 fixture 回归）：问题里要出现 fixture 的内置 shader 路径。
            bool ok = ThreeDAssetRules.Check(out string failedProblem, out string failedReport);
            Check(!ok && failedReport == null && failedProblem != null && failedProblem.Contains(BuiltInShaderPath),
                $"检查 / 失败时不生成“检查通过”的 report，问题指向 fixture 的内置 shader" +
                $"（report={failedReport ?? "null"}，problem={(failedProblem == null ? "null" : failedProblem.Split('\n')[0])}）");
            AssetDatabase.DeleteAsset(BuiltInShaderPath);
            AssetDatabase.Refresh();
        }

        // ---- 音频 ----
        static void Audio()
        {
            const string source = "--- !u!82 &1\nAudioSource:\n  m_ObjectHideFlags: 0\n";
            Check(!AudioRules.AudioComponentsIn(Root + "/Art/Test.prefab", source).Any(),
                "音频 / manifest 根内的 AudioSource 豁免");
            Expect("音频 / manifest 根外的 AudioSource 仍拦下", AudioRules.AudioComponentsIn("Assets/Other/Test.prefab", source), "AudioSource");

            Check(AudioRules.ClipFolderProblem(SoundKind.Sfx, ClipPath) == null &&
                  AudioRules.ClipFolderProblem(SoundKind.Sfx, AmbiencePath)?.Contains("Sfx/Short") == true,
                "音频 / manifest 声明的 Sfx/Short、Ambience 按类别认（Sfx 不能用 Ambience）");
            Check(AudioRules.ClipFolderProblem(SoundKind.Ambience, AmbiencePath) == null,
                "音频 / manifest 声明的 Ambience 认环境声");
            Check(AssetConventions.AudioDurationProblem(ClipPath, 5f) == null &&
                  AssetConventions.AudioDurationProblem(ClipPath, 5.01f)?.Contains("Audio/Sfx/Long") == true,
                "音频 / manifest 根内也按 5 秒分 Short/Long");
            Check(AudioImportRules.Problem(ClipPath) == null && AudioImportRules.Problem(AmbiencePath) == null,
                "音频 / manifest 根内的导入设置自动套好");
            string loose = AudioImportRules.Problem(LooseAudioPath);
            Check(loose != null && loose.Contains("source-manifest") && !loose.Contains("Assets/Audio/"),
                $"音频 / 根内没声明文件夹时报错指向 manifest，不误导去 Assets/Audio/：{loose}");

            var importer = AssetImporter.GetAtPath(ClipPath) as AudioImporter;
            if (importer == null)
            {
                Check(false, "音频 / 临时 WAV 没导入");
                return;
            }
            Check(importer.forceToMono && !importer.ambisonic && importer.defaultSampleSettings.loadType == AudioClipLoadType.DecompressOnLoad,
                "音频 / Sfx/Short：单声道、加载时解压");
            bool mono = importer.forceToMono;
            importer.forceToMono = false;
            Expect("音频 / 单声道规矩仍套用", new[] { AudioImportRules.Problem(ClipPath) }, "Force To Mono");
            importer.forceToMono = mono;
        }

        // ---- 整个项目 ----
        // 不在永久正例里跑 ThreeDAssetRules.Check：F1 导入真实内容后、F2 转换 shader 前，21 个内置管线 shader
        // 会让整个项目检查预期红。整个项目检查由构建前检查 preflight.3d-assets 和 G5 证据单独跑。

        // ---- 建临时 fixture ----

        static void WriteManifest(string audioFolders) =>
            Write(ManifestPath,
                "{\"schemaVersion\":1,\"root\":\"" + Root + "\",\"exemptRules\":[\"audio-components\",\"ui-text\"]," +
                "\"audioFolders\":[" + audioFolders + "]}");

        static void Write(string assetPath, string text)
        {
            string path = Full(assetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException(assetPath));
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }

        static void WriteBytes(string assetPath, byte[] bytes)
        {
            string path = Full(assetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException(assetPath));
            File.WriteAllBytes(path, bytes);
        }

        static void WritePng(string assetPath, Color color)
        {
            var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                texture.SetPixels(Enumerable.Repeat(color, 16).ToArray());
                texture.Apply();
                string path = Full(assetPath);
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException(assetPath));
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        static byte[] Wav(float seconds)
        {
            const int rate = 44100;
            int samples = Mathf.Max(1, Mathf.RoundToInt(rate * seconds));
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + samples * 2);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(rate);
            writer.Write(rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(samples * 2);
            for (int i = 0; i < samples; i++)
                writer.Write((short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 8000));
            writer.Flush();
            return stream.ToArray();
        }

        static string Full(string assetPath) =>
            Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? throw new InvalidOperationException(), assetPath);

        static void Expect(string name, IEnumerable<string> problems, string substring)
        {
            string text = string.Join("\n", problems.Where(p => p != null));
            Check(text.Contains(substring), $"{name}（要含「{substring}」）：{text}");
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS: {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: {message}");
            }
        }

        const string UrpShader = @"
Shader ""JunoFrameworkFixture/Urp""
{
    SubShader
    {
        Tags { ""RenderPipeline"" = ""UniversalPipeline"" }
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include ""Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl""
            struct Attributes { float4 positionOS : POSITION; };
            struct Varyings { float4 positionCS : SV_POSITION; };
            Varyings vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                return output;
            }
            half4 frag(Varyings input) : SV_Target { return half4(1, 1, 1, 1); }
            ENDHLSL
        }
    }
}
";

        const string BuiltInShader = @"
Shader ""JunoFrameworkFixture/BuiltIn""
{
    SubShader
    {
        Tags { ""RenderType"" = ""Opaque"" }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include ""UnityCG.cginc""
            struct appdata { float4 vertex : POSITION; };
            struct v2f { float4 position : SV_POSITION; };
            v2f vert(appdata input)
            {
                v2f output;
                output.position = UnityObjectToClipPos(input.vertex);
                return output;
            }
            fixed4 frag(v2f input) : SV_Target { return fixed4(1, 0, 0, 1); }
            ENDCG
        }
    }
}
";
    }
}
