# JunoFramework 架构

本文说明 JunoFramework 由哪些部分组成、各部分怎么配合、为什么这样设计。日常操作步骤见 [manual.md](manual.md)；起步指引见 [getting-started.md](getting-started.md)；亮点速览与完整术语见 [highlights.md](highlights.md) 与 [glossary.md](glossary.md)；各模块的详细说明见 [modules/](modules/)，关键决策记录见 [decisions/](decisions/)；替换示例玩法见 [recipes/replacing-demo.md](recipes/replacing-demo.md)，新增冒烟测试见 [recipes/adding-smoke-test.md](recipes/adding-smoke-test.md)；发布签名见 [release-signing.md](release-signing.md)，平台边界见 [platforms.md](platforms.md)，服务器部署边界见 [server-production.md](server-production.md)，许可说明见 [license.md](license.md)；服务器配置、开发指令与接口细节见 [server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md)。完整文档索引见文末第 14 节。

## 1. 定位、边界与分层

JunoFramework 是一个可整体作为起始工程使用的游戏框架：客户端在 `client/`，配套服务器在 `server/`。框架不认识具体的游戏内容，它在固定位置留出接口，公共示例层或新项目的游戏层在接口上登记自己的服务、界面、场景入口和玩法。

本仓库同时包含**框架层**与可运行的**公共示例层**：登录、主界面、成长、每日签到、TargetPractice（打靶演示）、PlayScene 公共玩法基类、公共 UI 与公共 Loading、`Scene/Login` 与 `Scene/Main` 等场景，以及框架与公共流程的测试。`server/` 是配套游戏服务器（账号、玩家数据、成长、签到、SDK 账号服务），和客户端放在同一个仓库里，可直接联调。新项目可以直接在这个仓库上改，示例流程之外的关卡与玩法由项目自行扩展。完整术语见 [glossary.md](glossary.md)。

框架的设计目标有三条：第一，把启动、资源、界面、输入、声音、表格、网络这些容易反复踩坑的环节收进固定的入口，让业务代码只关心自己的规则与界面；第二，让客户端与服务器共用同一份协议与规则，避免两边各算一套；第三，把模块与产品做成声明式配置，让裁剪能力、切换平台和更新方式只改配置，不必改框架源码。围绕这三条，框架把公共功能放在底层，把示例流程放在游戏层，二者之间只通过服务、事件和约定好的接口往来。这样既可以直接运行示例，也可以按项目需要逐层替换。

阅读架构时可以把整套系统理解成“固定骨架 + 可替换内容”：固定骨架包括启动顺序、场景流程、界面栈、资源管理、网络连接、表格读取与服务器共用规则，它们提供稳定的接口与生命周期管理；可替换内容放在游戏层，包括登录界面、主界面入口、成长与每日签到这类业务服务、玩法场景与窗口。新项目通常不需要改骨架，而是从游戏层按自己的需要保留、改造或替换；如果确实需要扩展骨架能力，应先确认现有契约是不是已经提供了扩展点，再按模块页面的扩展步骤接入并在测试里验证。这样的分层让“跑通示例”和“改成自己的游戏”之间不是二选一，而是可以逐步过渡。

### 1.1 运行时拓扑

```
【公共示例层 / 新项目游戏层】登录界面、主界面、成长窗口、签到窗口、打靶玩法等
  ├─①→【业务服务】登录、成长、签到
  ├─②→【场景流程】换场景
  ├─③→【界面系统】打开、关闭窗口，弹提示
  ├─④→【资源管理】加载图、预制体等资源
  └─⑤→【公共功能】时间、屏幕、声音、输入、画质、文字、表格

【场景流程】
  ├─⑥→【下载和热更】进场景前下载缺的资源
  ├─⑦→【界面系统】换场景时显示 Loading 画面
  └─⑧→【资源管理】预加载这个场景的资源，离开时一起释放

【界面系统】 └─⑨→【资源管理】打开窗口时加载窗口
【业务服务】 ├─⑩⇄ 游戏服务器：一条连接，登录时连上，之后一直连着
             └─⑫→【场景流程】被踢、会话过期、要更新时回登录场景
【下载和热更】 └─⑪⇄ 资源服务器：资源目录、版本要求、资源包
```

- 界面要做事（登录、购买经验包、领签到奖励）就调业务服务发出请求，结果以数据变化和事件回到界面；要换场景就交给场景流程：`SceneFlow`（随包，`GameFlow` 是兼容门面）、`LoginFlow` 与 `QuitFlow`（热更）、真正换场景的 `SceneLoader`（随包）。打开窗口、弹提示都经界面系统；资源经资源管理加载；读表、取文字、输入、声音、画质都经公共功能，每样只有一个入口。
- 每进一个场景之前先下载该场景要用、本机还没有的资源包，下载与加载期间显示 Loading，进入前预加载、离开时释放；窗口本身也是资源，打开时加载。所有业务服务共用一条和游戏服务器的连接，断线自动重连、没回复的请求重连后重发；会话没了就回登录场景；检查更新与下载资源包走资源服务器。
- 箭头只往下走：下面的部分不知道上面的存在，所以 `Core/` 与 `Game/` 可以整体复用。调试用的 `Dev/`、测试程序集 `Tests/`、`Editor/` 不在主链上，只增加调试、测试与构建能力；正式包没有 `Dev` 和测试，`Editor` 不进包。

### 1.2 代码分层与热更边界

```
【公共示例层 / 新项目游戏层】Gameplay/：登录、主界面、成长、签到、打靶等界面与玩法
【游戏层·服务】Gameplay/<功能>/Service/：成长、签到
┄┄┄┄ 上面两层：热更代码 ／ 下面两层：随包代码 ┄┄┄┄
【框架·业务】Game/ 的热更部分：Hot、Login、Net、Tables、Ads、Generated
【框架·底层】Game/ 其余部分：启动、界面系统、下载和热更、公共功能、换场景、原生桥
【框架·基础】Core/：资源管理、对象池、事件、日志
```

- 上层能用下面任何一层，下层不能用上层。热更代码在 Android、WebGL 上可以像资源一样热更（HybridCLR）；随包代码装在安装包里，改了要出新安装包。Windows 上所有代码都随包（Mono，不做代码热更）。
- 和服务器共用的 `Shared/` 放协议与共用规则，服务器编同一份源码；`Dev/` 与 `Tests/` 只在开发包；`Editor/` 只在 Unity 里。分层的目的就是让上面各层能独立替换，同时让底层服务只依赖更稳定的基础服务。

### 1.3 程序集

| 程序集 | 位置与热更 | 职责 |
|---|---|---|
| `JunoFramework.Core.*`（Diagnostics / Events / Pooling / Assets） | `Core/`，随包 | 日志与开关、事件与可观察值、对象池、资源管理 |
| `JunoFramework.Shared` / `.Protocol` | `Shared/`，随包（共用） | 共用规则、协议生成代码 |
| `JunoFramework.Game` / `.Contracts` | `Game/`，随包 | 启动、场景、界面、输入、相机画质、音频、屏幕、文字、原生桥与各种契约 |
| `JunoFramework.Game.Hot` / `.Login` / `.Net` / `.Ads` / `.AppUpdate` | `Game/` 子目录，热更或随包 | 热更入口、场景调度、登录、连接、广告、强更、表格读取 |
| `JunoFramework.Gameplay` / `.Service` | `Gameplay/`，热更 | 公共示例层界面、场景入口、玩法；成长与签到服务 |
| `JunoFramework.Editor` / `.Gameplay.Editor` / `.Analyzers` | `Editor/` 等，仅编辑器 | 出包、检查、本机服务器、转换工具、界面布局用例、Roslyn 规则 |
| `JunoFramework.Dev` / `.Dev.Hot`；`JunoFramework.Tests.*` | `Dev/`、`Tests/`，仅开发包 | 开发者面板；框架与公共流程冒烟测试、运行器、性能工具 |

