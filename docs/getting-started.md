# 起步指引

这份指引带你在自己的电脑上从零开始把 JunoFramework 跑起来：先准备好环境，再一步步完成首次导入、转换表格与协议、启动本机游戏服务器、按 Play 走通示例流程、最后跑一遍冒烟测试。每一步都给出可以观察的检查点与期望日志，最后附上首次导入与启动时最常见的错误表。更完整的日常操作见 [manual.md](manual.md)，设计说明见 [architecture.md](architecture.md)，各模块说明见 [modules/](modules/)。

## 1. 环境前提

| 依赖 | 版本或要求 | 用途 |
|---|---|---|
| **Unity** | **2022.3.62f3**（URP 14.0.12）；在 Unity Hub 里安装并勾选 Android / WebGL Build Support | 打开 `client/` 工程；本仓库固定使用这一 Unity 版本，未针对其它版本做兼容承诺 |
| **.NET 10 SDK** | `winget install Microsoft.DotNet.SDK.10` | 运行、编译与测试 `server/`；命令行构建工具 |
| **.NET 8 SDK 或运行时** | `winget install Microsoft.DotNet.SDK.8` | `client/Tools/Luban` 的表格转换（目标框架为 net8.0，.NET 10 不替代） |
| **Python 3** | 普通 Python（不要用 `-I` 运行依赖第三方库的脚本） | 供 `client/Tools/` 脚本使用 |
| `fonttools` | `pip install fonttools` | `python Tools/make_font.py` 生成字体 |
| `openpyxl` | `pip install openpyxl` | `python Tools/edit_text.py` 编辑文本表；运行时要加普通参数，不要用 `-I` |
| **OpenSSL** | `openssl` 命令行在 PATH 中可执行；用 `openssl version` 检查 | 发布签名时生成密钥、导出公钥与签名；步骤见 [release-signing.md](release-signing.md) |
| **git 与网络** | 首次导入需要本机安装 git 并能访问 GitHub | `client/Packages/manifest.json` 里的 HybridCLR、Luban、UniTask 是 git URL 依赖；导入缓存后可离线运行 |
| **HybridCLR**（出 Android / WebGL 包前） | Unity 菜单 `HybridCLR/Installer...`，需要联网 | 只为 Android / WebGL 出包前安装；只在 Windows 上跑示例可以先不装 |
| `protoc` | `client/Tools/protoc/bin/protoc.exe` 为固定版本 36.2，**只带 Windows 版** | 协议转换；其它系统请换成同版本的对应平台包 |

说明：.NET 8 与 .NET 10 是两个独立要求——Luban 用 .NET 8，服务器用 .NET 10；两个都装最省事。git 只在第一次解析包时需要；导入完成之后直接复制整个目录也能运行，但少数编辑器功能会降级（见 `README.md` 关于 git 的说明）。OpenSSL 只在发布签名时使用，跑示例流程不需要。

## 2. 第 1 步：拿到工程并用 Unity 打开

第一次打开工程前，请确认你拿到的是完整目录而不是只有部分文件：仓库根应包含 `README.md`、`docs/`、`client/`、`server/` 等目录，`client/Packages/manifest.json` 与 `client/ProjectSettings/ProjectVersion.txt` 应存在。准备一份稳定的网络环境，关闭不必要的占用程序，留出足够的磁盘空间与首次导入时间；然后按下面的顺序操作。

