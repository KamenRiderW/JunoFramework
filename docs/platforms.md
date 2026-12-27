# 平台支持与边界

这份文档说明 JunoFramework 在各平台上的支持范围、已经验证过的内容、只在存根阶段或完全未验证的部分，以及固定版本工具链的限制。平台支持矩阵不是商店合规清单，也不承诺对所有平台的 Player 构建与发布流程负责；遇到未列出的平台或版本时，按本文的边界自行评估与验证。

## 1. 支持矩阵

| 平台 | 产品 id | 脚本后端 / 分发方式 | 当前状态 | 说明 |
|---|---|---|---|---|
| Windows（`StandaloneWindows64`） | `offline-windows`（`Standalone` / `None`）、`online-windows`（`Standalone` / `Resources`） | Mono | **已验证**：编辑器导入、编译、Play 走通示例流程、Windows 开发包与检查/冒烟 | 代码随包，不做远程代码热更；离线产品为单机式，在线产品支持资源更新与远程内容；本机游戏服务器在 Windows 上运行 |
| Android | `online-android` | IL2CPP / `Mobile` / `CodeAndResources` | **已验证**：编辑器导入、Android 真机开发包、原生桥与联调 | 需要 HybridCLR 与 Android Build Support；带原生 androidlib（平台桥与自带 SDK）与广告模块的原生入口；`ProjectSettings.asset` 的 `AndroidMinSdkVersion` 为 22，目标 SDK 未显式指定（由 Unity 默认）；真机通过 USB 调试与端口转发连接本机服务器 |
| WebGL | `online-webgl` | IL2CPP / `Web` / `CodeAndResources` | **已验证**：编辑器导入、浏览器开发包、启动/下载/热更与网络联调 | 单线程运行；网络、音频与应用更新使用 `Assets/Plugins/WebGL/*.jslib`；浏览器内存有限，完整冒烟套件可能无法一次跑完；没有持久化的已验证缓存存储；用本机资源服务器（默认 59338）提供页面与资源 |
| iOS | 无出包产品 | — | **仅存根、未验证** | `client/Assets/Plugins/iOS/JunoFrameworkSdk.mm` 只是形状：`JunoFrameworkSdk_IsAvailable` 返回 0，其余函数回复 `not_available`；在 Windows 上无法编译；需要 Mac、Xcode 与真机自行接入并验证。请不要把它当作已支持平台 |
| macOS / Linux（作为开发或运行主机） | 无 | — | **未验证** | Unity 编辑器与 Python 流程理论上可用，但生成、构建、检查与 Player 运行均未在非 Windows 主机上验证；`client/Tools/protoc` 只带 Windows 版可执行文件；需要自行换同版本 protoc 并重新验证 |
| `test-windows-web` | 测试产品 | Mono / `Web` / `Resources` | 仅测试与验证用 | 用于在 Windows 上验证远程内容相关行为，不在 `developmentProducts` 里，不是发布产品 |
| `l2-*` 夹具产品（8 个） | `l2-appupdate-off/on/webgl-off/webgl-on`、`l2-login-only`、`l2-net-only`、`l2-ads-off/on` | 按配置 | 仅模块解析与自动化测试夹具 | 验证模块启停、能力裁剪与平台/更新组合；不参与正式产品发布，不要当成可发布产品 |

产品与模块的字段含义、改法示例和配置夹具见 [architecture.md](architecture.md) 第 9 节与 [modularity-and-build.md](modules/modularity-and-build.md)。

这张表里的“已验证”是指在本仓库的开发与测包环境中实际跑过导入、编译、示例流程与对应检查，并不代表所有设备、所有浏览器版本或所有商店渠道都得到了保证；标为“仅存根、未验证”或“未验证”的平台，请不要按已支持来设计上线计划。你的项目如果需要新增平台，应先确认 Unity、原生插件、输入、音频、网络与构建配置在该平台上的行为，再把验证结果写成自己的平台说明与检查项。

## 2. 各平台已验证与未验证的范围

**已验证（Windows、Android、WebGL）**：

- 编辑器（Use Asset Database）：首次导入、转换表格与协议、Play 走通登录 → 主界面 → 成长 / 每日签到 → TargetPractice、编辑器检查与正反例、冒烟测试（依赖服务器的组要求开发模式服务器）。
- Windows 开发包：出开发包、运行、Play 流程与冒烟测试；本机 `serve_webgl.py` 之外的平台相关构建按手册操作。
- Android 真机开发包：出开发包、在真机上安装运行、触屏输入、原生桥、登录/网络/成长/签到等流程；部分系统的返回键回调路径未在真机验证。
- WebGL 浏览器开发包：页面加载、资源服务器、远程内容下载与补丁流程、浏览器网络传输、音频与界面；浏览器内存有限，完整套件可能只能分阶段运行。
- 服务器：`server/` 在本机开发模式下的单元测试与客户端联调通过；`dotnet test tests/JunoFramework.Server.Tests` 可独立运行，不依赖真实网络。