具体哪些程序集属于热更、按什么顺序加载，由 `ProjectSettings/JunoFrameworkModules.json` 的 `hotOrder` 和模块的 `hotAssemblies` 决定（见第 9 节）。

## 2. 启动顺序

游戏打开后，由 Boot 场景里的启动脚本按顺序建起各部分。标"（热更）"的在 Android、WebGL 上可热更，没标的装在安装包里：

```
【启动】Boot 场景里的启动脚本
  ├─①→【公共功能】设好系统设置、文字、帧率、屏幕、画质
  ├─②→【界面系统】建好界面相机、各层界面、Loading 画面
  ├─③→【资源管理】准备好
  ├─④→【下载和热更】问资源服务器：有没有更新？版本要求是多少？
  ├─⑤→【热更代码】（热更）加载进来
  │      └─⑥→【业务服务】（热更）建好，这时还没连游戏服务器
  └─⑦→【场景流程】进第一个场景：登录场景
         └─⑧→【公共示例层 / 游戏层】（热更）登录界面：登录时才连上游戏服务器
```

- ① 先设好全局入口：时间、声音、输入在 Boot 场景加载之前就自建，这里按系统设置调整；表格等第一次换场景（⑦）时才读入。② 先建好界面系统，下载进度与出错提示才有地方显示。③ 之后所有资源都经 `Services` 里的资源管理加载、释放。
- ④ 检查更新最多等 `SystemSettings` 里的时限（5 秒）；连不上就用本机已有内容继续，下次启动再检查。版本过旧停在"去更新"；有远程目录时读补丁清单 `patch_manifest.json`，校验后在登录前按清单下载补丁。
- ⑤ Android、WebGL 上热更代码装在 `Code` 资源包里，有更新先下载再加载；Windows 随包。代码热更和游戏服务器无关。⑥ 热更代码加载后建好各业务服务（连接、登录、玩家数据，以及游戏层的成长、签到服务），此时不连服务器。
- ⑦ 进登录场景：先下载登录场景要用的资源、读表，再显示登录界面（`Scene/Login`）。本仓库自带 `Assets/Scenes/Login.unity`，新项目可替换。⑧ 玩家点登录才连接游戏服务器（Android 上用账号 SDK 时先试一次自动登录），成功后换到主场景（`Scene/Main`）。

核心对象：`Bootstrap`、`Services`、`SceneLoader`、`SceneFlow` / `GameFlow`、`LoginFlow` / `QuitFlow`、`GameEntry` / `GameServices`。

启动顺序这样安排是为了让每一步失败时都有明确的兜底：资源服务与界面系统先就绪，下载与出错提示才有地方显示；热更代码在进入第一个场景之前加载，业务服务在热更代码之后创建，登录场景才第一次连接服务器。检查更新超时或失败时使用本机已有内容继续运行，版本过旧时停在更新页，游戏服务器连不上时在登录界面给出提示并允许重试，避免启动过程因单个外部依赖异常而卡死。

排查启动问题时可以按这张顺序图定位当前阶段：如果卡在下载或更新提示，先查资源目录、版本要求与补丁清单；如果停在更新页，检查版本要求里的最低与最新版本配置；如果业务服务没有创建，查热更代码加载与初始化日志；如果登录界面打不开，查登录场景资源与场景入口；如果连不上服务器，区分是客户端配置、网络还是服务器未启动。每一步都尽量把失败限制在自身范围内，具体规则见 [startup-and-scenes.md](modules/startup-and-scenes.md) 与 [assets-and-hot-update.md](modules/assets-and-hot-update.md)；理解这个顺序后，再看后面的模块页面，就知道每个系统在启动链路里处于哪一环。

## 3. 资源管理

### 3.1 接口与使用面

- `IAssetManager` 是底层加载 / 释放接口；`Services` 持有全局实例。`AssetScope` 是作用域，离开场景时整个作用域释放；`AssetHandle<T>` 是加载句柄；`SceneEntry` 是场景入口基类；`PrefabPool` 是按 key 预热、复用实例的对象池。资源生命周期跟着场景与窗口走：进入场景或打开窗口时加载，离开或关闭后由作用域统一释放，避免手动计数和泄漏。

### 3.2 分组、key、label

- 资源通过 Addressables 管理，分组分三层：启动层（`Boot`、`Code`，固定随包）、常驻层（由模块配置的 `residentGroups` 声明）、按需层（由 `onDemandGroups` 声明，用到时下载）。
- key 规则：类别 / 名字，或类别 / 子类 / 名字；每段首字母大写、只用字母和数字；预置类别：`UI`、`Char`、`FX`、`Audio`、`Input`、`Scene`、`Config`、`Shader`、`Test`、`Code`、`Env`、`Prop`、`Anim`、`Timeline`。key 发布后尽量不改。
- label 是预加载标签，例如 `Preload_Login`、`Preload_Main`、`Preload_TargetPractice`；进场景前按 label 下载、预加载。
- `AssetKeys` / `AssetLabels` 由编辑器在 Addressables 变化时自动生成（菜单 `JunoFramework/资源/重新生成 Key 常量` 可手动跑）；key 不合法或在 `Default Local Group` 会报红字。检查菜单：`JunoFramework/检查/` 下的 `Key 和分组校验`、`重复打包`、`资源完备矩阵`、`稳定资源路径清单`。
- 界面图按规则进图集；构建前 `UiAtlasOrganizer` 自动整理，计划外改写会报错并留恢复入口（`JunoFramework/资源/恢复图集整理越界改动`）。

### 3.3 下载与热更

- 启动时检查远程 catalog 与版本要求；进场景前按 `Preload_` label 下载缺失的包。
- 热更构建（`JunoFramework/远程内容/热更构建（当前平台）`）与发版存档比较，只把变化的资源打补丁；补丁按原分组命名 `Patch_<原分组名>`，并生成 `patch_manifest.json`；登录前按清单下载、校验、激活，失败可回退旧版本。
- 内容签名：发布根（`ServerData/Release/<product>/<platform>/`）带签名索引、detached `.sig`、`release.json` 指针和 `signing-ledger.jsonl` 台账；客户端验签并按平台、安装基线、内容代际绑定，失败回退。`Tools/content_sign.py` 是签名 / 审计命令行工具（`sign` / `audit` / `selftest`）；密钥生成、`productionKeyId` 公钥登记与完整步骤见 [release-signing.md](release-signing.md)。

### 3.4 分发方式

每个产品在 `ProjectSettings/JunoFrameworkModules.json` 的 `products[]` 里显式声明 `distribution`（`Web` / `Mobile` / `Standalone`）和 `update`（`None` / `Resources` / `CodeAndResources`）：

| 方式 | 启动层 | 常驻层 | 按需层 | 热更 |
|---|---|---|---|---|
| **A 网页式**（WebGL 默认） | 进包 | 远程 | 远程 | 远程换新包 |
| **B 移动式**（Android 默认） | 进包 | 进包 | 远程，用到时下载 | 按需层换新包；常驻层变了的打补丁包 |
| **C 单机式**（Windows 默认） | 进包 | 进包 | 进包 | 变了的打成远程补丁包 |

