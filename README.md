# JunoFramework

JunoFramework 是一个面向 Unity 2022.3 + URP 的游戏框架：它既是可以直接打开运行的完整起始工程，也是一套可按产品裁剪能力、并带配套游戏服务器的客户端框架。

本仓库采用单仓库结构：根目录放文档、许可证与仓库文件，下面是 `client/`（Unity 客户端工程）和 `server/`（配套 .NET 10 游戏服务器）。客户端包含框架层与可运行的公共示例流程——启动、登录、主界面、成长、每日签到、打靶玩法——以及框架与公共流程的测试；服务器提供账号、玩家数据、成长、签到与 SDK 账号服务。第一次接触时，建议先用 Unity 打开 `client/` 跑一遍示例流程，再按工具面板和冒烟测试了解各项能力，最后按手册把示例替换成自己的项目内容。框架把每个系统都做成独立的入口与可替换的实现：资源和界面只认统一服务，业务服务通过事件与可观察数据通知界面，规则由服务器计算并保存。这样既可以直接运行本仓库的示例流程，也可以按产品需要逐层替换界面、玩法、表格、协议与服务器模块。

## 视频介绍

- [JunoFramework：可直接运行的 Unity 2022.3 + URP 游戏框架](https://www.bilibili.com/video/BV19T2jzvEhV/)
- [【Unity】资源管理与热更全流程拆解：分组、作用域、补丁、签名｜JunoFramework](https://www.bilibili.com/video/BV1bc2JzTEUf/)

## 特性

- **资源与更新**：Addressables 封装、分组与 key 自动生成、图集整理与检查、远程下载 / 热更 / 补丁、内容签名与回滚；
- **启动与场景**：固定启动顺序、场景调度、Loading、进场景前下载与预加载；
- **界面系统**：窗口栈、模态与阻塞规则、返回键与暂停键路由、确认框与提示、屏幕适配与安全区、复用列表、本地化文字与字体；
- **公共功能**：输入、相机、画质分档、声音、表格（Luban）、多语言；
- **网络与登录**：WebSocket + Protobuf、断线重连与请求去重、玩家数据、原生桥、账号 SDK 扩展点、配套服务器；
- **模块化与构建**：模块与产品配置、能力裁剪、出包前检查、热更构建、包审计；
- **公共示例流程**：登录、主界面、成长、每日签到、打靶玩法与公共玩法窗口；
- **开发与调试工具**：开发者面板、编辑器检查与正反例工具、冒烟测试、Roslyn 分析器。

## 这份框架适合谁

如果你正在做一个 Unity 项目，希望一开始就有可靠的启动流程、资源加载与热更、界面栈、表格与多语言、网络连接和一套能本地联调的游戏服务器，可以直接从这个仓库开始：它把常见的坑提前处理好，把每个系统收在统一入口后面，规则由服务器计算与保存。

你可以先用内置的示例流程把工程跑起来，看清每个系统如何协作，再按自己的项目替换界面、玩法、表格、协议和服务器模块。框架不要求你一次全部用上：模块与产品配置可以按需要裁剪能力，出包、检查和测试都会按配置生成对应的计划，删掉不用的模块不会留下悬空的引用。

文档按“先跑起来、再读原理、最后动手改”的顺序组织：先看起步指引和操作手册，遇到想了解设计取舍的地方再看架构、模块说明和决策记录；资源加载另有带小测的学习手册，适合边读边练。源码里每个模块都有清晰的入口与边界，编辑器工具把检查、出包、测包与调试按钮收在同一个工具面板里，发现问题时可以很快定位到对应的系统。

本仓库自有代码采用 MIT 许可，第三方组件与素材的许可与署名单独列在 `THIRD_PARTY_NOTICES.md`；本仓库不接受外部提交与合并请求（Pull Request），使用与问题反馈约定见 `CONTRIBUTING.md`，安全相关问题按 `SECURITY.md` 私下反馈，版本变化记录在 `CHANGELOG.md` 中。文档与界面以中文为主，代码里的标识符、协议字段和配置键沿用英文命名，便于在编辑器、代码与配置之间对照查找。

本仓库的示例流程覆盖登录、主界面、成长、每日签到与打靶，足够用来验证网络、表格、界面、资源与服务器链路是否打通；熟悉之后按配方替换成自己的内容即可。上手时最常见的三个问题是：Unity 打开了仓库根目录而不是 `client/` 目录、表格或协议还没转换、游戏服务器没有以开发模式启动。按环境要求与快速开始的顺序逐条检查，通常很快就能看到登录界面。遇到报错时，先读完整的错误文本与日志标签，再按操作手册的常见问题一节定位；不要在没看清原因前反复重装环境或跳过检查。每次改完代码、资源或配置，建议至少跑一遍冒烟测试与出包前检查，确认示例流程仍然正常；准备发布时再按发布签名与平台说明补齐密钥、公钥和部署配置。

## 环境要求

| 依赖 | 用途 |
|---|---|
| **Unity 2022.3.62f3**（URP 14.0.12） | `client/` 工程本体；建议安装 Android 与 WebGL 构建支持 |
| **.NET 10 SDK** | 运行、编译和测试 `server/`（服务器、共用代码同步、单元测试） |
| **.NET 8 SDK 或运行时** | `client/Tools/Luban` 的表格转换（目标框架为 net8.0，.NET 10 不替代） |
| **Python 3** | `fonttools` 供 `make_font.py`；`openpyxl` 供 `edit_text.py`（用普通 Python 运行，不要加 `-I`）；其余脚本只用标准库 |
| **OpenSSL**（`openssl` 命令行） | 发布签名用的密钥生成与公钥导出；步骤见 [docs/release-signing.md](docs/release-signing.md) |
| **HybridCLR**（Unity 菜单 `HybridCLR/Installer...`） | 出 Android / WebGL 包前安装，需要联网 |
| **git** 与网络 | 首次导入时 Unity 解析 `client/Packages/manifest.json` 里的 git URL 依赖（HybridCLR、Luban、UniTask）需要本机安装 git 并能访问 GitHub；导入缓存后可离线运行 |

> **关于 git**：首次导入需要本机有 git 并能访问 GitHub（见上表）；导入完成后，运行 `client/` 并不依赖 git——直接复制完整仓库目录也能用。装了 git 时，少数编辑器功能会顺带使用它（构建信息里的提交号、图集整理对比、工具面板未提交文件数）；没有 git 时自动降级。直接复制目录、未纳入 git 时，同步服务器共用代码后 `server/shared/SOURCE.txt` 记 `client_commit: unknown`；放进 git 仓库后重新同步会写入真实提交号。

## 快速开始

1. **用 Unity Hub 打开 `client/` 目录**（不要打开仓库根目录；根目录不是 Unity 工程）。首次导入会联网解析包；完成后 Console 没有红字、菜单栏出现 `JunoFramework` 即成功。更完整的起步检查点与首次导入排错见 [docs/getting-started.md](docs/getting-started.md)。
2. **转换表格和协议**（生成代码或数据还没生成时）：
   - `JunoFramework/资源/转换表格`
   - `JunoFramework/服务器/转换协议`
3. **启动游戏服务器**：菜单 `JunoFramework/服务器/启动游戏服务器`。它会先检查并同步 `server/shared/`，再在后台以开发模式启动服务器，默认监听 `http://127.0.0.1:59339`。客户端默认到相对 `client/` 的 `../server` 找服务器；服务器默认到相对 `server/` 的 `../client` 找客户端。状态和日志写在 `Library/JunoFramework/GameServer.json` 与 `GameServer.log`。进入 Play 时默认自动启动。
4. **运行示例流程**：打开 `Assets/Scenes/Boot.unity` 按 Play：Boot → 登录场景（账号密码登录，第一次使用的账号自动注册；有可用账号 SDK 时也可 SDK 登录）→ 主界面（状态条与成长、签到、全部下载、打靶入口）→ 成长窗口购买经验包、每日签到自动弹出 → 打靶玩法（限时一局，结算按命中数领金币）→ 返回主界面。
5. **认识工具面板**：菜单 `JunoFramework/工具面板`，可查看与运行出包、远程内容、测包、服务器、检查、资源与自检工具，每个工具带说明与确认标签。
6. **跑冒烟测试**（可选）：停在登录界面、不要先登录，从右上角 DEV → Tests & Scenes → Run Smoke Tests。登录、SDK、成长、网络、签到等组需要开发模式的游戏服务器（默认会自动启动）。

详细步骤见 [docs/manual.md](docs/manual.md)，设计说明见 [docs/architecture.md](docs/architecture.md)，服务器用法见 [server/README.md](server/README.md) 与 [server/SERVER_GUIDE.md](server/SERVER_GUIDE.md)。

## 目录结构

| 路径 | 内容 |
|---|---|
| `client/` | Unity 工程（**用 Unity Hub 打开这一层**）：`Assets/`、`Packages/`、`ProjectSettings/`、`Protocol/`、`Tables/`、`ArtSource/`、`ServerExport/`、`Tools/` 内置工具链 |
| `client/Assets/Scripts/` | `Core/` 基础；`Game/` 框架主体（部分热更）；`Gameplay/` 公共示例层（登录、主界面、成长、签到、PlayScene、打靶与服务）；`Shared/` 与服务器共用的协议和规则；`Tests/` 测试；`Dev/`、`Editor/`、`Analyzers/` 开发与编辑器能力 |
| `client/Assets/Scenes/`、`client/Assets/Data/`、`client/Tables/`、`client/Protocol/` | 场景（Boot、Login、Main、TargetPractice 与 Test）、数据与表源、表格源、协议源 |
| `client/Assets/Plugins/` | 原生插件（Android / iOS / WebGL） |
| `client/Tools/` | 内置工具链（见下） |
| `server/` | 配套 .NET 10 游戏服务器：`JunoFramework.Server.sln`、`src/` 三个项目、`tests/JunoFramework.Server.Tests`、`tools/sync-from-client.cs`、`shared/`、`README.md`、`SERVER_GUIDE.md` |
| `docs/` | 架构与模块文档、操作手册、决策记录、学习手册 |
| 根目录文件 | `README.md`、`LICENSE`、`THIRD_PARTY_NOTICES.md`、`CONTRIBUTING.md`、`SECURITY.md`、`CHANGELOG.md`、`.gitignore` |

### 内置工具链（`client/Tools/`）

- `Luban/`：表格转换（`Luban.dll`，需 .NET 8）；
- `protoc/`：协议转换（`bin/protoc.exe`，**仅 Windows 版**；其他系统请换同版本的对应平台包）；
- `serve_webgl.py`：WebGL 本地测试服务器；`perf_log.py`：性能日志转 CSV；`content_sign.py`：内容签名与审计；
- `make_font.py` + 字表：字体生成（输出 `JunoFrameworkSans-{Boot,Main,CJK}.ttf`，依赖 fonttools）；
- `edit_text.py`：文本表命令行编辑（依赖 openpyxl，需普通 Python）；
- `Roslyn/`：分析器工程、构建脚本与核对工具（`build.py` 的 `build` / `check` 子命令）。

`client/Tools/` 只包含上面这些运行与内容制作工具。

## 文档索引

- [docs/getting-started.md](docs/getting-started.md) —— 起步指引：检查点、首次导入常见错误与下一步。
- [docs/architecture.md](docs/architecture.md) —— 架构：定位与边界、分层与程序集、启动顺序、资源管理、场景与界面、输入 / 相机 / 画质 / 音频、表格与多语言、网络与服务器、原生与 SDK、模块化与构建、开发与调试工具、内置工具链、作为新项目起点、术语表、服务器架构摘要。
- [docs/manual.md](docs/manual.md) —— 操作手册：第一次跑起来、日常开发、表格 / 文字 / 协议、资源 / 界面 / 场景、做一个新功能、出包 / 测包 / 热更 / 发布、用本仓库开始新项目、内置工具链速查、常见问题与限制。
- [docs/highlights.md](docs/highlights.md) —— 亮点速览：这套框架解决哪些常见问题、各模块的看点。
- [docs/glossary.md](docs/glossary.md) —— 完整术语表（架构与手册共用的术语解释）。
- [docs/modules/](docs/modules/) —— 模块说明：启动与场景、资源与热更、界面、网络与登录、表格与本地化、输入与渲染、音频、模块化与构建、公共示例层、测试与开发工具、服务器实现。
- [docs/decisions/](docs/decisions/) —— 关键决策记录：图集、音频压缩、资源分组与热更、事件与服务、输入与渲染、性能与内存、模块化与确定性构建、协议 / 表格 / 服务器、测试与验证。
- [docs/resource-loading-handbook/index.html](docs/resource-loading-handbook/index.html) —— 资源加载学习手册（额外学习材料）：6 节短课 + 1 节综合复习（HTML，含小测）+ 速查表，结合 Addressables 讲清 JunoFramework 的分组 / key / label / 资源目录、引用计数与作用域、对象池、打包边界、热更、下载、缓存与签名。
- [docs/recipes/replacing-demo.md](docs/recipes/replacing-demo.md) —— 配方：把公共示例流程替换成自己的游戏；[docs/recipes/adding-smoke-test.md](docs/recipes/adding-smoke-test.md) —— 配方：加一组冒烟测试。
- [docs/release-signing.md](docs/release-signing.md) —— 发布签名：密钥生成、公钥登记、签名与审计；[docs/platforms.md](docs/platforms.md) —— 平台边界；[docs/server-production.md](docs/server-production.md) —— 服务器部署边界；[docs/license.md](docs/license.md) —— 许可说明。
- `server/README.md` —— 服务器简介、目录与快速开始。
- `server/SERVER_GUIDE.md` —— 服务器配置、日志、开发指令、同步、业务模块、SDK 账号接口与常见问题。
- `THIRD_PARTY_NOTICES.md` —— 第三方组件与素材的许可证和署名。
- [LICENSE](LICENSE) —— 本仓库自有代码的许可证（MIT）。
- [CONTRIBUTING.md](CONTRIBUTING.md)、[SECURITY.md](SECURITY.md)、[CHANGELOG.md](CHANGELOG.md) —— 贡献与使用说明（不接受外部提交）、安全披露与版本记录。

## 已知边界

- 本仓库包含框架层与公共示例流程（登录、主界面、成长、每日签到、打靶）以及测试；要做自己的游戏，按 [docs/manual.md](docs/manual.md) 第 7 节替换或扩展公共示例层，或按 [docs/recipes/replacing-demo.md](docs/recipes/replacing-demo.md) 逐文件替换。
- 本仓库不带 `client/README.md`；根目录的 README 只说明仓库与用法。
- 平台验证以 Windows（开发与测试）、Android、WebGL 为主；iOS 只有存根，需要 Mac 与 Xcode 自行接入验证；详见 [docs/platforms.md](docs/platforms.md)。
- `client/Tools/protoc` 只带 Windows 版；其他系统需要自行替换为同版本 protoc。
- `server/` 面向本机开发与测包（默认 `http://127.0.0.1:59339`，SQLite 存储，开发模式带开发指令）；正式部署所需的域名、证书、CDN 与生产数据库不在本仓库范围内，边界见 [docs/server-production.md](docs/server-production.md)。
- 仓库里的图片、字体、DLL 等大文件以普通文件存放，不依赖 Git LFS，用 git 克隆即可完整获取；首次导入需要 git 与网络（见环境要求）；导入完成后直接复制目录得到的非 git 目录可以运行，但服务器同步会记 `client_commit: unknown`。