**未验证或明确不在范围内**：

- iOS 的编辑器/真机构建、原生 SDK 调用与任何运行时行为全部未验证；iOS 没有产品配置，也不在开发产品列表里。
- 真手柄未实机验证；手机浏览器里的触屏只在桌面环境模拟过；Android 部分系统的返回键回调路径未验证。
- 真机性能与画面效果只做了脱敏的对比摘要与可复现步骤，不是面向所有机型的支持清单；具体设置以项目目标机型实测为准，见 [performance-and-memory.md](decisions/performance-and-memory.md) 与 [input-and-rendering.md](decisions/input-and-rendering.md)。
- 商店上架合规（AAB、隐私政策、账号删除线上流程、渠道 SDK 上架审核、应用商店签名与证书管理）不在本仓库范围内；本仓库只提供框架、示例与开发/测包工具。
- 持续集成配置、跨操作系统生成与验证、生产服务器部署均不在本仓库范围内，见 [server-production.md](server-production.md) 与 [architecture.md](architecture.md)。

判断某个平台是否“能用”，要分开看三件事：编辑器里能否编译与 Play、Player 构建能否出包并在目标设备上运行、发布与合规流程是否走通。本仓库覆盖了前两项中的开发与测包路径，第三项只留给项目方根据自己的商店、渠道与合规要求完成。因此在实际项目里，即使某个平台在表中标为已验证，也仍然需要按你的目标机型、浏览器与发布渠道重新做一次冒烟和必要的真机检查。

## 3. 固定 Unity 版本与升级边界

- 本仓库固定使用 **Unity 2022.3.62f3**（URP 14.0.12）；包版本固定在 `client/Packages/manifest.json` 与 `client/Packages/packages-lock.json` 中，包括 Addressables 1.22.3、Input System 1.19.0、Cinemachine 3.1.7、Timeline 1.7.7、TextMeshPro 3.0.7 等，以及三个 git URL 包：HybridCLR v8.15.0、Luban v1.2.0、UniTask 2.5.10。
- 仓库没有为其它 Unity 版本、URP 版本或 Unity 6 做兼容承诺，也没有自动升级迁移工具。升级 Unity 或关键包后，需要重新验证：首次导入无红字、协议与表格转换、编辑器检查/正反例、冒烟测试、各目标平台的开发包与出包前检查，以及原生插件与 HybridCLR 的兼容性。
- 工具链版本也是固定的：服务器与共用代码目标为 .NET 10；`client/Tools/Luban` 需要 .NET 8；`client/Tools/protoc` 为 36.2（与 `Google.Protobuf` 运行时 3.36.2 对应）；分析器用 `client/Tools/Roslyn/build.py` 重建与核对。
- 协议（`client/Protocol/VERSION`）、表格数据版本（`Tables/Datas/Version.xlsx`）与内容签名密钥代际都有各自的版本约束：协议改动必须客户端与服务器一起发布；表格版本不一致只警告但应一起更新；签名轮换链遵循 [release-signing.md](release-signing.md) 的规则。

固定版本的好处是行为可复现、文档、示例与检查结果能对得上；代价是升级时要自己承担验证工作。因为本仓库的框架代码依赖特定的 Unity、URP、Addressables 与原生插件版本，不能假设换一个大版本后只改几个编译错误就万事大吉：资源打包、图集压缩、输入系统、渲染管线、HybridCLR 与服务器共用代码都可能出现细微差异。升级前请先保留一份能运行的版本，再在新的工作目录里逐步升级，并把导入结果、转换结果、检查结果与各平台冒烟结果对照一遍，确认没有新增错误或未解释的行为变化后再切换。

## 4. 内置工具链的平台边界