资源管理的核心约定是“谁打开、谁负责释放”：场景与窗口各自持有作用域，离开或关闭时集中释放，不需要手动记录引用次数；分组与 key 的规则由编辑器工具生成常量并检查，避免运行时到处写字符串。热更与签名只在发布链路启用，本地开发保持简单；真正发版前按发布签名的步骤配置公钥与密钥，再走构建前检查与包内容审计。

## 4. 场景、界面与流程

### 4.1 场景与场景流程

- `SceneLoader`（随包）：下载缺少的资源 → 显示 Loading → 预加载 → 切场景 → 释放旧场景资源。`SceneFlow`（随包）决定下一个场景，`GameFlow` 是兼容门面；`LoginFlow` / `QuitFlow`（热更）处理登录生命周期与退出确认。
- 本仓库自带的场景：`Assets/Scenes/Boot.unity`、`Login.unity`、`Main.unity`、`TargetPractice.unity`，以及 `Assets/Scenes/Test/` 下 6 个测试场景。
- 框架约定的资源 key 写在 `FrameworkKeys`：`Scene/Login`（Boot 之后进的第一个场景；回到登录界面时切回它）与 `Scene/Main`（登录成功后进；玩法场景结束时返回它）。替换这两个场景时保留 key 与 `Preload_Login` / `Preload_Main` label。
- 公共示例流程：Boot → 登录 → 主界面 →（成长窗口 / 每日签到窗口）→ 从主界面进入打靶玩法 → 结算领奖后返回主界面。账号密码第一次登录自动注册；主界面入口由 `Config/MainEntries`（`MainEntries`）声明：成长窗口 `UI/GrowthWindow`、占位面板 `UI/PlaceholderPanel`、签到窗口 `UI/DailyRewardWindow`、打靶场景 `Scene/TargetPractice` 与一个仅开发可用的测试入口。新增或替换主界面按钮只需改这份配置与对应资源。

### 4.2 界面系统

- `UiManager`（`Services.Ui`）：窗口栈（界面栈与系统栈）、层级规则、打开 / 关闭与生命周期、过渡挡板 `UiTransitionBlocker`、确认框 `ConfirmPopup`、提示 `Toast`、返回键与暂停键路由、`NoticeCenter` 全局通知。
- `UiPanel` 是面板基类，属性声明层级、是否阻塞玩法输入（`BlocksGameplayInput`）、是否处理返回键（`HandlesBack`）、是否允许多个（`AllowMultiple`）、是否需要光标（`NeedsCursor`）等；打开参数可用 `UiPanel<TArgs>`。
- 屏幕适配：横屏 / 竖屏两种屏幕模式、画面区域与安全区（`GameScreen`、`CameraFit`、`ScreenFrame`）、Windows 窗口显示设置；检查菜单 `JunoFramework/检查/界面适配规矩`、`界面适配截图`。
- 控件：`UiRecycleList`（滚动复用列表）、文字样式 `UiTextStyles`、`UiLocalizedText`、按钮音效 `UiButtonSound`；界面字体两级（随包启动字体 + 远程主字体与中文补充字体）。编辑器工具 `UiPrefabBuilder`（按布局描述生成预制体）、`UiMockupCompare`（与示例图对比）、`UiLayoutPreview`（离线排布）是仓库内部回归用的工具，没有菜单入口、不公开支持；公开项目按 Unity 的常规方式制作界面 Prefab。

### 4.3 公共示例层与玩法基座

- 登录：`LoginEntry` 与 `LoginHud`。没有可用账号 SDK 时显示账号密码；SDK 替代游戏登录时只显示 SDK 登录 / 注册；其余显示账号密码加 SDK 一行。SDK 模式下首次进登录场景会先静默尝试自动登录，退出登录或被踢回来的不自动登。失败是正常结果，界面显示对应提示并可重试。
- 主界面：`MainEntry`、`MainHud`（key `UI/MainHud`）、`MainEntries` 与 `FullDownloadEntry`。标题下是当前玩家状态条（名字、等级、经验、金币）；按入口配置生成按钮；登录后第一次进主界面询问一次"全部下载"；随后当天还能签到时自动弹一次签到窗口。
- 成长：`GrowthWindow` 与逻辑类 `GrowthWindowLogic`、`GrowthStatusBar`、`GrowthNotices`。数值只有等级（最高 20 级）、经验、金币；玩法赚金币，金币买经验包，经验够了自动升级并把多出的经验带到下一级。数值由服务器按表格计算并保存；金币不够、满级等正常拒绝由提示显示，窗口没开也会提示。
- 每日签到：`DailyRewardWindow` 与逻辑类 `DailyRewardWindowLogic`、`DailyRewardCard`、`DailyRewardPopup`、`DailyRewardNotices`。一轮 5 天，一天领一次，按服务器配置的时区在固定时刻换天（默认北京时间 0 点）；漏签不重置、不补；一轮领完下一天回到第 1 天。换天由服务器到点推送，客户端不按本地倒计时自己换；领取的金币由签到模块调用成长模块发放。
- 玩法基座：`GameplayEntry`（`PlayScene`）管理暂停、切后台自动暂停、暂停 / 死亡 / 结算模态窗口、返回键与暂停键路由、结算领奖与返回主界面；公共窗口有 `GameplayChrome`、`GameplayPausePanel`、`GameplayDeathPanel`、`GameplayResultPanel`。结算时把"玩法 id + 成绩"报给成长服务，奖励由服务器计算；一局只能领一次，请求不跟场景绑定。成长和签到都按同样的路子分工：界面只显示数据，逻辑放在逻辑类里，真正的校验与数值计算在服务器。
- 打靶演示：`TargetPracticeEntry` 用靶子 / 子弹 / 火花对象池；限时 60 秒，靶子从两侧横向飞过，点击发射子弹，命中加分，时间到显示结算并按命中数领金币（每命中一次的金币在只导给服务器的奖励表里配置）；最高分存在本机。它是演示公共玩法场景骨架与对象池的小玩法。
- 公共层服务：`GameplayServices` 在 `[GameInit(GameInitStage.Install)]` 中向 `GameServices.WhenReady` 登记创建，在 `PlayerSession.Ended` 上清掉玩家数据；持有成长服务 `IGrowthService` 与每日签到服务 `IDailyRewardService`。界面和玩法只认服务的事件与数据，不直接碰协议类型；`JunoFramework.Gameplay` 不引用 `JunoFramework.Protocol`，协议收发集中在 `JunoFramework.Gameplay.Service`。
- 公共示例层的各个窗口与场景都按同一套约定组织：进入场景时加载本场景资源，窗口从界面系统打开，数据从服务与事件来，离开时统一释放。理解这条链路后，替换任何一个示例模块都可以照同样的骨架来，不必改动框架底层；资源的加载与释放跟着场景和窗口的生命周期走，用完即放就不会留下悬空引用。

界面与玩法的约定保持一致：数据从事件来，窗口只管显示与把用户操作翻译成服务请求，场景入口负责拿资源与切场景；测试也按真实入口走一遍打开窗口、点击按钮、切换场景与领取奖励的流程，因此改动任何一个示例模块后，都可以用冒烟测试确认整条链路没有断开。

## 5. 输入、相机、画质与音频