1. 用 git 克隆仓库（图片、字体、DLL 等大文件随仓库以普通文件存放，无需 git-lfs），或者直接复制完整的工程目录。目录应包含仓库根的 `README.md`、`docs/`、`client/`、`server/` 等。
2. 打开 Unity Hub，选择 **Open**，目录选仓库里的 **`client/`**，**不要打开仓库根目录**（根目录不是 Unity 工程，没有 `Packages/` 与 `ProjectSettings/`）。
3. 第一次打开时 Unity Package Manager 会下载 Unity 包，并用 git 从 GitHub 解析三个 git 包（HybridCLR、Luban、UniTask），再导入资源与编译脚本。联网正常时解析包大约半分钟，首次完整导入通常要几分钟；期间不要重复点 Play，也不要同时开两个 Unity 打开同一个工程。
4. 检查点：
   - Console 没有红色报错；Unity 状态栏的编译转圈结束后可以运行。
   - 菜单栏出现 `JunoFramework` 菜单。
   - `client/Assets/Scenes/` 下有 `Boot.unity`、`Login.unity`、`Main.unity`、`TargetPractice.unity`。
   - `client/Library/` 被创建；Addressables 相关窗口能打开，Console 可能出现 `[AssetKeys] 已生成 …` 或 `[AssetKeys] 已是最新，无需更新。`（地址常量与标签常量的生成日志）。
   - 如果打开的是仓库根目录，Unity 会提示工程目录无效或找不到工程设置；改开 `client/` 即可。

首次导入失败或卡住时，直接查本文第 7 节的首次导入错误表。导入阶段最容易忽略的是“网络与 git 只影响第一次”：第一次导入需要联网解析 git 包，成功之后包会进入本机缓存，之后即使断网也能打开工程与运行；因此如果首次导入失败，先把网络、git 与代理理顺，再重试导入，而不要急着改动工程文件或删除已有内容。导入过程还会生成本机缓存与编译产物，这些目录不进入版本控制，也不会随仓库分发，删掉它们只会让下次打开重新导入。

在打开工程之前，可以先确认本机的几个版本号：Unity Hub 里能看到 2022.3.62f3 是否已安装；终端里分别查看两个 .NET SDK 与 Python、OpenSSL 是否可用。这样做的好处是，一旦导入或后续步骤报错，可以先排除环境缺失，而不是在工程里反复重试。若你使用公司网络或代理，请提前确认 git 能访问 GitHub，并让 Unity 继承相同的代理配置；如果之前别的项目占用了同一个端口或开着另一台服务器进程，也请先停掉，以免后面启动本机服务器时发生端口冲突。

## 3. 第 2 步：转换表格与协议

仓库的表格源（`client/Tables/Datas/*.xlsx`）与协议源（`client/Protocol/*.proto`）需要转换成读表代码、数据与协议代码；首次导入后若 `client/Assets/Data/Tables/` 或生成代码与源不一致，先执行：

1. 菜单 `JunoFramework/资源/转换表格`（先保存 Excel；脚本依赖 .NET 8；不需要退出 Play 但建议在编辑状态下操作）。
2. 菜单 `JunoFramework/服务器/转换协议`（固定版本 protoc，只带 Windows 版）。

检查点与期望日志：

- Console 出现 `[Tables] 转换完成（…）：… 张表；…`，写清代码与数据有无变化；代码变化后 Unity 会自动重新编译，等编译结束再继续。
- Console 出现 `[Protocol] 转换完成（…）：…`，写清协议文件数、消息数与协议版本。
- 生成物在 `client/Assets/Scripts/Game/Generated/Tables/`、`client/Assets/Data/Tables/`、`client/ServerExport/Tables/` 与 `client/Assets/Scripts/Shared/Protocol/Generated/`；这些目录不要手改。
- 如果出现 `[Tables] 转换没做（工程里的文件没动）：表格有 N 个问题…` 或 `[Protocol] 转换没做（工程里的文件没动）：协议有 N 个问题…`，按红字逐条修源文件后再点一次；转换失败时不会写入任何变化。
- Play 中如果 Console 出现 `[Tables]` 或 `[Protocol]` 的“改过但还没转换”提示，退出 Play，重新转换后再进。

## 4. 第 3 步：启动本机游戏服务器

示例流程的登录、成长、每日签到等要用到配套的游戏服务器。默认客户端到相对 `client/` 的 `../server` 找服务器，服务器默认到相对 `server/` 的 `../client` 找客户端。

**用菜单启动（推荐）**：

