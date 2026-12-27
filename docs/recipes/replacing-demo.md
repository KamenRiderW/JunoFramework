# 配方：把公共示例层替换成自己的游戏

这份配方按步骤把仓库自带的公共示例层（登录、主界面、成长、每日签到、打靶玩法）替换成你自己的项目内容，并给出一份可以照着做的最小可玩配置。公共示例层的结构见 [public-demo-layer.md](../modules/public-demo-layer.md)，界面、场景与场景入口的约定见 [startup-and-scenes.md](../modules/startup-and-scenes.md) 与 [ui-system.md](../modules/ui-system.md)，日常流程见 [manual.md](../manual.md) 第 7 节。

配方分两层：先按“最小可玩配置”在自己的干净工程里跑通一条“登录 → 主界面 → 自己的玩法 → 结算返回”的链路，再按“逐文件清单”清理或替换不再使用的示例代码、资源、表格、协议与服务器模块。建议每一步都保留一份能回退的副本，并在修改后按文中的检查点确认结果。

这份配方面向已经能把示例工程打开并跑起来的人；如果你还没完成首次导入，请先按 [getting-started.md](../getting-started.md) 准备好环境并走通示例流程。配方里的路径、菜单名与配置字段以当前仓库为准；不同平台上的菜单入口与文件路径一致，出包与真机相关的平台限制见 [platforms.md](../platforms.md)。配方不要求你先理解框架的全部实现，但遇到不确定的改动时，回到对应模块页面确认职责与扩展方式，比凭猜测改配置文件更稳妥。

替换之前先想清楚三件事：第一，哪些示例内容要保留、哪些要改造、哪些要完全删除。登录与主界面通常是所有项目都要用的入口，可以直接保留并改界面文案；成长与每日签到如果符合你的玩法，可以作为数值与每日奖励的基础继续改造，不符合就删除并换成自己的服务；打靶只是用来演示玩法场景骨架的小玩法，适合替换成你自己的关卡入口。第二，改动会牵动哪些资源与配置。一个界面或玩法通常同时涉及代码、预制体、场景、Addressables 分组与标签、文本表、数值表、协议、服务器模块与测试，只删代码不清理这些引用，检查就会报 key 或分组缺失；只删资源不清理配置，进入 Play 时又会找不到预制体。第三，每次改动的验证点是什么。把“能编译、能转换、能通过检查、能从 Boot 走通流程、冒烟汇总正常”拆成几个小检查点，每做完一小块就确认一次，比全部改完再排错省时得多。

这份配方给出的最小样例选择“保留成长服务作为可选的数值与奖励服务，替换打靶为自己的玩法”，原因是成长服务已为玩法结算提供对局编号与金币奖励链路，保留它可以让示例工程量更小；如果你的项目不需要等级、经验与金币，也可以按后面的完整清单把成长一并删除，只要同时处理它与其他代码的耦合点即可。无论选择哪条路径，最终目标都是让主界面只保留你项目真正需要的入口，让每个入口背后都有可运行的场景或界面，并且所有检查与冒烟结果正常。

## 开始之前

1. 准备一份可以随意修改的工作目录（复制整个仓库即可；不要直接在正式发布目录上改）。
2. 确认基线可运行：用 Unity 打开 `client/`，按 [getting-started.md](../getting-started.md) 完成首次导入、转换表格与协议、启动本机游戏服务器，从 `Assets/Scenes/Boot.unity` 按 Play，走通登录 → 主界面 → 成长 → 每日签到 → 打靶；再从右上角 DEV → Tests & Scenes → Run Smoke Tests 确认汇总为 `Smoke tests: ALL OK`。
3. 记下基线状态（版本控制提交号或目录快照），后面每一步出问题时可以对照基线定位是哪一步引入的。

## 逐文件清单

下表列出公共示例层在仓库里的全部主要落点。路径都相对于仓库根目录；删除或替换时记得连同 Unity 的 `.meta` 文件一起处理，并清理分组、key、label、表格与配置里的引用。只替换一部分时，保留的部分可以直接沿用原路径。

使用这份清单时，建议按“先配置、再场景与预制体、再代码、再表格与协议、再服务器、最后测试”的顺序读：先确认自己保留哪些功能，再从 `MainEntries.asset` 与 Addressables 分组改入口；入口确定后再清理对应的脚本、资源与数据；涉及协议与服务器时，客户端与服务器要一起改、一起转换同步；最后更新测试与界面布局用例，让自动化检查覆盖新的内容。下表每一项都写明了作用与替换或清理时的做法，实际项目中可以按自己的命名与目录结构调整，但不要遗漏同样作用的文件。

### 代码（`client/Assets/Scripts/Gameplay/`）

| 路径 | 作用 | 替换或清理时的做法 |
|---|---|---|
| `JunoFramework.Gameplay.asmdef` | 界面与玩法的随包程序集（不引用协议） | 保留；新玩法的界面与入口代码放进这个程序集 |
| `Service/JunoFramework.Gameplay.Service.asmdef` | 游戏层服务程序集（可引用协议） | 保留；游戏层服务放这里 |
| `Service/GameplayServices.cs` | 游戏层服务的持有点：在 `[GameInit(GameInitStage.Install)]` 里登记创建与清理 | 保留；把不需要的服务从字段、`Create`、`PlayerLeft`、`ResetOnLoad` 与 `IsReady` 里一起删掉 |
| `Login/LoginEntry.cs`、`Login/LoginHud.cs` | 登录场景入口与登录界面 | 保留登录流程时可改界面与文案；替换登录界面时保留 `Scene/Login` 的 key 与场景入口约定 |
| `Main/MainEntry.cs`、`Main/MainHud.cs`、`Main/MainEntries.cs`、`Main/FullDownloadEntry.cs`、`Main/PlaceholderPanel.cs` | 主场景入口、主界面、主界面入口配置、全部下载入口、占位面板 | 保留主场景时可沿用并按配置增删按钮；`MainEntry.cs` 里对成长状态条与每日签到自动弹出的引用要随服务一起调整 |
| `Growth/`（`GrowthWindow.cs`、`GrowthWindowLogic.cs`、`GrowthStatusBar.cs`、`GrowthNotices.cs`、`GrowthFormat.cs`、`GrowthTexts.cs`、`GrowthRoleReporter.cs`） | 成长窗口与表现类 | 不保留成长玩法就整目录删除；但要先处理 `GameplayEntry.cs` 的领奖行与 `MainEntry.cs` 的状态条引用（见下文“移除成长服务”说明） |
| `Growth/Service/`（`IGrowthService.cs`、`NetGrowthService.cs`、`GrowthState.cs`、`GrowthEvents.cs`、`GrowthRules.cs`、`JunoFramework.Gameplay.Service.asmref`） | 成长服务：收发成长协议、对局编号、发奖励 | 作为可选的数值与奖励服务保留最省事；删除时同步改协议、表格、服务器模块与测试 |
| `DailyReward/`（`DailyRewardWindow.cs`、`DailyRewardWindowLogic.cs`、`DailyRewardCard.cs`、`DailyRewardPopup.cs`、`DailyRewardNotices.cs`、`DailyRewardTexts.cs`） | 每日签到窗口、卡片与自动弹出 | 不保留就整目录删除；同时处理后文列出的场景、预制体、表格、协议、服务器与测试 |
| `DailyReward/Service/`（`IDailyRewardService.cs`、`NetDailyRewardService.cs`、`DailyRewardState.cs`、`DailyRewardEvents.cs`、`JunoFramework.Gameplay.Service.asmref`） | 每日签到服务 | 同上 |
| `PlayScene/GameplayEntry.cs` | 公共玩法场景入口基类：暂停、切后台自动暂停、死亡与结算窗口、返回键、领奖与退出 | 保留；新玩法的场景入口继承它。若完全移除成长服务，同时改掉 `OnEnter` 里的开局编号请求 `GameplayServices.Growth.StartGameplay` 与 `ClaimReward` / `OnRewardChanged` / `OnRewardFailed` 中引用成长服务的部分 |
| `PlayScene/GameplayChrome.cs`、`PlayScene/GameplayPausePanel.cs`、`PlayScene/GameplayDeathPanel.cs`、`PlayScene/GameplayResultPanel.cs` | 公共玩法窗口：暂停按钮、暂停面板、死亡面板、结算面板 | 保留；新玩法复用这些窗口与默认 key |
| `TargetPractice/`（`TargetPracticeEntry.cs`、`PracticeBullet.cs`、`PracticeTarget.cs`、`IHighScoreStore.cs`、`PlayerPrefsHighScoreStore.cs`） | 演示玩法“点击打靶” | 替换成自己的玩法时整目录删除，并用下方最小样例新增自己的场景入口 |
| `Editor/GameplayUiLayoutCases.cs`、`Editor/JunoFramework.Gameplay.Editor.asmdef` | 界面适配检查里登记的示例界面用例 | 保留文件；删掉已删除界面的用例（`LoginHud`、`MainHud`、`GrowthWindow`、`DailyRewardWindow`、`PlaceholderPanel`、玩法窗口与 `PracticeHud` 等），新增自己界面的用例 |