- 输入 `GameInput`（Input System，只用新的）：玩法动作、输入拦截与放开、指针、触屏控件（固定摇杆、转镜头区域、按钮）、镜头输入、返回键与暂停键；入口在框架，玩法动作对应什么由数据与游戏层决定。检查菜单 `JunoFramework/检查/输入规矩`。
- 相机与画质：Cinemachine 与 `CameraFit` 分工（镜头输入、画面区域适配）；`GameQuality` 画质分档（数据驱动、默认档、渲染比例、界面相机结构、SSAO 开关）；检查菜单 `JunoFramework/检查/画质规矩`。
- 音频 `GameAudio`：界面音效、3D 音效与循环音、环境声、音乐（各自池与上限）、唯一听者；`SoundEmitter` 场景声源；音效表 `Assets/Data/Audio/Sounds.asset`；声音文件夹按 `Short` / `Long` / `Ambience` / `Music` 分类并自动套用导入设置；检查菜单 `JunoFramework/检查/声音规矩`，整理菜单 `JunoFramework/资源/整理声音导入设置`。

## 6. 表格、文字与多语言

- 表格：`Tables/Datas/*.xlsx` 是源文件，用 `Tools/Luban`（需要 .NET 8）转换，菜单 `JunoFramework/资源/转换表格`；转换前先检查，只写有变化的文件并删除多出来的文件；生成读表代码到 `Assets/Scripts/Game/Generated/Tables/`、数据到 `Assets/Data/Tables/`，以及给服务器的导出 `ServerExport/Tables/`。运行时由 `GameTables` 读表；表格数据在 `Config` 分组，可随资源热更。`Tools/edit_text.py` 可在不开 Excel 时改文本表。
- 服务器字段与版本：只给服务器用的表或字段在表格里标 `s` 分组（例如玩法奖励表只导给服务器）；表格版本在 `Tables/Datas/Version.xlsx`，登录请求与回复各带一份，对不上时两边打警告、不拦登录。
- 文本与多语言：`Tables/Datas/Text.xlsx` 按模块分 sheet，一种语言一列；启动阶段文字另存到 `Assets/Data/Text/BootTexts.json`；运行时 `GameText`、`TextKey`、`UiLocalizedText` 绑定显示。文字与表格都走同一条转换管线：改源文件后在 Unity 里转换，生成代码与数据随资源热更；只给服务器用的数据不进客户端包。`Tools/make_font.py` 从思源黑体（`ArtSource/Fonts/`）生成固定字重字体：`JunoFrameworkSans-Boot.ttf`（随包启动）、`JunoFrameworkSans-Main.ttf`（主字体）、`JunoFrameworkSans-CJK.ttf`（中文补充）；收集的字在 `Tools/font_ui_chars.txt` 与 `font_extra_chars.txt`，菜单 `JunoFramework/资源/收集界面用到的字` 可更新固定字表。加一种语言需给文本表加列、补字形并登记语言。

表格与文本的转换都尽量做到幂等：只写有变化的文件，重复运行结果一致，生成的代码与数据可以放进版本库直接对比。改动源文件后先转换再进 Play，客户端与服务器读同一份导出的数据，登录时对表格版本各打一次警告，方便发现两边版本不同步的问题。

## 7. 网络、登录与服务器

- 网络 `GameConnection`（`JunoFramework.Game.Net`，`GameServices.Net`，热更程序集）：所有平台都走 WebSocket + Protobuf；`Tools/protoc` 把 `Protocol/*.proto` 转成 C#（生成代码在 `Assets/Scripts/Shared/Protocol/`）。请求 / 回复、断线自动重连、重连后重发与按请求编号去重、会话令牌与恢复会话、被踢下线通知；业务请求编号从 1 递增，推送编号为 0；只有登录时才建立连接。
- 协议规则：`Protocol/` 下的 `.proto` 文件使用 `junoframework.*` 命名（如 `package junoframework.login;`、`option (junoframework.msg_id) = …;`、`option (junoframework.msg_id_base) = …;`），命名空间为 `JunoFramework.Protocol.*`；服务器自己的模块存档消息使用 `junoframework.save.*`。只加字段、不改已有编号与类型，删掉的字段写 `reserved`；任何协议改动都要把 `Protocol/VERSION` 加一，客户端与服务器同期发新版本（握手只接受相同协议版本）；协议改动不能热更，热更构建与出包前检查会拦下。检查菜单 `JunoFramework/检查/协议规矩`。
- 共用规则与玩家数据：`Assets/Scripts/Shared/Rules/`（`JunoFramework.Shared`）放两边都编的规则（账号名 `AccountName`、成长计算 `GrowthMath`、整数运算 `IntMath`、共用测试数据 `SharedRuleCases`）。玩家数据 `PlayerData` 只留框架字段，各模块的那份放在 `modules` 里按编号分发（`PlayerDataParts` / `PlayerDataFeed`）；登录、恢复会话与服务器推送的全量都走这条结构。协议与规则两边永远同源，避免客户端和服务器对同一条规则各算一套。
- 登录与账号 SDK：`LoginFlow` 管登录生命周期，`PlayerSession` 保存当前玩家；账号密码登录第一次使用自动注册、之后校验密码。账号 SDK 通过 `NativeBridge` 暴露，`NativeLoginSdk` 包装真实 SDK，`FakeLoginSdk` 只在 Editor 与开发包可用；`SdkAccountWatcher` 跟踪 SDK 切换账号，`SdkRoleReporter` 上报角色信息。本仓库自带的 SDK 渠道名是 `junoframework`，游戏内账号前缀是 `junoframework:`（例如 `junoframework:10001`）。接入真实渠道时替换原生 SDK 与验证器即可。
- 同一仓库的服务器与同步：`server/` 与 `client/` 相邻放在同一个仓库。两边都要的代码只在 `client/` 里改：协议（`Protocol/`）、共用规则与协议生成代码（`Assets/Scripts/Shared/`）、表格（`Tables/`）；`server/shared/` 是同步过去的只读副本，含共用代码与 `ServerExport/` 的服务器读表代码和数据。同步命令在 `server/` 下执行：`dotnet run tools/sync-from-client.cs`，只检查用 `-- --check`。同步会同时生成逻辑模块的存档消息代码，并写 `shared/SOURCE.txt`（来源客户端提交）与 `MANIFEST.txt`（每个文件的 SHA-256）；逻辑工程下的 `SAVES_MANIFEST.txt` 记录存档消息与生成文件的 SHA-256，两份清单都在编译时核对，被手改会编译失败。
- 默认路径与环境变量：客户端默认到相对 `client/` 的 `../server` 找服务器，可用环境变量 `JUNOFRAMEWORK_SERVER_DIR` 覆盖；服务器状态和日志在 `Library/JunoFramework/GameServer.json` 与同目录的 `GameServer.log`，自动启动偏好键为 `JunoFramework.GameServerAutoStart`。服务器默认到相对 `server/` 的 `../client` 找客户端，可用环境变量 `JUNOFRAMEWORK_CLIENT_DIR` 覆盖。菜单 `JunoFramework/服务器/启动游戏服务器` 会先检查并同步 `shared/`，再以开发模式启动服务器；停止与状态也有对应菜单。未纳入 git 的目录同步时 `shared/SOURCE.txt` 记 `client_commit: unknown`；放进 git 后重新同步会记录真实提交号。

网络、登录与服务器这三块是连在一起的：客户端只通过 `GameConnection` 说话，业务服务把回复翻译成事件，界面不碰协议；服务器侧用同一份协议与规则，并把玩家数据按模块存档。排查联调问题时，先确认协议版本、共用代码同步情况与服务器日志，再查具体业务。