1. 菜单 `JunoFramework/服务器/启动游戏服务器`。菜单会先检查并同步 `server/shared/` 的共用代码，再在后台以开发模式启动服务器；第一次要编译十几秒，之后几秒。
2. 检查点：
   - Console 出现 `[GameServer] 正在启动：…，http://127.0.0.1:59339…`，健康检查通过后再出现 `[GameServer] 游戏服务器起来了：ws://127.0.0.1:59339/ws（日志 …）`。
   - 状态与日志写在 `client/Library/JunoFramework/GameServer.json` 与 `client/Library/JunoFramework/GameServer.log`；`JunoFramework/服务器/游戏服务器状态` 能看到进程号、端口、健康检查与共用代码状态。
   - 服务器自己的日志在 `server/src/JunoFramework.Server/Logs/server-*.log`，启动后第一行 `[Server]` 写开发模式、协议版本、心跳与会话时限、表格版本、起始等级与满级；打开 `http://127.0.0.1:59339/health` 返回 `ok`（浏览器或命令行访问均可）。
3. 停止：菜单 `JunoFramework/服务器/停止游戏服务器`；Unity 退出时也会自动停止。

**命令行启动（单独排查服务器问题时）**：在 `server/` 目录下执行：

```bash
dotnet run tools/sync-from-client.cs          # 从 client/ 同步共用代码与表格导出（菜单会自动做）
dotnet run --project src/JunoFramework.Server -- --environment Development
```

不带 `--environment Development` 就是正式配置：开发指令不认，没配令牌签名密钥时服务器不会启动（见错误表）。命令行启动时客户端菜单会识别同一端口上已经运行的服务器，不重复启动。

如果服务器启动失败，先看菜单给出的最后日志与 `Library/JunoFramework/GameServer.log`，不要反复重启；常见原因是客户端还没转换过表格、`server/shared/` 没同步、端口被占用或没有以开发模式启动。确认 `JunoFramework/服务器/游戏服务器状态` 里的进程、端口、健康检查与共用代码状态都正常，再进入下一步。启动成功后可以保持服务器运行，后续的 Play 与冒烟测试都会直接复用它；如果改了协议、共用规则或表格，先停掉服务器、重新同步并启动，新代码与新表格才会生效。

## 5. 第 4 步：从 Boot 按 Play 走示例流程

1. 打开 `client/Assets/Scenes/Boot.unity`，确认 `JunoFramework/测包/Play 时从 Boot 场景开始` 开着（默认开）；直接按 Play。服务器没开且地址为本机时，进入 Play 会自动启动服务器。
2. 检查点按顺序观察：
   - Console 先出现 `[Boot] …` 日志，例如 `[Boot] Game services published (…` 与 `[Boot] Gameplay services created (growth, daily reward).`；场景切换时有 `[Scene] …` 日志。
   - 进入登录界面：Editor 与开发包里有账号、密码输入框与登录按钮，并多一行 SDK 登录/注册按钮；账号密码第一次登录会自动注册。
   - 点登录后经 Loading 进入主界面：标题下是名字、等级、经验条与金币的状态条；下方是成长（成长、成长 B、每日签到）、玩法（打靶）两组按钮，左上角有退出登录，有远程内容可下载时还有“全部下载”入口。
   - 点成长后打开成长窗口，可以用金币购买经验包；金币不足、满级等会被服务器拒绝并给出提示。
   - 进入主界面后，当天还能签到时自动弹出每日签到窗口一次（一轮五天；窗口里的卡片与领取按钮状态由服务器数据决定）。
   - 点打靶进入 `TargetPractice` 场景：限时 60 秒，点击发射子弹打中飞过的靶子得分，时间到出现结算面板并按命中数领取金币；点返回回到主界面。Console 有 `[Gameplay] 'TargetPractice' finished: …` 日志。
   - 在登录界面或主界面停着时，可以从画面右上角 DEV 打开开发者面板；看不到时在左上角 2 秒内连点 5 下或按反引号键。
3. 如果停在某个场景、Console 有红字：先看完整错误文本与日志标签，再对照第 7 节错误表与 [manual.md](manual.md) 第 9 节。第一次跑通后，可以再把登录 → 主界面 → 成长 / 每日签到 / 打靶这条链路完整走一遍，确认退出登录与返回主界面也正常；这样下次替换示例或升级版本时，你就有一套熟悉的基线可以对照。

