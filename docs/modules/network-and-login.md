# 网络与登录

网络与登录模块负责客户端和游戏服务器之间的连接、协议、共用规则、登录生命周期、玩家数据分发与账号 SDK 接入。它的原则是“界面不碰协议、服务只翻译结果、规则两边共用同一份代码”：连接层只关心消息怎么收发与重连，业务服务把回复翻译成事件，界面和玩法只订阅事件与可观察数据。服务器本身的实现见 [server-implementation.md](server-implementation.md)，协议、表格与服务器的取舍见 [protocol-tables-and-server.md](../decisions/protocol-tables-and-server.md)，服务与事件的约定见 [events-and-services.md](../decisions/events-and-services.md)。

## 职责

- 提供所有平台统一的连接入口：WebSocket 传输、Protobuf 消息、请求编号、超时、心跳、断线重连、会话恢复与请求去重。
- 管理协议的源文件、生成代码、版本与检查规则，并维护客户端和服务器共用的规则代码。
- 管理登录流程、当前玩家、按模块分发玩家数据，以及账号 SDK 的接入点与账号切换。
- 在连接失败、被踢、会话过期、需要更新、服务器维护等情况下给出明确的界面与回退路径。
- 与同一个仓库里的服务器共享协议、规则与表格导出，避免两边各维护一份。

## 程序集与代码位置

以下路径均相对 `client/Assets/Scripts/`：

| 路径 | 主要内容 |
|---|---|
| `Game/Net/` | `GameConnection`、`ConnectionSettings`、`ConnectionWatcher`、`ReconnectOverlay`、`NetServiceFactory`、`NetDevActions` |
| `Game/Net/Transport/` | `IWebSocket`、`DotNetWebSocket`、`BrowserWebSocket` |
| `Game/Login/` | `NetLoginService`、`LoginServiceFactory`、`PlayerDataFeed`、`NativeLoginSdk`、`FakeLoginSdk`、`NoLoginSdk`、`SdkAccountWatcher`、`SdkRoleReporter` |
| `Game/Contracts/` | 业务契约接口，如 `IProtocolConnection`、`Login`、`Net` 等契约目录 |
| `Game/Hot/` | `GameEntry`、`GameServices`、`LoginFlow`、`QuitFlow`、`GameFlow` |
| `Shared/Protocol/` | 生成的消息代码在 `Generated/`；手写 `Envelope`、`MessageRegistry`、`ProtocolFiles`、`PlayerDataParts` |
| `Shared/Rules/` | `AccountName`、`GrowthMath`、`IntMath`、`SharedRuleCases` |
| `Gameplay/*/Service/` | 游戏层服务，例如成长与每日签到的网络服务，属于 `JunoFramework.Gameplay.Service` |

协议源文件在 `client/Protocol/`，转换工具在 `client/Tools/protoc/`；服务器目录 `server/shared/` 是从客户端同步过去的只读副本。

## 连接与协议