联调时建议先只改客户端能独立验证的部分，再动协议与服务器；协议一旦改动就要同步更新客户端与服务器并一起发版本，避免两边握手版本不一致。把服务器当作一个独立的进程来排查：先确认它在开发模式下启动、`shared/` 已同步、日志里没有协议或表格版本警告，再检查具体请求的处理结果。

## 8. 原生与 SDK

- `NativeBridge`：登录、广告等跨平台桥接；`NativeSdk` 按平台选择 Android / iOS / Null 实现。框架在原生侧只负责桥接与统一接口，具体渠道逻辑放在可替换的驱动里。
- Android：`Assets/Plugins/Android/` 下有 `JunoFrameworkPlatform.androidlib`（框架自己的 Java 代码：返回键转发等）与 `JunoFrameworkSdk.androidlib`（账号 SDK 样板，可换成渠道 SDK）。原生返回键默认不进包；检查菜单 `JunoFramework/检查/SDK 的 Java 代码`。
- iOS：`Assets/Plugins/iOS/JunoFrameworkSdk.mm` 存根（未完整验证，需要 Mac 与 Xcode 自行接入）。
- WebGL：`Assets/Plugins/WebGL/` 下有三个 jslib：`JunoFrameworkSocket`（WebSocket）、`JunoFrameworkAudio`（声音解锁）、`JunoFrameworkAppUpdate`（打开网址与刷新页面）。
- 广告接口预留（`JunoFramework.Game.Ads`）；接真实 SDK 时按 `NativeBridge` 与验证器扩展点接入。

原生桥接与账号 SDK 只定义统一接口，具体渠道实现放在可替换的驱动里；没有真实 SDK 时可以在编辑器与开发包里使用假实现跑通登录流程，接入真实渠道时再替换原生库与验证器，不需要改动上层的登录界面与业务服务。

## 9. 模块化、产品与构建

- 框架默认模块：`core`、`protocol`、`tables`、`dev`、`tests-framework`（写在 `JunoFrameworkModuleCatalog`，不进项目 JSON）。
- 项目配置 `client/ProjectSettings/JunoFrameworkModules.json`（`schemaVersion: 2`）用 `modules[]`、`products[]`、`developmentProducts`、`hotOrder`、`codeRules` 声明模块、产品、热更顺序与代码规矩；模块化细节见 [modules/modularity-and-build.md](modules/modularity-and-build.md)。
- 本仓库的模块覆盖服务、玩法、场景、测试、应用更新、原生、网络传输、登录、网络、广告十项；产品含四个出包产品（`offline-windows`、`online-windows`、`online-android`、`online-webgl`）、`test-windows-web` 与八个 `l2-*` 夹具产品；`developmentProducts` 列四个出包产品。
- `ModuleResolver` → `BuildPlan` 生成确定性的构建计划（同一输入两次输出逐字节相同）；出包、Addressables、热更顺序、分发、检查、测试 profile 都读它。配置不合法、缺字段、依赖或平台不符时，构建、菜单与命令行直接停下并给出规则 ID 与修改建议。之所以把模块与产品声明收在一份 JSON 里，是为了让加删能力、换平台或改分发方式只改配置，不必去动框架源码。
- 构建入口：`ProductBuildRunner` / `ProductBuildCli`；`CodeBuild`（热更代码准备、HybridCLR）、`AddressablesBuild`、`PlayerBuild`；构建前检查覆盖签名、版本要求、key、分组 / 图集、缺字、分发方式等；`BuildArtifactAudit` 审计包内容与能力裁剪。产物在 `Builds/<平台>/`，远程内容在 `ServerData/<平台>/`（发布根 `ServerData/Release/<product>/<platform>/`）。

### 9.1 `JunoFrameworkModules.json` 字段表

顶层字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `schemaVersion` | 数字 | 配置格式版本，当前为 `2`（旧版 schema 的升级要求见 [modules/modularity-and-build.md](modules/modularity-and-build.md)）。 |
| `modules` | 数组 | 模块声明列表，可加删；默认模块 `core`、`protocol`、`tables`、`dev`、`tests-framework` 由框架提供，不需要写进数组。每个模块可声明：`id`（唯一名）、`displayName`、`assemblies`（随包程序集）、`hotAssemblies`（热更程序集）、`residentGroups`（常驻 Addressables 分组）、`onDemandGroups`（按需分组）、`tests`（测试程序集）、`testOnly`（只用于测试/开发产品）、`providesCapabilities`（提供的能力名）、`requires`（依赖模块 id）、`platforms`（支持平台；不写表示不限）、`nativePlugins`（`path` + `platforms`）、`probeAssemblies` / `probeNamespaces` / `probeTypes`（能力探测入口）与 `l3Strip`（测试过滤标记，见 9.3）。 |
| `products` | 数组 | 产品声明列表；每个产品声明 `id`、`platform`、`scriptingBackend`、`distribution`（`Web` / `Mobile` / `Standalone`）、`update`（`None` / `Resources` / `CodeAndResources`）、`offlineGameplay`、`testProfile`、`modules`（启用的模块 id）、`capabilities`（要求具备的能力）与 `expectedSkip`（预期跳过的测试项）。 |
| `developmentProducts` | 字符串数组 | 允许出开发包的产品 id；本仓库为四个出包产品（`offline-windows`、`online-windows`、`online-android`、`online-webgl`）。 |
| `hotOrder` | 数组 | 热更程序集加载顺序（`name` + `devOnly`）；被引用的程序集要排在引用者前面；`devOnly: true` 的项只在开发包加载。 |
| `codeRules` | 对象 | 代码规矩：`protocolFreeAssemblies`（不引用协议的程序集）、`gameLayerFolder`（游戏层目录）、`gameLayerUntilSplit`（按游戏层规矩检查的测试程序集）。 |

> 字段值写错、模块依赖缺失、平台或后端不符、产品引用了不存在的模块时，`ModuleResolver` 会停下并给出规则 ID 与修改建议；按提示改 `JunoFrameworkModules.json`（模块化细节见 [modules/modularity-and-build.md](modules/modularity-and-build.md)）。

为方便理解，可以把模块与产品的配置关系记成两层：`modules` 声明“这个能力需要哪些程序集、分组、测试、依赖与平台”，`products` 声明“某个产品要哪些模块、具备哪些能力、用什么分发与更新方式、预期跳过哪些测试”。产品只引用模块 id，不直接写程序集名；模块之间的依赖由 `requires` 表达，热更程序集顺序由 `hotOrder` 单独列出。修改配置时先想清楚改动落在哪一层：新增能力通常先在 `modules` 声明模块，再把它加入需要的产品；调整测试范围改 `testProfile` 与 `expectedSkip`；改分发或更新策略只改产品字段。不要为了让某一项检查通过而删掉产品需要的模块或能力，也不要手工修改生成的能力表，应按菜单提示重新生成并跑模块解析与检查。

### 9.2 改法示例

1. **给产品加一个模块**：在 `modules` 里确认模块已声明，把模块 id 加入 `products[].modules`，`requires` 里列出它依赖的模块；若模块带热更程序集，按依赖顺序写进 `hotOrder`（被引用的在前，`devOnly` 按是否需要进产品包标注）。例如给 `online-android` 加广告：在 `online-android.modules` 追加 `game-ads`（它依赖 `core`，已包含），保存后重新生成资源路径清单并跑检查。
2. **改分发方式或更新方式**：改产品的 `distribution`（`Web` / `Mobile` / `Standalone`）与 `update`（`None` / `Resources` / `CodeAndResources`），同时确认 `modules` 里的模块与分组符合第 3.4 节的分发表；`update` 必须与 `distribution` 和平台匹配。
3. **加一个产品（例如测试产品）**：复制现有产品改 `id`，按需要改 `platform` / `scriptingBackend` / `distribution` / `update` / `testProfile`（`FrameworkOnly` 或 `Full`）/ `modules` / `capabilities` / `expectedSkip`；如果要出开发包，再把它加进 `developmentProducts`。只改 `codeRules` 时只影响代码规矩检查，不影响构建计划中的模块与分组。