## 6. 第 5 步：工具面板与冒烟测试

1. 菜单 `JunoFramework/工具面板`：顶部显示当前平台、Play Mode Script、服务器状态与未提交文件数；面板按分类列出出包、远程内容、测包、服务器、检查、资源与自检工具，每项带说明与确认标签。
2. 跑冒烟测试：停在登录界面、不要先登录，从 DEV → Tests & Scenes → Run Smoke Tests。运行器会先跑 `Test/SampleScene` 中的自动测试，再按固定顺序跑其余组；需要游戏服务器的组要保证服务器处于开发模式。
3. 检查点：
   - 通过时弹框标题为 `Smoke tests: ALL OK`；Console 出现 `[SmokeTestRunner] SUMMARY ALL OK: … PASS, 0 FAIL`，每组一行 `OK [组名] n/n PASS, 0 FAIL`，以及 `Unexpected errors / warnings: 0`。
   - 每日签到组默认跳过，汇总里显示 `SKIP (opt-in) [DailyRewardSmokeTest]`；需要它时在专用开发服务器上给运行器加启动参数 `-allowServerTimeShift`（网页用网址参数 `?allowServerTimeShift`）单独运行。
   - Console 里的红字、黄字大多是测试故意触发的错误分支，判断结果只看汇总行或弹框，不看颜色。
   - 冒烟测试用的账号与口令是测试代码里 `PublicTestAccounts` 定义的公开合成常量，仅供本机开发服务器使用，不是线上凭据。

## 7. 首次导入与启动错误表

遇到报错时，先判断它发生在哪个阶段，再查对应的表格：如果 Unity 还没进入工程、停在包解析或导入界面，查“首次导入与包解析”；如果菜单或脚本执行时报错，查“工具链与平台”；如果已经能进入编辑器、但转换、Play 或连接服务器失败，查“转换、场景与服务器”。同一现象可能由多个原因造成，按表格从上到下排除；不确定原因时，先保留完整错误文本与日志标签，再按“先看错误里的包名/文件名/配置键，再检查对应环境或文件”的顺序定位，不要在没有看清原因前反复重装 Unity 或删除工程。首次导入失败时最常见的原因是网络或 git 不可用，其次是没有从 `client/` 打开工程；这两类问题在日志里都有明确的关键词，按关键词核对即可。若错误信息里出现了具体的配置项或类名，可以直接在仓库里搜索它所在位置，再对照 [manual.md](manual.md) 第 9 节排查。

先按“现象里的关键词”找到对应行；完整错误文本通常比颜色更有用。Unity 的提示文字可能随版本或语言略有差异，以关键子串与原因判断。

### 首次导入与包解析

| 现象（日志或界面关键词） | 原因 | 处理 |
|---|---|---|
| `An error occurred while resolving packages:`，下面列出 `com.code-philosophy.hybridclr`、`com.code-philosophy.luban`、`com.cysharp.unitask` 等 git 包，并出现 `Error when executing git command`、`fatal: unable to access 'https://github.com/…'`、`Could not resolve host`、`Connection was reset`、`timed out` 等字样；本机没有安装 git 时同一段里显示 `No 'git' executable was found. Please install Git on your system then restart Unity and Unity Hub`；弹框提示 `Some or all packages may not be imported which may cause compilation errors.` | 首次导入解析 `client/Packages/manifest.json` 的 git URL 依赖时，GitHub 不可达、网络断开、代理未配置或 TLS 被拦截（无 git 时会在同一阶段报无法执行 git 命令，包解析同样失败） | 确认本机已安装 git 且 `git --version` 可用；检查网络与代理能访问 GitHub；重试导入。若只是网络不稳定可多试一次；有可用镜像/代理时先配置好再重试。导入缓存完成之后即可离线运行 |
| 打开工程时提示不是有效 Unity 工程、找不到 `ProjectSettings` 或 `Assets` | 用 Unity Hub 打开了仓库根目录而不是 `client/` | 改用 **`client/`** 目录打开；根目录只放文档与仓库文件 |
| 导入后图片、字体或 DLL 缺失，或文件大小明显不对 | 克隆或复制不完整、下载中断，或误用旧版本地缓存 | 确认 `git status` 干净且克隆完整；必要时重新克隆或重新复制完整目录（仓库大文件随仓库直接存放，无需 git-lfs） |
| 导入时间很长、一直停在 `Resolving packages` / `Importing`，但没有报错 | 首次要下载 Unity 包、git 包并导入资源与编译，耗时与机器、磁盘和网络有关，通常需要几分钟 | 等它完成；不要重复点 Play 或同时开第二个 Unity 打开同一工程。若长时间无进展，查网络与磁盘占用，再按上一条排查 |
| 编译出现 `error CS…` 且导入日志里有包解析失败 | 包依赖没有解析好，脚本缺少引用的程序集 | 先解决上面的包解析错误并重新导入；不要在有包解析错误时继续编译或运行 |