判断一个脚本“能不能删”，看它是否只被你要删除的示例内容引用：如果某个脚本只被 `Growth`、`DailyReward` 或 `TargetPractice` 目录里的代码、对应的预制体与测试引用，就可以随功能一起删除；如果它被框架入口、主界面、登录流程或你保留的公共玩法窗口引用，就要保留或改写。`GameplayEntry` 与 `PlayScene/` 下的公共窗口是很多玩法都会复用的骨架，通常应保留；`GameplayServices` 是游戏层服务的总入口，删除任何服务时都要同步更新它的字段、创建、清理与就绪判断。不要只删除 `.cs` 文件而留下 `.meta`、asmref 或 asmdef 引用，也不要把还在引用的类连同功能一起删掉，否则编译错误会堆在一起，很难分辨是哪一个删除造成的。

### 场景、预制体与数据

| 路径 | 作用 | 替换或清理时的做法 |
|---|---|---|
| `client/Assets/Scenes/Boot.unity` | 启动场景（唯一在 Build Settings 里的场景） | 保留 |
| `client/Assets/Scenes/Login.unity` | 登录场景，key `Scene/Login`，label `Preload_Login` | 保留 key 与 label；可替换场景内容 |
| `client/Assets/Scenes/Main.unity` | 主场景，key `Scene/Main`，label `Preload_Main` | 保留 key 与 label；可替换场景内容 |
| `client/Assets/Scenes/TargetPractice.unity` | 打靶玩法场景，key `Scene/TargetPractice`，label `Preload_TargetPractice` | 替换成自己的场景后删除或改名（例如 `MyGame.unity`，key `Scene/MyGame`，label `Preload_MyGame`） |
| `client/Assets/Scenes/Test/` | 测试与开发用场景（`PreloadFlowTest`、`SampleScene`、`Sandbox` 等） | 保留；其中 `Test/PreloadFlowTest` 对应 `MainEntries.asset` 里的开发入口，可按需删掉该入口 |
| `client/Assets/Prefabs/Login/LoginHud.prefab` | 登录界面预制体（key `UI/LoginHud`） | 保留登录时继续使用；替换界面时同步 key 与布局用例 |
| `client/Assets/Prefabs/Main/MainHud.prefab` | 主界面预制体（key `UI/MainHud`） | 同上 |
| `client/Assets/Prefabs/UI/GrowthWindow.prefab` | 成长窗口（key `UI/GrowthWindow`） | 删除成长玩法时删除 |
| `client/Assets/Prefabs/UI/DailyRewardWindow.prefab` | 每日签到窗口（key `UI/DailyRewardWindow`） | 删除每日签到时删除 |
| `client/Assets/Prefabs/UI/PlaceholderPanel.prefab` | 占位界面（key `UI/PlaceholderPanel`） | 可保留作占位入口，或换成自己的界面 |
| `client/Assets/Prefabs/Gameplay/GameplayChrome.prefab`、`GameplayPausePanel.prefab`、`GameplayResultPanel.prefab` | 公共玩法窗口（key `UI/GameplayChrome`、`UI/GameplayPausePanel`、`UI/GameplayResultPanel`） | 保留；新增玩法场景时确认这些 key 在预加载标签里可被预加载 |
| `client/Assets/Prefabs/TargetPractice/`（`PracticeBullet.prefab`、`PracticeHit.prefab`、`PracticeTarget.prefab`） | 打靶用对象池预制体（key `FX/PracticeBullet`、`FX/PracticeHit`、`Char/PracticeTarget`） | 删除打靶时一并删除并清理分组 |
| `client/Assets/Data/Main/MainEntries.asset` | 主界面入口配置（key `Config/MainEntries`）：成长入口列表与玩法入口列表 | 按下方最小样例修改；删掉不用的入口，新增自己的入口 |
| `client/Assets/Data/Audio/TargetPracticeSounds.asset` | 打靶玩法音效表 | 删除打靶时删除 |
| `client/Assets/Data/Audio/Sounds.asset` | 公共界面音效表 | 保留（结算与按钮音效使用） |
| `client/Assets/Data/System/SystemSettings.asset` | 服务器地址（默认 `ws://127.0.0.1:59339/ws`）、屏幕模式、语言、下载与重连参数 | 保留；按项目改服务器地址与语言 |
| `client/Assets/Data/System/GameQuality.asset` | 画质档位 | 保留 |
| `client/Assets/Data/Input/GameInput.asset`、`GameplayActions.inputactions` | 输入动作配置 | 保留；新玩法需要的动作加在这里 |
| `client/Assets/Data/Text/BootTexts.json` | 启动阶段文字 | 保留 |
| `client/Assets/Data/Tables/*.bytes` | 转换后的表格数据 | 改表格并转换后自动更新，不手改 |

场景与预制体的清理要和代码、数据的清理保持同步：Unity 会为每个资源生成 `.meta`，在编辑器里删除资源会同时移除对应的 `.meta`，如果只在文件管理器里删文件，留下的 `.meta` 或残留引用会让导入报错。删除场景或预制体后，回到 Addressables 分组窗口删除对应条目，再执行 `重新生成 Key 常量`；如果只是改场景内容而没有换 key，可以保留地址与标签，让引用它的入口继续工作。数据资产方面，`MainEntries.asset` 是主界面按钮的来源，删掉按钮时先改这里，再删被它引用的窗口或场景；`TargetPracticeSounds.asset` 只服务打靶玩法，删除打靶时可以一起删除，但公共的 `Sounds.asset` 通常仍被结算音效与界面音效使用，不要误删。