### 9.3 配置夹具与内容预算

- **8 个 `l2-*` 夹具产品**：`l2-appupdate-off`、`l2-appupdate-on`、`l2-appupdate-webgl-off`、`l2-appupdate-webgl-on`、`l2-login-only`、`l2-net-only`、`l2-ads-off`、`l2-ads-on`。它们是模块化与能力开关的测试夹具（成对的 on/off 目标用来验证应用更新、登录、网络、广告的启用与裁剪），只给模块解析与检查测试使用，不参与正式产品发布，也不在 `developmentProducts` 里。
- **`l3Strip`**：模块上的布尔标记（本仓库标在 `game-scenes` 与 `game-tests` 两个模块）。启用 L3 测试过滤时，这些模块及其分组、能力会从构建计划里去掉并记一条 `MOD-L3-STRIP` 警告；正常产品（`testProfile: Full`）不过滤。
- **`testProfile`**：产品的测试范围名：`FrameworkOnly` 只跑框架测试，`Full` 跑框架与游戏层测试。
- **`expectedSkip`**：该产品预期跳过的测试项（按日志标签前缀列出，例如离线产品 `offline-windows` 跳过 `[AudioSmokeTest]`、`[HotUpdateFlowSmokeTest]`、`[NetSmokeTest]`、`[RemoteContentSmokeTest]`、`[ScreenSmokeTest]`），供冒烟测试汇总核对产品能力缺口造成的跳过。默认需要显式开启才运行的组（例如拨动整台开发服务器时间的每日签到组）在汇总里单独列为跳过，不计入 `expectedSkip` 核对。
- **`JunoFrameworkContentBudget.json`**（`client/ProjectSettings/JunoFrameworkContentBudget.json`）：内容预算配置，构建后按 bundle 大小只警告、不阻断构建。字段：`schemaVersion`（当前 1）、`warnBytes`（阈值字节数，默认 80 MB = `83886080`）、`groupPrefixes`（受监视的组名前缀；本仓库为空，即不监视任何组）、`exemptGroupPrefixes`（豁免前缀，本仓库为 `Scene_`）、`exemptGroups`（豁免完整组名，本仓库为 `Shared_Shaders`）；`Patch_` 开头的补丁组由代码固定排除。配置缺失或非法时按默认值（80 MB、不监视任何组）继续并打降级警告。

配置改动后的验证顺序：先保存 `JunoFrameworkModules.json` 或 `JunoFrameworkContentBudget.json`，再在工具面板或菜单里重新生成资源路径清单；随后跑代码规矩、模块解析检查与出包前检查。模块解析报错时会给出规则编号、涉及的模块或产品以及修改建议，按提示改配置即可；不确定某个改动会影响哪些产品时，可以先看构建计划里的产品清单、模块闭包与能力集合，确认后再出包。

## 10. 开发与调试工具与内置工具链

### 10.1 开发者面板与性能工具

