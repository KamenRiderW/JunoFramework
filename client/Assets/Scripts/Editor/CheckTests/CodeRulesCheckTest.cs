using System.Linq;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：用故意写对、写错的代码片段，看代码规矩能不能一一认出来。
    /// 查的是 CodeRules。起；第 10 项加了日志、测试专用方法、颜色三条；第 11 项加了屏幕一条；第 15 项加了声音一条；第 17 项加了文本 key 一条；
    /// 加了热更代码的初始化、热更程序集的设置两条；加了热更代码不直接调原生一条；加了输入只通过 GameInput 一条；第 20 项补充在热更程序集那一条里加了界面和玩法不引用协议、框架不引用游戏层、没有脚本落进 Assembly-CSharp，加了只给开发包的程序集；第 21 项加了界面类用 Lifetime 一条。菜单 JunoFramework/自检工具/正反例：代码规矩，
    /// 结果看 [CodeRulesCheckTest] 日志（最后一行是 PASS / FAIL 数）。都是内存里的文本，不产生文件；最后一例检查整个项目。
    /// </summary>
    public static class CodeRulesCheckTest
    {
        const string Tag = "[CodeRulesCheckTest]";
        const string Business = "Assets/Scripts/Game/Sample.cs";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;

            // ---- 第 1 条：时间和帧率的参数只由 GameTime 写 ----
            // 要拦下的写法
            Expect("直接赋值 timeScale", "Time.timeScale = 0f;", true);
            Expect("全名、没有空格", "UnityEngine.Time.timeScale=1;", true);
            Expect("复合赋值 fixedDeltaTime", "Time.fixedDeltaTime *= 2f;", true);
            Expect("maximumDeltaTime", "Time.maximumDeltaTime = 0.1f;", true);
            Expect("captureFramerate", "Time.captureFramerate = 30;", true);
            Expect("targetFrameRate", "Application.targetFrameRate = 30;", true);
            Expect("vSyncCount", "QualitySettings.vSyncCount = 0;", true);
            Expect("注释后面的代码仍然算", "/* note */ Time.timeScale = 0.5f;", true);

            // 不该拦的写法
            Expect("比较 ==", "if (Time.timeScale == 1f) return;", false);
            Expect("比较 != / <=", "bool a = Time.timeScale != 0f || Time.timeScale <= 1f;", false);
            Expect("读取", "float s = Time.timeScale;", false);
            Expect("行注释里的", "// Time.timeScale = 0", false);
            Expect("文档注释里的", "/// 暂停：Time.timeScale = 0（……）", false);
            Expect("块注释里的", "/* Application.targetFrameRate = 30; */", false);
            Expect("GameTime 的接口", "GameTime.SetTargetFrameRate(30);", false);
            Expect("字符串里的", "Debug.Log(\"Time.timeScale = 0\");", false);
            Expect("逐字字符串里的", "var s = @\"QualitySettings.vSyncCount = 0\";", false);
            Expect("字符串里有 // 之后的代码仍然算", "var url = \"http://x\"; Time.timeScale = 0f;", true);

            // ---- 第 2 条：业务代码打日志只走 GameLog ----
            ExpectLog("Debug.Log", Business, "Debug.Log(\"[Boot] ready\");", true);
            ExpectLog("Debug.LogWarning + 插值", Business, "Debug.LogWarning($\"[Remote] {x}\");", true);
            ExpectLog("全名 UnityEngine.Debug.LogError", Business, "UnityEngine.Debug.LogError(e.Message);", true);
            ExpectLog("Debug.LogException", Business, "Debug.LogException(e);", true);
            ExpectLog("Debug.LogFormat", Business, "Debug.LogFormat(\"{0}\", x);", true);
            ExpectLog("GameLog", Business, "GameLog.Info(\"[Boot] ready\");", false);
            ExpectLog("Debug.isDebugBuild 不是打日志", Business, "if (Debug.isDebugBuild) return;", false);
            ExpectLog("注释里的", Business, "// Debug.Log(\"x\");", false);
            ExpectLog("字符串里的", Business, "var s = \"Debug.Log(x)\";", false);
            ExpectLog("开发者功能", "Assets/Scripts/Dev/Panel/DevOverlay.cs", "Debug.Log(\"[Dev] x\");", false);
            ExpectLog("测试", "Assets/Scripts/Tests/Gameplay/UiSmokeTest.cs", "Debug.Log(\"[UiSmokeTest] PASS\");", false);
            ExpectLog("编辑器工具", "Assets/Scripts/Editor/Build/PlayerBuild.cs", "Debug.Log(\"[Build] ok\");", false);
            ExpectLog("别处的 Editor 目录", "Assets/Scripts/Core/Assets/Editor/AssetDebugWindow.cs", "Debug.Log(\"x\");", false);
            ExpectLog("日志入口自己", "Assets/Scripts/Core/Diagnostics/GameLog.cs", "public static void Info(string m) => Debug.Log(m);", false);

            // ---- 第 3 条：只为测试存在的方法要在编译开关里 ----
            ExpectGuard("开关外的 Dev 方法", "public int DevAddGold(long amount) => 1;", true);
            ExpectGuard("开关外的 Simulate 方法（async、泛型返回值）", "async UniTask<Response> SimulateAsync(string what)\n{\n}", true);
            ExpectGuard("开关里", "#if UNITY_EDITOR || DEVELOPMENT_BUILD\npublic int DevAddGold(long amount) => 1;\n#endif", false);
            ExpectGuard("开关里（顺序、空格不同）", "#if DEVELOPMENT_BUILD||UNITY_EDITOR\npublic void SimulateNext(int s) { }\n#endif", false);
            ExpectGuard("开关的 #else 分支", "#if UNITY_EDITOR || DEVELOPMENT_BUILD\nint a;\n#else\npublic void DevReset() { }\n#endif", true);
            ExpectGuard("只有 UNITY_EDITOR 不算", "#if UNITY_EDITOR\npublic void DevReset() { }\n#endif", true);
            ExpectGuard("开关里再套一层", "#if UNITY_EDITOR || DEVELOPMENT_BUILD\n#if UNITY_ANDROID\npublic void DevReset() { }\n#endif\n#endif", false);
            ExpectGuard("#endif 之后就不在开关里了", "#if UNITY_EDITOR || DEVELOPMENT_BUILD\nint a;\n#endif\npublic void DevReset() { }", true);
            ExpectGuard("调用不算", "local.DevAddGold(10);\nresponse = await SimulateAsync(what);\nawait SimulateAsync(what);", false);
            ExpectGuard("Dev 后面是小写不算", "public void Develop() { }", false);
            ExpectGuard("类名不算", "public static class DevHooks\n{\n}", false);
            ExpectGuard("注释里的", "// public void DevReset() { }", false);
            ExpectGuard("开发者功能里的", "public void DevReset() { }", false, "Assets/Scripts/Dev/Hot/Gameplay/GrowthDevActions.cs");

            // ---- 第 4 条：业务代码里不写颜色 ----
            ExpectColor("具名颜色", Business, "_label.color = Color.white;", true);
            ExpectColor("局部变量的具名颜色", Business, "Color c = Color.red;", true);
            ExpectColor("全是数字的 new Color", Business, "_image.color = new Color(1f, 0.5f, 0f);", true);
            ExpectColor("全是数字的 new Color32", Business, "var c = new Color32(255, 128, 0, 255);", true);
            ExpectColor("静态只读字段", Business, "public static readonly Color Accent = new Color(0.9f, 0.5f, 0.1f, 1f);", true);
            ExpectColor("HTML 颜色串", Business, "ColorUtility.TryParseHtmlString(\"#FF0000\", out var c);", true);
            ExpectColor("Inspector 字段的默认值（SerializeField）", Business, "[SerializeField] Color _background = new Color(0.06f, 0.07f, 0.09f, 1f);", false);
            ExpectColor("Inspector 字段的默认值（public 字段）", Business, "public Color Color = Color.white;", false);
            ExpectColor("Inspector 字段的默认值（[SerializeField] private，拷走的项目可能这么写）", Business, "[SerializeField] private Color _tint = Color.white;", false);
            ExpectColor("private 字段没标 SerializeField（不进 Inspector）", Business, "private Color _tint = Color.white;", true);
            ExpectColor("由现有颜色算出来的", Business, "_fade.color = new Color(c.r, c.g, c.b, alpha);", false);
            ExpectColor("Color.Lerp", Business, "var c = Color.Lerp(a, b, t);", false);
            ExpectColor("读别处的颜色", Business, "Color32 c = image.color;", false);
            ExpectColor("注释里的", Business, "// 以前是 Color.white", false);
            ExpectColor("字符串里的", Business, "var s = \"Color.white\";", false);
            ExpectColor("开发者功能", "Assets/Scripts/Dev/Panel/DevUi.cs", "public static readonly Color DimColor = new Color(0f, 0f, 0f, 0.6f);", false);

            // ---- 第 5 条：屏幕的方向、分辨率只由 GameScreen 写，业务代码不直接读安全区 ----
            ExpectScreen("Screen.orientation", Business, "Screen.orientation = ScreenOrientation.Portrait;", true);
            ExpectScreen("autorotateToPortrait", Business, "Screen.autorotateToPortrait = false;", true);
            ExpectScreen("全名 fullScreenMode", Business, "UnityEngine.Screen.fullScreenMode = FullScreenMode.Windowed;", true);
            ExpectScreen("fullScreen", Business, "Screen.fullScreen = true;", true);
            ExpectScreen("SetResolution", Business, "Screen.SetResolution(1280, 720, FullScreenMode.Windowed);", true);
            ExpectScreen("业务代码读 safeArea", Business, "var safe = Screen.safeArea;", true);
            ExpectScreen("测试里写方向也拦", "Assets/Scripts/Tests/Framework/ScreenSmokeTest.cs", "Screen.orientation = ScreenOrientation.LandscapeLeft;", true);
            ExpectScreen("读 orientation、比较", Business, "if (Screen.orientation == ScreenOrientation.Portrait) return;", false);
            ExpectScreen("读 width / height", Business, "var size = new Vector2(Screen.width, Screen.height);", false);
            ExpectScreen("GameScreen 的接口", Business, "GameScreen.SetDisplay(option); var safe = GameScreen.SafeArea;", false);
            ExpectScreen("注释里的", Business, "// Screen.orientation = ScreenOrientation.Portrait;", false);
            ExpectScreen("开发者功能读 safeArea", "Assets/Scripts/Dev/Panel/DevOverlay.cs", "var safe = Screen.safeArea;", false);
            ExpectScreen("测试读 safeArea", "Assets/Scripts/Tests/Framework/DevModeSmokeTest.cs", "var safe = Screen.safeArea;", false);
            ExpectScreen("GameScreen 自己", CodeRules.GameScreenPath, "Screen.autorotateToPortrait = plan.Portrait; return Screen.safeArea;", false);

            // ---- 第 6 条：声音只通过 GameAudio ----
            ExpectAudio("AddComponent<AudioSource>", Business, "var source = gameObject.AddComponent<AudioSource>();", true);
            ExpectAudio("全名 AudioListener", Business, "go.AddComponent<UnityEngine.AudioListener>();", true);
            ExpectAudio("typeof 建物体", Business, "new GameObject(\"Sfx\", typeof(AudioSource));", true);
            ExpectAudio("写全局音量", Business, "AudioListener.volume = 0.5f;", true);
            ExpectAudio("写全局暂停", Business, "AudioListener.pause = true;", true);
            ExpectAudio("复合赋值全局音量", Business, "AudioListener.volume *= 0.5f;", true);
            ExpectAudio("PlayClipAtPoint", Business, "AudioSource.PlayClipAtPoint(clip, Vector3.zero);", true);
            ExpectAudio("测试里也拦", "Assets/Scripts/Tests/Framework/AudioSmokeTest.cs", "gameObject.AddComponent<AudioSource>();", true);
            ExpectAudio("读全局暂停、比较", Business, "if (AudioListener.pause == true) return; var v = AudioListener.volume;", false);
            ExpectAudio("找组件（读）", Business, "var listeners = FindObjectsOfType<AudioListener>();", false);
            ExpectAudio("GameAudio 的接口", Business, "GameAudio.Play(\"UiClick\"); GameAudio.MusicVolume = 0.5f;", false);
            ExpectAudio("注释里的", Business, "// gameObject.AddComponent<AudioSource>();", false);
            ExpectAudio("GameAudio 自己", CodeRules.GameAudioFolder + "GameAudio.cs", "var source = _root.AddComponent<AudioSource>(); AudioListener.pause = stopped;", false);

            // ---- 第 7 条：文本 key 只写在 TextKey 静态字段里 ----
            ExpectTextKey("静态只读字段", Business, "static readonly TextKey WrongPassword = new TextKey(\"Login.WrongPassword\");", false);
            ExpectTextKey("public 静态只读字段、全名", Business, "public static readonly JunoFramework.Game.Localization.TextKey Ok = new JunoFramework.Game.Localization.TextKey(\"Common.Ok\");", false);
            ExpectTextKey("静态只读字段（target-typed new）", Business, "static readonly TextKey Retry = new(\"Boot.Retry\");", false);
            ExpectTextKey("静态只读字段、初始值换到下一行", Business, "static readonly TextKey WrongPasswordVeryLongName =\n    new TextKey(\"Login.WrongPassword\");", false);
            ExpectTextKey("换行的 new TextKey，上一行不是字段声明", Business, "var key =\n    new TextKey(\"Login.WrongPassword\");", true);
            ExpectTextKey("用字段取文字", Business, "_hud.ShowError(GameText.Get(WrongPassword));", false);
            ExpectTextKey("表格里来的 key", Business, "label.text = GameText.GetByKey(row.NameKey);", false);
            ExpectTextKey("方法里 new TextKey", Business, "_text.text = GameText.Get(new TextKey(\"Login.WrongPassword\"));", true);
            ExpectTextKey("局部变量（target-typed new）", Business, "TextKey key = new(\"Login.WrongPassword\");", true);
            ExpectTextKey("不是只读的静态字段", Business, "static TextKey Key = new TextKey(\"Login.WrongPassword\");", true);
            ExpectTextKey("GetByKey 直接写字符串", Business, "var s = GameText.GetByKey(\"Login.WrongPassword\");", true);
            ExpectTextKey("FormatByKey 直接写插值字符串", Business, "var s = GameText.FormatByKey($\"Growth.{name}\", (\"level\", 3));", true);
            ExpectTextKey("SetByKey 直接写字符串", Business, "_label.SetByKey(\"Main.EntryGrowth\");", true);
            ExpectTextKey("注释里的", Business, "// GameText.GetByKey(\"Login.WrongPassword\")", false);
            ExpectTextKey("测试里的", "Assets/Scripts/Tests/Gameplay/TextSmokeTest.cs", "var s = GameText.GetByKey(\"Nope.Missing\"); var k = new TextKey(\"Nope.Missing\");", false);

            // ---- 第 8 条：热更代码用 [GameInit]，随包代码用 [RuntimeInitializeOnLoadMethod] ----
            const string HotFile = "Assets/Scripts/Gameplay/Sample.cs";
            ExpectInit("热更代码里的 RuntimeInitializeOnLoadMethod", HotFile, true, "[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]", true);
            ExpectInit("热更代码里的全名写法", HotFile, true, "[UnityEngine.RuntimeInitializeOnLoadMethod]", true);
            ExpectInit("热更代码里的 GameInit", HotFile, true, "[GameInit(GameInitStage.Install)]", false);
            ExpectInit("测试（热更）里的 RuntimeInitializeOnLoadMethod", "Assets/Scripts/Tests/Sample.cs", true, "[RuntimeInitializeOnLoadMethod]", true);
            ExpectInit("随包代码里的 GameInit", Business, false, "[GameInit]", true);
            ExpectInit("随包代码里的全名 GameInitAttribute", Business, false, "[JunoFramework.Game.HotUpdate.GameInitAttribute(GameInitStage.Reset)]", true);
            ExpectInit("随包代码里的 RuntimeInitializeOnLoadMethod", Business, false, "[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]", false);
            ExpectInit("注释里的", HotFile, true, "// 不用 [RuntimeInitializeOnLoadMethod]", false);
            ExpectInit("字符串里的", HotFile, true, "Debug.Log(\"[RuntimeInitializeOnLoadMethod] ran\");", false);
            ExpectInit("编辑器代码不管", "Assets/Scripts/Editor/Sample.cs", false, "[GameInit]", false);
            var owners = CodeRules.AssemblyFolders();
            Check(CodeRules.IsHotPath("Assets/Scripts/Game/Net/GameConnection.cs", owners) && CodeRules.IsHotPath("Assets/Scripts/Game/Hot/GameEntry.cs", owners) &&
                  !CodeRules.IsHotPath("Assets/Scripts/Game/Net/Transport/IWebSocket.cs", owners) && !CodeRules.IsHotPath("Assets/Scripts/Game/Bootstrap.cs", owners) &&
                  CodeRules.IsHotPath("Assets/Scripts/Dev/Hot/NetDevActions.cs", owners) && !CodeRules.IsHotPath("Assets/Scripts/Dev/Panel/DevOverlay.cs", owners),
                "热更 / 文件属于哪个程序集按最近的 asmdef / asmref 算（Game/Net 热更、它下面的 Transport 随包，Dev/Hot 热更、Dev 随包）");

            // ---- 第 9 条：热更程序集的设置（整个项目） ----
            var assemblyProblems = CodeRules.CheckHotAssemblies();
            Check(assemblyProblems.Count == 0, assemblyProblems.Count == 0 ? "热更 / 热更程序集的设置、引用、Boot 场景的脚本都对" : "热更 / " + string.Join("；", assemblyProblems));
            var guids = CodeRules.AssemblyGuids();
            string gameGuid = "GUID:" + AssetDatabase.AssetPathToGUID("Assets/Scripts/Game/JunoFramework.Game.asmdef");
            Check(CodeRules.ResolveReference(gameGuid, guids) == "JunoFramework.Game" && CodeRules.ResolveReference("JunoFramework.Game", guids) == "JunoFramework.Game"
                  && CodeRules.ResolveReference("GUID:0000", guids) == "GUID:0000",
                "热更 / asmdef 里写成 GUID 的引用换回程序集名（勾了 Use GUIDs 的 asmdef）；名字和 Assets/Scripts 以外的 GUID 原样");
            string[] none = new string[0];
            // 碰不到协议的名单用测试自己的：拷走框架的项目里名单是空的（只带框架层建新项目时发现的），照样测得到
            var testProtocolFree = new[] { "JunoFramework.Gameplay" };
            Check(CodeRules.CheckProtocolFree("JunoFramework.Gameplay", new[] { "JunoFramework.Game", CodeRules.ProtocolAssembly }, false, none, testProtocolFree) != null
                  && CodeRules.CheckProtocolFree("JunoFramework.Gameplay", new[] { "JunoFramework.Game" }, true, new[] { CodeRules.ProtobufDll }, testProtocolFree) != null,
                "热更 / 界面和玩法的程序集引用协议（asmdef 的引用、或勾了 Override References 后的 Google.Protobuf.dll）要报");
            Check(CodeRules.CheckProtocolFree("JunoFramework.Gameplay", new[] { "JunoFramework.Game", "JunoFramework.Gameplay.Service" }, false, new[] { CodeRules.ProtobufDll }, testProtocolFree) == null
                  && CodeRules.CheckProtocolFree("JunoFramework.Gameplay.Service", new[] { CodeRules.ProtocolAssembly }, true, new[] { CodeRules.ProtobufDll }, testProtocolFree) == null,
                "热更 / 不报：界面和玩法引用游戏层的服务（没勾 Override References 时列了 dll 也不生效）；游戏层的服务本来就要引用协议");
            // 框架不引用游戏层：按名字、按 GUID 写的引用都认，只在 Editor 编译的框架程序集也查
            var gameLayer = new[] { "JunoFramework.Gameplay", "JunoFramework.Gameplay.Service", "JunoFramework.Gameplay.Editor", "JunoFramework.Tests.Gameplay" };
            Check(CodeRules.CheckFrameworkLayering("JunoFramework.Game.Hot", new[] { "JunoFramework.Game", "JunoFramework.Gameplay.Service" }, gameLayer) != null,
                "分层 / 框架的程序集按名字引用游戏层的要报");
            // 造的 GUID 对照表：只拷走框架的工程里没有游戏层的 asmdef（仅框架层）。
            var fakeGuids = new System.Collections.Generic.Dictionary<string, string> { ["0123456789abcdef0123456789abcdef"] = "JunoFramework.Gameplay" };
            Check(CodeRules.CheckFrameworkLayering("JunoFramework.Dev.Hot", new[] { "GUID:0123456789abcdef0123456789abcdef" }.Select(r => CodeRules.ResolveReference(r, fakeGuids)), gameLayer) != null,
                "分层 / 框架的程序集按 GUID 引用游戏层的要报（先换回名字）");
            Check(CodeRules.CheckFrameworkLayering("JunoFramework.Editor", new[] { "JunoFramework.Game", "JunoFramework.Gameplay" }, gameLayer) != null,
                "分层 / 只在 Editor 编译的框架程序集引用游戏层的也要报（框架的编辑器工具也会被拷走）");
            Check(CodeRules.CheckFrameworkLayering("JunoFramework.Dev", new[] { "JunoFramework.Tests.Gameplay" }, gameLayer) != null,
                "分层 / 冒烟测试拆开后 JunoFramework.Tests.Gameplay 当游戏层，框架引用它也要报");
            Check(CodeRules.CheckFrameworkLayering("JunoFramework.Gameplay.Editor", new[] { "JunoFramework.Editor", "JunoFramework.Gameplay" }, gameLayer) == null
                  && CodeRules.CheckFrameworkLayering("JunoFramework.Game.Hot", new[] { "JunoFramework.Game", "JunoFramework.Protocol" }, gameLayer) == null,
                "分层 / 不报：游戏层引用框架和游戏层自己的；框架引用框架的");
            // 只给开发包的程序集按 asmdef 的编译开关认（出包前的脚本检查用；开发包里一定有的才查"开发包里没有"，补充 2）
            var devOnly = new[] { ("JunoFramework.Dev", true), ("JunoFramework.Tests.Framework", true), ("JunoFramework.Tests.Gameplay", true), ("JunoFramework.AndroidDev", false) };
            var devDlls = new System.Collections.Generic.HashSet<string> { "JunoFramework.Game.dll", "JunoFramework.Dev.dll", "JunoFramework.Tests.Framework.dll", "JunoFramework.Tests.Gameplay.dll" };
            var releaseDlls = new System.Collections.Generic.HashSet<string> { "JunoFramework.Game.dll" };
            string leaked = PlayerBuild.DevOnlyScriptsProblem(new System.Collections.Generic.HashSet<string> { "JunoFramework.Game.dll", "JunoFramework.Tests.Gameplay.dll" }, devDlls, devOnly);
            Check(leaked != null && leaked.Contains("JunoFramework.Tests.Gameplay.dll") && !leaked.Contains("JunoFramework.Dev.dll"), $"开发包 / 正式包的脚本里有只给开发包的程序集要报：{leaked}");
            string missing = PlayerBuild.DevOnlyScriptsProblem(releaseDlls, new System.Collections.Generic.HashSet<string> { "JunoFramework.Game.dll", "JunoFramework.Dev.dll" }, devOnly);
            Check(missing != null && missing.Contains("JunoFramework.Tests.Framework.dll") && missing.Contains("JunoFramework.Tests.Gameplay.dll") && !missing.Contains("JunoFramework.Dev.dll") && !missing.Contains("JunoFramework.AndroidDev.dll"),
                $"开发包 / 开发包的脚本里没有它要报（有平台限制、别的开关的不要求开发包里有）：{missing}");
            string restrictedLeaked = PlayerBuild.DevOnlyScriptsProblem(new System.Collections.Generic.HashSet<string> { "JunoFramework.Game.dll", "JunoFramework.AndroidDev.dll" }, devDlls, devOnly);
            Check(restrictedLeaked != null && restrictedLeaked.Contains("JunoFramework.AndroidDev.dll"), $"开发包 / 有平台限制的出现在正式包里也要报：{restrictedLeaked}");
            Check(PlayerBuild.DevOnlyScriptsProblem(releaseDlls, devDlls, devOnly) == null
                  && PlayerBuild.DevOnlyScriptsProblem(releaseDlls, releaseDlls, new (string, bool)[0]) == null,
                "开发包 / 不报：正式包没有、开发包有；工程里没有只给开发包的程序集（拷走框架时可以不带测试）");
            // 编译开关的认法（补充 2）：两边的顺序、空格不限；只在 Editor 编译的不算；有平台限制、别的开关的算只给开发包，但开发包里不一定有
            string[] none2 = new string[0], editor = { "Editor" }, android = { "Android" }, dev = { CodeRules.DevCondition };
            var kinds = new[]
            {
                CodeRules.DevOnlyKind(none2, none2, dev),
                CodeRules.DevOnlyKind(none2, none2, new[] { "DEVELOPMENT_BUILD||UNITY_EDITOR" }),
                CodeRules.DevOnlyKind(none2, none2, new[] { "  UNITY_EDITOR  ||  DEVELOPMENT_BUILD " }),
                CodeRules.DevOnlyKind(editor, none2, dev),
                CodeRules.DevOnlyKind(android, none2, dev),
                CodeRules.DevOnlyKind(none2, new[] { "WebGL" }, dev),
                CodeRules.DevOnlyKind(new[] { "Editor", "Android" }, none2, dev),
                CodeRules.DevOnlyKind(none2, none2, new[] { CodeRules.DevCondition, "ENABLE_X" }),
                CodeRules.DevOnlyKind(none2, none2, new[] { "UNITY_EDITOR" }),
                CodeRules.DevOnlyKind(null, null, null),
            };
            Check(kinds[0] == (true, true) && kinds[1] == (true, true) && kinds[2] == (true, true) && kinds[3] == (false, false) && kinds[4] == (true, false)
                  && kinds[5] == (true, false) && kinds[6] == (true, false) && kinds[7] == (true, false) && kinds[8] == (false, false) && kinds[9] == (false, false),
                $"开发包 / 编译开关：两边的顺序、空格不限；只在 Editor 编译的不算；有平台限制、别的开关的算只给开发包、开发包里不一定有；别的开关、没写都不算（{string.Join(" ", kinds)}）");
            var projectDevOnly = CodeRules.DevOnlyAssemblies().Select(a => a.Name).ToList();
            Check(projectDevOnly.Contains("JunoFramework.Dev") && projectDevOnly.Contains("JunoFramework.Dev.Hot") && !projectDevOnly.Contains("JunoFramework.Game") && !projectDevOnly.Contains("JunoFramework.Editor"),
                $"开发包 / 项目里按编译开关认出框架的开发者功能（{string.Join("、", projectDevOnly)}）");

            // ---- 第 9 条里只看 asmdef / asmref 的那几项（补充 2：拿项目的列表改一份再查，测到"第 9 条真的在查"，不只测纯函数） ----
            var asmdefs = CodeRules.ReadAsmdefs();
            var asmrefs = CodeRules.ReadAsmrefs();
            // 拷走框架的项目里没有游戏层的 asmdef：没有时补一个造的，跨层、名单这几例照样测得到（只带框架层建新项目时发现的）
            bool hasGameLayer = asmdefs.Any(a => a.Name == "JunoFramework.Gameplay");
            var asmdefsWithGame = hasGameLayer ? asmdefs
                : asmdefs.Concat(new[] { new CodeRules.AsmdefInfo { Path = "Assets/Scripts/Gameplay/JunoFramework.Gameplay.asmdef", Name = "JunoFramework.Gameplay" } }).ToList();
            var layoutProblems = CodeRules.CheckAssemblyLayout(asmdefs, asmrefs);
            Check(layoutProblems.Count == 0, layoutProblems.Count == 0 ? "分层 / 项目的 asmdef、asmref 都对" : "分层 / " + string.Join("；", layoutProblems));
            var noDevSwitch = asmdefs.Select(a => a.Name == "JunoFramework.Dev" ? WithConstraints(a) : a).ToList();
            var lostSwitch = CodeRules.CheckAssemblyLayout(noDevSwitch, asmrefs);
            Check(asmdefs.Any(a => a.Name == "JunoFramework.Dev") && lostSwitch.Count == 1 && lostSwitch[0].Contains("JunoFramework.Dev") && lostSwitch[0].Contains(CodeRules.DevCondition),
                $"开发包 / JunoFramework.Dev.asmdef 的编译开关被误删要报（Dev/、Tests/ 下的 asmdef 都要带）：{string.Join("；", lostSwitch)}");
            var testsIntoService = asmrefs.Concat(new[] { new CodeRules.AsmrefInfo { Path = "Assets/Scripts/Tests/Gameplay/GrowthService/JunoFramework.Gameplay.Service.asmref", Reference = "JunoFramework.Gameplay.Service" } }).ToList();
            var leakedTests = CodeRules.CheckAssemblyLayout(asmdefs, testsIntoService);
            Check(leakedTests.Count == 1 && leakedTests[0].Contains("Tests/Gameplay/GrowthService"),
                $"开发包 / Tests/ 下的 asmref 把测试并进正式的程序集要报：{string.Join("；", leakedTests)}");
            var gameIntoFramework = asmrefs.Concat(new[] { new CodeRules.AsmrefInfo { Path = "Assets/Scripts/Gameplay/Shop/Service/JunoFramework.Game.Hot.asmref", Reference = "JunoFramework.Game.Hot" } }).ToList();
            var frameworkIntoGame = asmrefs.Concat(new[] { new CodeRules.AsmrefInfo { Path = "Assets/Scripts/Game/Shop/JunoFramework.Gameplay.asmref", Reference = "JunoFramework.Gameplay" } }).ToList();
            var crossA = CodeRules.CheckAssemblyLayout(asmdefsWithGame, gameIntoFramework);
            var crossB = CodeRules.CheckAssemblyLayout(asmdefsWithGame, frameworkIntoGame);
            Check(crossA.Count == 1 && crossA[0].Contains("Gameplay/Shop/Service") && crossB.Count == 1 && crossB[0].Contains("Game/Shop"),
                $"分层 / asmref 跨层要报：游戏层的文件夹并进框架、框架的文件夹并进游戏层（{string.Join("；", crossA.Concat(crossB))}）");
            var fakeAsmrefGuids = new System.Collections.Generic.Dictionary<string, string> { ["fedcba9876543210fedcba9876543210"] = "JunoFramework.Gameplay" };
            var guidWritten = new CodeRules.AsmrefInfo { Path = "Assets/Scripts/Game/Shop/X.asmref", Reference = CodeRules.ResolveReference("GUID:fedcba9876543210fedcba9876543210", fakeAsmrefGuids) };
            Check(CodeRules.CheckAsmrefLayer(guidWritten, asmdefsWithGame, CodeRules.GameLayerAssemblies(asmdefsWithGame)) != null,
                "分层 / asmref 写成 GUID 的先换回名字再查");
            var fakeAsmdefs = new[]
            {
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/Game/JunoFramework.Game.asmdef", Name = "JunoFramework.Game" },
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/Gameplay/JunoFramework.Gameplay.asmdef", Name = "JunoFramework.Gameplay" },
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/Gameplay/Editor/JunoFramework.Gameplay.Editor.asmdef", Name = "JunoFramework.Gameplay.Editor", IncludePlatforms = new[] { "Editor" } },
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/Tests/JunoFramework.Tests.Framework.asmdef", Name = "JunoFramework.Tests.Framework" },
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/Tests/Gameplay/JunoFramework.Tests.Gameplay.asmdef", Name = "JunoFramework.Tests.Gameplay" },
            };
            // A-4 测试注入：分层值从 BuildPlan.codeRules 来，这里显式传一份，拷走框架、JSON 还没填的项目里也测得到。
            var testGameLayerFolder = "Assets/Scripts/Gameplay/";
            var testGameLayerUntilSplit = new[] { "JunoFramework.Tests.Gameplay" };
            var fakeLayer = CodeRules.GameLayerAssemblies(fakeAsmdefs, testGameLayerUntilSplit, testGameLayerFolder);
            Check(fakeLayer.SetEquals(new[] { "JunoFramework.Gameplay", "JunoFramework.Gameplay.Editor", "JunoFramework.Tests.Gameplay" })
                  && CodeRules.IsGameLayerFolder("Assets/Scripts/Gameplay/Growth/Service/", fakeAsmdefs, fakeLayer, testGameLayerFolder)
                  && CodeRules.IsGameLayerFolder("Assets/Scripts/Tests/Gameplay/", fakeAsmdefs, fakeLayer, testGameLayerFolder)
                  && !CodeRules.IsGameLayerFolder("Assets/Scripts/Tests/Framework/Net/", fakeAsmdefs, fakeLayer, testGameLayerFolder)
                  && !CodeRules.IsGameLayerFolder("Assets/Scripts/Game/Net/", fakeAsmdefs, fakeLayer, testGameLayerFolder),
                "分层 / 游戏层的程序集按 asmdef 在不在 Gameplay/ 下认（加上拆出的 JunoFramework.Tests.Gameplay），文件夹按离它最近的上层 asmdef 认（Tests/ 根是框架测试）");
            // 注入空文件夹：不按文件夹认游戏层（框架默认值），不能把 Assets/Scripts 下所有程序集都算成游戏层。
            var noFolderLayer = CodeRules.GameLayerAssemblies(fakeAsmdefs, new string[0], "");
            Check(noFolderLayer.SetEquals(new string[0]) && !CodeRules.IsGameLayerFolder("Assets/Scripts/Gameplay/Growth/", fakeAsmdefs, noFolderLayer, ""),
                "分层 / codeRules 为空时（框架默认）不按文件夹认游戏层，空文件夹不能匹配所有路径");
            // 行为断言用注入的 testGameLayerUntilSplit，不再钉生产 JSON 值；
            // “JSON 里写了什么、计划/CodeRules 就读到什么”由 ModuleResolverCheckTest 的临时 fixture 断言。
            Check(CodeRules.CheckFrameworkLayering("JunoFramework.Tests.Framework", new[] { "JunoFramework.Tests.Gameplay" }, fakeLayer) != null
                  && CodeRules.CheckFrameworkLayering("JunoFramework.Tests.Gameplay", new[] { "JunoFramework.Tests.Framework" }, fakeLayer) == null,
                "分层 / 测试拆分后：框架测试不引用游戏测试，游戏测试单向引用框架（gameLayer 用注入值，空 JSON/仅框架层也能跑）");
            var withoutList = asmdefsWithGame.Where(a => !testProtocolFree.Contains(a.Name)).ToList();
            var missingListed = CodeRules.CheckAssemblyLayout(withoutList, asmrefs, testProtocolFree).Where(p => p.Contains("ProtocolFreeAssemblies")).ToList();
            Check(missingListed.Count == testProtocolFree.Length,
                $"分层 / 碰不到协议的程序集名单里的名字没有 asmdef 要报（改名、拷走框架后名单会过时）：{string.Join("；", missingListed)}");
            // Google.Protobuf.dll 的 Auto Reference（补充 2 按 Unity 实际编译的引用查）
            string listedName = testProtocolFree[0];
            var withProtobuf = new[] { "Library/ScriptAssemblies/JunoFramework.Game.dll", "D:/Project/Assets/ThirdParty/Protobuf/" + CodeRules.ProtobufDll };
            var withoutProtobuf = new[] { "Library/ScriptAssemblies/JunoFramework.Game.dll", "D:/Project/Assets/Plugins/Google.Protobuf.Extra.dll" };
            Check(CodeRules.CheckProtobufAutoReference(listedName, false, withProtobuf, testProtocolFree) != null
                  && CodeRules.CheckProtobufAutoReference(listedName, false, new[] { "D:\\Project\\Assets\\" + CodeRules.ProtobufDll }, testProtocolFree) != null,
                "分层 / 界面和玩法的程序集编译时碰得到 Google.Protobuf.dll、asmdef 里又没写（DLL 开着 Auto Reference）要报");
            Check(CodeRules.CheckProtobufAutoReference(listedName, true, withProtobuf, testProtocolFree) == null
                  && CodeRules.CheckProtobufAutoReference(listedName, false, withoutProtobuf, testProtocolFree) == null
                  && CodeRules.CheckProtobufAutoReference("JunoFramework.Game.Hot", false, withProtobuf, testProtocolFree) == null,
                "分层 / 不报：asmdef 里写了的（由另一项报）、碰不到的、不在名单里的程序集");
            // 不传名单时用 CodeRules.ProtocolFreeAssemblies（出包前的 CheckHotAssemblies 走的是这条路）；拷走框架、名单是空的项目里没有可测的，跳过
            if (CodeRules.ProtocolFreeAssemblies.Length > 0)
            {
                string defaultListed = CodeRules.ProtocolFreeAssemblies[0];
                Check(CodeRules.CheckProtocolFree(defaultListed, new[] { CodeRules.ProtocolAssembly }, false, none) != null
                      && CodeRules.CheckProtobufAutoReference(defaultListed, false, withProtobuf) != null,
                    $"分层 / 不传名单时用 CodeRules.ProtocolFreeAssemblies（出包前的检查走这条路）：{defaultListed} 引用协议、碰得到 Google.Protobuf.dll 都要报");
            }
            // 界面文字规矩查哪些程序集的文本 key（补充 2 按 asmdef 认，不按名字）
            var textKeyAssemblies = CodeRules.TextKeyAssemblies();
            Check(textKeyAssemblies.Contains("JunoFramework.Game") && (!hasGameLayer || textKeyAssemblies.Contains("JunoFramework.Gameplay")) && textKeyAssemblies.Contains("JunoFramework.Dev")
                  && !textKeyAssemblies.Contains("JunoFramework.Editor") && !textKeyAssemblies.Contains("JunoFramework.Gameplay.Editor")
                  && !textKeyAssemblies.Contains("JunoFramework.Tests.Framework") && !textKeyAssemblies.Contains("JunoFramework.Tests.Gameplay"),
                $"界面文字 / 查文本 key 的程序集：只在 Editor 编译的、Tests/ 下的除外（{string.Join("、", textKeyAssemblies.OrderBy(n => n))}）");
            // 没有脚本落进 Assembly-CSharp（S-A2）
            Check(CodeRules.CheckPredefinedAssemblies(new[] { ("Assembly-CSharp", new[] { "Assets/HybridCLRGenerate/AOTGenericReferences.cs" }),
                      ("Assembly-CSharp-Editor", new[] { "Assets/Editor/Tool.cs" }) }).Count == 2,
                "分层 / Assembly-CSharp、Assembly-CSharp-Editor 里有脚本各报一条");
            Check(CodeRules.CheckPredefinedAssemblies(new[] { ("JunoFramework.Game", new[] { "Assets/Scripts/Game/Bootstrap.cs" }), ("Assembly-CSharp", new string[0]) }).Count == 0,
                "分层 / 不报：自己的程序集里的脚本；默认程序集是空的");

            // ---- 第 10 条：热更代码不直接调原生 ----
            ExpectNative("热更代码里的 DllImport", HotFile, true, "[DllImport(\"__Internal\")] static extern void JunoFramework_Call(int id);", true);
            ExpectNative("全名 DllImportAttribute", HotFile, true, "[System.Runtime.InteropServices.DllImportAttribute(\"x\")]", true);
            ExpectNative("extern 方法（特性在上一行）", HotFile, true, "public static extern int JunoFramework_IsAvailable();", true);
            ExpectNative("extern 写在 static 前面", HotFile, true, "extern static void JunoFramework_Call();", true);
            ExpectNative("extern unsafe、返回指针", HotFile, true, "static extern unsafe byte* JunoFramework_Buffer(int size);", true);
            ExpectNative("extern 属性（InternalCall）", HotFile, true, "public static extern int JunoFramework_Value { get; }", true);
            ExpectNative("AndroidJavaClass", HotFile, true, "using (var c = new AndroidJavaClass(\"com.x.Y\")) c.CallStatic(\"f\");", true);
            ExpectNative("AndroidJavaObject 字段", HotFile, true, "AndroidJavaObject _activity;", true);
            ExpectNative("全名 AndroidJavaObject", HotFile, true, "var o = new UnityEngine.AndroidJavaObject(\"java.lang.Object\");", true);
            ExpectNative("AndroidJavaProxy 的子类", HotFile, true, "sealed class Callback : AndroidJavaProxy { }", true);
            ExpectNative("AndroidJNI", HotFile, true, "AndroidJNI.AttachCurrentThread();", true);
            ExpectNative("测试（热更）里也拦", "Assets/Scripts/Tests/Sample.cs", true, "new AndroidJavaClass(\"com.junoframework.sdk.JunoFrameworkSdk\");", true);
            ExpectNative("经接口用", HotFile, true, "var result = await NativeSdk.Login.LoginAsync(ct);", false);
            ExpectNative("注释里的", HotFile, true, "// 不直接用 AndroidJavaClass、[DllImport]", false);
            ExpectNative("字符串里的", HotFile, true, "GameLog.Info(\"AndroidJavaClass failed\");", false);
            ExpectNative("extern alias", HotFile, true, "extern alias Legacy;", false);
            ExpectNative("名字里包含的不算", HotFile, true, "var n = MyAndroidJavaClassCache.Count;", false);
            ExpectNative("名字里带 extern 的不算", HotFile, true, "var external = externalCount + 1;", false);
            ExpectNative("随包代码可以", Business, false, "[DllImport(\"__Internal\")] static extern void JunoFrameworkAudio_Init(); new AndroidJavaClass(\"x\");", false);

            // ---- 第 11 条：输入只通过 GameInput ----
            const string Gameplay = "Assets/Scripts/Gameplay/Sample.cs";
            // 要拦下的写法
            ExpectInput("旧输入 GetKeyDown", Business, "if (Input.GetKeyDown(KeyCode.Space)) Jump();", true);
            ExpectInput("全名 UnityEngine.Input", Business, "var p = UnityEngine.Input.mousePosition;", true);
            ExpectInput("全名、名单外的成员也算", Business, "UnityEngine.Input.simulateMouseWithTouches = false;", true);
            ExpectInput("旧输入的触摸", Business, "for (int i = 0; i < Input.touchCount; i++) Fire(Input.GetTouch(i).position);", true);
            ExpectInput("旧输入的输入法组字", Business, "string s = Input.compositionString;", true);
            ExpectInput("Keyboard.current", Business, "if (Keyboard.current.spaceKey.wasPressedThisFrame) Jump();", true);
            ExpectInput("全名 Gamepad.current", Business, "var pad = UnityEngine.InputSystem.Gamepad.current;", true);
            ExpectInput("Touchscreen.current", Business, "var t = Touchscreen.current?.primaryTouch;", true);
            ExpectInput("EnhancedTouch 的 activeTouches", Business, "foreach (var t in Touch.activeTouches) Fire(t.screenPosition);", true);
            ExpectInput("开发者功能里也拦", "Assets/Scripts/Dev/Sample.cs", "if (Keyboard.current.backquoteKey.wasPressedThisFrame) Toggle();", true);
            ExpectInput("测试里也拦", "Assets/Scripts/Tests/Sample.cs", "var m = Mouse.current.position.ReadValue();", true);
            ExpectInput("热更的玩法代码", Gameplay, "if (Input.GetMouseButtonDown(0)) Shoot();", true);
            ExpectInput("插值字符串 {} 里读旧输入", Business, "GameLog.Info($\"tap {Input.mousePosition}\");", true);
            ExpectInput("逐字插值字符串 {} 里读旧输入", Business, "GameLog.Info($@\"touches {Input.touchCount}\");", true);
            ExpectInput("插值里嵌套的插值", Business, "GameLog.Info($\"a {Describe($\"b {Keyboard.current}\")}\");", true);
            ExpectInput("using static 旧输入", Business, "using static UnityEngine.Input;", true);
            ExpectInput("别名引进旧输入", Business, "using LegacyInput = UnityEngine.Input;", true);
            ExpectInput("DualShockGamepad.current", Business, "var pad = DualShockGamepad.current;", true);
            ExpectInput("XInputController.current", Gameplay, "if (XInputController.current != null) Rumble();", true);
            ExpectInput("传感器的 .current", Business, "var g = UnityEngine.InputSystem.Gyroscope.current;", true);
            ExpectInput("设备列表 Gamepad.all", Business, "foreach (var pad in Gamepad.all) Rumble(pad);", true);
            // 不该拦的写法
            ExpectInput("经 GameInput", Gameplay, "if (GameInput.JumpPressed) Jump();", false);
            ExpectInput("按名字取动作", Gameplay, "if (GameInput.WasPressed(GameInputActions.Attack)) Attack();", false);
            ExpectInput("自己的命名空间（全名）", Business, "var move = JunoFramework.Game.Input.GameInput.Move;", false);
            ExpectInput("自己的命名空间（简写）", Business, "bool back = Input.GameInput.BackPressed;", false);
            ExpectInput("using 新输入系统", Business, "using UnityEngine.InputSystem;", false);
            ExpectInput("EventSystem.current", Business, "var es = EventSystem.current;", false);
            ExpectInput("测试里自己加的设备", "Assets/Scripts/Tests/Sample.cs", "var kb = InputSystem.AddDevice<Keyboard>(); InputSystem.QueueStateEvent(kb, new KeyboardState(Key.Space));", false);
            ExpectInput("名字里带 Input 的不算", Gameplay, "int n = PlayerInput.touchCount + _lastInput.anyKey;", false);
            ExpectInput("屏幕的 currentResolution 不算", Business, "var r = Screen.currentResolution;", false);
            ExpectInput("Camera.current 不算", Business, "var c = Camera.current;", false);
            ExpectInput("IMGUI 的 Event.current 不算", "Assets/Scripts/Dev/Sample.cs", "if (Event.current.type == EventType.Repaint) Draw();", false);
            ExpectInput("插值字符串的字面部分不算", Business, "GameLog.Info($\"Input.mousePosition, Keyboard.current: {{not code}} {count}\");", false);
            ExpectInput("Game/Input 里可以", CodeRules.GameInputFolder + "GameInput.cs", "var keyboard = Keyboard.current;", false);
            ExpectInput("编辑器代码不管", "Assets/Scripts/Editor/Sample.cs", "if (Input.GetKey(KeyCode.A)) Move();", false);
            ExpectInput("注释里的", Business, "// 不用 Input.GetKey、Keyboard.current", false);
            ExpectInput("字符串里的", Business, "GameLog.Info(\"Keyboard.current is null\");", false);

            // ---- 第 12 条：画质只通过 GameQuality ----
            // 要拦下的写法
            ExpectQuality("切 Quality 等级", Business, "QualitySettings.SetQualityLevel(0, true);", true);
            ExpectQuality("全名、上一档", Business, "UnityEngine.QualitySettings.IncreaseLevel();", true);
            ExpectQuality("下一档", Gameplay, "QualitySettings.DecreaseLevel(false);", true);
            ExpectQuality("换这一档的渲染管线", Business, "QualitySettings.renderPipeline = lowAsset;", true);
            ExpectQuality("换默认的渲染管线", Business, "GraphicsSettings.defaultRenderPipeline = asset;", true);
            ExpectQuality("换渲染管线（旧名字）", Business, "GraphicsSettings.renderPipelineAsset = asset;", true);
            ExpectQuality("写渲染比例", Gameplay, "UniversalRenderPipeline.asset.renderScale = 0.5f;", true);
            ExpectQuality("改渲染比例（*=）", Business, "urp.renderScale *= 0.9f;", true);
            ExpectQuality("测试里也拦", "Assets/Scripts/Tests/Sample.cs", "QualitySettings.SetQualityLevel(2);", true);
            ExpectQuality("开发者功能里也拦", "Assets/Scripts/Dev/Sample.cs", "asset.renderScale = scale;", true);
            ExpectQuality("插值字符串 {} 里写渲染比例", Business, "GameLog.Info($\"scale {(urp.renderScale = 0.5f)}\");", true);
            ExpectQuality("using static QualitySettings", Business, "using static UnityEngine.QualitySettings;", true);
            ExpectQuality("别名引进 QualitySettings", Gameplay, "using QS = UnityEngine.QualitySettings;", true);
            ExpectQuality("using static GraphicsSettings", Business, "using static UnityEngine.Rendering.GraphicsSettings;", true);
            ExpectQuality("打开渲染调试界面的开关", Business, "DebugManager.instance.enableRuntimeUI = true;", true);
            ExpectQuality("测试里直接关渲染调试界面的开关", "Assets/Scripts/Tests/Sample.cs", "UnityEngine.Rendering.DebugManager.instance.enableRuntimeUI = false;", true);
            ExpectQuality("开发者功能里直接显示渲染调试界面", "Assets/Scripts/Dev/Sample.cs", "manager.displayRuntimeUI = true;", true);
            // 不该拦的写法
            ExpectQuality("经 GameQuality", Gameplay, "GameQuality.SetTier(\"High\");", false);
            ExpectQuality("读等级、读渲染比例", Business, "int level = QualitySettings.GetQualityLevel(); float s = asset.renderScale;", false);
            ExpectQuality("比较渲染比例", Business, "if (asset.renderScale == 1f) return;", false);
            ExpectQuality("读当前的渲染管线", Business, "var rp = GraphicsSettings.currentRenderPipeline;", false);
            ExpectQuality("using 渲染的命名空间", Business, "using UnityEngine.Rendering;", false);
            ExpectQuality("插值字符串里读渲染比例", Business, "GameLog.Info($\"scale {urp.renderScale:F2} (QualitySettings.SetQualityLevel)\");", false);
            ExpectQuality("自己的字段名", Business, "_renderScale = value;", false);
            ExpectQuality("读渲染调试界面的开关", "Assets/Scripts/Tests/Sample.cs", "bool before = DebugManager.instance.enableRuntimeUI; if (manager.displayRuntimeUI == false) return;", false);
            ExpectQuality("经 RenderingDebugger", "Assets/Scripts/Dev/Sample.cs", "RenderingDebugger.DevOpen();", false);
            ExpectQuality("Game/Quality 里可以", CodeRules.GameQualityFolder + "GameQuality.cs", "QualitySettings.SetQualityLevel(tier, true); asset.renderScale = scale;", false);
            ExpectQuality("Game/Quality 里可以写渲染调试界面的开关", CodeRules.GameQualityFolder + "RenderingDebugger.cs", "manager.enableRuntimeUI = false; manager.displayRuntimeUI = true;", false);
            ExpectQuality("编辑器代码不管", "Assets/Scripts/Editor/Sample.cs", "QualitySettings.SetQualityLevel(1);", false);
            ExpectQuality("注释里的", Business, "// 不直接调 QualitySettings.SetQualityLevel", false);

            // ---- 第 13 条：界面类用 Lifetime，不用 destroyCancellationToken ----
            // 要拦下的写法
            ExpectPanel("界面类里绑定用 destroyCancellationToken", Gameplay,
                "public sealed class GoldPanel : UiPanel\n{\n    void Awake() => Gold.Bind(Show, destroyCancellationToken);\n}", true);
            ExpectPanel("带类型参数的界面、写了命名空间", Business,
                "sealed class W : JunoFramework.Game.UI.UiPanel<TextKey>\n{\n    protected override void OnOpen(TextKey t) => Logic = new L(this, destroyCancellationToken);\n}", true);
            ExpectPanel("测试里也拦", "Assets/Scripts/Tests/Doubles/Sample.cs",
                "class P : UiPanel { void Start() => EventBus.Global.Subscribe<E>(On, destroyCancellationToken); }", true);
            // 不该拦的写法
            ExpectPanel("界面类用 Lifetime", Gameplay,
                "public sealed class GoldPanel : UiPanel\n{\n    protected override void OnOpen(object a) => Gold.Bind(Show, Lifetime);\n}", false);
            ExpectPanel("不是界面类的组件", Gameplay,
                "public sealed class GoldBar : MonoBehaviour\n{\n    void Start() => Gold.Bind(Show, destroyCancellationToken);\n}", false);
            ExpectPanel("注释里的", Gameplay, "class P : UiPanel\n{\n    // 不用 destroyCancellationToken\n}", false);
            ExpectPanel("UiPanel.cs 自己", CodeRules.UiPanelPath,
                "public abstract class UiPanel<TArgs> : UiPanel { }\nvar t = component.destroyCancellationToken;", false);

            bool projectOk = CodeRules.Check(out string problem);
            Check(projectOk, projectOk ? "整个项目：十三条代码规矩都通过" : "整个项目：" + problem);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void Expect(string name, string line, bool violation)
        {
            bool found = CodeRules.FindTimeWrites("sample.cs", line).Any();
            Check(found == violation, $"{name}：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectLog(string name, string path, string line, bool violation)
        {
            bool found = CodeRules.FindDirectLogs(path, line).Any();
            Check(found == violation, $"日志 / {name}（{path}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectColor(string name, string path, string line, bool violation)
        {
            bool found = CodeRules.FindColorLiterals(path, line).Any();
            Check(found == violation, $"颜色 / {name}（{path}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectScreen(string name, string path, string line, bool violation)
        {
            bool found = CodeRules.FindScreenAccess(path, line).Any();
            Check(found == violation, $"屏幕 / {name}（{path}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectAudio(string name, string path, string line, bool violation)
        {
            bool found = CodeRules.FindAudioAccess(path, line).Any();
            Check(found == violation, $"声音 / {name}（{path}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectTextKey(string name, string path, string line, bool violation)
        {
            bool found = CodeRules.FindTextKeyMisuse(path, line).Any();
            Check(found == violation, $"文本 key / {name}（{path}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectInit(string name, string path, bool hot, string line, bool violation)
        {
            bool found = CodeRules.FindInitMisuse(path, line, hot).Any();
            Check(found == violation, $"初始化 / {name}（{path}，{(hot ? "热更" : "随包")}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectNative(string name, string path, bool hot, string line, bool violation)
        {
            bool found = CodeRules.FindNativeCalls(path, line, hot).Any();
            Check(found == violation, $"原生调用 / {name}（{path}，{(hot ? "热更" : "随包")}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectInput(string name, string path, string line, bool violation)
        {
            bool found = CodeRules.FindInputAccess(path, line).Any();
            Check(found == violation, $"输入 / {name}（{path}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectPanel(string name, string path, string text, bool violation)
        {
            bool found = CodeRules.FindPanelDestroyToken(path, text).Any();
            Check(found == violation, $"界面的生命周期 / {name}（{path}）：\"{text.Replace("\n", " ⏎ ")}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectQuality(string name, string path, string line, bool violation)
        {
            bool found = CodeRules.FindQualityAccess(path, line).Any();
            Check(found == violation, $"画质 / {name}（{path}）：\"{line}\" → {(found ? "拦下" : "放过")}");
        }

        static void ExpectGuard(string name, string text, bool violation, string path = Business)
        {
            bool found = CodeRules.FindUnguardedTestMethods(path, text).Any();
            Check(found == violation, $"编译开关 / {name}（{path}）：\"{text.Replace("\n", " ⏎ ")}\" → {(found ? "拦下" : "放过")}");
        }

        /// <summary>去掉编译开关的副本（模拟在 Inspector 里误删了 Define Constraints）。</summary>
        static CodeRules.AsmdefInfo WithConstraints(CodeRules.AsmdefInfo asmdef, params string[] constraints)
        {
            var copy = asmdef.Clone();
            copy.DefineConstraints = constraints;
            return copy;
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