删除资源时最好在 Unity 工程窗口里操作，让编辑器同步更新 `.meta`、资源数据库与 Addressables 分组；如果你同时要替换新资源，可以先放入新资源、把入口与配置指向新资源并验证通过，再删除旧资源，这样任何时候工程里都有一条可运行的链路。删除或改名资源后，记得检查场景、预制体、配置资产与代码里的引用是否还在；`JunoFramework/资源/重新生成 Key 常量`、`Key 和分组校验` 与 `重复打包` 检查会帮你发现不少遗漏，但脚本里直接写的字符串路径或 key 仍需要自己搜索确认。对不确定是否保留的文件夹，可以先从入口与分组里摘掉，等确认不再引用后再删除磁盘文件。

### Addressables 分组与标签

- 分组文件在 `client/Assets/AddressableAssetsData/AssetGroups/`：`Boot`、`Code`、`Config`、`Common`、`UI`、`UI_Common`、`UI_FontCjk`、`UI_Loading`、`Scene_Login`、`Scene_Main`、`Scene_TargetPractice`、`Test`、`Shared_Shaders`、`Built In Data`、`Default Local Group`。
- 场景 key 与预加载标签：`Scene/Login` + `Preload_Login`、`Scene/Main` + `Preload_Main`、`Scene/TargetPractice` + `Preload_TargetPractice`；`Scene_Main` 分组里还有 `Config/MainEntries` 与 `UI/MainHud`，`Scene_TargetPractice` 分组里还有 `UI/GameplayChrome`、`UI/GameplayPausePanel`、`UI/GameplayResultPanel` 与打靶预制体。
- 替换打靶时：新场景放进新的 Addressables 分组（例如 `Scene_MyGame`）并加 address `Scene/MyGame`、label `Preload_MyGame`；把 `UI/GameplayChrome`、`UI/GameplayPausePanel`、`UI/GameplayResultPanel` 三个已有条目加上 `Preload_MyGame` 标签（它们仍在原分组里，不需要重复打包）；然后删除 `Scene_TargetPractice` 分组或其中的打靶条目。
- 改完分组后在 Unity 里等待或执行 `JunoFramework/资源/重新生成 Key 常量`，让 `AssetKeys` / `AssetLabels` 常量更新。

Addressables 的分组、key 与标签是资源加载、下载与裁剪的基础：分组决定一起打包与一起卸载的单位，key 决定代码怎样找到资源，标签决定进入场景前要预先下载与加载哪些内容。替换示例玩法时，最容易出的问题是“场景能打开但进入时报缺失 Chrome 窗口”或“检查报重复打包”，原因通常是只给新场景加了地址，却忘了把公共玩法窗口预制体打上新场景的预加载标签，或者把同一个预制体复制进了两个分组。正确做法是保持一个资源只在一条地址上、标签可以多个：在已有条目上追加新场景的 `Preload_<场景名>` 标签，不要复制条目或复制资源文件。改完分组后记得跑 key 与分组检查、重复打包检查，并等待或手动触发常量重新生成，让代码里的 `AssetKeys` / `AssetLabels` 与 Addressables 设置一致。

### 表格、导出与生成代码

| 路径 | 作用 | 替换或清理时的做法 |
|---|---|---|
| `client/Tables/Datas/Growth.xlsx` | 成长数值（`GrowthGlobal`、`LevelExp`、`ExpPack`、`GameplayReward`） | 保留成长服务时保留；替换成自己的数值表或只保留 `GameplayReward`（按玩法 id 给每分金币）；`GameplayReward` 的 `s` 分组只导出给服务器 |
| `client/Tables/Datas/DailyReward.xlsx` | 每日签到 5 天奖励 | 删除每日签到时删除该文件与 `__tables__.xlsx` 里对应登记 |
| `client/Tables/Datas/Example.xlsx`、`__beans__.xlsx`、`__enums__.xlsx` | 示例表、结构体与枚举定义 | 可作为自己表格的模板保留，或清理掉未用项 |
| `client/Tables/Datas/Text.xlsx` | 所有界面文字（按模块分 sheet：`Boot`、`Common`、`Login`、`Main`、`Download`、`Growth`、`Gameplay`、`TargetPractice`、`Net`、`Example`、`DailyReward`） | 保留；删除不用玩法的文字 row（或工作表中对应行），新增自己的 key；改完必须重新转换表格 |
| `client/Tables/Datas/Version.xlsx` | 表格数据版本（发新版本时改 `version`） | 保留；改版本号时客户端与服务器一起更新 |
| `client/Tables/Datas/__tables__.xlsx` | 表登记（表的全名、数据 sheet、主键、分组、输出） | 删除或新增表时同步登记 |
| `client/Assets/Scripts/Game/Generated/Tables/` | 转换生成的读表代码（`ConfigTables.cs`、`TableSchemas.cs`、各模块目录） | 由 `转换表格` 自动更新，不手改 |
| `client/ServerExport/Tables/` | 表格的服务器导出（`Code/ConfigTables.cs` 与 `Data/*.bytes`） | 由转换生成，之后同步到 `server/shared/ServerExport/` |

表格的源头是 `client/Tables/Datas/*.xlsx`，`Assets/Data/Tables/` 与 `ServerExport/Tables/`、`Assets/Scripts/Game/Generated/Tables/` 都是转换生成物，不要手改生成物；要改数值、文字或表结构，改 Excel（或 `edit_text.py`）后重新执行 `转换表格`。文字 key 的命名保持“模块.名字”的格式，新增或删除 key 后都要转换一次，否则界面会显示成缺字、空白，或者检查报 key 不存在。只给服务器用的数值放在表格的 `s` 分组，客户端与服务器都要用的放 `c,s`；删除某个功能时，把对应的数据 sheet、`__tables__.xlsx` 登记与生成目录一起清理，避免留下无人使用但仍在导出的表。`Version.xlsx` 的版本号在每次发新版本时更新，客户端与服务器一起发布；`__beans__.xlsx` 与 `__enums__.xlsx` 是结构体与枚举定义，示例条目仅作模板，可以保留或替换成自己的定义。

### 协议与共用规则

| 路径 | 作用 | 替换或清理时的做法 |
|---|---|---|
| `client/Protocol/login.proto`、`net.proto`、`player.proto`、`options.proto` | 登录、连接、玩家数据与协议编号选项（基础协议） | 保留 |
| `client/Protocol/growth.proto` | 成长与领奖协议（编号段 3000–3999，消息 3001/3002/3003/3006 等） | 保留成长服务时保留；删除成长时同步删除该文件、生成代码与服务器模块 |
| `client/Protocol/daily_reward.proto` | 每日签到协议（编号段 4000–4999） | 删除每日签到时同步删除 |
| `client/Protocol/VERSION` | 协议版本号；任何协议改动都要加一，客户端与服务器一起发布 | 改协议后递增；握手只接受相同版本 |
| `client/Assets/Scripts/Shared/Protocol/Generated/` | 协议生成代码（`Login.cs`、`Net.cs`、`Player.cs`、`Growth.cs`、`DailyReward.cs` 等） | 由 `转换协议` 自动生成，不手改 |
| `client/Assets/Scripts/Shared/Protocol/`（`Envelope.cs`、`MessageRegistry.cs`、`ProtocolFiles.cs`、`PlayerDataParts.cs`） | 消息封装、消息登记、协议版本与玩家数据分发 | 保留 |
| `client/Assets/Scripts/Shared/Rules/`（`AccountName.cs`、`GrowthMath.cs`、`IntMath.cs`、`SharedRuleCases.cs`） | 客户端与服务器共用的规则与共用用例 | 保留两边都用的规则；删除成长时同时评估 `GrowthMath` 与 `SharedRuleCases` 里的成长用例 |