- 所有平台都使用 WebSocket 与 Protobuf。连接只在登录时建立：启动、检查更新与下载阶段不需要连接游戏服务器。业务代码一般不直接使用连接，而是由业务服务发请求、订阅回复与推送。
- `GameConnection` 发请求时返回递增的请求编号，服务器回复带同一个编号，主动推送的编号为 0。连接上后先握手，握手带上协议版本与安装包版本；服务器只接受与自己相同的协议版本。旧客户端会收到需要更新，客户端比服务器新时会收到服务器维护中。
- 断线后按递增间隔自动重连，使用会话令牌恢复会话，并把还没有收到结果的请求按原编号重发。服务器按请求编号去重，处理过的请求直接回放原回复；恢复会话或重放之后，服务器会再推一次全量玩家数据。每一条进入游戏的登录会话有自己的会话纪元，回到登录界面后，之前发出、后来才到的结果会按失败收尾，不再改动当前玩家的状态。
- 心跳每十秒一次，超过时限没有任何消息或请求超时都会触发断线；重连失败到上限后放弃，界面弹出连接中断提示，玩家可以重试或回到登录界面。被踢、会话过期、需要更新与服务器维护都有各自的提示与回到登录的路径。
- 协议源文件写在 `client/Protocol/*.proto`，命名使用 `junoframework.*`，每种消息写消息编号并落在模块的编号段内；命名空间为 `JunoFramework.Protocol.*`。转换由菜单 `JunoFramework/服务器/转换协议` 调用固定版本的 protoc 完成，生成代码在 `Shared/Protocol/Generated/`，不要手改。
- 协议规矩是只加字段、不改已有字段的编号与类型，删掉的字段写 `reserved`；给玩家看的文字发文本 key，失败原因发枚举，要两边算一致的数值用整数。任何协议改动都要把 `Protocol/VERSION` 加一，客户端与服务器在同一个窗口一起发新版本；协议随包发布，不走热更。协议检查入口是 `JunoFramework/检查/协议规矩`。
- 共用规则放在 `Shared/Rules/`，客户端与服务器编同一份源码：账号名规则、成长计算、整数除法与万分比运算、两边都跑的共用测试数据。涉及两边一致的计算必须使用这套规则，不要各写一份。

## 登录、玩家数据与账号 SDK

- `NetLoginService` 实现登录接口：账号密码第一次使用时自动注册，之后校验密码；账号 SDK 登录使用渠道给游戏的一次性票据，服务器会等外部验证结果再回复，验证失败、超时或渠道拒绝都作为正常失败返回，不会阻塞逻辑线程。
- `LoginEntry` 与 `LoginHud` 是公共示例层的登录场景入口与界面，有三种显示模式：有可替代游戏登录的 SDK 时只显示 SDK 的登录与注册，并优先尝试自动登录；在编辑器与开发包里同时显示账号密码与 SDK 按钮；没有可用 SDK 时只显示账号密码。登录界面的文字来自文本表，登录失败的提示按失败原因选择。
- `PlayerSession` 保存当前玩家本身的信息，是一个可观察的数据源；登录成功时开始一次登录，回到登录界面时结束。游戏层服务登记在登录结束事件上清理自己持有的玩家数据，所以即使登录成功但还没进入游戏就回到登录界面，数据也会被清掉。
- 服务器下发的玩家数据由 `PlayerDataFeed` 按模块分发：每个模块的数据消息带一个编号，放在玩家数据的模块字典里；游戏层服务在创建时登记自己接收哪一种消息，数据交到服务手里时，所有服务都改完状态后才分发进入游戏或全量同步事件。框架的协议与玩家模块不认识具体游戏模块。
- 账号 SDK 通过原生桥提供统一接口：Android 上是自己写的 SDK 库，其他平台没有原生 SDK 时，编辑器与开发包使用假 SDK，正式包使用空实现。账号 SDK 自己登出或切换账号时，观察者会把游戏带回登录场景；角色信息上报由上报组件负责，等级来自游戏层登记的来源。
- 本仓库自带的账号 SDK 渠道名是 `junoframework`，游戏内账号格式是 `junoframework:<编号>`；SDK 账号服务运行在同一个进程里，接口为 `/sdk/*`，细节见 [server-implementation.md](server-implementation.md) 与 `server/SERVER_GUIDE.md`。

## 与服务器的同步与默认路径

- `server/` 与 `client/` 放在同一个仓库里相邻的目录。两边都需要的代码只在客户端改：协议、共用规则与生成代码、表格；同步命令在 `server/` 下执行：`dotnet run tools/sync-from-client.cs`，只检查不写入用 `-- --check`。同步会写入文件清单与来源记录，编译时按清单核对，被手改会编译失败。
- 客户端默认到相对 `client/` 的 `../server` 找服务器，可用环境变量 `JUNOFRAMEWORK_SERVER_DIR` 覆盖；服务器默认到相对 `server/` 的 `../client` 找客户端，可用环境变量 `JUNOFRAMEWORK_CLIENT_DIR` 覆盖。
- 通过编辑器菜单 `JunoFramework/服务器/启动游戏服务器` 启动时，会先检查并同步共用代码，再以开发模式在后台运行服务器；状态与日志写在 `Library/JunoFramework/GameServer.json` 与同目录的 `GameServer.log`。命令行方式与常见错误见 `server/SERVER_GUIDE.md`。
- 开发包与网页可以用启动参数或网址参数临时指定别的服务器地址；正式包的服务器地址必须是加密连接且不是本机地址，否则出包前检查会拦下。

