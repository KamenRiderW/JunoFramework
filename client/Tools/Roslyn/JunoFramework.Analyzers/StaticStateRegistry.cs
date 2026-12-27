using System;
using System.Collections.Generic;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// PQ1001 的静态可变状态 allowlist（类型级）。
    ///
    /// 条目格式：<c>(完全限定类型名, 原因)</c>。原因必填，写清楚“为什么必须是静态、谁在什么时候重置/清空”，
    /// <c>python -I Tools/Roslyn/build.py verify</c> 会断言原因非空、类型名不重复。
    ///
    /// 规则不是禁止静态状态，而是要求显式登记：新增静态可变字段/属性时，先确认它是否必要；
    /// 要保留就在本文件加一条并重编分析器（见 Tools/Roslyn/README.md）。
    /// 类型用手写的完全限定名（如 <c>JunoFramework.Game.GameTime</c>），不要引用运行时程序集。
    /// </summary>
    internal static class StaticStateRegistry
    {
        /// <summary>一条登记：类型名 + 原因。</summary>
        internal sealed class Entry
        {
            internal Entry(string typeName, string reason)
            {
                TypeName = typeName;
                Reason = reason;
            }

            public string TypeName { get; }

            public string Reason { get; }
        }

        /// <summary>
        /// 现有业务代码里允许存在静态可变状态的类型。按完全限定名排序，便于查找和比对。
        /// </summary>
        internal static readonly Entry[] Entries =
        {
            new Entry(
                "JunoFramework.Core.Assets.VerifiedAssetBundleProvider",
                "provider 的“Editor 开发例外只警告一次”标记：只在 Editor 没有签名索引时用一次，避免每帧刷日志；Player 没有这个例外（fail closed）。进程内只写一次，不需要重置。"),
            new Entry(
                "JunoFramework.Core.Assets.VerifiedContentCache",
                "跨帧增量整包校验的进程级串行队列、每帧读取块大小和当前/累计字节进度（D 方案）：provider 装载与下载大小查询在运行期跨帧更新，场景装载读进度条；SubsystemRegistration 的 ResetIncrementalVerificationState 每次进 Play 清空队列/忙标记/进度，取消和完成也会出队或释放，避免关闭 Domain Reload 时残留。"),
            new Entry(
                "JunoFramework.Core.Assets.VerifiedContentRuntime",
                "运行时已验证签名索引/内置公钥/pending 缓存引用/大小查询 stamp：SignedContentSource 验签+绑定+高水位通过后 SetVerified，provider 和清理计划只读；SubsystemRegistration Reset 每次进 Play 清空，避免关闭 Domain Reload 时上一次的索引/公钥残留。"),
            new Entry(
                "JunoFramework.Core.Events.EventBus",
                "全局事件总线的唯一实例（Global）：任何地方发事件都经它；由 ResetOnLoad 在每次进 Play 时重置成新实例，避免关闭 Domain Reload 时上一次的订阅和排队事件残留。"),
            new Entry(
                "JunoFramework.Game.Ads.AdsProvider",
                "模块契约里的广告服务唯一入口（随包程序集 JunoFramework.Game.Contracts，命名空间仍是 JunoFramework.Game.Ads）：Ads 模块在启动时（[GameInit] Install）经 SetFactory 注册工厂；没有模块时 Factory 为空，CreateAsync 回落到 NoAdService；ResetOnLoad 在每次进 Play 的 SubsystemRegistration 把工厂复位为 null（等同无模块的 Null 路径），避免关闭 Domain Reload 时上一次的工厂和模块实现残留。"),
            new Entry(
                "JunoFramework.Game.AppUpdate",
                "强更检查的唯一入口：Bootstrap 启动时 CheckAsync 写检查结果和版本要求，服务器回需要更新时再取一次；取文件/打开网址/刷新是测试可替换的委托；ResetOnLoad 在每次进 Play 时重置 Status/Policy/PolicyUrl/Detail 和三个委托（含开发包的模拟状态）。"),
            new Entry(
                "JunoFramework.Game.Audio.GameAudio",
                "声音的唯一入口：持有登记的音效表、声音源池、循环音、听者跟随目标、音量和音乐状态；进场景时更新，退出 Play 时重置。"),
            new Entry(
                "JunoFramework.Game.Bootstrap",
                "启动入口的只读诊断状态（最近一次启动的耗时和第一个场景 key）：Bootstrap 实例销毁后日志、开发者面板和冒烟测试还要读；每次启动覆盖，ResetOnLoad 在进 Play 时先清空。"),
            new Entry(
                "JunoFramework.Game.Contracts.AppUpdateProvider",
                "模块契约里的强更检查唯一入口（随包核心）：强更模块在启动时经 Set 注册实现，消费者（Game/Game.Hot/Gameplay 和可选模块）只读 Current；没有模块时是 NullAppUpdate；ResetOnLoad 在每次进 Play 的 SubsystemRegistration 重置为 NullAppUpdate，避免关闭 Domain Reload 时上一次的实现残留。"),
            new Entry(
                "JunoFramework.Game.Contracts.LoadingInterfaceRegistry",
                "加载界面登记表与场景映射表的唯一持有者：宿主/游戏层在 [GameInit] 经 Register/MapScene 登记多套加载界面及场景映射，LoadingInterfaceHost 解析后选择加载界面；Version 每次登记、映射变化和重置时递增，供宿主核对缓存的快照是否仍对应当前登记；ResetOnLoad 在每次进 Play 的 SubsystemRegistration 清空 Interfaces/SceneMappings、把 Changed 置空并递增 Version，避免关闭 Domain Reload 时上一次的登记残留。"),
            new Entry(
                "JunoFramework.Game.Contracts.StartupSceneProvider",
                "首场景覆盖的唯一入口：游戏层在 [GameInit] 经 SetFirstScene 登记首场景 key，Bootstrap 加载首场景前读取 Current；不登记时 Current 为 null，按原有配置的首场景启动；ResetOnLoad 在每次进 Play 的 SubsystemRegistration 调 Reset 把 Current 置 null，避免关闭 Domain Reload 时上一次的覆盖残留。"),
            new Entry(
                "JunoFramework.Game.DevHooks",
                "业务代码访问开发者功能的唯一接口：开发者功能在 BeforeSceneLoad 时 Install 挂上实现，每次进 Play 前清空；正式包里是空壳。"),
            new Entry(
                "JunoFramework.Game.GameScreen",
                "屏幕状态的唯一入口：Bootstrap 应用系统设置后 Initialize，锁方向、画面区域和模拟状态跨场景保留；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.GameTime",
                "时间和帧率的唯一入口：timeScale/帧率申请、实际设置和实测帧率跨场景保留；每次进 Play 重置，主线程校验。"),
            new Entry(
                "JunoFramework.Game.Hot.GameFlow",
                "场景流程的兼容门面：只把原来的常量和方法转发到 SceneFlow / LoginFlow / QuitFlow；SceneLoader 是测试可替换的切场景钩子（实际状态和重置在 SceneFlow），门面自己不保留状态。"),
            new Entry(
                "JunoFramework.Game.Hot.GameServices",
                "框架业务服务的持有点（登录、登录 SDK、广告、连接、玩家数据）：热更入口在进第一个场景前发布，回登录/进 Play 时清空。"),
            new Entry(
                "JunoFramework.Game.Hot.LoginFlow",
                "登录生命周期的入口（退出登录、回登录场景、回登录失败的兜底）：记录正在退出登录和正在回登录（单一 in-flight 的完成源），每次进 Play 重置并让等待方拿到 false。"),
            new Entry(
                "JunoFramework.Game.Hot.NoticeCenter",
                "全局提示的唯一处理入口：启动时自动订阅 NoticeEvent，记录已显示条数和最近文字供测试读取；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.Hot.QuitFlow",
                "退出游戏的确认流程：QuitAction 是测试可替换的退出动作，记录确认框/SDK 退出框是否开着；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.HotUpdate.CodeLoader",
                "热更代码加载的唯一入口：Bootstrap 启动时写加载来源、结果、失败点和各段耗时，供日志、开发者面板和测试读取；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.HotUpdate.HotUpdateStatus",
                "热更新状态的只读记录：Bootstrap 记账 guard 去向和补丁结果，开发者面板和日志读取；进 Play 时自动清空。"),
            new Entry(
                "JunoFramework.Game.HotUpdate.PatchManifestLoader",
                "补丁清单的唯一入口：Bootstrap 每次启动经 LoadAsync 读清单并校验，结果、地址和详情给热更流程与日志用；LoadAsync 开头调 Reset 清空上一次结果，ResetOnLoad 每次进 Play 重置 Fetch 和结果。"),
            new Entry(
                "JunoFramework.Game.HotUpdate.SignedContentSource",
                "证据日志开关 EvidenceLogging：默认关（证据行走 Info），由 -contentSigningDiag（WebGL `?contentSigningDiag=1`）打开后升为 Warn；只改变日志级别，不执行网络/激活/回滚；SubsystemRegistration 重置，避免关闭 Domain Reload 时上一次的命令行状态残留。"),
            new Entry(
                "JunoFramework.Game.Input.GameInput",
                "输入的唯一入口：持有输入配置、Action Map、挡住/打字申请、选中的输入框和指针状态，跨场景保留；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.Input.SingleTouchFilter",
                "Input System 事件过滤器的进程级安装状态和丢弃计数：GameInput 首次用到时 Install 只装一次，丢了几次触摸供诊断读取；GameInput.ResetOnLoad 每次进 Play 调 Reset 清空。"),
            new Entry(
                "JunoFramework.Game.LoadingScreen",
                "Loading 界面单例（Instance）：Bootstrap 创建一次、跨场景常驻（DontDestroyOnLoad），销毁时清空。"),
            new Entry(
                "JunoFramework.Game.Localization.GameText",
                "文字的唯一入口：持有当前语言、随包启动文字、表里的文字和每语言整理好的字典；读表和换语言时更新，回登录/进 Play 时重置。"),
            new Entry(
                "JunoFramework.Game.Login.PlayerSession",
                "当前玩家的唯一入口：登录成功时写入、LoginFlow.EndLogin 时清空（GameFlow 门面转发）；界面绑 Current 这个可观察数据。"),
            new Entry(
                "JunoFramework.Game.Login.SdkAccountWatcher",
                "SDK 账号事件的全局观察者：启动时自动装上、整个应用期间订阅，记下处理/切换计数供测试读取（待用凭证在 Contracts 的 SdkPendingCredentials）；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.Login.SdkLoggedOutEvent",
                "SDK 自己登出的全局次数（RaisedCount）：SdkLoggedOutEvent 构造函数里加一，登录流程记下登录前的值、比较“登录途中 SDK 登出了”；进程内单调递增、常驻不重置（代码注释明确“不清零”，只比较前后变化）。"),
            new Entry(
                "JunoFramework.Game.Login.SdkPendingCredentials",
                "SDK 里切换账号带来的新凭证的唯一暂存处（Contracts）：SdkAccountWatcher 写、登录场景取一次，还没进游戏时发 PendingCredentialArrived；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.Login.SdkRoleReporting",
                "游戏层和 SDK 角色上报之间的契约状态（Contracts）：游戏层登记 LevelSource、升级时发 LevelUp，Login 模块的 SdkRoleReporter 订阅后上报；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.Login.LoginDevActions",
                "开发者面板 Login & SDK 组记住“换假 SDK 之前用的是哪个”（_swapped）：点按钮时换进假的、再点换回原来的，面板上显示现在用的是哪个；每次进 Play 在 GameInit Reset 清空（只在 Editor 和开发包编译）。"),
            new Entry(
                "JunoFramework.Game.Login.LoginProvider",
                "登录服务的唯一入口（Contracts）：可选模块 game-login 在 Install 时注册工厂，GameEntry 经它创建登录服务/SDK/玩家数据分发；每次进 Play 在 SubsystemRegistration 重置。"),
            new Entry(
                "JunoFramework.Game.Net.NetProvider",
                "游戏服务器连接的唯一入口（Contracts）：可选模块 game-net 在 Install 时注册工厂，GameEntry 经它创建连接；没有模块时 Factory 为空、Create 返回 null；每次进 Play 在 SubsystemRegistration 重置，避免关闭 Domain Reload 时上一次的工厂残留。"),
            new Entry(
                "JunoFramework.Game.Native.NativeBackKey",
                "安卓返回键转发层的进程级安装状态和待取按键数（只有 Editor 和开着 JUNOFRAMEWORK_ANDROID_BACK_KEY 的安卓包编译）：原生回调直接进静态方法，没有实例可挂；每次进 Play 时 ResetOnLoad 清空，待取按键由 GameInput 每帧 TakePresses 取走。"),
            new Entry(
                "JunoFramework.Game.Native.NativeBridge",
                "原生桥的常驻单例（Instance）和请求编号/收到计数：第一次用到时才创建、跨场景保留，退出 Play 时清空。"),
            new Entry(
                "JunoFramework.Game.Native.NativeSdk",
                "热更代码拿原生 SDK 接口的唯一入口：第一次用到时按平台创建登录/广告实现，进程内缓存，退出 Play 时清空。"),
            new Entry(
                "JunoFramework.Game.Net.ConnectionWatcher",
                "断线/重连提示的全局观察者：启动时自动装上、整个应用期间订阅，记录提示层版本、确认框状态和计数供测试读取；每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.Net.Transport.DotNetWebSocket",
                "开发包和 Editor 里所有连接的收发循环计数（_devRunningLoops）：每个连接开始/结束循环时由 DevLoopStarted/DevLoopEnded 跨线程增减，供冒烟测试确认关闭后回到 0；没有实例能统一持有，进程内常驻、不单独重置，全部连接 Dispose 后自然回到 0。"),
            new Entry(
                "JunoFramework.Game.Quality.GameQuality",
                "画质的唯一入口：持有当前档位、档位默认值、临时渲染比例和 SSAO 开关；启动时套用存档，跨场景保留，每次进 Play 重置。"),
            new Entry(
                "JunoFramework.Game.RemoteLoadingView",
                "远程 Loading 表现最近一次后台下载的结果（LastBackgroundDownloadSucceeded）：只给测试和排查用，Bootstrap 每次启动调 StartAsync 时写入；ResetOnLoad 每次进 Play 时清空。"),
            new Entry(
                "JunoFramework.Game.SceneFlow",
                "通用场景路由的唯一入口（随包）：持有这次运行有没有主场景 MainAvailable 和测试可替换的切场景钩子 SceneLoader；每次进 Play 由 RuntimeInitializeOnLoadMethod 重置为 true / 默认加载。"),
            new Entry(
                "JunoFramework.Game.ScreenFrame",
                "画面区域两边填充的常驻单例（Instance）：Bootstrap 创建一次、跨场景常驻，销毁时清空。"),
            new Entry(
                "JunoFramework.Game.Services",
                "随包全局服务的持有点（资源、常驻作用域、场景、界面系统）：Bootstrap 建好发布，每次进 Play 前清空。"),
            new Entry(
                "JunoFramework.Game.SystemSettings",
                "启动时应用的系统设置资源（Current）和没配置时的默认值（Fallback）：Bootstrap 最先 Apply，之后全局只读；ResetOnLoad 每次进 Play 时清空 Current（回到 Fallback）。"),
            new Entry(
                "JunoFramework.Game.Tables.GameTables",
                "读进来的表的唯一入口：Initialize 读表后常驻，记录加载耗时和按文件索引；回登录/进 Play 时清空。"),
            new Entry(
                "JunoFramework.Game.UI.Controls.UiRecycleListClip",
                "回收列表裁剪组件的进程级节流标记（_warned）：OnEnable 拿不到 RectMask2D 私有字段时置 true 并只打一次警告，避免每帧刷日志；进程内常驻、不重置（重置会再次刷警告）。开发包的 DevAlwaysFullPass 也是进程内常驻的测试开关。"),
            new Entry(
                "JunoFramework.Game.UI.Controls.UiTextOverflowCheck",
                "Editor 和开发包里文字溢出检查的进程级订阅和下一帧检查标记（_installed/_scheduled）：TMP 的文字变化事件是全局的，检查只能挂一次，同一帧只排一次检查；每次进 Play 时 ResetOnLoad 退订并清空 Reported/Pending。"),
            new Entry(
                "JunoFramework.Game.UI.PersistentEventSystem",
                "常驻 EventSystem 单例（Instance）：Bootstrap 创建一次、跨场景常驻，销毁时清空。"),
            new Entry(
                "JunoFramework.Game.UI.UiFonts",
                "字体加载的全局状态（主字体、CJK 补充字体、常驻引用）：EnsureCjkAsync 加载后跨场景保留，退出 Play 时清空。"),
            new Entry(
                "JunoFramework.Game.UI.UiManager",
                "UI 界面系统单例（Instance）：Bootstrap 创建一次、跨场景常驻；_quitting 在退出 Play/应用时跳过后续界面操作。DevOpenDiagnostics/DevOpenDiagnosticsClock 是 Editor/开发包专用的测试口子（默认 true/null），在 UiManager.ResetOnLoad（SubsystemRegistration）复位。"),
            new Entry(
                "JunoFramework.Gameplay.DailyReward.DailyRewardPopup",
                "签到弹窗的开关（AutoOpenEnabled）：冒烟测试运行器跑测试时关掉、跑完还原，只用于测试隔离；ResetOnLoad 每次进 Play 时重置为 true（正式行为），进程内常驻。"),
            new Entry(
                "JunoFramework.Gameplay.Growth.Service.GrowthRules",
                "成长规则的读表缓存（每张表的 maxLevel）：表常驻、避免每次查表，重新读表时清空。"),
            new Entry(
                "JunoFramework.Gameplay.Login.LoginEntry",
                "登录场景的“这次启动自动登录只试一次”标记：每次进 Play 时清空，测试可用 DevAllowAutoLoginAgain 再打开。"),
            new Entry(
                "JunoFramework.Gameplay.PlayScene.GameplayEntry",
                "玩法入口的自动暂停开关（AutoPauseEnabled）：测试临时关掉，免得窗口失焦打断测试；[GameInit(Reset)] ResetOnLoad 在每次进 Play 时重置为 true，默认值就是正式行为。"),
            new Entry(
                "JunoFramework.Gameplay.TargetPractice.TargetPracticeEntry",
                "打靶最高分存储的测试注入点（HighScoreStore，null = PlayerPrefs 默认实现）和内容失败测试开关（FailContentLoads）：只用于测试隔离；[GameInit(Reset)] ResetHighScore 每次进 Play 重置为 null/false，也就是正式行为。"),
            new Entry(
                "JunoFramework.Gameplay.Service.GameplayServices",
                "游戏层服务的持有点（成长、签到）：[GameInit] 里建好，回登录/切换账号时清空，框架不认识具体服务。"),
            new Entry(
                "JunoFramework.Gameplay.UI.InfoDialoguePanel",
                "打开中的信息/对话面板计数（_openCount / OpenCount）：GameKitCursorLock 每帧读它决定 Playing 时是否解锁显示光标；OnOpen 加一，OnClose/OnDestroy 幂等减一，切场景由 UiManager.CloseSceneUi 关闭窗口栈面板归零；[GameInit(Reset)] ResetOnLoad 每次进 Play 清零，避免关闭 Domain Reload 时残留。"),
            new Entry(
                "JunoFramework.Protocol.ProtocolFiles",
                "协议总表的懒加载缓存（Registry）：从生成的 All 建一次、只读、任何线程都能用，进程内常驻。"),
        };

        private static readonly HashSet<string> RegisteredTypes = CreateRegisteredTypes();

        /// <summary>包含类型的完全限定名在 allowlist 里没有。</summary>
        internal static bool Contains(string typeName) => RegisteredTypes.Contains(typeName);

        private static HashSet<string> CreateRegisteredTypes()
        {
            var types = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in Entries)
            {
                types.Add(entry.TypeName);
            }

            return types;
        }
    }
}