协议文件只在 `client/Protocol/` 维护，`Shared/Protocol/Generated/` 由 `转换协议` 生成，服务器通过同步工具拿到同一份生成代码与共用规则；不要在服务器侧手改生成的协议或共用规则，也不要复制一份协议定义到服务器。改协议时遵守只加字段、不改已有字段编号与类型、删除字段写 `reserved` 的规矩；任何协议改动都要把 `Protocol/VERSION` 加一，并与服务器一起发布。成长与每日签到的协议分别占用自己的消息编号段，删除功能时连带删掉对应的 `.proto` 与生成代码，重新转换协议并同步服务器，再运行协议规矩检查，确认没有消息编号重复、生成的代码与源文件不一致等问题。

### 服务器（`server/`）

| 路径 | 作用 | 替换或清理时的做法 |
|---|---|---|
| `server/src/JunoFramework.Server.Logic/ServerModules.cs` | 装配玩家、登录、成长、每日签到模块 | 删除成长或每日签到模块时同步删掉对应字段与构造调用 |
| `server/src/JunoFramework.Server.Logic/Growth/`（`GrowthModule.cs`、`growth_save.proto`、`Generated/GrowthSave.cs`） | 成长业务与服务器存档 | 与成长协议、表格一起保留或删除；删除后更新 `SAVES_MANIFEST.txt`（重跑同步工具生成） |
| `server/src/JunoFramework.Server.Logic/DailyReward/`（`DailyRewardModule.cs`、`daily_reward_save.proto`、`Generated/DailyRewardSave.cs`） | 每日签到业务与服务器存档 | 同上 |
| `server/shared/` | 从客户端同步来的协议生成代码、共用规则与表格导出（含 `MANIFEST.txt`、`SOURCE.txt`） | 不手改；客户端改完后在 `server/` 下运行 `dotnet run tools/sync-from-client.cs` 重新同步 |
| `server/tests/JunoFramework.Server.Tests/`（`DailyRewardTests.cs`、`ModuleTests.cs`、`PlayerSaveTests.cs`、`ServerTimeTests.cs`、`SqlitePlayerStoreTests.cs`、`TestHost.cs` 等） | 服务器单元测试 | 删除对应模块后同步删掉或改写相关测试与 `TestHost` 的表夹具，再跑 `dotnet test tests/JunoFramework.Server.Tests` |

服务器侧的修改要遵循同一条原则：客户端是协议、共用规则与表格的唯一来源，`server/shared/` 是同步来的只读副本；业务模块在 `ServerModules.cs` 里装配，模块自己的存档消息放在模块目录下的 `.proto` 里，通过同步工具生成并写入 `SAVES_MANIFEST.txt`，编译时会核对是否被手改。删除成长或每日签到模块时，除了删业务目录与装配代码，还要删或改写对应的单元测试、`TestHost` 里的表夹具与存档清单；清理完后在 `server/` 下运行 `dotnet run tools/sync-from-client.cs` 与 `dotnet test tests/JunoFramework.Server.Tests`，确认同步与编译一致、测试没有残留对已删模块的引用。若要新增自己的业务模块，可以参照成长或每日签到的写法：在构造函数登记请求处理、开发指令、存档部件与要下发给客户端的数据部件，再在服务器测试里覆盖正常、失败、重放与存档读写路径。

### 测试与配置

| 路径 | 作用 | 替换或清理时的做法 |
|---|---|---|
| `client/Assets/Scripts/Tests/Gameplay/GameplayTestSuites.cs` | 游戏测试套件登记清单与预期额外日志 | 删掉不再存在的测试组与计数，按 [adding-smoke-test.md](adding-smoke-test.md) 增改自己的组；同步 `FullTagOrder` |
| `client/Assets/Scripts/Tests/Gameplay/{GameplaySmokeTest,GameplayUiWindowSmokeTest,GrowthSmokeTest,GrowthLogicSmokeTest,DailyRewardSmokeTest,DailyRewardLogicSmokeTest,GameServicesSmokeTest}.cs` | 示例玩法与服务的冒烟测试 | 删除对应功能时同步删除或改写；`LoginSmokeTest`、`SdkSmokeTest`、`DailyRewardSmokeTest` 引用成长服务的地方一起处理 |
| `client/Assets/Scripts/Tests/Runner/SmokeTestRunner.cs` | 运行器与预期通过数常量（`CodePass`、`SdkPass`、`InputPass` 等） | 删除或调整组时同步改预期数；新增组按配方登记 |
| `client/Assets/Scripts/Tests/Gameplay/{HighScoreTestSupport,ReturnSeamEntry,DefaultReturnEntry,PerfTour,PerfTourPlan,UiShotHarness}.cs` | 打靶和玩法测试辅助、性能巡检与截图辅助 | 删除对应功能时检查引用后一起清理 |
| `client/ProjectSettings/JunoFrameworkModules.json` | 模块与产品配置：`modules`、`products`、`developmentProducts`、`hotOrder`、`codeRules` | 改 `game-gameplay.onDemandGroups` 的分组名；保留或删除 `game-services`、`game-gameplay`、`game-scenes`、`game-tests` 时确认产品 `modules` 与 `hotOrder`、`codeRules.protocolFreeAssemblies` 一致；字段说明见 [architecture.md](../architecture.md) 第 9 节 |
| `client/ProjectSettings/JunoFrameworkContentBudget.json`、`JunoFrameworkAppUpdate.json`、`JunoFrameworkContentSigning.json` | 内容预算、版本要求与内容签名公钥配置 | 按项目修改；发布签名见 [release-signing.md](../release-signing.md) |
| `client/Assets/Scripts/Editor/CheckTests/`、`client/Assets/Scripts/Editor/Rules/` | 编辑器检查与正反例 | 如果检查或测试夹具里硬编码了示例模块名、表名或 key，改完后按提示同步检查项与正反例 |

测试与配置的更新经常被放到最后，但它们决定了“改完之后还能不能放心运行”。删掉一个示例功能后，如果对应测试还在，编译会报错或冒烟会失败；如果测试类还在但测试套件提供者里仍登记着它，运行时会因为找不到测试类型或预期数不符而报问题。反过来，如果只改了功能而没有更新界面布局用例，界面适配检查可能仍按旧界面查找预制体或状态名，产生误报或漏检。`JunoFrameworkModules.json` 也是同样的道理：删场景或分组后要同步 `modules[].onDemandGroups`、`residentGroups`、产品 `modules` 与 `hotOrder`，并通过模块解析与出包前检查确认配置仍然合法。建议每改完一块功能就同步更新这一块对应的测试、布局用例与配置，不要攒到最后一起改。

每完成一个区域的清理，都建议在编辑器里跑一次相关检查：删除代码与资源后先等编译通过；改表格后跑 `转换表格` 与表格规矩检查；改协议后跑 `转换协议` 与协议规矩检查；改分组与入口后跑 `Key 和分组校验`、`重复打包`、`正式包内容检查（先整理图集）`；最后从 Boot 完整走一遍并运行冒烟测试。这样即使某个引用没有清干净，也能在改动最小的阶段定位到它，而不是等到最后汇总出一堆互相纠缠的错误。

## 最小可玩配置样例

下面的样例在保留登录、主界面与成长服务的前提下，把主界面入口收敛成“一个占位界面 + 一个自己的玩法”，并新增一个最小玩法场景。它不依赖新美术，也不要求先改协议或服务器，适合先跑通链路。