### 工具链与平台

| 现象 | 原因 | 处理 |
|---|---|---|
| `dotnet` 找不到，或 `dotnet --list-sdks` 里没有 8 / 10 | 没有安装对应版本的 .NET SDK，或没加入 PATH | 安装 .NET 10 SDK（服务器与构建工具）与 .NET 8 SDK/运行时（Luban 表格转换）；重开终端后确认 `dotnet --list-sdks` |
| `转换表格` 报 Luban / `net8.0` 运行失败 | 只装了 .NET 10，Luban 的目标框架是 net8.0 | 安装 .NET 8 SDK 或运行时；再点一次 `转换表格` |
| `python Tools/edit_text.py` 报 `No module named 'openpyxl'` | 没装 `openpyxl`，或用了 `python -I` 隔离模式看不到 site-packages | 运行 `pip install openpyxl`；运行 `edit_text.py` 用普通 Python，不要加 `-I`（`make_font.py` 同理需 `fonttools`） |
| `python Tools/make_font.py` 报找不到 `fonttools` | 没有安装字体库 | `pip install fonttools`；在 `client/` 下按第 8 节命令生成字体 |
| `转换协议` 报找不到 `protoc.exe` 或无法执行 | `client/Tools/protoc/` 只带 Windows 版 `protoc.exe`；在 Linux/macOS 上无法直接运行 | 使用 Windows；或从官方 protoc 36.2 发布包替换成对应平台的可执行文件，保持版本一致 |
| 出 Android / WebGL 包前报缺 HybridCLR | 没有执行 `HybridCLR/Installer...` 安装（需要联网） | 在 Unity 菜单 `HybridCLR/Installer...` 安装；只在 Windows 跑示例可以先不装，出包前必须装 |
| 发布签名命令报找不到 `openssl` | 环境里没有 `openssl` 或不在 PATH | 安装 OpenSSL 并确认 `openssl version` 可用；步骤见 [release-signing.md](release-signing.md) |

### 转换、场景与服务器