- 开发者面板只在开发包与 Editor：画面右上角 DEV；看不到时在左上角 2 秒内连点 5 下，或按键盘 `` ` `` 键打开。分组随模块变化，常用的有 Status、Tests & Scenes、Screen & Graphics、Input、Audio、Server Time、Benchmarks、Gameplay、Login & SDK、Network。
- Perf HUD 默认关，在 DEV → Status 或启动参数 `-perfHud=1` 打开；`-perfLog=30` 每 30 秒写一行 `[Perf]`，用 `python -I Tools/perf_log.py <日志> -o perf.csv` 转换；巡检与测量工具在 DEV → Benchmarks。

### 10.2 测试

- 本仓库自带测试程序集 `JunoFramework.Tests.Framework`（框架冒烟与运行器 `SmokeTestRunner`、`TestSuiteRegistry`、测试替身、性能工具）、`JunoFramework.Tests.Framework.Net`（网络组）与 `JunoFramework.Tests.Gameplay`（登录、成长、签到、打靶、输入、相机、画质、声音等公共流程测试）。测试按真实入口走流程，不只测实现细节。
- 运行冒烟测试：从 Boot 启动，停在登录界面、不要先登录；DEV → Tests & Scenes → Run Smoke Tests。运行器先切到 `Test/SampleScene` 跑自动测试，再按固定顺序跑其余组，最后弹出汇总并打一行 `[SmokeTestRunner] SUMMARY`。每次启动只能跑一次；一组超时会停下并标出卡住的组。
- 需要服务器的组：Login、Sdk、Growth、Net 需要游戏服务器处于开发模式（Editor 里默认随进 Play 自动启动）。每日签到（DailyReward）组会拨动整台开发服务器的业务时间，因此默认跳过（运行器加启动参数 `-allowServerTimeShift`、网页用网址参数 `?allowServerTimeShift` 才运行，且应在专用开发服务器或没有其它环境连接时单独运行），结束或异常时都会还原。跑整套时同一台服务器一次只跑一个环境。冒烟测试用的账号与口令是测试代码中 `PublicTestAccounts` 定义的公开合成常量，仅用于本机开发服务器，不是线上默认凭据。Console 里会有故意触发的红字、黄字，是否通过只看汇总行或弹框（`ALL OK` 对 `PROBLEMS FOUND`）。
- 设备上运行：开发包加启动参数 `-runSmokeTests`（WebGL 用 `?runSmokeTests`）；Windows 包可加 `-quitAfterSmokeTests`，退出码 0 表示全部通过；只跑网络组用 `-runNetSmokeTest`。正式包没有开发者面板与测试。
- 编辑器检查与正反例：出包前检查与单项检查在 `JunoFramework/检查/…`；只读的正反例工具在 `JunoFramework/自检工具/…`。`Assets/Scripts/Tests/Generated/` 下的能力表由模块配置生成，改 `providesCapabilities` 后要按菜单提示重新生成。

### 10.3 Roslyn 分析器

- `Assets/Scripts/Analyzers/JunoFramework.Analyzers.dll` 是编译期规则程序集，源码工程在 `Tools/Roslyn/`（分析器工程、验证工程、样例、说明与哈希文件）。
- 规则包括：命名空间约定（`PQ1003`）、async 安全（`PQ1002`）、静态可变状态登记（`PQ1001`）、`[AllocCritical]` 方法里的装箱 / 闭包等问题（`PQ600`、`PQ601`）等。
- 改分析器源码后重建与核对（在 `client/` 下）：`python -I Tools/Roslyn/build.py build` 编译并更新 DLL、对应 `.meta` 的 `userData` 与哈希；`python -I Tools/Roslyn/build.py check` 核对源码、DLL、`.meta` 与哈希是否一致，并按文件系统扫描 `Assets/` 下的 asmdef / asmref 引用（不依赖 git）。
- 新的静态状态类型登记到 `Tools/Roslyn/JunoFramework.Analyzers/StaticStateRegistry.cs`；生成到 `Generated/` 之外的输出登记到 `GeneratedCodeRegistry.cs`；改完重新构建分析器。分析器只在编译期工作，不进任何安装包；规则报错时按提示改代码或补登记，而不是关掉规则。

### 10.4 内置工具链

`client/Tools/` 提供运行与内容制作所需的内置工具链：

| 工具 | 用途 | 依赖 |
|---|---|---|
| `Luban/`、`protoc/` | 表格转换 / 协议转换 | .NET 8；仅 Windows 版 protoc |
| `serve_webgl.py`、`perf_log.py`、`content_sign.py` | WebGL 本地服务器 / 性能日志转 CSV / 内容签名与审计 | Python 3 |
| `make_font.py` + 字表、`edit_text.py` | 生成字体 / 文本表编辑 | fonttools；openpyxl（普通 Python） |
| `Roslyn/` | 分析器工程、构建脚本与核对工具 | .NET SDK、NuGet |

`client/Tools/` 只包含上面这些运行与内容制作工具。

开发与调试工具和测试只存在于 Editor 和开发包，正式包不会带上；因此可以放心用它们验证改动，同时不要把测试或开发者功能写进正式流程。检查工具与正反例用于守住边界，不替代真实运行验证；每次提交前以冒烟测试与出包前检查的结果为准。

排查问题时通常按“日志 → 状态面板 → 单项检查”的顺序：先看 Console 或设备日志里的标签与完整错误，再打开开发者面板确认当前模块、服务器与资源加载状态，最后用对应的单项检查缩小范围。检查失败时先修根因再重跑，不要为了通过而关闭检查或跳过步骤；改完代码、资源或配置后，重新跑一次冒烟测试与出包前检查，确认改动没有影响其他模块。

## 11. 作为新项目起点

本仓库可以直接当起始工程：保留或替换公共示例层，改成本项目自己的游戏。框架层、公共示例层和服务器都已经放好，开箱即可运行与测试；逐文件替换步骤另见 [recipes/replacing-demo.md](recipes/replacing-demo.md)。

开始改造时建议保留一份可对照的基线：先跑通现有示例流程与冒烟测试，确认环境无误，再逐块替换。每替换一块都重新转换表格或协议、重新生成资源路径清单并跑检查，出问题时能马上知道是哪一步引入的；如果某个示例模块暂时不需要，可以先从产品配置里移除对应模块，再清理场景、分组与表格引用，最后用出包前检查确认没有残留的依赖。

改造过程中不要一次删掉所有示例：先让新入口与新场景跑通，再逐块移除旧的界面、资源、表格、协议与测试，每移除一块就转换一次、生成一次资源路径清单并跑检查。这样做的好处是，出现报错时能判断是哪一个改动引入的；如果替换中途需要暂停，也能保留一条仍然可运行的链路。遇到不确定的删除范围时，先保留旧代码并从配置里摘掉入口，等新内容稳定后再清理代码与资源；所有示例代码都按公开接口与统一服务编写，保留它们不会阻碍你接入自己的内容。

1. **改产品标识与全局设置**：Player Settings 的公司名、产品名、包名；`SystemSettings.asset` 的服务器地址、屏幕模式、下载与语言；Addressables 的 Production profile 远程地址；版本要求与签名配置文件（`JunoFrameworkAppUpdate.json`、`JunoFrameworkContentSigning.json`）。
2. **保留或替换公共示例层**：`Assets/Scripts/Gameplay/` 下的登录、主界面、成长、每日签到、PlayScene、TargetPractice 都是示例层。要保留就改界面、数值表与文案；要替换则提供自己的场景与场景入口（沿用 `Scene/Login`、`Scene/Main` 时保留 key 与 `Preload_Login` / `Preload_Main` label），更新 `Config/MainEntries`，并按 `GameplayServices` 的方式登记自己的服务。协议、表格与服务器模块（登记在 `ServerModules`）同步替换或扩展。保留与替换可以只做一部分，例如保留登录与主界面、只换打靶为自己的关卡。
3. **改模块与产品配置**：`ProjectSettings/JunoFrameworkModules.json` 的 `hotOrder`（被引用的在前）、各模块的 `residentGroups` / `onDemandGroups`、`codeRules.protocolFreeAssemblies`、`products` 与 `developmentProducts`。删改场景、分组或标签后把配置里的引用一起改掉，否则构建前检查会拦下。
4. **调整分析器登记**：`StaticStateRegistry.cs` 中登记的是本仓库公共层类型，换成自己的类型（或删除）后运行 `python -I Tools/Roslyn/build.py build` 与 `check`。自己的生成器输出放 `Generated/` 并带 `<auto-generated>` 文件头；例外登记在 `GeneratedCodeRegistry.cs`。
5. **改工具与菜单**：保留 `JunoFramework/` 菜单根最省事；要换自己的菜单根，需要同步改菜单常量、工具清单与相关检查。新建源文件后按需重新生成 `AssetKeys` / `AssetLabels`。
6. **重生成资源路径清单并检查**：菜单 `JunoFramework/资源/生成稳定资源路径清单` 生成 `ProjectSettings/JunoFrameworkResourcePaths.json`；然后跑 `JunoFramework/检查/代码规矩`、出包前检查、正反例工具与冒烟测试。
7. **服务器**：如需改名或精简 `server/`，保持 `JunoFramework.Server.sln` 与四个项目（`JunoFramework.Server`、`.Server.Logic`、`.Shared`、`.Server.Tests`）的引用一致，同时保持 `sync-from-client.cs` 与客户端 `GameServer` 的默认路径（`../server`、`../client`）、环境变量与菜单名称一致；改完先同步，再跑服务器单元测试与客户端联调。这一步不是必须的：保留默认名字与路径即可直接开发。
8. **验证**：从 Boot 按 Play，能走通登录 → 主界面 → 成长 / 签到 → 打靶；冒烟测试与出包前检查通过；改过协议或表格后两边版本一致、`shared/` 已同步。

完成替换或改造后，不要只看“编译通过”就结束：至少再从 Boot 走一遍登录、主界面、自己的入口与返回流程，跑一次冒烟测试与正式包内容检查，确认没有残留的示例入口、失效的 key 或孤立的资源。如果项目有服务器模块改动，先在 `server/` 下同步共用代码并运行单元测试，再回到客户端联调；如果改了表格或协议，确认客户端与服务器的版本一起更新。保留一套可以随时运行的最小检查顺序，后续每次改玩法内容都按同一顺序验证，发现回归时会更容易定位是哪一层被影响。

## 12. 术语表

完整术语表见 [glossary.md](glossary.md)；这里列出理解架构最常用的术语。

- **随包 / 热更**：装在安装包里、改了要出新安装包的代码或资源 / 可通过资源包更新的代码或资源。
- **全程作用域**：`Services` 持有的全局生命周期对象。
- **分组 / key / label**：Addressables 的资源分组、资源名与预加载标签。
- **场景流程**：`SceneFlow`、`SceneLoader`、`LoginFlow`、`QuitFlow` 的总称。
- **分发方式**：A 网页式（`Web`）/ B 移动式（`Mobile`）/ C 单机式（`Standalone`）。
- **常驻层 / 按需层**：登录、主界面要用的内容 / 用到时才下载的内容。
- **热更构建**：与发版存档比较、只打变化内容和补丁的构建。
- **业务时间**：服务器时钟加开发偏移得到的逻辑时间，用于换天等按时间变化的规则；客户端不按本地钟自己换。
- **内容签名**：对发布根与补丁材料的签名、验签与审计链路（`content_sign.py`）。
- **对局编号**：开始一局玩法时服务器发的编号，结算领奖时带上，保证同一局只领一次。
- **内置工具链**：`client/Tools/` 下随仓库分发的工具与脚本（见第 10.4 节）。

## 13. 服务器架构摘要

服务器工程在 `server/`，面向本机开发与测包，使用 C# / .NET 10，详细配置、日志、开发指令与接口说明见 [server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md)，部署边界见 [server-production.md](server-production.md)。

- 四个项目：`src/JunoFramework.Server`（宿主，net10.0：Kestrel + WebSocket 的 `/ws` 与 `/health`、SDK 账号接口 `/sdk/*`、连接管理、一个逻辑线程、配置、日志与 SQLite 存储）、`src/JunoFramework.Server.Logic`（业务核心：会话、握手、请求去重 `GameLogic`，登录、玩家、成长、每日签到、SDK 账号模块；纯 C#，不碰网络、线程与数据库）、`src/JunoFramework.Shared`（编译 `shared/` 下的共用代码并核对清单）、`tests/JunoFramework.Server.Tests`（xUnit 单元测试，用假连接、手动时钟、内存存储与临时文件 SQLite）。
- 协议与连接：客户端所有平台都连 `/ws`；Protobuf 消息与客户端同源；服务器只接受与自身相同的协议版本；握手、恢复会话、心跳、踢下线与开发指令使用请求编号 0；业务请求带编号，断线重连后按编号去重并回放原回复，回放后再推一次全量同步。
- 业务核心：所有业务在一个逻辑线程上按顺序执行，不加锁；模块在构造函数里登记请求处理函数与开发指令；玩家数据按模块分存档存进 `player_modules`，每个模块在自己的文件夹里写存档消息 `.proto`（`package junoframework.save.<模块>;`），由同步工具生成代码并按 `SAVES_MANIFEST.txt` 在编译时核对。业务时间由 `ServerTime` 管理并按配置换天；到点由服务器给在线玩家推全量（`PlayerSync`，带原因），客户端不自己换天。需要等外部结果的请求用 `RequestContext.ReplyAfter` 分两段处理，不阻塞逻辑线程；网络、线程与存储留在宿主，业务逻辑保持纯 C#，便于测试与复用。
- 数据与运行：开发时用 SQLite，玩家数据在 `src/JunoFramework.Server/Data/players.db`（框架字段 + 按模块的 `player_modules`），SDK 账号在 `sdk_accounts.db`；默认监听 `http://127.0.0.1:59339`，开发模式由 `--environment Development` 开启（正式配置需要配置令牌签名密钥）。日志每天一个文件写在 `Logs/server-*.log`。
- 常用命令（在 `server/` 下）：`dotnet run tools/sync-from-client.cs`（同步）、`dotnet run --project src/JunoFramework.Server -- --environment Development`（开发模式启动）、`dotnet test tests/JunoFramework.Server.Tests`（单元测试）。平时由客户端菜单 `JunoFramework/服务器/启动游戏服务器` 自动同步并启动。

服务器与本机开发环境的默认约定保持简单直接：默认监听本机地址、使用 SQLite 文件存储、开发模式自动生成令牌密钥并开放开发指令；这些设计让本地联调不需要额外部署依赖，也意味着正式上线前需要按部署边界自行补齐域名、证书、数据库与密钥管理。

## 14. 文档索引

这一节把仓库里的公开文档按阅读顺序和主题集中列出，方便从架构文档直接跳到操作手册、模块说明或专题文档。第一次接触时建议先读 [getting-started.md](getting-started.md)，把工程导入并跑通示例；再读 [manual.md](manual.md) 完成日常开发；想理解某个系统为什么这样设计时，从 [modules/](modules/) 的模块说明读到 [decisions/](decisions/) 的决策记录；需要替换示例玩法、补测试、发布签名或上线部署时，再查配方与专题文档。文档之间出现不一致时，以代码、配置与实际检查结果为准，并把发现记录下来，方便后续更新文档。

- **入口与导航**：[README.md](../README.md) 是仓库总览与环境要求；[highlights.md](highlights.md) 按模块概括这套框架解决的问题与看点；[glossary.md](glossary.md) 解释架构、手册与模块页共用的术语；[getting-started.md](getting-started.md) 给出从零导入的检查点、期望日志与首次导入错误表；[manual.md](manual.md) 按“我要做什么”组织日常开发、表格与协议、资源与界面、出包、热更、发布与常见问题。
- **模块与决策**：[modules/](modules/) 按职责说明每个模块的程序集与代码位置、关键入口、扩展步骤、测试方式与性能限制，包含启动与场景、资源与热更、界面系统、网络与登录、表格、文字与多语言、输入、相机、渲染与画质、音频、模块化与构建、公共示例层、测试与开发工具、服务器实现；[decisions/](decisions/) 按“问题与背景、候选与取舍、验证环境与方法、结论、代价与限制、可复现步骤”记录图集格式、音频压缩、资源分组与热更、事件与服务、输入与渲染、性能与内存、模块化与确定性构建、协议、表格与服务器、测试与验证等关键取舍。
- **配方与专题**：[recipes/replacing-demo.md](recipes/replacing-demo.md) 逐文件说明怎样替换公共示例层；[recipes/adding-smoke-test.md](recipes/adding-smoke-test.md) 说明怎样新增一组冒烟测试；[release-signing.md](release-signing.md) 说明发布密钥、`productionKeyId`、签名、审计与轮换；[platforms.md](platforms.md) 给出各平台的支持与未验证边界；[server-production.md](server-production.md) 说明服务器参考实现的生产部署边界、上线清单与可观测性扩展点；[license.md](license.md) 用白话解释许可与第三方署名；[resource-loading-handbook/index.html](resource-loading-handbook/index.html) 是结合 Addressables 的资源加载学习手册。
- **服务器与仓库文件**：[server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md) 说明服务器目录、配置、日志、开发指令、同步与 SDK 账号接口；[CONTRIBUTING.md](../CONTRIBUTING.md) 说明贡献与使用约定（不接受外部提交）、问题反馈与安全渠道；[SECURITY.md](../SECURITY.md) 说明安全问题的私密报告渠道、支持范围与开发服务器限制；[CHANGELOG.md](../CHANGELOG.md) 记录公开版本变化；[LICENSE](../LICENSE) 与 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md) 是许可原文与第三方组件清单。

按角色阅读时，新项目开发者可以从起步指引开始，先跑通示例，再读手册第 7 节与替换配方；框架维护者可以从架构第 1 节与第 9 节进入模块与决策页；发布负责人可以先看发布签名、平台边界与服务器部署边界；第一次接入服务器时按服务器文档与协议、表格、服务器决策记录联调。每一篇模块页末尾都列出相关文档，便于继续跳转；如果文档只讲到概念而你需要具体命令或菜单，回到操作手册与对应模块页即可。

文档的分工也值得说明：架构本文负责讲清“有哪些部分组成、为什么这样划分、主要流程与配置约定”，不重复抄写操作步骤与字段细节；模块页负责讲每个系统的职责、代码位置、扩展步骤与限制；决策记录负责讲候选方案、验证方法与取舍理由；操作手册与起步指引负责实际使用的命令、菜单与排错；配方与专题负责具体任务与发布边界。阅读时如果发现某个细节在某一页没有展开，就按该页给出的链接继续查，而不是在架构页里堆叠所有操作说明。代码、配置与实际检查结果始终是最终依据；文档、配置表与模块页在同一主题上应保持一致，发现不一致时按 [CONTRIBUTING.md](../CONTRIBUTING.md) 的问题反馈方式反馈并在自己的副本里同步更新，避免同一事实在不同页面出现不同说法。