### 样例配置的设计取舍

为什么最小样例不直接连协议与服务器？因为替换示例的第一道门槛通常是“新入口能否在现有框架里跑起来”，而不是业务复杂度。先用一个纯客户端玩法把入口、场景加载、窗口、暂停、结算与返回串起来，能确认包配置、Addressables 标签、场景入口与主界面配置都正确；这些环节一旦出错，表现通常与业务代码无关，混在一起排查会更困难。等最小链路稳定后，再按上一节的方式为自己的玩法接入服务、协议与服务器模块，就能把新增的逻辑错误与配置错误分开定位。

为什么保留成长服务？因为公共玩法基类在结算时默认会调用成长服务领取奖励，主界面状态条也会读取成长数据；保留成长服务作为“玩法数值与奖励服务”可以让最小样例无需改动基础流程，同时演示了游戏层服务如何与界面和玩法配合。如果你的项目不需要等级、金币或每日奖励，按后面的清单删除成长时，记得同时处理 `GameplayEntry` 的领奖行、主界面状态条绑定、`GameplayServices` 的引用以及测试里读取成长等级的地方；把这几处一起改完，再去掉协议、表格与服务器模块，就能得到一套只有登录、主界面与你自己的玩法的精简结构。

为什么用 `PlaceholderPanel` 作为临时占位入口？它是示例自带的占位界面，用来演示“主界面打开一个界面窗口”的入口类型，也方便你在替换成自己的窗口前先确认 `MainEntries.asset` 的成长入口列表仍然可用。当你做好自己的界面预制体后，把 `PanelKey` 换成自己的界面 key，并把对应的窗口放进预加载标签即可；如果主界面不需要任何界面入口，也可以把 `Growth` 列表留空，只保留玩法入口，`MainHud` 会按空列表生成按钮而不会报错。

### 1. 新增最小玩法入口脚本

在 `client/Assets/Scripts/Gameplay/MyGame/` 下新建 `MyGameEntry.cs`：

```csharp
using JunoFramework.Game.Input;
using JunoFramework.Gameplay.PlayScene;
using UnityEngine;

namespace JunoFramework.Gameplay.MyGame
{
    /// <summary>最小玩法：限时 20 秒，点击场景加一分，时间到显示结算并返回主界面。</summary>
    public sealed class MyGameEntry : GameplayEntry
    {
        const float RoundSeconds = 20f;
        float _remaining;
        int _score;

        // 为 null 时不向服务器请求对局编号与奖励；要接奖励时改成自己的玩法 id 并配好 Growth.xlsx 的 GameplayReward。
        protected override string GameplayId => null;

        protected override void OnGameplayStart()
        {
            _score = 0;
            _remaining = RoundSeconds;
        }

        void Update()
        {
            if (!IsPlaying) return;
            _remaining -= Time.deltaTime;
            if (GameInput.TryGetPointerDown(out _, out bool overUi) && !overUi) _score++;
            if (_remaining <= 0f)
                Finish("我的玩法", $"得分 {_score}", _score);
        }
    }
}
```

保留 `GameplayEntry` 基类后，暂停按钮、暂停面板、返回键与结算面板都由基类打开与关闭，不需要自己处理窗口栈。要接服务器奖励时，把 `GameplayId` 改成自己的 id（例如 `"MyGame"`），在 `client/Tables/Datas/Growth.xlsx` 的 `GameplayReward` sheet 加一行（`id=MyGame`、`gold_per_hit` 按需要填写），重新转换表格并同步服务器。

### 2. 新建场景

在 Unity 里：

1. 新建场景并保存为 `client/Assets/Scenes/MyGame.unity`。
2. 在场景里新建一个空物体，重命名为 `MyGameEntry`，添加组件 `MyGameEntry`。
3. 添加一台相机（`Main Camera`；界面与画质设置需要时按 [startup-and-scenes.md](../modules/startup-and-scenes.md) 的约定挂 `CameraFit`）。
4. 保存场景，确认 Hierarchy 里没有多余的示例脚本。

### 3. 地址入口与预加载标签

1. 打开 Addressables Groups 窗口，新建一个远程分组并命名为 `Scene_MyGame`，执行 `JunoFramework/远程内容/分组套用本地远程模板`。
2. 把 `Assets/Scenes/MyGame.unity` 拖进 `Scene_MyGame` 分组，Change Address 填 `Scene/MyGame`，Labels 加 `Preload_MyGame`。
3. 在 `Scene_TargetPractice` 分组里找到 `UI/GameplayChrome`、`UI/GameplayPausePanel`、`UI/GameplayResultPanel` 三个条目，给它们加上 `Preload_MyGame` 标签（保留原有标签与地址，不需要把预制体复制到新分组）。
4. 执行 `JunoFramework/资源/重新生成 Key 常量`，确认 Console 出现 `[AssetKeys] 已生成 …` 或 `[AssetKeys] 已是最新，无需更新。`。

### 4. 模块配置样例

把 `client/ProjectSettings/JunoFrameworkModules.json` 里 `modules` 数组中 `id` 为 `game-gameplay` 的 `onDemandGroups` 改为包含新分组：

```json
{
  "id": "game-gameplay",
  "displayName": "游戏玩法",
  "assemblies": ["JunoFramework.Gameplay"],
  "hotAssemblies": ["JunoFramework.Gameplay"],
  "onDemandGroups": ["Scene_TargetPractice", "Scene_MyGame"],
  "requires": ["core", "protocol", "tables", "game-services"]
}
```

如果删除了打靶场景与分组，就从 `onDemandGroups` 中去掉 `Scene_TargetPractice`，只保留 `Scene_MyGame`。其它顶层字段与产品配置保持原样；模块字段的含义见 [architecture.md](../architecture.md) 第 9.1 节。

### 5. 主界面入口配置样例

编辑 `client/Assets/Data/Main/MainEntries.asset`，把 `Growth:` 与 `Gameplay:` 两段替换成下面的最小样例（保留文件前面 `MonoBehaviour`、`m_Script`、`m_Name` 等行不动）：

```yaml
  Growth:
  - Title:
      _key: Main.EntryGrowthB
    PanelKey: UI/PlaceholderPanel
  Gameplay:
  - Title:
      _key: Main.MyGame
    SceneKey: Scene/MyGame
    DevOnly: 0
```

其中 `Main.EntryGrowthB` 已经存在于 `Text.xlsx` 的 `Main` sheet；新增 `Main.MyGame` 一行（key、简体中文标题、English 标题、用途说明、最大长度），例如中文填“我的第一关”，然后执行 `JunoFramework/资源/转换表格`。如果复用已有的文字 key，可以跳过这一步；无论哪种方式，`MainEntries.asset` 里的 `Title` 与 `SceneKey` 都必须能在文本表与 Addressables 里查到。

### 6. 一步步做与每步检查

