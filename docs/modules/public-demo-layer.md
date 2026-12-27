# 公共示例层

公共示例层是本仓库随框架一起提供的可运行示例流程，包括登录、主界面、成长、每日签到、公共玩法基座与打靶玩法。它既用来演示框架各模块如何配合，也可以作为新项目的起点：保留的部分改界面与数值表，替换的部分按同样的骨架实现自己的场景入口、服务与界面。替换步骤见 [recipes/replacing-demo.md](../recipes/replacing-demo.md)，界面系统见 [ui-system.md](ui-system.md)，服务与事件约定见 [events-and-services.md](../decisions/events-and-services.md)。

## 职责

- 提供一条完整可玩的示例链路：启动后进入登录场景，登录成功进入主场景，在主界面打开成长或每日签到窗口，从主界面进入打靶玩法并在结算后返回主界面。
- 演示业务服务的写法：服务只负责收发协议与把结果翻译成事件，界面订阅可观察数据与事件，真正的数值计算与校验在服务器。
- 演示场景入口、窗口生命周期、对象池、资源分组与主界面入口配置的配合。
- 作为新项目的替换样板：每一块示例都可以保留、改造或替换，不需要改动框架底层。

## 代码位置与组成

以下路径均相对 `client/Assets/Scripts/Gameplay/`：

| 目录 | 主要内容 |
|---|---|
| `Login/` | `LoginEntry`（登录场景入口）、`LoginHud`（登录界面） |
| `Main/` | `MainEntry`、`MainHud`、`MainEntries`、`FullDownloadEntry`、`PlaceholderPanel` |
| `Growth/` | `GrowthWindow`、`GrowthWindowLogic`、`GrowthStatusBar`、`GrowthNotices`、`GrowthFormat`、`GrowthTexts`、`GrowthRoleReporter`；服务在 `Growth/Service/` |
| `DailyReward/` | `DailyRewardWindow`、`DailyRewardWindowLogic`、`DailyRewardCard`、`DailyRewardPopup`、`DailyRewardNotices`、`DailyRewardTexts`；服务在 `DailyReward/Service/` |
| `PlayScene/` | `GameplayEntry`（公共玩法场景入口）、`GameplayChrome`、`GameplayPausePanel`、`GameplayDeathPanel`、`GameplayResultPanel` |
| `TargetPractice/` | `TargetPracticeEntry`、`PracticeBullet`、`PracticeTarget`、`IHighScoreStore`、`PlayerPrefsHighScoreStore` |
| `Service/` | `GameplayServices`：在游戏初始化时向框架登记创建，在玩家会话结束时清理 |
| `Editor/` | `GameplayUiLayoutCases`：界面布局用例，只在编辑器中参与检查 |

相关资源与数据：主界面入口配置在 `Assets/Data/Main/MainEntries.asset`（key 为 `Config/MainEntries`）；场景包括 `Scene/Login`、`Scene/Main`、`Scene/TargetPractice`；界面 key 包括 `UI/LoginHud`、`UI/MainHud`、`UI/GrowthWindow`、`UI/DailyRewardWindow`、`UI/PlaceholderPanel`、`UI/GameplayChrome`、`UI/GameplayPausePanel`、`UI/GameplayResultPanel`；表格在 `client/Tables/Datas/`（成长、每日签到、示例与文本表）；协议在 `client/Protocol/growth.proto` 与 `daily_reward.proto`；服务器业务模块在 `server/src/JunoFramework.Server.Logic/` 的成长与每日签到目录。

## 示例流程

### 登录与主界面

- `LoginEntry` 订阅登录成功与登录失败事件，进入登录场景时根据可用的账号 SDK 选择显示模式：只有 SDK 登录、同时显示账号密码与 SDK、或只有账号密码。登录成功后切换主场景；失败时显示对应原因并允许重试。玩家账号密码第一次登录会自动注册，之后校验密码；账号 SDK 登录使用一次性票据。
- `MainEntry` 是主场景入口，按 `MainEntries` 配置生成按钮并绑定入口标题文字。标题下方的状态条显示名字、等级、经验与金币；主界面还提供“退出登录”与“全部下载”入口。登录后第一次进入主界面会询问一次是否全部下载剩余远程内容；当天还能签到时自动弹出一次每日签到窗口。

### 成长

