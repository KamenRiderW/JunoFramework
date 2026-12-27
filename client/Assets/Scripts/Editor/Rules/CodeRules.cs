using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 代码规矩：出包前扫一遍所有脚本，查有没有绕过统一入口、写死颜色、程序集分层不对这类问题。
    /// 起。出包前检查（开发包、正式包）和正式包内容检查都会跑，也可以用菜单 JunoFramework/检查/代码规矩。
    /// 扫描 Assets/Scripts 下所有 .cs，去掉注释、清空字符串后按文本匹配。正反例：菜单 JunoFramework/自检工具/正反例：代码规矩。
    /// 1. **时间和帧率的参数只能由 GameTime 写**——Time.timeScale、fixedDeltaTime、maximumDeltaTime、maximumParticleDeltaTime、
    ///    captureDeltaTime、captureFramerate、Application.targetFrameRate、QualitySettings.vSyncCount 的赋值（=、+=、-=、*=、/=）
    ///    只能出现在 GameTime.cs 里（测试代码也不例外；测试里要模拟"绕过入口直接写"时用反射，这里扫不到）。读取、比较不算。
    /// 2. **业务代码打日志只走 GameLog**：业务代码里不许直接写 Debug.Log*（Log、LogWarning、LogError、LogException……）。
    /// 3. **只为测试存在的方法要在编译开关里**：业务代码里名字以 Dev / Simulate 开头的方法（约定：作弊、模拟失败这类方法这样起名）
    ///    必须声明在 #if UNITY_EDITOR || DEVELOPMENT_BUILD 里（不能在它的 #else 分支里），正式包里才没有。
    /// 4. **业务代码里不写颜色**：颜色放在资源里（文字样式表、材质、预制体）。拦 Color.white 这类具名颜色、
    ///    全是数字的 new Color(...) / new Color32(...)、ColorUtility.TryParseHtmlString。不拦：Inspector 字段的默认值
    ///    （[SerializeField] 或 public 字段的初始值——只是新建资源时的默认值，实际值在资源里）、由现有颜色算出来的颜色（new Color(c.r, c.g, c.b, a)）。
    /// 5. **屏幕的方向、分辨率只能由 GameScreen 写，业务代码不直接读安全区**：Screen.orientation、autorotateTo*、fullScreen、
    ///    fullScreenMode 的赋值和 Screen.SetResolution(...) 只能出现在 GameScreen.cs 里（测试代码也不例外，测试用 GameScreen 的 Dev 方法）；
    ///    业务代码不直接读 Screen.safeArea（要走 GameScreen.SafeArea：它是画面区域里的安全区，测试还能模拟刘海）。
    /// 6. **声音只通过 GameAudio**：加 AudioSource / AudioListener 组件（AddComponent、typeof）、写 AudioListener.volume / pause、
    ///    AudioSource.PlayClipAtPoint 只能出现在 Assets/Scripts/Game/Audio/ 下（测试代码也不例外）。绕过去的声音不受音量设置管，WebGL 上还会在解锁时一起响。
    /// 7. **文本 key 只写在 TextKey 静态字段里**：业务代码里 new TextKey(...) 只能出现在 static readonly TextKey 字段的声明里
    ///    （出包前的界面文字规矩用反射找出这些字段，查 key 都在文本表里）；GameText.GetByKey / FormatByKey、UiLocalizedText.SetByKey 的 key 不能直接写字符串
    ///    （它们给表格、服务器来的 key 用）。
    /// 8. **热更代码用 [GameInit]，不用 [RuntimeInitializeOnLoadMethod]**：热更程序集（AssetConventions.HotAssemblies）的代码里
    ///    不能用 [RuntimeInitializeOnLoadMethod]（真机上从资源里加载的程序集 Unity 不会调它），随包代码里不能用 [GameInit]（加载器只在热更程序集里找）。测试代码也不例外。
    /// 9. **程序集的设置和分层**（起）：热更名单里的程序集都有 asmdef、关掉自动引用；只给开发包的带编译开关 UNITY_EDITOR || DEVELOPMENT_BUILD、
    ///    其余不带；名单的顺序是依赖顺序（被引用的在前）；随包程序集（只在 Editor 用的除外）不能引用热更程序集；Boot 场景和它引用的预制体上的脚本都在随包程序集里；
    ///   界面和玩法的程序集不引用协议（按 asmdef 和 Unity 实际编译的引用两处查，含 DLL 的 Auto Reference）、名单里的程序集都在；
    ///    框架的程序集（只在 Editor 用的也算）不引用游戏层的程序集；asmref 不跨层（游戏层的文件夹里不并进框架的程序集，反过来也不行）；
    ///   Dev/、Tests/ 下的 asmdef（不是只在 Editor 编译的）带编译开关，asmref 只并进只给开发包或只在 Editor 编译的程序集；
    ///   没有脚本落进 Unity 默认的 Assembly-CSharp。
    /// 10. **热更代码不直接调原生**：热更程序集的代码里不写 [DllImport] / extern 方法，不用 AndroidJavaClass / AndroidJavaObject
    ///    AndroidJavaProxy / AndroidJNI。原生调用放随包代码（Game/Native/ 的原生桥），热更代码经接口（NativeSdk）用。原生这一侧改了要发新安装包，
    ///    热更推下去的代码要是直接调新的 Java 方法，旧安装包上会崩；HybridCLR 的热更代码也不能有 extern。测试代码也不例外。
    /// 11. **输入只通过 GameInput**：Assets/Scripts/Game/Input/ 以外不读旧输入（UnityEngine.Input 的成员：Input.GetKey、Input.mousePosition、
    ///    Input.touches……；写全名 UnityEngine.Input. 的一律算），不读 Input System 设备的 .current（Keyboard / Mouse / Gamepad / Joystick / Touchscreen /
    ///    Pointer / Pen / 传感器）和 EnhancedTouch 的 activeTouches。旧输入在只用新输入时一调就抛异常；.current 在安卓上不一定是按的那个设备
    ///    （有好几个"键盘"），也绕过了"挡住玩法输入"。开发者功能、测试也走 GameInput；测试里模拟设备输入用自己加的设备（InputSystem.AddDevice），不碰 .current。
    ///    编辑器代码不管。没写全名的只认旧输入的成员名，所以自己的命名空间 JunoFramework.Game.Input（Input.GameInput 这种写法）不会被误拦。
    /// 12. **画质只通过 GameQuality**：切 Quality 等级（QualitySettings.SetQualityLevel / IncreaseLevel / DecreaseLevel）、
    ///    换渲染管线（QualitySettings.renderPipeline、GraphicsSettings.renderPipelineAsset / defaultRenderPipeline 的赋值）、写 renderScale
    ///    只能出现在 Assets/Scripts/Game/Quality/ 下（测试代码也不例外；测试里要模拟"绕过入口切档"时用反射）。绕过去切档，GameQuality 记的档位、
    ///    玩家存档、GameTime 的垂直同步都会对不上；直接写 renderScale 会连界面一起降、或者被 GameQuality 每帧盖掉。编辑器代码不管。
    ///   URP 渲染调试界面的开关（DebugManager 的 enableRuntimeUI、displayRuntimeUI 的赋值）也只在这里写（RenderingDebugger）：
    ///    绕过去打开会把三指双击这些快捷方式一起打开，切场景、打开开发者面板时也不会关。
    /// 13. **界面类用 Lifetime，不用 destroyCancellationToken**：声明了 UiPanel 子类的文件里不写 destroyCancellationToken（UiPanel.cs 自己除外）。
    ///    destroyCancellationToken 到帧末才取消，界面关了以后的半帧里绑定还会刷新、逻辑类还会发请求（审查 C1）；UiPanel.Lifetime 在关闭的那一刻取消。
    ///    测试代码也不例外，编辑器代码不管。查不到的：逻辑类拿到的令牌、界面预制体里的子组件（判断不了在不在界面里，子组件用 UiPanel.LifetimeOf）。
    /// "业务代码"（第 2–5、7 条）= Assets/Scripts 下除了开发者功能（Dev/）、测试（Tests/）、编辑器工具（Editor/ 目录）、日志入口（Core/Diagnostics/）、
    /// protoc 生成的协议代码（Shared/Protocol/Generated/）以外的代码。
    /// </summary>
    public static class CodeRules
    {
        public const string ScriptsRoot = "Assets/Scripts";
        public const string GameTimePath = "Assets/Scripts/Game/Time/GameTime.cs";
        public const string GameScreenPath = "Assets/Scripts/Game/Screen/GameScreen.cs";
        public const string GameAudioFolder = "Assets/Scripts/Game/Audio/";
        public const string GameInputFolder = "Assets/Scripts/Game/Input/";
        public const string GameQualityFolder = "Assets/Scripts/Game/Quality/";
        public const string UiPanelPath = "Assets/Scripts/Game/UI/UiPanel.cs";

        /// <summary>不算业务代码的目录（第 2、3 条不管它们）。另外任何一层叫 Editor 的目录也不算。</summary>
        public static readonly string[] NonBusinessFolders =
        {
            "Assets/Scripts/Dev/",
            "Assets/Scripts/Tests/",
            "Assets/Scripts/Editor/",
            "Assets/Scripts/Core/Diagnostics/",
            // protoc 生成的协议代码：消息 DevCommand 的构造函数会被第 3 条当成"只为测试存在的方法"；
            // 它的规矩由协议规矩（ProtocolRules）管，服务器也用同一份，不能包编译开关。
            "Assets/Scripts/Shared/Protocol/Generated/",
        };

        /// <summary>编译开关：只认这一个条件（两边的顺序、空格不限）。</summary>
        public const string DevCondition = "UNITY_EDITOR || DEVELOPMENT_BUILD";

        static readonly Regex RuntimeInitAttribute = new Regex(@"\[\s*(UnityEngine\s*\.\s*)?RuntimeInitializeOnLoadMethod(Attribute)?\b");
        static readonly Regex GameInitUse = new Regex(@"\[\s*(\w+\s*\.\s*)*GameInit(Attribute)?\b");

        // 第 10 条：[DllImport]、extern 成员（关键字 extern 出现在代码里就算，不管和 static、unsafe 的先后，extern alias 除外）、安卓的 Java 调用。
        static readonly Regex NativeCall = new Regex(
            @"\[\s*(System\s*\.\s*Runtime\s*\.\s*InteropServices\s*\.\s*)?DllImport(Attribute)?\b" +
            @"|\bextern\b(?!\s+alias\b)" +
            @"|\bAndroidJava(Class|Object|Proxy)\b" +
            @"|\bAndroidJNI(Helper)?\s*\.");

        static readonly Regex TimeWrite = new Regex(
            @"\b(?<name>Time\s*\.\s*(timeScale|fixedDeltaTime|maximumDeltaTime|maximumParticleDeltaTime|captureDeltaTime|captureFramerate)" +
            @"|Application\s*\.\s*targetFrameRate|QualitySettings\s*\.\s*vSyncCount)\s*[-+*/]?=(?!=)");

        static readonly Regex ScreenWrite = new Regex(
            @"\bScreen\s*\.\s*(orientation|autorotateToPortrait|autorotateToPortraitUpsideDown|autorotateToLandscapeLeft|autorotateToLandscapeRight|fullScreen|fullScreenMode)\s*=(?!=)" +
            @"|\bScreen\s*\.\s*SetResolution\s*\(");

        static readonly Regex SafeAreaRead = new Regex(@"\bScreen\s*\.\s*safeArea\b");

        static readonly Regex AudioAccess = new Regex(
            @"\bAddComponent\s*<\s*(UnityEngine\s*\.\s*)?(AudioSource|AudioListener)\s*>" +
            @"|\btypeof\s*\(\s*(UnityEngine\s*\.\s*)?(AudioSource|AudioListener)\s*\)" +
            @"|\bAudioListener\s*\.\s*(volume|pause)\s*[-+*/]?=(?!=)" +
            @"|\bAudioSource\s*\.\s*PlayClipAtPoint\s*\(");

        // 第 11 条：旧输入（写全名的任何成员；没写全名的按旧输入的成员名认，前面紧跟着 . 的不算——那是别的命名空间里的 Input，
        // 比如 JunoFramework.Game.Input；using static / 别名引进来的旧输入）、Input System 设备的 .current（任何类型的，EventSystem、Camera、
        // IMGUI 的 Event 除外：DualShockGamepad、XInputController、传感器这些都算）和设备列表 .all、EnhancedTouch 的 activeTouches。
        static readonly Regex InputAccess = new Regex(
            @"\bUnityEngine\s*\.\s*Input\s*\.\s*\w" +
            @"|(?<!\.\s*)\bInput\s*\.\s*(GetKey|GetKeyDown|GetKeyUp|GetButton|GetButtonDown|GetButtonUp|GetAxis|GetAxisRaw|" +
            @"GetMouseButton|GetMouseButtonDown|GetMouseButtonUp|GetTouch|GetJoystickNames|GetAccelerationEvent|GetPenEvent|ResetInputAxes|" +
            @"mousePosition|mouseScrollDelta|mousePresent|touchCount|touches|touchSupported|touchPressureSupported|stylusTouchSupported|" +
            @"multiTouchEnabled|simulateMouseWithTouches|anyKey|anyKeyDown|inputString|acceleration|accelerationEvents|accelerationEventCount|" +
            @"gyro|compass|location|deviceOrientation|compositionString|compositionCursorPos|imeCompositionMode|imeIsSelected|" +
            @"backButtonLeavesApp|compensateSensors|penEventCount)\b" +
            @"|\busing\s+(static\s+)?(\w+\s*=\s*)?(global\s*::\s*)?UnityEngine\s*\.\s*Input\s*;" +
            @"|\b(?!(EventSystem|Camera|Event)\b)[A-Z]\w*\s*\.\s*(current|all)\b" +
            @"|\.\s*activeTouches\b");

        // 第 12 条：切 Quality 等级、换渲染管线、写 renderScale、写渲染调试界面的开关（任何对象上的；读取、比较不算）；using static / 别名引进来的 QualitySettings、GraphicsSettings。
        static readonly Regex QualityAccess = new Regex(
            @"\busing\s+(static\s+)?(\w+\s*=\s*)?(global\s*::\s*)?UnityEngine\s*\.\s*(Rendering\s*\.\s*)?(QualitySettings|GraphicsSettings)\s*;" +
            @"|\bQualitySettings\s*\.\s*(SetQualityLevel|IncreaseLevel|DecreaseLevel)\s*\(" +
            @"|\bQualitySettings\s*\.\s*renderPipeline\s*=(?!=)" +
            @"|\bGraphicsSettings\s*\.\s*(renderPipelineAsset|defaultRenderPipeline)\s*=(?!=)" +
            @"|\.\s*renderScale\s*[-+*/]?=(?!=)" +
            @"|\.\s*(enableRuntimeUI|displayRuntimeUI)\s*=(?!=)");

        // 第 13 条：声明了 UiPanel 子类（UiPanel 或 UiPanel<…>，可以写命名空间）的文件、里面的 destroyCancellationToken。
        static readonly Regex PanelClass = new Regex(@"\bclass\s+\w+(\s*<[^>{]*>)?\s*:\s*(\w+\s*\.\s*)*UiPanel\b");
        static readonly Regex DestroyToken = new Regex(@"\bdestroyCancellationToken\b");

        static readonly Regex NewTextKey =new Regex(@"\bnew\s+(\w+\s*\.\s*)*TextKey\s*\(|\bTextKey\s+\w+\s*=\s*new\s*\(");

        static readonly Regex TextKeyField = new Regex(@"\bstatic\s+readonly\s+(\w+\s*\.\s*)*TextKey\s+\w+\s*=");

        static readonly Regex LiteralKey = new Regex(@"\b(GetByKey|FormatByKey|SetByKey)\s*\(\s*\$?""""");

        static readonly Regex DirectLog = new Regex(
            @"\bDebug\s*\.\s*Log(Warning|Error|Exception|Assertion|Format|WarningFormat|ErrorFormat|AssertionFormat)?\s*\(");

        // 方法声明：可选的修饰符 + 返回类型 + 名字（Dev / Simulate 开头）+ ( 或 <。前面是 await、return 这类关键字的是调用，不算。
        static readonly Regex TestOnlyMethod = new Regex(
            @"^\s*(?:(?:public|internal|private|protected|static|async|override|virtual|sealed|new|extern|unsafe)\s+)*" +
            @"(?!(?:await|return|new|throw|yield|else|case|var|using|goto)\b)[\w<>\[\],.?]+\s+(?<name>(?:Dev|Simulate)[A-Z]\w*)\s*[(<]");

        static readonly Regex ColorLiteral = new Regex(
            @"\bColor\s*\.\s*(white|black|red|green|blue|yellow|cyan|magenta|gray|grey|clear)\b" +
            @"|\bnew\s+Color(32)?\s*\(\s*[-+]?[\d.]+f?\s*(,\s*[-+]?[\d.]+f?\s*){2,3}\)" +
            @"|\bColorUtility\s*\.\s*TryParseHtmlString\b");

        // Inspector 字段的默认值：[SerializeField] 字段或 public 字段（不含 static）声明时的初始值。修饰符可以带 private / protected / internal（本项目不写，拷走的项目可能写）。
        static readonly Regex SerializedColorField = new Regex(
            @"^\s*(?<attrs>(?:\[[^\]]*\]\s*)*)(?:(?:(?<pub>public)|private|protected|internal)\s+)*Color(?:32)?\s+\w+\s*=");

        internal static void CheckMenu()
        {
            if (Check(out string problem))
                Debug.Log("[CodeRules] 代码规矩检查通过：时间和帧率的参数只由 GameTime 写；业务代码的日志都走 GameLog；只为测试存在的方法都在编译开关里；业务代码里不写颜色；" +
                          "屏幕的方向、分辨率只由 GameScreen 写，业务代码不直接读安全区；声音组件和全局音量只由 GameAudio 用；文本 key 只写在 TextKey 静态字段里；" +
                          "热更代码用 [GameInit]、随包代码用 [RuntimeInitializeOnLoadMethod]；热更程序集的设置、引用和 Boot 场景的脚本都对，界面和玩法的程序集不引用协议，框架的程序集不引用游戏层，" +
                          "没有脚本落进 Assembly-CSharp；热更代码不直接调原生；输入只通过 GameInput 读；" +
                          "画质只通过 GameQuality 切；界面类用 Lifetime。");
            else Debug.LogError("[CodeRules] " + problem);
        }

        /// <summary>检查整个 Assets/Scripts。没问题返回 true；有问题时 problem 按规矩分段列出每一处（文件:行 和那一行）。</summary>
        public static bool Check(out string problem)
        {
            var timeWrites = new List<string>();
            var directLogs = new List<string>();
            var unguarded = new List<string>();
            var colors = new List<string>();
            var screen = new List<string>();
            var audio = new List<string>();
            var textKeys = new List<string>();
            var inits = new List<string>();
            var natives = new List<string>();
            var inputs = new List<string>();
            var qualities = new List<string>();
            var panels = new List<string>();
            var owners = AssemblyFolders();
            foreach (var file in Directory.GetFiles(ScriptsRoot, "*.cs", SearchOption.AllDirectories))
            {
                string path = file.Replace('\\', '/');
                string text = File.ReadAllText(path);
                if (path != GameTimePath) timeWrites.AddRange(FindTimeWrites(path, text));
                directLogs.AddRange(FindDirectLogs(path, text));
                unguarded.AddRange(FindUnguardedTestMethods(path, text));
                colors.AddRange(FindColorLiterals(path, text));
                screen.AddRange(FindScreenAccess(path, text));
                audio.AddRange(FindAudioAccess(path, text));
                textKeys.AddRange(FindTextKeyMisuse(path, text));
                bool hot = IsHotPath(path, owners);
                // 产品构建时，计划外的程序集不进包（例如离线包用 FrameworkOnly，JunoFramework.Tests.Gameplay 被
                // UNITY_EDITOR || JUNOFRAMEWORK_TEST_PROFILE_FULL 挡掉）。它们既不是热更代码也不是随包代码，[GameInit] 的归属检查不适用。
                if (IsActiveProductAssembly(OwnerAssembly(path, owners)))
                    inits.AddRange(FindInitMisuse(path, text, hot));
                natives.AddRange(FindNativeCalls(path, text, hot));
                inputs.AddRange(FindInputAccess(path, text));
                qualities.AddRange(FindQualityAccess(path, text));
                panels.AddRange(FindPanelDestroyToken(path, text));
            }
            var assemblies = CheckHotAssemblies();

            var sb = new StringBuilder();
            if (timeWrites.Count > 0)
                sb.Append("时间和帧率的参数只能通过 GameTime 设置（GameTime.Pause / RequestTimeScale / SetTargetFrameRate / RequestFrameRate），下面这些地方直接写了：\n- ")
                  .Append(string.Join("\n- ", timeWrites)).Append('\n');
            if (directLogs.Count > 0)
                sb.Append("业务代码打日志要用 GameLog（Info / Warn / Error / Exception，JunoFramework.Core.Diagnostics），下面这些地方直接写了 Debug.Log*：\n- ")
                  .Append(string.Join("\n- ", directLogs)).Append('\n');
            if (unguarded.Count > 0)
                sb.Append($"只为测试存在的方法（名字以 Dev / Simulate 开头）要声明在 #if {DevCondition} 里，下面这些没有：\n- ")
                  .Append(string.Join("\n- ", unguarded)).Append('\n');
            if (colors.Count > 0)
                sb.Append("业务代码里不写颜色（放进文字样式表、材质、预制体；Inspector 字段的默认值可以），下面这些地方写了颜色：\n- ")
                  .Append(string.Join("\n- ", colors)).Append('\n');
            if (screen.Count > 0)
                sb.Append("屏幕的方向、分辨率只能通过 GameScreen 设置（SetDisplay 等），业务代码读安全区用 GameScreen.SafeArea，下面这些地方直接用了 Screen：\n- ")
                  .Append(string.Join("\n- ", screen)).Append('\n');
            if (audio.Count > 0)
                sb.Append("声音只能通过 GameAudio 播放和设置（GameAudio.Play / PlayMusic / MusicVolume / SoundVolume，声音名字在音效表里），下面这些地方直接用了声音组件或全局音量：\n- ")
                  .Append(string.Join("\n- ", audio)).Append('\n');
            if (textKeys.Count > 0)
                sb.Append("文本 key 只能写在 static readonly TextKey 字段里（GameText.Get(那个字段)），GetByKey / FormatByKey / SetByKey 只给表格、服务器来的 key 用，下面这些地方直接写了 key：\n- ")
                  .Append(string.Join("\n- ", textKeys)).Append('\n');
            if (inits.Count > 0)
                sb.Append("热更代码的启动初始化用 [GameInit]（JunoFramework.Game.HotUpdate，加载完热更代码时调），不用 [RuntimeInitializeOnLoadMethod]（真机上 Unity 不会调从资源里加载的程序集里的它）；" +
                          "随包代码照旧用 [RuntimeInitializeOnLoadMethod]、不用 [GameInit]，下面这些地方用错了：\n- ")
                  .Append(string.Join("\n- ", inits)).Append('\n');
            if (assemblies.Count > 0)
                sb.Append("程序集的设置或分层不对（热更名单 AssetConventions.HotAssemblies、asmdef 的引用，docs/modules/modularity-and-build.md）：\n- ").Append(string.Join("\n- ", assemblies)).Append('\n');
            if (natives.Count > 0)
                sb.Append("热更代码不直接调原生（[DllImport] / extern、AndroidJavaClass / AndroidJavaObject / AndroidJavaProxy / AndroidJNI）：原生调用放随包代码（Game/Native/），" +
                          "热更代码经 NativeSdk 的接口用（原生这一侧改了要发新安装包，热更代码直接调新的原生方法时旧安装包上会崩），下面这些地方直接调了：\n- ")
                  .Append(string.Join("\n- ", natives)).Append('\n');
            if (inputs.Count > 0)
                sb.Append("输入只能通过 GameInput 读（玩法动作 Move / JumpPressed / WasPressed(名字)……，返回键 BackPressed，指针 TryGetPointerDown，开发者按键 KeyPressed），" +
                          "不直接读旧输入（UnityEngine.Input，含 using static / 别名）和 Input System 设备的 .current / .all / activeTouches，下面这些地方直接读了：\n- ")
                  .Append(string.Join("\n- ", inputs)).Append('\n');
            if (qualities.Count > 0)
                sb.Append("画质只能通过 GameQuality 切（SetTier / UseDefaultTier，开发者面板和测试用 DevSetTier / DevSetRenderScale），不直接切 Quality 等级、换渲染管线、写 renderScale" +
                          "（GameQuality 记的档位、玩家存档、垂直同步会对不上，渲染比例会连界面一起降）；URP 渲染调试界面的开关只经 RenderingDebugger 开关" +
                          "（DevOpen / DevClose，直接写 enableRuntimeUI、displayRuntimeUI 会把它的快捷方式一起打开），下面这些地方直接改了：\n- ")
                  .Append(string.Join("\n- ", qualities)).Append('\n');
            if (panels.Count > 0)
                sb.Append("界面类（UiPanel 的子类）的绑定、订阅、异步等待用 Lifetime（关闭的那一刻取消），不用 destroyCancellationToken（帧末才取消，关了以后的半帧里还会刷新、发请求；" +
                          "docs/modules/ui-system.md），下面这些地方用了：\n- ")
                  .Append(string.Join("\n- ", panels)).Append('\n');
            problem = sb.Length == 0 ? null : sb.ToString().TrimEnd('\n');
            return problem == null;
        }

        // ---- 第 13 条----

        /// <summary>
        /// 声明了 UiPanel 子类的文件里用 destroyCancellationToken 的地方（第 13 条）。UiPanel.cs 自己（LifetimeOf 给不在界面里的组件兜底）、编辑器代码不管。
        /// 注释和字符串里的不算。
        /// </summary>
        public static IEnumerable<string> FindPanelDestroyToken(string path, string text)
        {
            path = path.Replace('\\', '/');
            if (path == UiPanelPath || path.Contains("/Editor/")) return new string[0];
            if (!PanelClass.IsMatch(StripCommentsAndStrings(text))) return new string[0];
            return FindLines(path, text, line => DestroyToken.IsMatch(line));
        }

        // ---- 第 12 条----

        /// <summary>
        /// Game/Quality/ 以外切 Quality 等级、换渲染管线、写 renderScale、写渲染调试界面开关的地方（第 12 条）。编辑器代码不管。注释和字符串的字面内容里的不算，
        /// 插值字符串 {} 里的代码算。
        /// </summary>
        public static IEnumerable<string> FindQualityAccess(string path, string text)
        {
            path = path.Replace('\\', '/');
            if (path.StartsWith(GameQualityFolder) || path.Contains("/Editor/")) return new string[0];
            return FindLines(path, text, line => QualityAccess.IsMatch(line), true);
        }

        // ---- 第 11 条----

        /// <summary>
        /// Game/Input/ 以外直接读旧输入、设备的 .current / .all、activeTouches 的地方（第 11 条）。编辑器代码不管。注释和字符串的字面内容里的不算，
        /// 插值字符串 {} 里的代码算（$"{Input.mousePosition}" 只用新输入时一执行就抛异常）。
        /// </summary>
        public static IEnumerable<string> FindInputAccess(string path, string text)
        {
            path = path.Replace('\\', '/');
            if (path.StartsWith(GameInputFolder) || path.Contains("/Editor/")) return new string[0];
            return FindLines(path, text, line => InputAccess.IsMatch(line), true);
        }

        // ---- 第 10 条----

        /// <summary>热更代码里直接调原生的地方（第 10 条）。随包代码、编辑器代码不管。注释和字符串里的不算。</summary>
        public static IEnumerable<string> FindNativeCalls(string path, string text, bool hot)
        {
            if (!hot || path.Replace('\\', '/').Contains("/Editor/")) return new string[0];
            return FindLines(path, text, line => NativeCall.IsMatch(line));
        }

        // ---- 第 8、9 条----

        /// <summary>热更代码里的 [RuntimeInitializeOnLoadMethod]、随包代码里的 [GameInit]（第 8 条）。编辑器代码不管。</summary>
        public static IEnumerable<string> FindInitMisuse(string path, string text, bool hot)
        {
            if (path.Replace('\\', '/').Contains("/Editor/")) return new string[0];
            return FindLines(path, text, line => hot ? RuntimeInitAttribute.IsMatch(line) : GameInitUse.IsMatch(line));
        }

        /// <summary>Assets/Scripts 下每个有 asmdef / asmref 的文件夹属于哪个程序集（文件夹路径以 / 结尾）。</summary>
        public static Dictionary<string, string> AssemblyFolders()
        {
            var result = new Dictionary<string, string>();
            var guids = AssemblyGuids();
            foreach (var file in Directory.GetFiles(ScriptsRoot, "*.asm*", SearchOption.AllDirectories))
            {
                string path = file.Replace('\\', '/');
                if (!path.EndsWith(".asmdef") && !path.EndsWith(".asmref")) continue;
                string json = File.ReadAllText(path);
                // asmref 在 Inspector 里新建时默认勾着 Use GUID（"GUID:…"），换回程序集名（复审）
                string name = path.EndsWith(".asmdef") ? JsonUtility.FromJson<AsmdefJson>(json).name : ResolveReference(JsonUtility.FromJson<AsmrefJson>(json).reference ?? "", guids);
                if (!string.IsNullOrEmpty(name)) result[Path.GetDirectoryName(path).Replace('\\', '/') + "/"] = name;
            }
            return result;
        }

        /// <summary>这个文件属于的程序集（离它最近的、有 asmdef / asmref 的上层文件夹）；没有归属时返回 null。</summary>
        public static string OwnerAssembly(string path, Dictionary<string, string> owners)
        {
            path = path.Replace('\\', '/');
            string best = null;
            foreach (var folder in owners.Keys)
                if (path.StartsWith(folder) && (best == null || folder.Length > best.Length)) best = folder;
            return best != null ? owners[best] : null;
        }

        /// <summary>这个文件属于的程序集是不是热更程序集。</summary>
        public static bool IsHotPath(string path, Dictionary<string, string> owners)
        {
            string owner = OwnerAssembly(path, owners);
            return owner != null && AssetConventions.IsHotAssembly(owner);
        }

        /// <summary>
        /// 程序集在这次产品构建的包内吗：计划里的随包/可选程序集，或热更名单里的程序集。没有产品构建作用域时一律算在（旧入口、编辑器检查照旧查全项目）。
        /// 2026-11-08 最终配置重跑发现：离线包排除 game-tests 后，只给 Full 测试档编译的 JunoFramework.Tests.Gameplay 既不在热更名单、也不在随包名单，
        /// 旧检查却按"随包程序集"拦它的 [GameInit] 和 asmdef 引用。按计划判断后，计划外的程序集不参与这两项归属检查。
        /// </summary>
        static bool IsActiveProductAssembly(string assembly)
        {
            BuildPlanScope scope = BuildPlanScope.Current;
            if (scope?.Plan?.Assemblies == null || string.IsNullOrEmpty(assembly)) return true;
            List<string> compile = scope.Plan.Assemblies.Compile;
            List<string> optional = scope.Plan.Assemblies.Optional;
            return (compile != null && compile.Contains(assembly))
                || (optional != null && optional.Contains(assembly))
                || AssetConventions.IsHotAssembly(assembly);
        }

        [System.Serializable]
        class AsmdefJson
        {
            public string name;
            public string[] references;
            public string[] includePlatforms;
            public string[] excludePlatforms;
            public string[] defineConstraints;
            public bool autoReferenced = true;
            public bool overrideReferences;
            public string[] precompiledReferences;
        }

        [System.Serializable]
        class AsmrefJson
        {
            public string reference;
        }

        /// <summary>Assets/Scripts 下的一个 asmdef（第 9 条用到的字段；References 里写成 GUID 的已经换回程序集名）。正反例可以拿项目的列表改一份再查。</summary>
        public sealed class AsmdefInfo
        {
            public string Path; // Assets/Scripts/…/X.asmdef
            public string Name;
            public string[] References = new string[0];
            public string[] IncludePlatforms = new string[0];
            public string[] ExcludePlatforms = new string[0];
            public string[] DefineConstraints = new string[0];
            public bool AutoReferenced = true;
            public bool OverrideReferences;
            public string[] PrecompiledReferences = new string[0];

            /// <summary>asmdef 所在的文件夹（以 / 结尾）。</summary>
            public string Folder => Path.Substring(0, Path.LastIndexOf('/') + 1);

            /// <summary>只在 Editor 编译（includePlatforms 只有 Editor）。</summary>
            public bool IsEditorOnly => IncludePlatforms.Length == 1 && IncludePlatforms[0] == "Editor";

            public AsmdefInfo Clone() => (AsmdefInfo)MemberwiseClone();
        }

        /// <summary>Assets/Scripts 下的一个 asmref（Reference 写成 GUID 的已经换回程序集名）。</summary>
        public sealed class AsmrefInfo
        {
            public string Path;
            public string Reference;

            public string Folder => Path.Substring(0, Path.LastIndexOf('/') + 1);
        }

        /// <summary>读 Assets/Scripts 下所有的 asmdef（按路径排序）。</summary>
        public static List<AsmdefInfo> ReadAsmdefs(Dictionary<string, string> guids = null)
        {
            guids ??= AssemblyGuids();
            var result = new List<AsmdefInfo>();
            foreach (var file in Directory.GetFiles(ScriptsRoot, "*.asmdef", SearchOption.AllDirectories))
            {
                string path = file.Replace('\\', '/');
                var data = JsonUtility.FromJson<AsmdefJson>(File.ReadAllText(path));
                if (string.IsNullOrEmpty(data.name)) continue;
                result.Add(new AsmdefInfo
                {
                    Path = path,
                    Name = data.name,
                    References = (data.references ?? new string[0]).Select(r => ResolveReference(r, guids)).ToArray(),
                    IncludePlatforms = data.includePlatforms ?? new string[0],
                    ExcludePlatforms = data.excludePlatforms ?? new string[0],
                    DefineConstraints = data.defineConstraints ?? new string[0],
                    AutoReferenced = data.autoReferenced,
                    OverrideReferences = data.overrideReferences,
                    PrecompiledReferences = data.precompiledReferences ?? new string[0],
                });
            }
            result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return result;
        }

        /// <summary>读 Assets/Scripts 下所有的 asmref（按路径排序）。</summary>
        public static List<AsmrefInfo> ReadAsmrefs(Dictionary<string, string> guids = null)
        {
            guids ??= AssemblyGuids();
            var result = new List<AsmrefInfo>();
            foreach (var file in Directory.GetFiles(ScriptsRoot, "*.asmref", SearchOption.AllDirectories))
            {
                string path = file.Replace('\\', '/');
                string reference = JsonUtility.FromJson<AsmrefJson>(File.ReadAllText(path)).reference;
                if (!string.IsNullOrEmpty(reference)) result.Add(new AsmrefInfo { Path = path, Reference = ResolveReference(reference, guids) });
            }
            result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return result;
        }

        /// <summary>
        /// 碰不到协议的程序集（A-4 迁到 BuildPlan）：界面和玩法只认事件和可观察的数据，不碰协议类型，由编译保证——asmdef 里不能引用
        /// JunoFramework.Protocol，也不能（勾了 Override References 后）引用 Google.Protobuf.dll，DLL 也不能开着 Auto Reference。第 9 条查：
        /// 编译报"缺引用"时 IDE 的快速修复正好是"给 asmdef 加上引用"，一点就把分层破坏了。
        /// 值来自 ProjectSettings/JunoFrameworkModules.json 的 codeRules.protocolFreeAssemblies（A-4；框架默认空）。
        /// </summary>
        public static string[] ProtocolFreeAssemblies
        {
            get
            {
                BuildPlanCodeRules rules = AssetConventions.ActivePlan?.CodeRules;
                return rules != null && rules.ProtocolFreeAssemblies != null
                    ? rules.ProtocolFreeAssemblies.ToArray()
                    : new string[0];
            }
        }

        public const string ProtocolAssembly = "JunoFramework.Protocol";
        public const string ProtobufDll = "Google.Protobuf.dll";

        /// <summary>
        /// 第 9 条的一部分：这个程序集在 ProtocolFreeAssemblies 里却引用了协议时返回问题，否则 null（references 已经换成程序集名）。
        /// protocolFree：查哪份名单（null = ProtocolFreeAssemblies；正反例传自己的，拷走框架、名单留空的项目里照样测得到）。
        /// </summary>
        public static string CheckProtocolFree(string name, IEnumerable<string> references, bool overrideReferences, IEnumerable<string> precompiledReferences,
            IReadOnlyCollection<string> protocolFree = null)
        {
            if (!(protocolFree ?? ProtocolFreeAssemblies).Contains(name)) return null;
            bool protocol = references != null && references.Contains(ProtocolAssembly);
            bool protobuf = overrideReferences && precompiledReferences != null && precompiledReferences.Contains(ProtobufDll);
            if (!protocol && !protobuf) return null;
            return $"{name} 引用了{(protocol ? " " + ProtocolAssembly : "")}{(protocol && protobuf ? " 和" : "")}{(protobuf ? " " + ProtobufDll : "")}：" +
                   "界面和玩法不碰协议类型（只认事件和可观察的数据），要用服务器的数据就在游戏层的服务程序集里转成自己的类型";
        }

        /// <summary>
        /// 第 9 条的一部分：按 Unity 实际编译的引用（compiledReferences，DLL 的路径）查 ProtocolFreeAssemblies 里的程序集碰不碰得到
        /// Google.Protobuf.dll。asmdef 里没写（listedInAsmdef 为 false）却碰得到，就是 DLL 开着 Auto Reference。asmdef 里写了的由 CheckProtocolFree 报，这里不重复。
        /// protocolFree：同 CheckProtocolFree。
        /// </summary>
        public static string CheckProtobufAutoReference(string name, bool listedInAsmdef, IEnumerable<string> compiledReferences, IReadOnlyCollection<string> protocolFree = null)
        {
            if (!(protocolFree ?? ProtocolFreeAssemblies).Contains(name) || listedInAsmdef || compiledReferences == null) return null;
            if (!compiledReferences.Any(p => p != null && p.Replace('\\', '/').Split('/').Last() == ProtobufDll)) return null;
            return $"{name} 编译时能用到 {ProtobufDll}，asmdef 里却没写：这个 DLL 开着 Auto Reference（在它的 Inspector 里取消 Auto Reference），" +
                   "不然界面和玩法的程序集都自动引用它";
        }

        /// <summary>
        /// 游戏层的程序集在这个文件夹下（asmdef 放在它下面的都算，新加的游戏程序集自动认对；其余 Assets/Scripts 下的是框架，别的项目拷走框架时拷 Gameplay/ 以外的）。
        /// 第 9 条查框架的程序集不引用游戏层：去掉的两处（JunoFramework.Editor、JunoFramework.Dev.Hot → JunoFramework.Gameplay）编译都能过、
        /// 各放了好几天才被查出来——编译报"缺引用"时 IDE 的快速修复就是往 asmdef 里加引用。框架要用游戏的东西就留登记的口子、由游戏层登记（docs/modules/modularity-and-build.md）。
        /// 值来自 ProjectSettings/JunoFrameworkModules.json 的 codeRules.gameLayerFolder（A-4；框架默认空，空表示不按文件夹认游戏层）。
        /// </summary>
        public static string GameLayerFolder
        {
            get
            {
                BuildPlanCodeRules rules = AssetConventions.ActivePlan?.CodeRules;
                return rules != null && !string.IsNullOrWhiteSpace(rules.GameLayerFolder) ? rules.GameLayerFolder : "";
            }
        }

        /// <summary>
        /// 不在 Gameplay/ 下、但算游戏层的程序集：3a-0 拆出的 <c>JunoFramework.Tests.Gameplay</c>（引用 Gameplay/Main 的冒烟测试）。
        /// 框架测试 <c>JunoFramework.Tests.Framework</c> 在 Tests/ 根，不进这个名单；文件夹属于哪一层按离它最近的上层 asmdef 认（IsGameLayerFolder）。
        /// 值来自 ProjectSettings/JunoFrameworkModules.json 的 codeRules.gameLayerUntilSplit（A-4；框架默认空）。
        /// </summary>
        public static string[] GameLayerUntilSplit
        {
            get
            {
                BuildPlanCodeRules rules = AssetConventions.ActivePlan?.CodeRules;
                return rules != null && rules.GameLayerUntilSplit != null
                    ? rules.GameLayerUntilSplit.ToArray()
                    : new string[0];
            }
        }

        /// <summary>
        /// 游戏层的程序集名：asmdef 在 Gameplay/ 下的，加上 GameLayerUntilSplit（第 9 条和正反例都用它）。
        /// gameLayerUntilSplit / gameLayerFolder：查哪份值（null = 计划的 codeRules；正反例传自己的，拷走框架、JSON 留空的项目里照样测得到）。
        /// </summary>
        public static HashSet<string> GameLayerAssemblies(IEnumerable<AsmdefInfo> asmdefs,
            IEnumerable<string> gameLayerUntilSplit = null, string gameLayerFolder = null)
        {
            string folder = gameLayerFolder ?? GameLayerFolder;
            var result = new HashSet<string>(gameLayerUntilSplit ?? GameLayerUntilSplit);
            if (string.IsNullOrEmpty(folder)) return result;
            foreach (var asmdef in asmdefs)
                if (asmdef.Path.StartsWith(folder, System.StringComparison.Ordinal)) result.Add(asmdef.Name);
            return result;
        }

        /// <summary>
        /// 这个文件夹（以 / 结尾）里的代码属于游戏层吗：离它最近的上层 asmdef（含它自己）是游戏层的就是；上面没有 asmdef 时看在不在 Gameplay/ 下。
        /// gameLayerFolder：同 GameLayerAssemblies（空表示不按文件夹认游戏层）。
        /// </summary>
        public static bool IsGameLayerFolder(string folder, IEnumerable<AsmdefInfo> asmdefs, ICollection<string> gameLayer,
            string gameLayerFolder = null)
        {
            string root = gameLayerFolder ?? GameLayerFolder;
            AsmdefInfo nearest = null;
            foreach (var asmdef in asmdefs)
                if (folder.StartsWith(asmdef.Folder, System.StringComparison.Ordinal) && (nearest == null || asmdef.Folder.Length > nearest.Folder.Length)) nearest = asmdef;
            return nearest != null ? gameLayer.Contains(nearest.Name)
                : !string.IsNullOrEmpty(root) && folder.StartsWith(root, System.StringComparison.Ordinal);
        }

        /// <summary>第 9 条的一部分：框架的程序集引用了游戏层的程序集时返回问题，否则 null（references 已经换成程序集名；游戏层自己引用什么不管）。</summary>
        public static string CheckFrameworkLayering(string name, IEnumerable<string> references, ICollection<string> gameLayer)
        {
            if (gameLayer.Contains(name) || references == null) return null;
            var bad = references.Where(gameLayer.Contains).Distinct().OrderBy(r => r, System.StringComparer.Ordinal).ToList();
            if (bad.Count == 0) return null;
            return $"框架的程序集 {name} 引用了游戏层的 {string.Join("、", bad)}：别的项目只拷走框架时它编译不过。框架要用游戏的东西就留登记的口子" +
                   "（事件、可观察的数据、登记的委托、特性），由游戏层在 [GameInit] 里登记（docs/modules/modularity-and-build.md），不要往 asmdef 里加引用";
        }

        /// <summary>
        /// 第 9 条的一部分：asmref 不跨层——游戏层的文件夹里的 asmref 把代码并进了不是游戏层的程序集（游戏的代码编进了框架），
        /// 或者框架的文件夹里的 asmref 并进了游戏层的程序集（拷走框架后它指向的程序集不存在），返回问题；否则 null。
        /// </summary>
        public static string CheckAsmrefLayer(AsmrefInfo asmref, IEnumerable<AsmdefInfo> asmdefs, ICollection<string> gameLayer)
        {
            bool folderIsGame = IsGameLayerFolder(asmref.Folder, asmdefs, gameLayer);
            bool targetIsGame = gameLayer.Contains(asmref.Reference);
            if (folderIsGame == targetIsGame) return null;
            return folderIsGame
                ? $"{asmref.Path} 在游戏层的文件夹里，却把代码并进了不是游戏层的 {asmref.Reference}：游戏的代码编进了框架，拷走框架时带不走（改成指向游戏层的程序集）"
                : $"{asmref.Path} 在框架的文件夹里，却把代码并进了游戏层的 {asmref.Reference}：拷走框架后它指向的程序集不存在（挪进 Gameplay/，或者改成指向框架的程序集）";
        }

        /// <summary>
        /// 只给开发包的代码放的文件夹（和"不算业务代码的目录"一致）：这里的 asmdef 不是只在 Editor 编译的就必须带编译开关 DevCondition，
        /// asmref 只能把代码并进只给开发包或只在 Editor 编译的程序集。原来由"正式包的脚本里没有 JunoFramework.Dev.dll"兜着，改成按编译开关认以后，
        /// 开关被误删、拼错就没有检查拦了，所以按位置要求。
        /// </summary>
        public static readonly string[] DevOnlyFolders = { "Assets/Scripts/Dev/", "Assets/Scripts/Tests/" };

        static bool IsInDevOnlyFolder(string path) => System.Array.Exists(DevOnlyFolders, folder => path.StartsWith(folder, System.StringComparison.Ordinal));

        /// <summary>第 9 条的一部分：Dev/、Tests/ 下的 asmdef 不是只在 Editor 编译的却没带编译开关时返回问题，否则 null。</summary>
        public static string CheckDevOnlyAsmdef(AsmdefInfo asmdef)
        {
            if (!IsInDevOnlyFolder(asmdef.Path) || asmdef.IsEditorOnly || HasDevCondition(asmdef.DefineConstraints)) return null;
            return $"{asmdef.Name}（{asmdef.Path}）在只给开发包的文件夹里，asmdef 要带编译开关 {DevCondition}（Define Constraints）：不带的话开发者功能、测试会进正式包";
        }

        /// <summary>第 9 条的一部分：Dev/、Tests/ 下的 asmref 把代码并进了既不是只给开发包、也不是只在 Editor 编译的程序集时返回问题，否则 null。</summary>
        public static string CheckDevOnlyAsmref(AsmrefInfo asmref, IEnumerable<AsmdefInfo> asmdefs)
        {
            if (!IsInDevOnlyFolder(asmref.Path)) return null;
            var target = asmdefs.FirstOrDefault(a => a.Name == asmref.Reference);
            if (target != null && (target.IsEditorOnly || HasDevCondition(target.DefineConstraints))) return null;
            return $"{asmref.Path} 在只给开发包的文件夹里，却把代码并进了 {asmref.Reference}（不是只给开发包、也不是只在 Editor 编译的）：这些代码会进正式包";
        }

        /// <summary>Unity 给没有程序集定义的脚本用的默认程序集（Assets 下没被 asmdef / asmref 管到的 .cs 落进这里）。</summary>
        public static readonly string[] PredefinedAssemblies = { "Assembly-CSharp", "Assembly-CSharp-firstpass", "Assembly-CSharp-Editor", "Assembly-CSharp-Editor-firstpass" };

        /// <summary>
        /// 第 9 条的一部分：默认程序集里有脚本时每个程序集返回一条问题（最多列 5 个文件）。所有代码都放 Assets/Scripts 下的程序集里；
        /// 工具生成的 .cs 改输出到 Assets 外面（S-A2：HybridCLR 试用时留下的 AOTGenericReferences.cs 让这台机器出的包多一个 Assembly-CSharp.dll，
        /// 新克隆的机器出包对不上）。
        /// </summary>
        public static List<string> CheckPredefinedAssemblies(IEnumerable<(string Name, string[] SourceFiles)> assemblies)
        {
            var problems = new List<string>();
            foreach (var (name, files) in assemblies)
            {
                if (System.Array.IndexOf(PredefinedAssemblies, name) < 0 || files == null || files.Length == 0) continue;
                var shown = files.OrderBy(f => f, System.StringComparer.Ordinal).Take(5);
                problems.Add($"{files.Length} 个脚本落进了 Unity 默认的 {name}（{string.Join("、", shown)}{(files.Length > 5 ? "……" : "")}）：" +
                             "自己的代码放 Assets/Scripts 下的程序集里；第三方的代码放 Assets/ThirdParty/<名字>/、没带 asmdef 就补一个（docs/license.md 第 2 节）；" +
                             "工具生成的脚本改输出到 Assets 外面；不用的请在 Unity 里删掉");
            }
            return problems;
        }

        /// <summary>
        /// asmdef 是不是只给开发包的（带编译开关 DevCondition——两边的顺序、空格不限——又不是只在 Editor 编译的），开发包里是不是一定有它
        /// （没有平台限制、编译开关只有这一条；有平台限制或别的开关的，出某个平台的开发包时可能本来就没有它）。
        /// </summary>
        public static (bool DevOnly, bool AlwaysInDevelopment) DevOnlyKind(string[] includePlatforms, string[] excludePlatforms, string[] defineConstraints)
        {
            includePlatforms ??= new string[0];
            excludePlatforms ??= new string[0];
            defineConstraints ??= new string[0];
            bool editorOnly = includePlatforms.Length == 1 && includePlatforms[0] == "Editor";
            bool devOnly = !editorOnly && HasDevCondition(defineConstraints);
            bool always = devOnly && includePlatforms.Length == 0 && excludePlatforms.Length == 0 && defineConstraints.Length == 1;
            return (devOnly, always);
        }

        /// <summary>
        /// 只给开发包的程序集（DevOnlyKind；现在是 JunoFramework.Dev、JunoFramework.Dev.Hot、JunoFramework.Tests.Framework、JunoFramework.Tests.Gameplay），按名字排序。出正式包前按它查"正式包的脚本里没有、
        /// 开发包的有"（PlayerBuild；原来写死 JunoFramework.Tests、JunoFramework.Dev，拷走框架不带测试程序集时永远过不了）。
        /// 按开关认的名单靠 Dev/、Tests/ 下必须带开关（CheckDevOnlyAsmdef）兜着：开关丢了出包前就拦，不会悄悄从名单里掉出去。
        /// </summary>
        public static List<(string Name, bool AlwaysInDevelopment)> DevOnlyAssemblies() => DevOnlyAssemblies(ReadAsmdefs());

        public static List<(string Name, bool AlwaysInDevelopment)> DevOnlyAssemblies(IEnumerable<AsmdefInfo> asmdefs) =>
            asmdefs.Select(a => (a.Name, Kind: DevOnlyKind(a.IncludePlatforms, a.ExcludePlatforms, a.DefineConstraints)))
                .Where(x => x.Kind.DevOnly)
                .Select(x => (x.Name, x.Kind.AlwaysInDevelopment))
                .OrderBy(x => x.Name, System.StringComparer.Ordinal)
                .ToList();

        /// <summary>asmdef 的编译开关里有没有 DevCondition（两边的顺序、空格不限，和查 #if 的同一个判断）。</summary>
        public static bool HasDevCondition(string[] defineConstraints) => defineConstraints != null && System.Array.Exists(defineConstraints, IsDevCondition);

        /// <summary>
        /// 界面文字规矩收集代码里的文本 key 时查的程序集：Assets/Scripts 下的 asmdef，只在 Editor 编译的、Tests/ 下的除外。
        /// 不按名字前缀、不写死名字：项目改名、测试程序集拆开以后照样对。
        /// </summary>
        public static HashSet<string> TextKeyAssemblies() =>
            new HashSet<string>(ReadAsmdefs().Where(a => !a.IsEditorOnly && !a.Path.StartsWith("Assets/Scripts/Tests/", System.StringComparison.Ordinal)).Select(a => a.Name));

        /// <summary>
        /// 第 9 条里只看 asmdef / asmref 的那几项（纯函数：正反例拿项目的列表改一份再查）：名单里碰不到协议的程序集都在、不引用协议；框架不引用游戏层；
        /// Dev/、Tests/ 下的 asmdef 带编译开关、asmref 只并进只给开发包或只在 Editor 编译的程序集；asmref 不跨层。protocolFree：同 CheckProtocolFree。
        /// </summary>
        public static List<string> CheckAssemblyLayout(IReadOnlyList<AsmdefInfo> asmdefs, IReadOnlyList<AsmrefInfo> asmrefs, IReadOnlyCollection<string> protocolFree = null)
        {
            var problems = new List<string>();
            var gameLayer = GameLayerAssemblies(asmdefs);
            var names = new HashSet<string>(asmdefs.Select(a => a.Name));
            foreach (string name in protocolFree ?? ProtocolFreeAssemblies)
                if (!names.Contains(name))
                    problems.Add($"碰不到协议的程序集名单（CodeRules.ProtocolFreeAssemblies）里的 {name} 在 Assets/Scripts 下没有 asmdef：改名、拷走框架后要改这份名单" +
                                 "（换成新项目的界面和玩法程序集，还没有就留空；docs/modules/modularity-and-build.md 的「模块与产品」）");
            foreach (var asmdef in asmdefs)
            {
                string protocol = CheckProtocolFree(asmdef.Name, asmdef.References, asmdef.OverrideReferences, asmdef.PrecompiledReferences, protocolFree);
                if (protocol != null) problems.Add(protocol);
                string framework = CheckFrameworkLayering(asmdef.Name, asmdef.References, gameLayer);
                if (framework != null) problems.Add(framework);
                string dev = CheckDevOnlyAsmdef(asmdef);
                if (dev != null) problems.Add(dev);
            }
            foreach (var asmref in asmrefs)
            {
                string dev = CheckDevOnlyAsmref(asmref, asmdefs);
                if (dev != null) problems.Add(dev);
                string layer = CheckAsmrefLayer(asmref, asmdefs, gameLayer);
                if (layer != null) problems.Add(layer);
            }
            return problems;
        }

        /// <summary>
        /// 第 9 条：热更名单和 asmdef 一致、随包程序集不引用热更程序集、Boot 场景用的脚本都随包、界面和玩法的程序集不引用协议（asmdef 和实际编译的引用）、
        /// 框架不引用游戏层、asmref 不跨层、开发者和测试的程序集带编译开关、没有脚本落进 Assembly-CSharp。
        /// hotAssemblies：查哪份热更名单（null = AssetConventions.HotAssemblies，即当前 BuildPlan；正反例可传自己的）。
        /// </summary>
        public static List<string> CheckHotAssemblies(
            IReadOnlyList<(string Name, bool DevOnly)> hotAssemblies = null)
        {
            var problems = new List<string>();
            var guids = AssemblyGuids();
            var asmdefs = ReadAsmdefs(guids);
            var asmrefs = ReadAsmrefs(guids);
            var byName = new Dictionary<string, AsmdefInfo>();
            foreach (var asmdef in asmdefs) byName[asmdef.Name] = asmdef;
            IReadOnlyList<(string Name, bool DevOnly)> hot = hotAssemblies ?? AssetConventions.HotAssemblies;
            for (int i = 0; i < hot.Count; i++)
            {
                var (name, devOnly) = hot[i];
                if (!byName.TryGetValue(name, out var asm))
                {
                    problems.Add($"热更程序集 {name} 在 Assets/Scripts 下没有 asmdef");
                    continue;
                }
                if (asm.AutoReferenced) problems.Add($"热更程序集 {name} 要关掉自动引用（autoReferenced），否则随包的 Assembly-CSharp 会引用它");
                bool guarded = HasDevCondition(asm.DefineConstraints);
                if (devOnly && !guarded) problems.Add($"热更程序集 {name} 只给开发包，asmdef 要带编译开关 {DevCondition}");
                if (!devOnly && guarded) problems.Add($"热更程序集 {name} 带了编译开关 {DevCondition}，正式包里就没有它；只给开发包的话在 ProjectSettings/JunoFrameworkModules.json 的 hotOrder 里标 devOnly");
                foreach (string referenced in asm.References)
                {
                    int at = -1;
                    for (int j = 0; j < hot.Count; j++)
                    {
                        if (string.Equals(hot[j].Name, referenced, System.StringComparison.Ordinal))
                        {
                            at = j;
                            break;
                        }
                    }
                    if (at > i) problems.Add($"热更程序集 {name} 引用了排在它后面的 {referenced}：名单要按依赖顺序（被引用的在前），加载时才找得到");
                }
            }
            problems.AddRange(CheckAssemblyLayout(asmdefs, asmrefs));
            var compiled = UnityEditor.Compilation.CompilationPipeline.GetAssemblies(UnityEditor.Compilation.AssembliesType.Editor);
            foreach (var assembly in compiled)
            {
                if (!byName.TryGetValue(assembly.name, out var asm)) continue;
                bool listed = asm.OverrideReferences && asm.PrecompiledReferences.Contains(ProtobufDll);
                string autoReference = CheckProtobufAutoReference(assembly.name, listed, assembly.compiledAssemblyReferences);
                if (autoReference != null) problems.Add(autoReference);
            }
            problems.AddRange(CheckPredefinedAssemblies(compiled.Select(a => (a.name, a.sourceFiles))));
            foreach (var asm in asmdefs)
            {
                if (AssetConventions.IsHotAssembly(asm.Name) || asm.IsEditorOnly) continue;
                // 计划外的程序集不进这次包（离线包排除 game-tests 时的 JunoFramework.Tests.Gameplay）；它们引用热更程序集不影响真机加载顺序。
                if (!IsActiveProductAssembly(asm.Name)) continue;
                foreach (string referenced in asm.References)
                    if (AssetConventions.IsHotAssembly(referenced))
                        problems.Add($"随包程序集 {asm.Name} 引用了热更程序集 {referenced}：真机上热更程序集是后加载的，随包代码引用不到它（要么挪进热更程序集，要么改成由热更代码挂接）");
            }
            foreach (string dependency in AssetDatabase.GetDependencies(AssetConventions.BootScenePath, true))
            {
                if (!dependency.EndsWith(".cs")) continue;
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(dependency);
                var type = script != null ? script.GetClass() : null;
                if (type != null && AssetConventions.IsHotAssembly(type.Assembly.GetName().Name))
                    problems.Add($"Boot 场景（随安装包）用到的脚本 {dependency} 在热更程序集 {type.Assembly.GetName().Name} 里：Boot 场景加载时热更代码还没加载");
            }
            return problems;
        }

        /// <summary>Assets/Scripts 下每个 asmdef 的 GUID → 程序集名：asmdef 勾了 Use GUIDs 时引用写成 "GUID:…"，第 9 条要换回名字才认得出热更程序集。</summary>
        public static Dictionary<string, string> AssemblyGuids()
        {
            var result = new Dictionary<string, string>();
            foreach (var file in Directory.GetFiles(ScriptsRoot, "*.asmdef", SearchOption.AllDirectories))
            {
                string path = file.Replace('\\', '/');
                string name = JsonUtility.FromJson<AsmdefJson>(File.ReadAllText(path)).name;
                if (!string.IsNullOrEmpty(name)) result[AssetDatabase.AssetPathToGUID(path)] = name;
            }
            return result;
        }

        /// <summary>asmdef 里的一条引用换成程序集名："GUID:…" 按 guids 换（不在 Assets/Scripts 下的保持原样，反正不是热更程序集），名字原样返回。</summary>
        public static string ResolveReference(string reference, Dictionary<string, string> guids) =>
            reference.StartsWith("GUID:") && guids.TryGetValue(reference.Substring(5), out string name) ? name : reference;

        /// <summary>这个文件算不算业务代码（第 2、3 条只管业务代码）。</summary>
        public static bool IsBusinessPath(string path)
        {
            path = path.Replace('\\', '/');
            if (path.Contains("/Editor/")) return false;
            foreach (var folder in NonBusinessFolders)
                if (path.StartsWith(folder)) return false;
            return true;
        }

        /// <summary>一个文件里直接写时间 / 帧率参数的地方（"路径:行号: 那一行"）。注释和字符串里的不算。</summary>
        public static IEnumerable<string> FindTimeWrites(string path, string text) => FindLines(path, text, line => TimeWrite.IsMatch(line));

        /// <summary>业务代码里直接调 Debug.Log* 的地方。注释和字符串里的不算；不是业务代码的文件直接放过。</summary>
        public static IEnumerable<string> FindDirectLogs(string path, string text)
        {
            if (!IsBusinessPath(path)) return new string[0];
            return FindLines(path, text, line => DirectLog.IsMatch(line));
        }

        /// <summary>业务代码里没包在编译开关里的 Dev / Simulate 方法声明。</summary>
        public static IEnumerable<string> FindUnguardedTestMethods(string path, string text)
        {
            var result = new List<string>();
            if (!IsBusinessPath(path)) return result;
            var lines = StripCommentsAndStrings(text).Split('\n');
            var original = text.Split('\n');
            var stack = new List<bool>(); // 每一层 #if：这一段是不是在编译开关里
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("#if"))
                {
                    stack.Add(IsDevCondition(trimmed.Substring(3)));
                    continue;
                }
                if (trimmed.StartsWith("#elif") || trimmed.StartsWith("#else"))
                {
                    if (stack.Count > 0) stack[stack.Count - 1] = false; // 开关的 #else 分支是正式包才编译的
                    continue;
                }
                if (trimmed.StartsWith("#endif"))
                {
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                if (stack.Contains(true) || !TestOnlyMethod.IsMatch(lines[i])) continue;
                result.Add($"{path}:{i + 1}: {(i < original.Length ? original[i].Trim() : trimmed)}");
            }
            return result;
        }

        /// <summary>业务代码里的颜色字面量（Inspector 字段的默认值除外）。注释和字符串里的不算。</summary>
        public static IEnumerable<string> FindColorLiterals(string path, string text)
        {
            if (!IsBusinessPath(path)) return new string[0];
            return FindLines(path, text, line =>
            {
                if (!ColorLiteral.IsMatch(line)) return false;
                var field = SerializedColorField.Match(line);
                bool fieldDefault = field.Success && (field.Groups["pub"].Success || field.Groups["attrs"].Value.Contains("SerializeField"));
                return !fieldDefault;
            });
        }

        /// <summary>
        /// 绕过 GameScreen 写屏幕方向、分辨率的地方（所有代码，GameScreen.cs 除外），和业务代码里直接读 Screen.safeArea 的地方。注释和字符串里的不算。
        /// </summary>
        public static IEnumerable<string> FindScreenAccess(string path, string text)
        {
            path = path.Replace('\\', '/');
            if (path == GameScreenPath) return new string[0];
            bool business = IsBusinessPath(path);
            return FindLines(path, text, line => ScreenWrite.IsMatch(line) || business && SafeAreaRead.IsMatch(line));
        }

        /// <summary>绕过 GameAudio 加声音组件、写全局音量、PlayClipAtPoint 的地方（所有代码，Game/Audio/ 下除外）。注释和字符串里的不算。</summary>
        public static IEnumerable<string> FindAudioAccess(string path, string text)
        {
            path = path.Replace('\\', '/');
            if (path.StartsWith(GameAudioFolder)) return new string[0];
            return FindLines(path, text, line => AudioAccess.IsMatch(line));
        }

        /// <summary>
        /// 业务代码里不在 static readonly TextKey 字段声明里的 new TextKey(...)，和直接写字符串 key 的 GetByKey / FormatByKey / SetByKey（第 7 条）。
        /// 注释里的不算；字符串清空后按文本匹配（"" 就是写了字符串字面量）。字段声明的初始值换到下一行（"… =" 换行 "new TextKey(…)"）也算在字段里。
        /// </summary>
        public static IEnumerable<string> FindTextKeyMisuse(string path, string text)
        {
            var result = new List<string>();
            if (!IsBusinessPath(path)) return result;
            var lines = StripCommentsAndStrings(text).Split('\n');
            var original = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                bool inField = TextKeyField.IsMatch(line) || i > 0 && TextKeyField.IsMatch(lines[i - 1]) && lines[i - 1].TrimEnd().EndsWith("=");
                if (LiteralKey.IsMatch(line) || NewTextKey.IsMatch(line) && !inField)
                    result.Add($"{path}:{i + 1}: {(i < original.Length ? original[i].Trim() : line.Trim())}");
            }
            return result;
        }

        static bool IsDevCondition(string condition)
        {
            if (condition == null) return false;
            string c = Regex.Replace(condition, @"\s+", "");
            return c == "UNITY_EDITOR||DEVELOPMENT_BUILD" || c == "DEVELOPMENT_BUILD||UNITY_EDITOR";
        }

        /// <summary>按行匹配（去掉注释、清空字符串以后）。keepInterpolation：插值字符串 {} 里的代码保留（第 11、12 条）。</summary>
        static IEnumerable<string> FindLines(string path, string text, System.Func<string, bool> match, bool keepInterpolation = false)
        {
            var lines = (keepInterpolation ? StripCommentsAndLiterals(text) : StripCommentsAndStrings(text)).Split('\n');
            var original = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!match(lines[i])) continue;
                string source = i < original.Length ? original[i].Trim() : lines[i].Trim();
                yield return $"{path}:{i + 1}: {source}";
            }
        }

        /// <summary>
        /// 和 StripCommentsAndStrings 一样，但插值字符串 $"…{…}…"（含 $@"" / @$""）只清空字面的部分，保留 {} 里的代码（里面的字符串、注释照样清掉，
        /// 嵌套的插值字符串一样处理；{{ }} 是字面的花括号）。保留换行。第 11、12 条用：$"{Input.mousePosition}" 要拦得到。
        /// </summary>
        public static string StripCommentsAndLiterals(string text)
        {
            var sb = new StringBuilder(text.Length);
            int i = 0;
            StripCode(text, ref i, sb, false);
            return sb.ToString();
        }

        /// <summary>处理代码到文件末尾（inHole 为 false）或插值的 {} 结束（inHole：遇到最外层的 } 停下、不吃掉它）。</summary>
        static void StripCode(string text, ref int i, StringBuilder sb, bool inHole)
        {
            int n = text.Length, depth = 0;
            while (i < n)
            {
                char c = text[i];
                char next = i + 1 < n ? text[i + 1] : '\0';
                if (inHole)
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        if (depth == 0) return;
                        depth--;
                    }
                }
                if (c == '/' && next == '/')
                {
                    while (i < n && text[i] != '\n') i++;
                }
                else if (c == '/' && next == '*')
                {
                    i += 2;
                    while (i < n && !(text[i] == '*' && i + 1 < n && text[i + 1] == '/'))
                    {
                        if (text[i] == '\n') sb.Append('\n');
                        i++;
                    }
                    i += 2;
                }
                else if (c == '$' && next == '"')
                {
                    i += 2;
                    StripInterpolated(text, ref i, sb, false);
                }
                else if ((c == '$' && next == '@' || c == '@' && next == '$') && i + 2 < n && text[i + 2] == '"')
                {
                    i += 3;
                    StripInterpolated(text, ref i, sb, true);
                }
                else if (c == '@' && next == '"')
                {
                    sb.Append("\"\"");
                    i += 2;
                    while (i < n)
                    {
                        if (text[i] == '"')
                        {
                            if (i + 1 < n && text[i + 1] == '"')
                            {
                                i += 2;
                                continue;
                            }
                            i++;
                            break;
                        }
                        if (text[i] == '\n') sb.Append('\n');
                        i++;
                    }
                }
                else if (c == '"' || c == '\'')
                {
                    sb.Append(c).Append(c);
                    i++;
                    while (i < n && text[i] != c && text[i] != '\n')
                    {
                        if (text[i] == '\\') i++;
                        i++;
                    }
                    if (i < n && text[i] == c) i++;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
        }

        /// <summary>插值字符串的内容（开头的 $" 已经吃掉）：字面的部分清空，{} 里的代码交给 StripCode，前后各补一个空格（免得和两边粘在一起）。</summary>
        static void StripInterpolated(string text, ref int i, StringBuilder sb, bool verbatim)
        {
            int n = text.Length;
            sb.Append("\"\"");
            while (i < n)
            {
                char c = text[i];
                if (c == '"')
                {
                    if (verbatim && i + 1 < n && text[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }
                    i++;
                    return;
                }
                if (!verbatim && c == '\\')
                {
                    i += 2;
                    continue;
                }
                if (!verbatim && c == '\n') return; // 没写完的字符串：到行尾为止
                if (c == '{' || c == '}')
                {
                    if (i + 1 < n && text[i + 1] == c)
                    {
                        i += 2; // {{ / }}：字面的花括号
                        continue;
                    }
                    if (c == '}')
                    {
                        i++;
                        continue;
                    }
                    i++;
                    sb.Append(' ');
                    StripCode(text, ref i, sb, true);
                    if (i < n && text[i] == '}') i++;
                    sb.Append(' ');
                    continue;
                }
                if (c == '\n') sb.Append('\n');
                i++;
            }
        }

        /// <summary>
        /// 去掉注释（// 和 /* */）、把字符串和字符字面量的内容清空（"" / @"" / ''），保留换行（行号对得上）。
        /// 插值字符串 $"..." 的 {} 里的代码也一并清空（在那里赋值很少见；第 11、12 条用 StripCommentsAndLiterals，保留它们）。
        /// </summary>
        public static string StripCommentsAndStrings(string text)
        {
            var sb = new StringBuilder(text.Length);
            int i = 0, n = text.Length;
            while (i < n)
            {
                char c = text[i];
                char next = i + 1 < n ? text[i + 1] : '\0';
                if (c == '/' && next == '/')
                {
                    while (i < n && text[i] != '\n') i++;
                }
                else if (c == '/' && next == '*')
                {
                    i += 2;
                    while (i < n && !(text[i] == '*' && i + 1 < n && text[i + 1] == '/'))
                    {
                        if (text[i] == '\n') sb.Append('\n');
                        i++;
                    }
                    i += 2;
                }
                else if (c == '@' && next == '"')
                {
                    sb.Append("\"\"");
                    i += 2;
                    while (i < n)
                    {
                        if (text[i] == '"')
                        {
                            if (i + 1 < n && text[i + 1] == '"')
                            {
                                i += 2;
                                continue;
                            }
                            i++;
                            break;
                        }
                        if (text[i] == '\n') sb.Append('\n');
                        i++;
                    }
                }
                else if (c == '"' || c == '\'')
                {
                    sb.Append(c).Append(c);
                    i++;
                    while (i < n && text[i] != c && text[i] != '\n')
                    {
                        if (text[i] == '\\') i++;
                        i++;
                    }
                    if (i < n && text[i] == c) i++;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            return sb.ToString();
        }
    }
}