| 步骤 | 操作 | 检查与预期 |
|---|---|---|
| 1 | 复制工作目录，按 [getting-started.md](../getting-started.md) 跑通基线；记录提交号或快照 | 首次导入无红字；`转换表格` 输出 `[Tables] 转换完成`；`启动游戏服务器` 输出 `[GameServer] 游戏服务器起来了：ws://127.0.0.1:59339/ws`；Play 走通登录 → 主界面 → 打靶；冒烟汇总 `Smoke tests: ALL OK` |
| 2 | 新增 `MyGameEntry.cs` | Unity 编译完成后 Console 没有编译错误；`Assets/Scripts/Gameplay/MyGame/MyGameEntry.cs` 出现在工程里 |
| 3 | 新建 `Assets/Scenes/MyGame.unity` 并挂上 `MyGameEntry` 与相机 | 场景能打开，Hierarchy 只有入口与相机等必要对象；保存后 `ProjectSettings/EditorBuildSettings.asset` 里仍只有 Boot（其它场景由 Addressables 管理） |
| 4 | 在 `Text.xlsx` 的 `Main` sheet 加 `Main.MyGame` 行并执行 `转换表格` | Console 输出 `[Tables] 转换完成（…）`；`Tables/`、`Assets/Data/Tables/`、`ServerExport/Tables/` 的变化出现在工作区；未出现 `[Tables] 转换没做` 红字 |
| 5 | 新建 Addressables 分组 `Scene_MyGame`，给场景设置 `Scene/MyGame` 与 `Preload_MyGame`，给三个公共玩法窗口预制体打 `Preload_MyGame` 标签；执行 `重新生成 Key 常量` | `[AssetKeys] 已生成 …` 或 `已是最新`；`JunoFramework/检查/Key 和分组校验` 没有问题；`检查/重复打包` 没有重复打包 |
| 6 | 修改 `JunoFrameworkModules.json` 的 `onDemandGroups` 与 `MainEntries.asset` 的最小样例 | 打开或切回主界面时 `MainEntries` 能正常加载；`JunoFramework/检查/正式包内容检查（先整理图集）` 不报 key 缺失或入口引用错误 |
| 7 | 执行 `JunoFramework/资源/生成稳定资源路径清单`，再跑 `JunoFramework/检查/代码规矩`、`检查/界面适配规矩`、`检查/正式包内容检查（先整理图集）` | 各项检查没有红字、没有“有问题”；`ProjectSettings/JunoFrameworkResourcePaths.json` 已更新 |
| 8 | 启动本机服务器（开发模式），从 `Assets/Scenes/Boot.unity` 按 Play | Boot → 登录 → 主界面；主界面显示“成长 B”和“我的第一关”两个按钮；点“成长 B”打开占位面板；点“我的第一关”进入 `MyGame`，Console 出现 `[Scene] 'MyGame' preload: …`；点击场景计分，20 秒后弹出结算面板并显示得分；点“返回”回到主界面，Console 出现 `[Gameplay] 'MyGame' finished: …` |
| 9 | 在 `MyGame` 里点暂停按钮、按返回键；回主界面后退出登录再登录一次 | 暂停面板出现，“继续”恢复、“退出”回主界面；退出登录回到登录场景；再次登录仍能进入主界面与自己的玩法 |
| 10 | 按需要继续清理示例：对照上面的逐文件清单删除不用的脚本、场景、预制体、表格、协议与服务器模块，重新转换、同步服务器并跑测试 | `转换表格`/`转换协议` 通过；`dotnet run tools/sync-from-client.cs` 与 `dotnet test tests/JunoFramework.Server.Tests` 通过；冒烟测试与 `正式包内容检查（先整理图集）` 通过 |

### 每一步在做什么、为什么

第 1 步的基线验证不能省：先用原始示例跑通，确认环境、表格转换、服务器与冒烟都正常，后面替换出现问题时就有一个可对照的基准。记录提交号或目录快照，也方便在改坏时回到起点；如果基线本身就有问题，先按起步指引解决环境再开始替换，不要把环境问题误判成替换引起的问题。基线验证时把看到的关键日志与界面状态记下来，也能帮助你判断后面看到的报错是新增问题还是原本就有的提示。

第 2 步新增自己的场景入口脚本，先只做最小逻辑，能让入口编译、能被场景挂上即可。之所以先跑通最小入口而不是直接把整个游戏搬进来，是为了把“框架接入”和“玩法内容”分开验证：等最小链路能进入场景、能暂停、能结算、能返回主界面之后，再逐步替换成自己的实际玩法，出问题时更容易判断是框架配置还是业务代码。`GameplayEntry` 已经处理了暂停、返回键、结算窗口与离开场景时的清理，自己的入口只需要关心开局、每帧推进与何时结束。

第 3 步新建场景时，场景里必须有入口组件与相机。入口组件负责调用基类流程，相机负责渲染玩法画面；如果项目使用框架的相机适配或屏幕模式，按启动与场景模块页面的约定挂上对应组件，避免在手机竖屏或不同宽高比下画面错位。场景保存后只保留需要的对象，不要把示例玩法残留的脚本或对象带进新场景。新场景不需要加进 Build Settings，它由 Addressables 管理，`Boot` 仍是唯一在 Build Settings 里的启动场景。

第 4 步添加文字 key 并转换表格，是为了让主界面按钮有正确的标题，也顺便确认表格转换流程在新工程里一直可用。如果使用已有的 key，可以直接复用并跳过这一步；如果新增 key，记得同时填简体中文、英文与用途说明，转换表格后检查生成的常量与文本表内容一致，避免出现界面空白或运行时报 key 不存在。

第 5 步设置 Addressables 与标签，是进入新场景时能预加载到场景与公共窗口的关键。场景的地址要与 `MainEntries.asset` 里的 `SceneKey` 完全一致；三个公共玩法窗口的预制体要带上新场景的预加载标签，否则场景能打开但暂停与结算窗口打不开，日志里会出现打不开 Chrome 窗口的错误。执行重新生成 Key 常量后，确认没有报错或缺失的 key，并跑 key 与分组校验、重复打包检查。

第 6 步修改模块配置与主界面入口，把“要显示的入口”和“要加载的分组”对应起来：`onDemandGroups` 里列出新场景分组，主界面入口列表里列出自己的按钮。第一次改 `MainEntries.asset` 时保留文件头部的 `MonoBehaviour` 与 `m_Script` 行，只改 `Growth:` 与 `Gameplay:` 两段，保存后切回 Unity 让资源刷新。检查时确认按钮文字使用转换后的文本 key，入口指向的场景地址存在，且没有把示例入口留在列表里。

第 7 步生成稳定资源路径清单并跑检查，是为了把配置、资源与代码的引用关系整体核对一遍。稳定资源路径清单会被构建与发布检查读取；代码规矩、界面适配规矩与正式包内容检查会检查 key、分组、缺失资源、文本溢出、适配与能力裁剪等常见问题。第一次拿到检查结果时，不要跳过报错直接 Play，先按提示修完能让后面的 Play 验证更可靠；某些检查需要打开编辑器并等待资源刷新，跑之前先确认没有正在编译。

第 8 步从 Boot 按 Play 验证完整流程：先登录进入主界面，再进入自己的玩法，确认入口、场景加载、暂停按钮、计分、计时结束与结算返回都正常。日志里出现场景预加载与玩法结束的行，说明场景流程与公共玩法基类都接上了；如果进入场景后没有暂停按钮或窗口打不开，回到第 5 步检查预加载标签与窗口 key；如果结算面板出现但奖励行提示失败，检查是否填写了玩法 id 但没有在表格里配置奖励，或者服务器表格还没同步。

第 9 步检查暂停、返回与重新登录，是因为这些路径容易在替换入口后失效。暂停按钮、返回键与暂停面板里的退出分别由公共玩法基类与界面系统处理，只有在场景入口正确继承基类、公共窗口正常预加载时才会工作；重新登录会发现未清理的旧数据或错误绑定，及时证明服务创建与清理流程没有留在旧示例上。每一步都在编辑器里操作，确保修改被保存。

