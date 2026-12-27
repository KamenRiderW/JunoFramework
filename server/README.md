# 游戏服务器

`server/` 是 JunoFramework 的游戏服务器：账号、玩家数据、成长、每日签到这类一问一答的请求；顺带是本项目自己写的渠道 SDK 的账号服务器（`/sdk/*`，HTTP + JSON）。客户端在同一个仓库的 `client/` 目录（Unity 工程），客户端用法见 [docs/manual.md](../docs/manual.md)、架构见 [docs/architecture.md](../docs/architecture.md)。解决方案、项目名和命名空间都叫 `JunoFramework.Server`。

服务器只负责账号和在线数据，不含关卡玩法逻辑；所有客户端通过 WebSocket 长连接和它通信，业务在一个逻辑线程上按顺序处理，保证同一个玩家的请求先来后到。开发和测包时，Unity 菜单会自动检查并同步共用代码，再在后台启动本机服务器；命令行方式适合单独排查服务器问题或跑单元测试。

- 语言和框架：C# / .NET 10、ASP.NET Core（Kestrel）自带的 WebSocket；所有平台的客户端（Windows、安卓、WebGL）都连 `/ws`。
- 协议：Protobuf（Google.Protobuf 3.36.2，和 `client/Tools/protoc/` 的 protoc 36.2 对应）。
- 存储：开发时用 SQLite（`src/JunoFramework.Server/Data/players.db`：框架的字段一个玩家一行，各业务模块的存档各一行；SDK 账号在 `sdk_accounts.db`；不进 git）。正式部署的数据库以后再选。
- 默认在本机跑，给开发和测包用；正式部署（云服务器域名、证书、CDN 与生产数据库）的边界见 [docs/server-production.md](../docs/server-production.md)。

## 目录

下表是服务器目录里主要文件夹的用途，路径都相对于 `server/`。

| 路径 | 是什么 |
|---|---|
| `src/JunoFramework.Server` | 宿主（net10.0）：Kestrel + WebSocket（`/ws`、`/health`）、SDK 账号接口（`/sdk/*`）、连接管理 `Net/`、一个逻辑线程、配置、日志、SQLite（`Hosting/`） |
| `src/JunoFramework.Server.Logic` | 业务核心和模块：会话、握手、请求去重（`GameLogic`），玩家、登录、成长、每日签到（`Players/`、`Login/`、`Growth/`、`DailyReward/`；模块存档的 `.proto` 和生成的 `Generated/` 在各自的文件夹里），SDK 账号（`Login/Sdk/`）。**纯 C#，.NET Standard 2.1、C# 9**：不碰网络、线程、数据库（都走接口；要等外部结果的请求用 `RequestContext.ReplyAfter`，结果由宿主排回逻辑线程），以后的单机版要把它直接跑在客户端里 |
| `src/JunoFramework.Shared` | 编 `shared/` 下的共用代码（协议、共用规则），按 `shared/MANIFEST.txt` 核对没被手改 |
| `tests/JunoFramework.Server.Tests` | 单元测试（xUnit）：业务核心用假的连接和时钟测，宿主的 SQLite 存储（玩家、SDK 账号）用临时文件测 |
| `shared/` | **从客户端工程同步来的，只读**：协议的生成代码、共用规则、表格的服务器导出（`ServerExport/`）。`SOURCE.txt` 记着来自客户端的哪个提交 |
| `tools/sync-from-client.cs` | 同步脚本（顺带用客户端工程的 protoc 生成模块的存档消息） |

## 快速开始

要装 .NET 10 SDK（`winget install Microsoft.DotNet.SDK.10`）。客户端工程默认放在旁边（`../client`）。第一次跑之前先同步共用代码：服务器用到的协议、共用规则和表格都来自客户端工程，同步脚本会把它们拷进 `shared/` 并记下每个文件的校验值。下面三条命令分别是同步共用代码、用开发配置启动服务器、跑服务器单元测试。

```
dotnet run tools/sync-from-client.cs                                  # 从客户端工程同步共用代码和表格
dotnet run --project src/JunoFramework.Server -- --environment Development  # 开发模式启动，地址 ws://127.0.0.1:59339/ws
dotnet test tests/JunoFramework.Server.Tests                          # 单元测试
```

平时不用自己敲命令：Unity 里的菜单 `JunoFramework/服务器/启动游戏服务器` 会先同步、再在后台启动，进 Play 时也会自动启动。菜单启动的服务器在后台运行，控制台输出写进客户端工程的 `Library/JunoFramework/GameServer.log`；开发数据放在 `src/JunoFramework.Server/Data/`，不进 git，停掉服务器后可以删掉重新开始。

## 注意

- `shared/` 是从客户端工程同步来的只读副本，不要直接改；协议、共用规则或表格要改，先在客户端工程里改，再运行同步脚本。
- 正式环境要配置令牌密钥，否则服务器不会启动；本机开发模式会自动生成一个开发用的密钥。
- 服务器只接受和客户端相同的协议版本，两边要一起更新；同步共用代码后重启服务器，新代码才会生效。
- 服务器目录里只有源代码和配置，日志和数据库会在运行时生成，它们已经写进 `.gitignore`，不会被提交。
- 服务器与客户端共用同一份协议和表格导出：改完这些源文件后先同步再启动，能避免多数联调问题；开发数据与日志都是本机临时文件，可以随时停掉服务器后清空重来，不会影响仓库里的源文件。

详细的用法（配置、日志、开发指令、加一条协议、SDK 账号接口、常见的错）见 [SERVER_GUIDE.md](SERVER_GUIDE.md)。

## 第三方组件与许可证

服务器里的表格读表辅助代码来自 Luban（MIT，许可证见 `src/JunoFramework.Server.Logic/ThirdParty/Luban/LICENSE`）。服务器使用的 NuGet 包（直接与传递依赖）和其它第三方组件见仓库根目录的 `THIRD_PARTY_NOTICES.md`。