- 成长只有等级、经验与金币三类数值：等级最高二十级，经验足够时自动升级并把多出的经验带到下一级，金币通过打靶玩法赚取，也可以用金币购买经验包；金币不足、满级等正常拒绝以提示显示，即使窗口没有打开也会通过通知提示。
- 数值由服务器按表格计算并保存，客户端只发出购买或领取请求并把结果翻译成事件；窗口与状态条绑定可观察数据，所以服务状态与事件同一时刻生效。成长窗口的逻辑放在独立的逻辑类里，可以用假界面在冒烟测试中直接验证。

### 每日签到

- 一轮五天，每天可领一次；漏签不重置、不补签，一轮领完后的下一天回到第一天。换天按服务器配置的时区在固定时刻切换，默认是北京时间零点；换天由服务器到点主动推送全量数据，客户端不按本地倒计时自己换。
- 领取奖励由签到服务调用成长模块发放金币，成长服务照常处理推送并更新界面；签到窗口、自动弹出与卡片状态都在客户端显示，真正的日期判断与奖励校验在服务器。

### 玩法基座与打靶

- `GameplayEntry` 是公共玩法场景入口基类，负责暂停、切后台自动暂停、暂停与死亡及结算等模态窗口、返回键与暂停键路由、结算领奖与返回主界面。公共窗口有 `GameplayChrome`、`GameplayPausePanel`、`GameplayDeathPanel` 与 `GameplayResultPanel`；玩法场景只需要继承入口并补充自己的规则。
- 结算时把玩法编号与成绩上报给成长服务，奖励数值由服务器通过只导给服务器的奖励表计算，客户端只显示结果；一局只能领一次，请求不跟具体场景绑定。`TargetPracticeEntry` 是演示用的小玩法：限时打靶，靶子与子弹、命中特效使用对象池，点击发射子弹并累计命中数，时间到时显示结算并按命中数领取金币；最高分保存在本机。
- 公共示例层的界面与玩法不引用协议程序集，协议收发集中在服务程序集里；这一点由代码规矩检查确保，界面代码因此不会直接接触协议类型，替换服务实现时界面不需要跟着改。

## 扩展与替换

1. **保留并改造**：要保留登录、主界面、成长或签到，就改对应界面预制体、文本表与数值表；协议、表格或服务器模块改动后按 [manual.md](../manual.md) 第 3 节转换并同步服务器。
2. **替换成自己的场景或玩法**：沿用 `Scene/Login`、`Scene/Main` 时保留 key 与预加载标签，实现自己的场景入口；从主界面进入的新玩法可以在 `Config/MainEntries` 增加入口，并实现自己的 `SceneEntry` 或继承 `GameplayEntry`。
3. **替换服务与数据**：在 `Gameplay/<功能>/Service/` 下按 `GameplayServices` 的方式登记服务，在游戏初始化阶段向框架登记创建、在玩家会话结束时清理；协议与表格在客户端源文件里改，服务器模块在同步后一起替换，并按 [network-and-login.md](network-and-login.md) 的步骤完成联调。
4. **移除不需要的示例模块**：从产品配置的模块列表里去掉对应模块，再清理场景、分组、表格与文本引用，最后跑出包前检查确认没有残留依赖；逐文件清单见 [recipes/replacing-demo.md](../recipes/replacing-demo.md)。

## 测试与验证

- 冒烟测试中的 Gameplay、GameplayUiWindow、Growth、GrowthLogic、DailyReward、DailyRewardLogic、Login、Sdk、GameServices 等组按真实入口运行：切换场景、点击按钮、发送请求、接收服务器回复，再核对界面与数据。需要服务器的小组要开着开发模式的游戏服务器；每日签到组会拨动整台开发服务器的业务时间，因此默认跳过，需要时加启动参数 `-allowServerTimeShift`（网页用网址参数 `?allowServerTimeShift`）在专用开发服务器上单独运行，并在结束或异常时还原。
- 替换示例内容后，至少跑一遍冒烟测试与 `JunoFramework/检查/正式包内容检查（先整理图集）`；改了界面图或文字还要跑界面资源、界面文字与适配检查。

## 性能与限制

- 公共示例层是为了演示框架能力而写的小体量内容：成长只有等级、经验与金币，每日签到一轮五天，打靶是限时小玩法；它不是完整的商业游戏内容，复杂玩法、关卡与美术资源由项目自行扩展。
- 打靶的最高分只存在本机，不随账号同步；成长与签到依赖服务器，离线产品按产品配置裁剪模块与场景，具体行为以模块配置与手册说明为准。
- 界面预制体按通用模板制作，受布局、文字溢出与适配检查约束；示例界面与占位素材来自公开授权素材，正式项目应替换为自己的内容。平台支持与未验证范围见 [platforms.md](../platforms.md)。