| 工具 | 平台要求 | 说明 |
|---|---|---|
| `client/Tools/protoc/bin/protoc.exe` | **仅 Windows 版** | 协议转换用；其它系统请从同版本（36.2）发布包替换为对应平台的可执行文件，并保持 `include/` 版本一致 |
| `client/Tools/Luban/` | 需要 .NET 8 SDK 或运行时 | 表格转换（Windows、macOS、Linux 上有 .NET 8 即可运行，但非 Windows 未验证） |
| `client/Tools/Roslyn/build.py` | 需要 .NET SDK 与 NuGet 网络（首次） | 分析器构建与核对；不依赖 git |
| `client/Tools/make_font.py` | Python 3 + `fonttools` | 字体子集生成；字体源文件与参数固定，可重复生成 |
| `client/Tools/edit_text.py` | 普通 Python（不要 `-I`）+ `openpyxl` | 文本表命令行编辑 |
| `client/Tools/serve_webgl.py` | Python 3 标准库 | WebGL 本地测试资源服务器；与编辑器 Hosting Service 共用 59338 端口，不能同时开 |
| `client/Tools/content_sign.py` | Python 3 标准库 + `openssl` 命令行 | 发布签名与审计；见 [release-signing.md](release-signing.md) |
| `client/Tools/perf_log.py` | Python 3 标准库 | 性能日志转 CSV |

## 5. 原生插件、SDK 与渠道边界

- Android：`Assets/Plugins/Android/JunoFrameworkPlatform.androidlib` 与 `JunoFrameworkSdk.androidlib` 是平台桥与自带账号 SDK 的安卓部分；真实渠道 SDK 需要自行接入替换原生实现，并按项目要求做 AAB/商店签名、隐私合规与账号删除流程。自带的 SDK 账号服务在 `server/` 的 `/sdk/*`，其登录接口没有限流与防暴力破解，令牌明文保存在设备上，刷新没有宽限期，生产使用前按 [server-production.md](server-production.md) 加固。
- WebGL：`JunoFrameworkSocket.jslib`、`JunoFrameworkAudio.jslib`、`JunoFrameworkAppUpdate.jslib` 提供浏览器侧的套接字、音频与应用更新桥接；WebGL 为单线程运行，需要浏览器支持对应 WebGL 版本。浏览器缓存与已验证缓存的限制见 [assets-and-hot-update.md](modules/assets-and-hot-update.md) 的性能与限制一节。
- iOS：`Assets/Plugins/iOS/JunoFrameworkSdk.mm` 仅为存根，未编译、未验证；接通真实 SDK 需要 Mac、Xcode、设备与渠道文档，并在项目里补上 iOS 产品配置、签名与验证。

## 6. 未验证项与触发条件

下表把没有验证的部分集中列出，便于项目在计划里明确风险与负责人；这些项目不是“以后再补”就能消失的，而是需要在对应触发条件出现时安排真实环境验证。如果某个平台或能力对你的项目是必需的，请把它当成自己的首个验证任务，而不是只依赖本文或示例仓库里的开发包结果。

| 未验证项 | 影响 | 触发条件 | 谁验 |
|---|---|---|---|
| iOS 构建、原生 SDK 与运行 | 无法声明 iOS 支持 | 首次接入 iOS 产品时 | 项目方/平台 owner |
| 非 Windows 主机上的生成、构建与运行 | 生成器与工具链只在 Windows 上验证；protoc 只有 Windows 版 | 需要跨平台开发或发布时 | 工具链 owner |
| Windows / Android / WebGL 的正式包与商店发布 | 只验证开发包与本地正式测试流程；商店签名、AAB、隐私与合规未做 | 首次上架或接渠道 SDK 时 | 发布 owner |
| 真手柄、移动浏览器触屏、Android 部分系统返回键 | 输入体验在这些环境下未实测 | 需要支持对应设备/浏览器时 | 输入 owner |
| 性能与机型矩阵 | 只有脱敏对比摘要与可复现步骤，不是所有机型结论 | 设定最低支持机型或出现卡顿/发热时 | 性能 owner |
| 多实例与生产部署 | `server/` 是本机开发与测包参考实现 | 首次正式部署时 | 部署 owner |

相关文档：[architecture.md](architecture.md)、[modularity-and-build.md](modules/modularity-and-build.md)、[server-production.md](server-production.md)、[release-signing.md](release-signing.md)、[testing-and-evidence.md](decisions/testing-and-evidence.md)。各模块页的“性能与限制”一节也分别列出了输入、音频、资源、界面与服务器在平台上的边界，遇到跨模块问题可以结合那些页面一起看；准备正式发布前，再按发布签名与服务器部署边界把密钥、证书、内容上传与生产加固补齐。如果项目需要支持未列出的平台或新版本引擎，先把本文当作现状基线，再制定自己的验证范围与验收条件，避免直接把示例仓库的已验证结论套用到新的环境中。