| 现象 | 原因 | 处理 |
|---|---|---|
| `[Tables] 转换没做（工程里的文件没动）：表格有 N 个问题…` | 表格里有类型不对、主键重复、引用不存在、资源名/声音名不存在、文本空行等错误 | 按红字逐条改 `client/Tables/Datas/*.xlsx`（先保存 Excel）后重新点 `转换表格`；表格有错时不会写入文件 |
| `[Protocol] 转换没做（工程里的文件没动）：协议有 N 个问题…` | `.proto` 有语法错误、消息编号重复、编号不在本文件编号段、消息名与 Unity 类同名等 | 按红字改 `client/Protocol/*.proto` 后重新点 `转换协议`；协议内容变化时把 `Protocol/VERSION` 加一，客户端与服务器一起发布 |
| Play 时 Console 提示 `[Tables]` 或 `[Protocol]` 改过但还没转换 | 改了表格或协议后没有转换，或改了 `Protocol/VERSION` 没重新生成 | 退出 Play，执行 `JunoFramework/资源/转换表格` 或 `JunoFramework/服务器/转换协议`，等编译结束后再进 |
| 启动服务器报 `GameServer:TokenKey is not set` | 用正式配置启动，没有配置令牌签名密钥 | 本地开发加 `--environment Development` 或用菜单启动（开发模式会自动生成开发密钥）；正式配置必须在 `appsettings.json` 或环境变量里配置 `GameServer:TokenKey` |
| 启动服务器报端口被占用 | 59339 端口上已有另一个游戏服务器或其它程序（菜单启动且是本项目服务器时会直接复用） | 用 `JunoFramework/服务器/游戏服务器状态` 确认是谁占用；停掉旧服务器或占用端口的程序后重试 |
| 启动服务器报读不了表格 | 客户端还没有转换表格，或 `server/shared/ServerExport/` 没同步 | 先在客户端执行 `转换表格`，再在 `server/` 下运行 `dotnet run tools/sync-from-client.cs`（或重新点菜单启动），重启服务器 |
| 编译报 `shared/` 与 `MANIFEST.txt` 对不上，或存档消息与 `SAVES_MANIFEST.txt` 对不上 | 有人手改了 `server/shared/` 或生成的存档代码，或同步到一半 | 在 `server/` 下运行 `dotnet run tools/sync-from-client.cs` 重新同步；不要直接改 `server/shared/` |
| `dotnet build` / `dotnet test` 报文件被占用或一直不退出 | 服务器还在运行；或 MSBuild 后台节点残留 | 先停掉游戏服务器（菜单或 `Ctrl+C`）；一直不退出时运行 `dotnet build-server shutdown` |
| 登录报“连不上服务器” | 游戏服务器没启动或没在开发模式；`client/` 旁边的 `../server` 不存在；或服务器地址不对 | 确认服务器已启动且日志在滚动；检查 `client/` 与 `server/` 是相邻目录（或设置 `JUNOFRAMEWORK_SERVER_DIR`）；查看 `Library/JunoFramework/GameServer.log` 与服务器日志 |
| 登录报“需要更新”或“服务器维护中” | 客户端与服务器协议版本不一致（握手只接受相同协议版本） | 重新转换协议、重启服务器并重新进 Play；客户端与服务器的协议永远一起发布 |
| 登录出现 `table data version differs` 警告 | 客户端与服务器的表格 `Version.xlsx` 版本不一致 | 改完表格后重新转换，在 `server/` 下同步并重启服务器；两边一起更新 |
| 出包被构建检查拦下 | 常见原因有 key / 分组校验、图集、缺字、协议版本、签名或远程地址配置没有准备好 | 按 `[Build] 出包中止：<原因>` 与检查输出逐项修；详见 [manual.md](manual.md) 第 6 节与第 9 节 |
| WebGL 打不开或资源 404 | 资源服务器指错目录，或 59338 端口被占 | 用 `JunoFramework/测包/启动资源服务器` 或 `python Tools/serve_webgl.py --build Builds/WebGL/Development --data ServerData/WebGL`；确认端口未被其它程序占用 |

错误表只覆盖最常见的入口问题，遇到表里没有的现象时，按“日志标签 → 对应模块页 → 检查工具输出”的顺序继续排查：先确认报错来自哪个系统，再看这个系统在模块说明里的扩展步骤与限制，最后用对应检查缩小范围。任何情况下都不要靠删除文件、关闭检查或跳过转换来让错误消失；多数问题修好根因后，重新转换或重新启动一次就能恢复正常。排查过程中把完整的错误文本、复现步骤与已经试过的处理记录下来，既方便自己回头确认，也方便在仓库里反馈问题。

## 8. 常用命令速查

在 `client/` 下执行（服务器命令在 `server/` 下执行；`Tools/` 里的脚本按需运行，不进安装包）：

```bash
# 表格与协议（也可以直接用 Unity 菜单）
python Tools/edit_text.py Tables/Datas/Text.xlsx --help   # 文本表命令行编辑（需普通 Python + openpyxl）
python Tools/make_font.py --target main cjk boot          # 生成字体（需 fonttools）
python -I Tools/Roslyn/build.py build                     # 改了分析器后重建
python -I Tools/Roslyn/build.py check                     # 核对分析器源码、程序集与元数据一致
python -I Tools/content_sign.py selftest                  # 内容签名工具自测
```