第 10 步继续清理示例时，按功能一块一块删，每删一块就重新转换、同步与跑检查；这样能把问题限定在一次很小的改动里，也方便在版本控制里逐个确认删除是否完整。全部替换完成后，再按检查清单从代码检查到出包前检查与冒烟测试走一遍，确认项目只剩自己需要的内容。

### 最小样例的扩展方向

最小样例只验证了“能进入自己的场景、能暂停与结算、能返回主界面”这条骨架，真实项目通常还会继续扩展几件事。第一，玩法内容：把 `Update` 里的简单计分替换成你的规则，需要物理、输入、动画、音频或特效时，按对应模块页面的约定接入统一入口，不要绕过框架直接持有资源；需要对象池时使用框架的预制体池，避免频繁创建销毁。第二，界面与引导：自己的 HUD、菜单、设置面板与提示都可以按界面系统的窗口约定制作，打开与关闭交给界面系统管理，这样返回键、窗口栈与场景切换时的清理才会自动工作。第三，数据与奖励：需要把成绩或进度保存到服务器时，按上一节的说明接入自己的服务与协议，而不是只在客户端存本地数据；如果继续使用成长服务发金币，就在玩法入口里把 `GameplayId` 填成自己的玩法 id，并在表格的 `GameplayReward` 表里补上对应行。

扩展时保持一个原则：新增内容先通过现有接口接入，不要为了一个玩法改框架的启动顺序、窗口栈或网络层；如果现有接口确实不够用，先确认是否已有可复用的契约或服务，再考虑在服务层补充能力。每加一块内容，都补一条对应的检查或冒烟测试，确认原有登录、主界面与场景切换没有被破坏。这样项目越做越大时，新玩法与原有示例之间仍然保持同一种组织方式，迁移与排错都会更容易。

### 接入自己的服务与协议（可选）

当最小玩法需要自己的玩家数据、金币消耗、排行榜或每日重置时，不要直接让界面保存业务数据，而是按项目现有的分层新增一个游戏层服务：协议与共用规则放在客户端源文件里，服务程序集只负责收发协议、维护可观察状态并把结果翻译成事件；界面与玩法只订阅事件与可观察状态，不直接引用协议类型。这样以后换界面、改玩法或热更服务实现时，不需要改动框架与其他模块。

具体做法是：在 `client/Protocol/` 为你的功能新建或扩展协议文件，分配未占用的编号段，写请求、回复与下发给客户端的数据消息，转换协议后更新 `Protocol/VERSION`；在 `client/Assets/Scripts/Gameplay/<功能>/Service/` 写接口、状态、事件与网络服务实现，像成长服务那样在构造函数里订阅玩家数据、挂接连接的消息处理，并把状态做成只读可观察数据；在 `GameplayServices` 里登记创建与清理；在服务器 `server/src/JunoFramework.Server.Logic/` 新增业务模块，在构造函数登记请求处理、存档消息与下发给客户端的数据部件，再挂到 `ServerModules`。最后同步服务器、补服务器单元测试与客户端冒烟测试，从真实入口验证一次完整请求与回复。

服务拆分的原则是“界面不碰协议、服务只翻译结果、规则两边共用同一份代码”。不要为了省事把网络请求写进界面脚本，也不要在客户端与服务器各写一套计算公式；需要两边一致的计算放到 `Shared/Rules/` 下，让客户端与服务器编同一份源码。业务拒绝用结果码返回，不抛异常；需要等待外部结果的请求用两段式处理，不在逻辑线程上阻塞。把这些约定跟示例里的成长、每日签到服务对照着写，新功能的接入成本会比重新摸索低很多。

## 完整替换或删除示例玩法

如果不想保留成长、每日签到或打靶，按下面的顺序一次动一块，避免同时改多处难以定位。

1. **先备份并记录基线**：保留一份能跑通的副本；后面每删一块都重新转换、生成清单并跑检查。
2. **主界面入口**：从 `MainEntries.asset` 删除对应入口（`Growth` 或 `Gameplay` 列表条目），或把入口改为自己的界面与场景 key；删掉不用的文字 key 后重新转换表格。
3. **场景与预制体**：在 Unity 里删除不再使用的场景、预制体与音效表（连同 `.meta`），清理 Addressables 分组里的条目、key 与 label，重新执行 `重新生成 Key 常量`。
4. **代码**：删除 `Gameplay/Growth/`、`Gameplay/DailyReward/` 或 `Gameplay/TargetPractice/` 中不用的目录；同步修改 `GameplayServices.cs`（去掉服务字段、创建、清理与 `IsReady` 条件）、`MainEntry.cs`（去掉状态条对 `GameplayServices.Growth` 的绑定与每日签到自动弹出调用）、`GameplayEntry.cs`（若移除了成长服务，去掉领奖相关引用或改为自己的奖励服务）、`Editor/GameplayUiLayoutCases.cs`（去掉已删界面的布局用例）。
5. **表格**：删除 `DailyReward.xlsx` 或只保留自己需要的表；从 `__tables__.xlsx` 去掉对应登记；在 `Text.xlsx` 删掉不用的 key；删除成长奖励表行；执行 `转换表格`，确认 Console 输出 `转换完成`，没有未引用的表或生成文件残留。
6. **协议与服务端**：删除不用的 `Protocol/*.proto` 文件与服务器模块目录，更新 `ServerModules.cs` 与相关测试，递增 `Protocol/VERSION`；执行 `转换协议`、`同步服务器`（`dotnet run tools/sync-from-client.cs`），再跑 `dotnet test tests/JunoFramework.Server.Tests`。
7. **测试与检查**：在 `Tests/Gameplay/` 删掉已删功能的冒烟测试，更新 `GameplayTestSuites.cs` 的登记、预期通过数与 `FullTagOrder`、`SmokeTestRunner.cs` 里对应的预期数常量；清理 `Editor/CheckTests/` 与 `Editor/Rules/` 中硬编码示例模块名或表名的检查项与正反例。跑一次 `Run Smoke Tests`，确认汇总为 `Smoke tests: ALL OK`，且没有 `UnregisteredSuites` 报出的未登记测试类。
8. **收尾检查**：执行 `生成稳定资源路径清单`、`代码规矩`、`界面适配规矩`、`正式包内容检查（先整理图集）`，确认没有残留引用；从 Boot 完整走一遍自己的流程。

完整删除前的顺序同样重要：先改入口和场景，让旧功能不再被主界面或流程引用；再删资源与代码，让编译错误集中在仍被引用的地方；接着清表格、协议与服务器，最后删测试并重跑检查。这样每一步都有明确的失败边界。删除功能时如果拿不准某个文件是否还被引用，可以先在编辑器里搜索文件名或类型名，确认没有剩余引用再删；也可以先禁用入口、保留代码跑一次检查，确认没有隐藏引用后再真正删除。版本控制里把“配置改动”“资源删除”“代码删除”“协议与服务器同步”“测试更新”分开提交或至少分开记录，出问题时更容易回退到某一个中间状态。

### 移除成长服务时的额外注意

`GameplayEntry.Finish(..., score)` 默认会调用 `GameplayServices.Growth.ClaimGameplayReward` 领取奖励，`MainEntry.cs` 的主界面状态条也会绑定 `GameplayServices.Growth.Growth`。如果完全删除成长服务，需要同时：

