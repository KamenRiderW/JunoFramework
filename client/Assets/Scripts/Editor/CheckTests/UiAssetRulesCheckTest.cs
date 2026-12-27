using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：用故意做对、做错的图、图集和字体，看界面资源规矩和重复打包检查认不认得出。
    /// 查的是 UiAssetRules 和 BundleDuplicateCheck；第 9 项补了图集内容、大图、Sprite 图位置的规则。
    /// 菜单 JunoFramework/自检工具/正反例：界面资源规矩，
    /// 结果看 [UiAssetRulesCheckTest] 日志（最后一行是 PASS / FAIL 数）。前两例检查整个项目（重复打包检查要做一次构建计算，要几秒）；
    /// 其余是规则的例子，都是内存里的数据，不产生文件。
    /// </summary>
    public static class UiAssetRulesCheckTest
    {
        const string Tag = "[UiAssetRulesCheckTest]";
        static int _pass, _fail;

        const string CommonAtlas = "Assets/Textures/UI/Atlases/Common.spriteatlasv2";
        const string LoginAtlas = "Assets/Textures/UI/Atlases/Scene_Login.spriteatlasv2";
        const string LoadingAtlas = "Assets/Textures/UI/Atlases/UI_Loading.spriteatlasv2";
        const string LooseAtlas = "Assets/Textures/UI/Atlases/Loose.spriteatlasv2";
        // 规则的例子都是内存里的合成路径（不读文件），名字和具体美术无关
        const string CommonButton = "Assets/Textures/UI/Buttons/ButtonSynthetic.png";
        const string LoginPanel = "Assets/Textures/UI/Panels/PanelSynthetic.png";
        const string LoadingIcon = "Assets/Textures/UI/Icons/IconLoadingSynthetic.png";
        const string LooseIcon = "Assets/Textures/UI/Icons/IconSynthetic.png";
        const string TwoAtlasIcon = "Assets/Textures/UI/Icons/IconSharedSynthetic.png";
        const string NoAtlasIcon = "Assets/Textures/UI/Icons/IconNoAtlasSynthetic.png";
        // 第 9 项：大图（不进图集）、界面文件夹以外的 Sprite 图和普通贴图
        const string LargeBackground = "Assets/Textures/UI/Large/LargeSynthetic.png";
        const string LargeInAtlas = "Assets/Textures/UI/Large/LargeInAtlasSynthetic.png";
        const string OutsideSprite = "Assets/Textures/Game/Hero.png";
        const string OutsideTexture = "Assets/Textures/TargetPractice/SoftCircle.png";
        static readonly string[] Sprites = { OutsideSprite };
        // 内容根豁免：临时 manifest 的根内、根外各放一组 3DGameKit 演示 UI 会遇到的 Sprite 路径（文件不用真存在，Evaluate 只看路径）。
        const string ExemptParent = "Assets/ThirdParty/JunoFrameworkUiAssetCheckTest";
        const string ExemptRoot = ExemptParent + "/__Fixture__";
        const string ExemptManifest = ExemptRoot + "/source-manifest.json";
        const string ExemptPortrait = ExemptRoot + "/Art/Sprites/AnimatedSprites/Ellen/CutsceneAnimation/CutsceneSynthetic.png";
        const string ExemptMenu = ExemptRoot + "/Art/Sprites/UI/Menu/MenuSynthetic.png";
        const string ExemptCreature = ExemptRoot + "/Art/Textures/Creatures/Alien_Bird.png";
        const string ExemptEffect = ExemptRoot + "/Art/Textures/Effects/Enemy_SpriteSheet.png";
        const string ExemptBlank = ExemptRoot + "/Art/Sprites/BlankSprite.png";
        const string OutsidePortrait = ExemptParent + "/Outside/Art/Sprites/AnimatedSprites/Ellen/CutsceneAnimation/CutsceneSynthetic.png";
        const string OutsideMenu = ExemptParent + "/Outside/Art/Sprites/UI/Menu/MenuSynthetic.png";
        const string OutsideCreature = ExemptParent + "/Outside/Art/Textures/Creatures/Alien_Bird.png";
        const string OutsideEffect = ExemptParent + "/Outside/Art/Textures/Effects/Enemy_SpriteSheet.png";
        const string OutsideBlank = ExemptParent + "/Outside/Art/Sprites/BlankSprite.png";
        static readonly string[] ExemptSprites = { ExemptPortrait, ExemptMenu, ExemptCreature, ExemptEffect, ExemptBlank };
        static readonly string[] OutsideSprites = { OutsidePortrait, OutsideMenu, OutsideCreature, OutsideEffect, OutsideBlank };
        const string CommonFont = "Assets/Fonts/InCommon.ttf";
        const string LooseFont = "Assets/Fonts/Other.ttf";
        const string UiFont = "Assets/Fonts/InUi.ttf";
        // TextMeshPro：样式表（Common）引用主字体资源、主字体文件、文字材质；中文补充字体资源在 UI_FontCjk
        const string StyleSheet = AssetConventions.UiTextStyleSheetPath;
        const string MainFontAsset = "Assets/Fonts/JunoFrameworkSans-Main SDF.asset";
        const string MainFontFile = "Assets/Fonts/JunoFrameworkSans-Main.ttf";
        const string NoticeMaterial = "Assets/Fonts/Materials/JunoFrameworkSans-Main SDF Navy.mat";
        const string CjkFontAsset = "Assets/Fonts/JunoFrameworkSans-CJK SDF.asset";
        const string CjkFontFile = "Assets/Fonts/JunoFrameworkSans-CJK.ttf";
        const string LooseMaterial = "Assets/Fonts/Materials/Loose.mat";

        /// <summary>字体分组里的条目（每个例子都带上）：它们引用的东西算"从字体分组进包"。</summary>
        static readonly UiAssetRules.ContentRoot[] FontRoots =
        {
            new UiAssetRules.ContentRoot(CommonFont, "Common", new[] { CommonFont }),
            new UiAssetRules.ContentRoot(StyleSheet, "Common", new[] { StyleSheet, MainFontAsset, MainFontFile, NoticeMaterial }),
            new UiAssetRules.ContentRoot(MainFontAsset, "Common", new[] { MainFontAsset, MainFontFile }),
            new UiAssetRules.ContentRoot(CjkFontAsset, "UI_FontCjk", new[] { CjkFontAsset, CjkFontFile }),
        };

        static readonly Dictionary<string, string[]> AtlasesOfTexture = new Dictionary<string, string[]>
        {
            { CommonButton, new[] { CommonAtlas } },
            { LoginPanel, new[] { LoginAtlas } },
            { LooseIcon, new[] { LooseAtlas } },
            { TwoAtlasIcon, new[] { CommonAtlas, LoginAtlas } },
            { LoadingIcon, new[] { LoadingAtlas } },
            { LargeInAtlas, new[] { CommonAtlas } },
        };

        static readonly Dictionary<string, string> GroupOf = new Dictionary<string, string>
        {
            { CommonAtlas, "Common" },
            { LoginAtlas, "Scene_Login" },
            { LoadingAtlas, "UI_Loading" },
            { CommonFont, "Common" },
            { UiFont, "UI" },
            { StyleSheet, "Common" },
            { MainFontAsset, "Common" },
            { CjkFontAsset, "UI_FontCjk" },
        };

        public static void Run()
        {
            _pass = _fail = 0;

            // 整个项目。重复打包检查要做一次构建计算，会触发 Console 的 Clear on Build，放在最前面，后面的日志才不会被清掉。
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            bool duplicateOk = BundleDuplicateCheck.Check(settings, out string duplicateProblem, out string duplicateReport);
            bool uiOk = UiAssetRules.Check(settings, out string uiProblem, out string uiReport);
            Check(duplicateOk, "整个项目：" + (duplicateOk ? duplicateReport : duplicateProblem));
            Check(uiOk, "整个项目：" + (uiOk ? uiReport : uiProblem));

            // 内容根声明 ui-assets 后，只跳过第 8 条的 Sprite 位置检查（根外仍查，其它规则照常）
            ContentRootExemption();

            // 界面图和图集
            Expect("主界面用公共图集里的按钮", "Scene_Main", CommonButton, false);
            Expect("登录界面用登录场景图集里的面板", "Scene_Login", LoginPanel, false);
            Expect("主界面用登录场景图集里的面板（跨场景）", "Scene_Main", LoginPanel, true, "一个分组的图集只给这个分组用");
            Expect("用了不在图集里的图", "Scene_Main", NoAtlasIcon, true, "不在任何图集里");
            Expect("图集不是 Addressable", "Scene_Main", LooseIcon, true, "不是 Addressable");
            Expect("一张图在两个图集里", "Scene_Main", TwoAtlasIcon, true, "一张图只能在一个图集里");
            Expect("随包的场景用公共图集里的图", null, CommonButton, true, "随包的内容不能依赖远程资源");
            Expect("界面文件夹以外的普通贴图（不是 Sprite）不管", "Scene_Main", OutsideTexture, false);
            Expect("引用图集文件本身不算用图", "Scene_Main", CommonAtlas, false);
            Expect("Loading 表现用公共图集里的图", "UI_Loading", CommonButton, true, "不能依赖公共图集");
            Expect("Loading 表现用自己分组图集里的图", "UI_Loading", LoadingIcon, false);
            Expect("Sprite 图放在界面文件夹以外", "Scene_Main", OutsideSprite, true, "界面用的 Sprite 图要放在");
            Expect("用 Large 下不在图集里的大图", "Scene_Main", LargeBackground, false);
            Expect("Large 下的大图在图集里", "Scene_Main", LargeInAtlas, true, "不进图集");

            // 图集里的图都要有人用；公共图集里的图要有两个以上分组用（第 9 项）
            ExpectContents("公共图集里的图两个分组用", "Common", new[] { "Scene_Main", "UI" }, false);
            ExpectContents("公共图集里的图只有 Common 自己用", "Common", new[] { "Common" }, false);
            ExpectContents("公共图集里的图只有一个分组用", "Common", new[] { "Scene_Main" }, true, expected: "却在公共图集里");
            ExpectContents("公共图集里的图没人用", "Common", new string[0], true, expected: "没有正式内容在用");
            ExpectContents("分组图集里的图只有这个分组用", "Scene_Main", new[] { "Scene_Main" }, false);
            ExpectContents("分组图集里的图没人用", "Scene_Main", new string[0], true, expected: "没有正式内容在用");
            ExpectContents("只有图集自己引用这张图（不算用）", "Common", new[] { "Common" }, true, atlasOnly: true, expected: "没有正式内容在用");
            ExpectContents("图集里的图导入设置是压缩的", "Common", new[] { "Scene_Main", "UI" }, true, compressed: true, expected: "导入设置是压缩的");

            // 大图：边长是 4 的倍数，各平台格式按规定（最大 2048）
            ExpectLarge("大图 1000×600、各平台按规定", 1000, 600, Formats(2048), false);
            ExpectLarge("大图 1001×600", 1001, 600, Formats(2048), true, "边长要是 4 的倍数");
            ExpectLarge("大图安卓没有单独设置", 1000, 600, Formats(2048, "Android", new UiAssetRules.AtlasPlatformSetting(false, TextureImporterFormat.Automatic, 50, 2048)), true, "没有单独设置（用默认）");
            ExpectLarge("大图各平台最大尺寸 1024", 1000, 600, Formats(1024), true, "最大 1024");

            // 字体
            Expect("用 Common 里的字体", "Scene_Main", CommonFont, false);
            Expect("字体不是 Addressable", "Scene_Main", LooseFont, true, LooseFont + " 要从字体分组");
            Expect("字体不在 Common", "Scene_Main", UiFont, true, UiFont + " 要从字体分组");
            Expect("随包的场景用远程字体", null, CommonFont, true, "随包的内容不能依赖远程的字体资源");
            Expect("用样式表引用的文字材质（不单独登记）", "Scene_Main", NoticeMaterial, false);
            Expect("用 UI_FontCjk 里的中文补充字体", "Scene_Main", CjkFontAsset, false);
            Expect("用字体分组没引用的文字材质", "Scene_Main", LooseMaterial, true, LooseMaterial + " 要从字体分组");
            Expect("随包的场景用 TextMeshPro 字体资源", null, MainFontAsset, true, "随包的内容不能依赖远程的字体资源");

            // Test 文件夹
            Expect("用了 Test 文件夹里的效果图", "Scene_Main", "Assets/Textures/Test/UI/Mockups/MockupPause.png", true, "测试资源和不用的素材不能进正式内容");
            Expect("用了 Test 文件夹里的预制体", "UI", "Assets/Prefabs/Test/TestCube.prefab", true, "测试资源和不用的素材不能进正式内容");
            Expect("随包的场景用了 Test 文件夹里的东西", null, "Assets/Prefabs/Test/TestLoadingView.prefab", true, "测试资源和不用的素材不能进正式内容");
            Expect("脚本不算（Tests 也不是 Test）", "Scene_Main", "Assets/Scripts/Tests/Runner/SmokeTestRunner.cs", false);
            Expect("文件名叫 Test 不算，只看文件夹", "Scene_Main", "Assets/Textures/Loading/Test.png", false);

            // 图集尺寸
            ExpectAtlas("公共图集 1024×1024 一页", "Common", 1, 1024, 1024, false);
            ExpectAtlas("公共图集 2048×1024", "Common", 1, 2048, 1024, true, "超过上限 1024×1024");
            ExpectAtlas("场景图集 2048×2048 一页", "Scene_Login", 1, 2048, 2048, false);
            ExpectAtlas("场景图集 4096×2048", "Scene_Login", 1, 4096, 2048, true, "超过上限 2048×2048");
            ExpectAtlas("图集两页", "Scene_Login", 2, 1024, 1024, true, "每个图集只能一页");
            ExpectAtlas("不是 Addressable 的图集按 2048 算", null, 1, 2048, 2048, false);

            // 图集各平台的格式
            ExpectFormats("公共图集各平台都按规定", "Common", Formats(1024), false);
            ExpectFormats("场景图集各平台都按规定（最大 2048）", "Scene_Login", Formats(2048), false);
            ExpectFormats("安卓还是 ASTC 4×4", "Common", Formats(1024, "Android", new UiAssetRules.AtlasPlatformSetting(true, TextureImporterFormat.ASTC_4x4, 50, 1024)), true, "Android 设置是");
            ExpectFormats("Windows 是不开 Crunch 的 DXT5", "Common", Formats(1024, "Standalone", new UiAssetRules.AtlasPlatformSetting(true, TextureImporterFormat.DXT5, 100, 1024)), true, "Standalone 设置是");
            ExpectFormats("iOS 没有单独设置", "Common", Formats(1024, "iPhone", new UiAssetRules.AtlasPlatformSetting(false, TextureImporterFormat.Automatic, 50, 1024)), true, "iPhone 设置是");
            ExpectFormats("WebGL 的 Crunch 质量是 50", "Common", Formats(1024, "WebGL", new UiAssetRules.AtlasPlatformSetting(true, TextureImporterFormat.DXT5Crunched, 50, 1024)), true, "WebGL 设置是");
            ExpectFormats("公共图集各平台最大尺寸设成 2048", "Common", Formats(2048), true, "最大 1024");

            // 图集、字体不打 label
            ExpectLabeled("图集打了 label", CommonAtlas, true, CommonAtlas + " 打了 label");
            ExpectLabeled("字体打了 label", CommonFont, true, CommonFont + " 打了 label");
            ExpectLabeled("TextMeshPro 字体资源打了 label", MainFontAsset, true, MainFontAsset + " 打了 label");
            ExpectLabeled("样式表打了 label", StyleSheet, true, StyleSheet + " 打了 label");
            ExpectLabeled("界面预制体打 label 没问题", "Assets/Prefabs/UI/Toast.prefab", false);

            // 重复打包（去掉 Test 组后还在两个以上的包文件里才算）
            ExpectDuplicates("主场景和 UI 组各一份", new[] { ("Scene_Main", "A"), ("UI", "B") }, true, "Shared.mat：2 份");
            ExpectDuplicates("只在 Test 组里重复", new[] { ("Test", "A"), ("Test", "B") }, false);
            ExpectDuplicates("Test 组和一个正式包", new[] { ("Test", "A"), ("Scene_Main", "B") }, false);
            ExpectDuplicates("同一分组的场景包和资源包", new[] { ("Scene_Main", "A"), ("Scene_Main", "B") }, true, "Shared.mat：2 份");
            ExpectDuplicates("两个正式包加一个 Test 包", new[] { ("Scene_Main", "A"), ("UI", "B"), ("Test", "C") }, true, "Shared.mat：2 份");

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>
        /// 临时建一个只声明 ui-assets 的 manifest：认根、根内/根外 Sprite 的正反例、未知规则仍报，
        /// 并确认豁免第 8 条时其它规则（这里用 Test 文件夹）照常拦。测完删掉临时目录，manifest 缓存失效。
        /// </summary>
        static void ContentRootExemption()
        {
            string badRoot = ExemptParent + "/Bad";
            string badManifest = badRoot + "/source-manifest.json";
            try
            {
                AssetDatabase.DeleteAsset(ExemptParent);
                Directory.CreateDirectory(Path.GetDirectoryName(Full(ExemptManifest)) ?? throw new InvalidOperationException(ExemptManifest));
                File.WriteAllText(Full(ExemptManifest),
                    "{\"schemaVersion\":1,\"root\":\"" + ExemptRoot + "\",\"exemptRules\":[\"" + SourceManifests.UiAssetsRule + "\"]}",
                    new UTF8Encoding(false));
                AssetDatabase.ImportAsset(ExemptManifest, ImportAssetOptions.ForceUpdate);
                AssetDatabase.Refresh();
                SourceManifests.Invalidate();

                var fixture = SourceManifests.ForAsset(ExemptPortrait);
                Check(fixture != null && fixture.Root == ExemptRoot && fixture.Exempts(SourceManifests.UiAssetsRule),
                    $"界面资源豁免 / manifest 认得 ui-assets（{(fixture == null ? "没找到根" : fixture.Root)}）");
                Check(SourceManifests.ExemptsUiAssets(ExemptPortrait) && !SourceManifests.ExemptsUiAssets(OutsidePortrait),
                    "界面资源豁免 / 按根范围认：根内是、根外不是");

                foreach (string sprite in ExemptSprites)
                    ExpectSpritePath("界面资源豁免 / 根内 " + Path.GetFileName(sprite) + " 不报第 8 条", sprite, false);
                foreach (string sprite in OutsideSprites)
                    ExpectSpritePath("界面资源豁免 / 根外同类 " + Path.GetFileName(sprite) + " 仍报第 8 条", sprite, true,
                        "界面用的 Sprite 图要放在");

                const string testAsset = "Assets/Textures/Test/UI/Mockups/MockupPause.png";
                var root = new UiAssetRules.ContentRoot("Assets/Prefabs/Sample.prefab", "Scene_Main",
                    new[] { "Assets/Prefabs/Sample.prefab", ExemptMenu, testAsset });
                var problems = UiAssetRules.Evaluate(new[] { root }, AtlasesOfTexture, GroupOf,
                    new UiAssetRules.AtlasRecord[0], null, new[] { ExemptMenu }, SourceManifests.ExemptsUiAssets);
                CheckRule("界面资源豁免 / 只跳过第 8 条，Test 文件夹等其它规则仍拦", problems, true,
                    "测试资源和不用的素材不能进正式内容");

                Directory.CreateDirectory(Path.GetDirectoryName(Full(badManifest)) ?? throw new InvalidOperationException(badManifest));
                File.WriteAllText(Full(badManifest),
                    "{\"schemaVersion\":1,\"root\":\"" + badRoot + "\",\"exemptRules\":[\"code\"]}",
                    new UTF8Encoding(false));
                AssetDatabase.ImportAsset(badManifest, ImportAssetOptions.ForceUpdate);
                AssetDatabase.Refresh();
                SourceManifests.Invalidate();
                string bad = string.Join("\n", SourceManifests.Problems);
                Check(bad.Contains("豁免规则") && bad.Contains("只允许") && bad.Contains(SourceManifests.UiAssetsRule),
                    $"界面资源豁免 / 未知规则仍报，并列出允许的 ui-assets：{bad}");
            }
            finally
            {
                AssetDatabase.DeleteAsset(ExemptParent);
                AssetDatabase.Refresh();
                SourceManifests.Invalidate();
            }
        }

        /// <summary>一个入口只引用一个 Sprite；spritePathExempt 按临时 manifest 的实际根判断，看第 8 条拦不拦。</summary>
        static void ExpectSpritePath(string name, string sprite, bool violation, string expected = null)
        {
            var root = new UiAssetRules.ContentRoot("Assets/Prefabs/Sample.prefab", "Scene_Main",
                new[] { "Assets/Prefabs/Sample.prefab", sprite });
            var problems = UiAssetRules.Evaluate(new[] { root }.Concat(FontRoots), AtlasesOfTexture, GroupOf,
                new UiAssetRules.AtlasRecord[0], null, new[] { sprite }, SourceManifests.ExemptsUiAssets);
            CheckRule(name, problems, violation, expected);
        }

        static string Full(string assetPath) =>
            Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? throw new InvalidOperationException(), assetPath);

        /// <summary>一个正式内容入口（group 为 null 表示随包的场景）只引用 dependency，看规则拦不拦（用到的 Sprite 图里只有 OutsideSprite 在界面文件夹以外）。</summary>
        static void Expect(string name, string group, string dependency, bool violation, string expected = null)
        {
            var root = new UiAssetRules.ContentRoot("Assets/Prefabs/Sample.prefab", group, new[] { "Assets/Prefabs/Sample.prefab", dependency });
            var problems = UiAssetRules.Evaluate(new[] { root }.Concat(FontRoots), AtlasesOfTexture, GroupOf, new UiAssetRules.AtlasRecord[0], null, Sprites);
            CheckRule(name, problems, violation, expected);
        }

        /// <summary>
        /// atlasGroup 分组的图集里有一张图，users 里每个分组各有一个入口用它（atlasOnly：只有图集自己的条目引用它；compressed：这张图导入设置是压缩的），
        /// 看第 7 条拦不拦。
        /// </summary>
        static void ExpectContents(string name, string atlasGroup, string[] users, bool violation, bool atlasOnly = false, bool compressed = false, string expected = null)
        {
            const string atlas = "Assets/Textures/UI/Atlases/Sample.spriteatlasv2";
            const string sprite = "Assets/Textures/UI/Icons/IconSample.png";
            var roots = atlasOnly
                ? new[] { new UiAssetRules.ContentRoot(atlas, atlasGroup, new[] { atlas, sprite }) }
                : users.Select(g => new UiAssetRules.ContentRoot($"Assets/Prefabs/User{g}.prefab", g, new[] { $"Assets/Prefabs/User{g}.prefab", sprite })).ToArray();
            var problems = UiAssetRules.EvaluateAtlasContents(roots, new Dictionary<string, string[]> { { sprite, new[] { atlas } } },
                new Dictionary<string, string> { { atlas, atlasGroup } }, compressed ? new[] { sprite } : new string[0]);
            CheckRule(name, problems, violation, expected);
        }

        static void ExpectLarge(string name, int width, int height, Dictionary<string, UiAssetRules.AtlasPlatformSetting> platforms, bool violation, string expected = null)
        {
            var image = new UiAssetRules.LargeImageRecord(LargeBackground, width, height, platforms);
            var problems = UiAssetRules.EvaluateLargeImages(new[] { image });
            CheckRule(name, problems, violation, expected);
        }

        static void ExpectAtlas(string name, string group, int pages, int width, int height, bool violation, string expected = null)
        {
            var atlas = new UiAssetRules.AtlasRecord(CommonAtlas, group, pages, width, height);
            var problems = UiAssetRules.Evaluate(new UiAssetRules.ContentRoot[0], AtlasesOfTexture, GroupOf, new[] { atlas });
            CheckRule(name, problems, violation, expected);
        }

        /// <summary>各平台都按 AssetConventions.AtlasFormats、最大尺寸 maxSize；platform 不为 null 时把这个平台换成 replacement。</summary>
        static Dictionary<string, UiAssetRules.AtlasPlatformSetting> Formats(int maxSize, string platform = null,
            UiAssetRules.AtlasPlatformSetting replacement = default)
        {
            var formats = new Dictionary<string, UiAssetRules.AtlasPlatformSetting>();
            foreach (var f in AssetConventions.AtlasFormats)
                formats[f.Platform] = new UiAssetRules.AtlasPlatformSetting(true, f.Format, f.Quality, maxSize);
            if (platform != null) formats[platform] = replacement;
            return formats;
        }

        static void ExpectFormats(string name, string group, Dictionary<string, UiAssetRules.AtlasPlatformSetting> platforms, bool violation, string expected = null)
        {
            var atlas = new UiAssetRules.AtlasRecord(CommonAtlas, group, 1, 512, 512, platforms);
            var problems = UiAssetRules.Evaluate(new UiAssetRules.ContentRoot[0], AtlasesOfTexture, GroupOf, new[] { atlas });
            CheckRule(name, problems, violation, expected);
        }

        static void ExpectLabeled(string name, string path, bool violation, string expected = null)
        {
            var problems = UiAssetRules.Evaluate(new UiAssetRules.ContentRoot[0], AtlasesOfTexture, GroupOf, new UiAssetRules.AtlasRecord[0], new[] { path });
            CheckRule(name, problems, violation, expected);
        }

        static void ExpectDuplicates(string name, (string group, string file)[] copies, bool violation, string expected = null)
        {
            var duplicates = copies.Select(c => new BundleDuplicateCheck.Duplicate(c.group, c.file, "Assets/Materials/Shared.mat"));
            var problems = BundleDuplicateCheck.FindProblems(duplicates);
            CheckRule(name, problems, violation, expected);
        }

        /// <summary>
        /// 负例不只看"报了没有"，还要看报的是不是这一条：problems 里得有 expected 这段说明。
        /// 以前只数个数，例子不小心触发了另一条规则时旧断言照样绿；现在换一条规则报就红。
        /// 正例（violation 为 false）要求一条问题都没有。
        /// </summary>
        static void CheckRule(string name, List<string> problems, bool violation, string expected)
        {
            string detail = problems.Count == 0 ? "没报" : "报了：" + string.Join("；", problems);
            if (!violation)
            {
                Check(problems.Count == 0, $"{name}：不应该报，{detail}");
                return;
            }
            if (string.IsNullOrEmpty(expected))
            {
                Check(false, $"{name}：负例没写要报哪条规则（expected），没法确认是这条规则拦下的");
                return;
            }
            Check(problems.Exists(p => p.Contains(expected)), $"{name}：应该报「{expected}」，{detail}");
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
    }
}