## 扩展步骤

1. **新增一条协议**：在对应模块的 `client/Protocol/*.proto` 里加消息与消息编号，新模块新建文件和编号段；执行 `JunoFramework/服务器/转换协议` 与 `JunoFramework/检查/协议规矩`；同步服务器，在业务模块里注册处理函数；客户端在对应服务里发请求、把回复翻译成事件；最后把 `Protocol/VERSION` 加一，两边一起发新版本。
2. **新增一个游戏层服务**：代码放 `Gameplay/<功能>/Service/`，接口、实现、事件与状态各自分开；在构造函数里先订阅玩家数据，再挂连接的消息处理；状态用可观察数据对外只读；在 `GameplayServices` 里登记创建与清理；协议与服务器步骤同第 1 条。
3. **新增或替换账号 SDK**：实现登录 SDK 契约并替换原生实现或验证器；在原生侧只保留桥接与接口，具体渠道逻辑放在可替换的驱动里。没有真实 SDK 时可以用假 SDK 跑通编辑器与开发包的流程。
4. **更换服务器地址或连接参数**：优先改 `SystemSettings` 里的网络设置；默认地址、超时、重连间隔、放弃时间与重连提示延迟都在这里集中配置。

## 测试与验证

- 客户端冒烟测试中的 Net、Login、Sdk、Growth 等组需要开发模式的游戏服务器，覆盖握手、断线重连与去重、登录失败路径、玩家数据分发与业务请求；每日签到（DailyReward）组同样需要服务器，但会拨动整台开发服务器的业务时间，因此默认跳过，需要时加启动参数 `-allowServerTimeShift`（网页用网址参数 `?allowServerTimeShift`）在专用开发服务器上单独运行，结束或异常时还原。服务器单元测试覆盖会话、令牌、请求去重、模块处理、SDK 账号与外部等待。
- 协议与表格改动后，先在客户端转换并跑协议规矩与表格规矩，再同步服务器、跑服务器单元测试，最后回到客户端联调；改了共用规则时，客户端冒烟与服务器测试会各跑一遍同一组用例。
- 连接与登录的排查顺序是：确认服务器以开发模式启动、共用代码已同步、协议版本与表格版本一致，再看两端日志里的标签与请求结果。详细说明见 [manual.md](../manual.md) 第 9 节与 `server/SERVER_GUIDE.md` 第 10 节。

## 性能与限制

- 每个会话在同一时间未收到回复的请求数量有上限，超过上限时断线重连后最早请求的回复可能已经不在服务器的回复缓存里；业务应避免同时堆积大量未完成请求。
- 协议消息最大一兆字节；消息编号、字段兼容与版本规则靠转换与检查约束，握手消息的兼容只能靠人工遵守规矩，没有机器检查。客户端与服务端的表格版本不一致时只打警告、不拦截登录。
- 防作弊只有成绩范围检查与对局编号去重；对局编号只存在服务器内存中，服务器重启前开的对局在重启后无法领奖。同一次外部等待有超时限制，排在后面的请求可能排队；生产部署需要的加密、限流、备份与监控不在本仓库实现范围内，边界见 [server-production.md](../server-production.md)。
- 真机验证以 Windows、Android 与 WebGL 为主；真手柄、部分移动浏览器触屏与 iOS 未验证。离线产品不发布连接与登录服务，调用方要先判断能力是否存在，具体见 [glossary.md](../glossary.md) 的能力条目与 [modularity-and-build.md](modularity-and-build.md)。