- 把 `GameplayEntry` 中 `ClaimReward`、`OnRewardChanged`、`OnRewardFailed` 与 `ShowResultReward` 相关的成长引用删掉或替换成自己的奖励服务；
- 把 `MainEntry.cs` 中 `hud.Status?.Bind(..., GameplayServices.IsReady ? GameplayServices.Growth.Growth : null)` 改成新的数值来源或直接去掉状态条绑定；
- 删除 `GameplayServices.cs` 中 `Growth` 属性、`Create`/`PlayerLeft`/`ResetOnLoad` 里对成长服务的引用，以及 `LoginSmokeTest`、`SdkSmokeTest` 等读取成长等级的地方；
- 删除 `Protocol/growth.proto`、`Shared/Rules/GrowthMath.cs` 中不再使用的规则、`ServerModules.cs` 里的成长模块与 `Growth.xlsx` 中不再使用的表，并同步服务器与测试。

### 替换完成后的自查

替换完成后，可以从三个角度做一次总检查。第一是入口角度：主界面只显示你项目需要的按钮，每个按钮打开的是自己的界面或场景，不再有成长 B、签到、打靶等默认示例入口残留；登录、退出登录、重新登录、返回与退出确认都正常。第二是引用角度：代码规矩、资源 key 与分组校验、重复打包、界面适配规矩与正式包内容检查都没有未解释的问题；`ProjectSettings/JunoFrameworkResourcePaths.json` 是最新生成的结果；没有孤儿资源、重复分组或缺失 key。第三是流程角度：从 Boot 按 Play，登录 → 主界面 → 自己的玩法 → 暂停/继续 → 结算 → 返回主界面能够完整走通，冒烟测试汇总为 `Smoke tests: ALL OK`，服务器单元测试与协议/表格同步检查通过。

如果你发现某些检查仍引用示例名称或示例表，这通常不是替换本身出错，而是检查的正反例或测试夹具里硬编码了示例模块名、表名或 key。按照提示找到对应检查项与测试，改成使用你自己的模块名、表名或 key，或者把与示例绑定的正反例替换成适合你项目的用例；不要通过关闭检查或删掉测试来让结果变绿，否则后面真的出现引用缺失时就没有保护了。若项目暂时不打算用某些平台或某些模块能力，可以按模块配置的说明从产品里裁掉对应模块，并保留配置说明，而不是留下无法解释的跳过项。

## 常见问题

下面列出替换过程中最常见的现象与处理办法。排查时先看完整错误文本与日志标签，确认是配置、资源、代码、数据、协议、服务器还是测试的问题，再回到对应章节；如果错误信息里出现了 key、路径、表名或类名，先把它当作线索去搜索引用位置，通常比猜测原因更快。改完后按对应步骤的检查点复核，并重新跑一次受影响的检查或冒烟测试。

| 现象 | 原因与处理 |
|---|---|
| Console 出现 `could not open its Chrome window` 或 `has no GameplayChrome` | 新场景进入前没有预加载到 `UI/GameplayChrome` 等窗口预制体。确认三个公共玩法窗口的 Addressables 条目带有新场景的 `Preload_<场景名>` 标签，或把它们的 key 放进新场景分组；再确认 `AssetKeys` 常量已重新生成 |
| `Key 和分组校验` 报 `Scene/MyGame` 或 `Main.MyGame` 不存在 | `MainEntries.asset` 的 `SceneKey` 要与 Addressables 的 address 完全一致；`Title._key` 要与转换后的 `Text.xlsx` key 完全一致。改完重新转换表格、重新生成 Key 常量并重跑检查 |
| `转换表格` 输出 `[Tables] 转换没做` | 表格有错时不会写任何文件。按红字逐条修 `Tables/Datas/*.xlsx`（类型、主键、引用、资源名、空行等）后再转换 |
| 文字显示为空白或出现缺字警告 | 新增文字后没有重新生成字体或字表里没有对应字。执行 `JunoFramework/资源/转换表格` 后按菜单提示更新字表与字体（`python Tools/make_font.py --target main cjk boot`），再跑 `检查/界面文字规矩` |
| `重复打包` 或 `Key 和分组校验` 报预制体被放进多个分组 | 不要把同一个预制体复制到两个分组；给同一个条目的 Labels 追加新场景的预加载标签即可 |
| 修改 `JunoFrameworkModules.json` 后被检查拦下 | 按提示的规则编号改字段：模块 id、依赖、分组名或产品列表必须与 `modules`/`products` 一致；改完重跑模块解析与出包前检查 |
| 服务器报未知玩法或奖励失败 | 给 `GameplayEntry.GameplayId` 填了 id 时，要在 `Growth.xlsx` 的 `GameplayReward` 表有同一 id 的行，改完重新转换表格并同步服务器；只在客户端改表而没有同步时服务器读不到新表 |
| 冒烟测试汇总为 `PROBLEMS FOUND` 并提示未登记测试类 | `Tests/` 里类名以 `SmokeTest` 结尾的 MonoBehaviour 必须在测试套件提供者中登记；删掉测试类或更新 `GameplayTestSuites.cs` 后重跑 |
| 删除示例后仍出现找不到旧类型或旧表名的编译/检查错误 | 只删了部分文件，仍有代码、测试、布局用例、检查正反例或配置引用旧名称；按错误里的类型名、表名或 key 搜索并同步清理，不要留下半删除状态 |
| 场景能打开但文字全空或界面不显示 | 文本表修改后没有重新转换、新增文字缺字，或语言设置与文本表不一致；重新转换表格、更新字表与字体，并跑界面文字与语言相关检查 |
| 修改配置后 Unity 报序列化字段丢失或资源引用错误 | 修改 `MainEntries.asset` 等资产时破坏了原有 YAML 字段结构或缩进；回到原文件格式，只替换需要改动的列表，保存后在 Inspector 里确认字段可读 |

排查替换问题时，最有效的办法是回到最近一次能运行的基线：确认是修改了哪一类文件之后开始报错，再看这一类文件的检查结果。例如只是改了表格就出现界面文字空白，通常是没有重新转换或文本 key 写错；只是改了 Addressables 就出现窗口打不开，通常是标签没有一起加上；只是删了协议就出现服务器启动或登录失败，通常是客户端与服务器没有一起同步。把问题归类到“配置、资源、代码、数据、协议、服务器、测试”中的一类，再去对应章节核对，比在 Console 里逐条猜原因更快。每次修完一个问题都重新跑一次相关检查并保存结果，避免修好一个又引入另一个。

在真实项目里，替换示例通常不是一次完成的：可以先换主界面按钮标题与图标，再换自己的玩法场景，之后逐步接入自己的服务与服务器模块，最后清理旧的示例代码与资源。每完成一个阶段都运行一次受影响的检查与一条真实流程，保留一条能工作的主线；遇到时间不够或需求变化，也能停在某个稳定的中间状态。如果你只是拿这套框架做原型验证，也可以保留更多示例内容作为参考，只替换最影响体验的部分，不必追求一次删干净；等产品方向稳定后，再按本配方做完整清理。

## 相关文档

- [public-demo-layer.md](../modules/public-demo-layer.md)：公共示例层的职责、组成与替换原则。
- [startup-and-scenes.md](../modules/startup-and-scenes.md)：场景 key、预加载标签、场景入口与主界面入口配置。
- [architecture.md](../architecture.md) 第 9 节：`JunoFrameworkModules.json` 字段表、改法示例与配置夹具说明。
- [manual.md](../manual.md) 第 7 节：从仓库开始新项目的日常操作步骤。
- [adding-smoke-test.md](adding-smoke-test.md)：为替换后的玩法补一组冒烟测试。