```bash
# 在 server/ 下
dotnet run tools/sync-from-client.cs                      # 同步协议、共用规则与表格导出
dotnet run tools/sync-from-client.cs -- --check           # 只检查是否一致
dotnet run --project src/JunoFramework.Server -- --environment Development
dotnet test tests/JunoFramework.Server.Tests             # 服务器单元测试
```

## 9. 界面检查点（对照截图用）

如果你在仓库里看到 `docs/images/getting-started/` 下的起步截图，可以用下面几处画面确认自己看到的是同一个状态。界面文字来自文本表，语言与默认屏幕模式改变时排版会略有不同，但元素与流程应一致：

1. **菜单栏**：Unity 顶部出现 `JunoFramework` 菜单，展开后有出包、远程内容、测包、服务器、检查、资源与自检工具等分类。
2. **工具面板**：`JunoFramework/工具面板` 窗口顶部显示当前平台、Play Mode Script、服务器状态与未提交文件数，下方按分类列出工具及说明。
3. **登录界面**：蓝绿色登录框，含账号、密码、登录按钮；Editor 与开发包下方多一行 SDK 登录与 SDK 注册。
4. **主界面**：顶部是玩家状态条（名字、等级、经验条、金币），下方左侧成长按钮、右侧玩法按钮，左上角退出登录；有可下载内容时状态条下有“全部下载”入口。
5. **成长与每日签到**：成长窗口有两张经验包卡片；每日签到窗口一排五张日卡，当天卡片高亮，领取按钮显示“领取”或当天已领后的倒计时。
6. **打靶玩法**：横屏场景里靶子从两侧飞过，顶部显示得分、最高分与剩余时间，暂停按钮在右上角；时间到弹出结算面板。

这些检查点的意义是让你确认看到的是“流程真的跑起来了”，而不是只有 Console 没有红字：能看到菜单与工具面板，说明编辑器工具与程序集已加载；能看到登录界面并登录进入主界面，说明表格、场景、界面、网络与服务器连成了完整链路；能看到成长窗口、签到弹窗与打靶结算，说明示例的公共示例层与框架服务都在工作。第一次跑通时建议按这个顺序逐个确认；之后替换示例或升级版本时，也可以用同一组检查点快速确认没有破坏基础流程。

如果这是你第一次接触这套框架，建议先在编辑器里把这些界面都打开看一遍，再开始读架构与模块文档：看到界面与流程，再看架构里的分层、启动顺序与服务边界，会更容易把抽象概念对上实际代码。遇到不认识的术语，直接查术语表；想了解“为什么这样设计”，从对应模块页末尾的链接跳到决策记录；准备动手替换或扩展时，再按配方一步一步做。每读一块都回到工程里验证一次，比一次性读完所有文档再动手更有效。

## 10. 接下来读什么

到这里你已经完成了从零导入、转换、启动服务器、走通示例流程与跑冒烟测试的基本闭环。接下来建议先读操作手册与架构文档，把日常操作与系统边界建立起来，再按项目需要读模块说明、决策记录与配方；每读完一块，回到工程里验证一次，比只读不练更容易记住。

- [manual.md](manual.md)：日常开发、表格文字协议、资源界面场景、出包与热更、常见问题。
- [architecture.md](architecture.md)：分层、启动顺序、各系统设计与模块化配置。
- [modules/](modules/) 与 [decisions/](decisions/)：按模块和关键决策细读。
- [highlights.md](highlights.md) 与 [glossary.md](glossary.md)：亮点速览与完整术语表。
- [recipes/replacing-demo.md](recipes/replacing-demo.md) 与 [recipes/adding-smoke-test.md](recipes/adding-smoke-test.md)：替换示例玩法、为项目加冒烟测试。
- [release-signing.md](release-signing.md)、[platforms.md](platforms.md)、[server-production.md](server-production.md)、[license.md](license.md)：发布签名、平台边界、服务器部署边界与许可说明。
- [resource-loading-handbook/index.html](resource-loading-handbook/index.html)：结合 Addressables 的资源加载学习手册。
