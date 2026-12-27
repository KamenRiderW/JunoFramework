# JunoFramework 操作手册

按"我要做什么"找流程。设计原理见 [architecture.md](architecture.md)；起步检查点与首次导入排错见 [getting-started.md](getting-started.md)；亮点速览见 [highlights.md](highlights.md)，完整术语表见 [glossary.md](glossary.md)，模块与决策说明见 [modules/](modules/) 与 [decisions/](decisions/)；替换公共示例流程的逐文件清单见 [recipes/replacing-demo.md](recipes/replacing-demo.md)，新增冒烟测试见 [recipes/adding-smoke-test.md](recipes/adding-smoke-test.md)；发布签名见 [release-signing.md](release-signing.md)；服务器配置、日志、开发指令与接口细节见 [server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md)。完整文档索引见文末第 10 节。

本仓库的目录约定：`client/` 是 Unity 工程（**用 Unity Hub 打开这一层**），`server/` 是配套的 .NET 10 游戏服务器，根目录放文档与许可。下文如果没有特别说明，`Tools/...`、`Tables/...`、`Protocol/...`、`Assets/...` 都是相对 `client/` 的路径；服务器命令在 `server/` 下执行。菜单都以 `JunoFramework/` 开头；工具面板（菜单 `JunoFramework/工具面板`）是这些菜单的图形入口。

> 本仓库自带公共示例流程：登录、主界面、成长、每日签到、打靶玩法与公共玩法窗口。下面写到"登录 / 主界面 / 成长 / 签到 / 打靶"的地方，本仓库都已有实现；做自己的项目时按第 7 节或 [recipes/replacing-demo.md](recipes/replacing-demo.md) 替换或扩展。

## 1. 第一次在这台电脑上跑起来

每台电脑做一次。

1. **准备代码（首次导入需要 git 与网络）**：图片、字体、DLL 等大文件随仓库以普通文件存放，无需 git-lfs，用 git 克隆或直接复制完整仓库目录都可以。`client/Packages/manifest.json` 里的 HybridCLR、Luban、UniTask 是 git URL 依赖，所以**首次打开工程导入包时需要本机有 git 并能访问 GitHub**；导入缓存后可离线运行。装了 git 时少数编辑器功能会顺带使用它，没有 git 时自动降级。
2. **装 Unity**：Unity Hub 安装 Unity 2022.3.62f3，勾选 Android / WebGL Build Support；用 Unity Hub 打开仓库里的 **`client/`** 目录（不要打开仓库根目录）。
3. **装 .NET SDK**：
   - **.NET 10 SDK**：运行、编译与测试服务器；`winget install Microsoft.DotNet.SDK.10`。
   - **.NET 8 SDK 或运行时**：转换表格（Luban 目标框架为 net8.0）；`winget install Microsoft.DotNet.SDK.8`。
4. **装 Python 3 与 OpenSSL**：Python 3 供 WebGL 本地服务器与 `client/Tools/` 脚本使用；字体与文本表另外装依赖：
   - `pip install fonttools`：供 `python Tools/make_font.py` 生成字体；
   - `pip install openpyxl`：供 `python Tools/edit_text.py` 编辑文本表；`edit_text.py` 要用普通 Python 运行，**不要加 `-I`**。
   其余脚本只用标准库。发布签名需要 `openssl` 命令行（生成密钥与导出公钥，完整步骤见 [release-signing.md](release-signing.md)）。
5. **（可选）装 HybridCLR**：出 Android / WebGL 包前在 Unity 菜单 `HybridCLR/Installer...` 安装（需联网）；只在 Windows 上跑可以先不装。
6. **首次导入**：等待导入完成；Console 没有红字、菜单栏出现 `JunoFramework` 即成功。`Assets/Scenes/` 里已有 `Login.unity`、`Main.unity`、`TargetPractice.unity`。首次导入遇到包解析失败或耗时过长时，对照 [getting-started.md](getting-started.md) 的错误表排查。
7. **转换表格和协议**：`JunoFramework/资源/转换表格`；`JunoFramework/服务器/转换协议`（生成代码或数据还没生成时）。
8. **启动游戏服务器**：
   - 菜单 `JunoFramework/服务器/启动游戏服务器`：先检查并同步 `server/shared/`，再在 `server/` 里后台以开发模式 `dotnet run`（默认监听 `http://127.0.0.1:59339`）；健康检查 `/health` 通了后打一条日志。第一次编译十几秒。客户端默认到相对 `client/` 的 `../server` 找服务器，放在别处时设 `JUNOFRAMEWORK_SERVER_DIR` 再重启 Unity。
   - 输出与状态：`Library/JunoFramework/GameServer.log`、`GameServer.json`。进入 Play 时默认自动启动（开关 `JunoFramework/服务器/进 Play 时自动启动游戏服务器`）；`停止游戏服务器`、`游戏服务器状态` 在同一个菜单下；Unity 退出时自动停止。
   - 命令行方式（在 `server/` 下）：`dotnet run --project src/JunoFramework.Server -- --environment Development`。
9. **按 Play**：打开 `Assets/Scenes/Boot.unity` 按 Play。正常经过 Boot → 登录 → 主界面，可打开成长窗口、每日签到窗口并进入打靶场景；账号密码第一次登录自动注册；服务器没开时进 Play 会自动启动（首次编译要等一会儿）。
10. **认识工具面板**：菜单 `JunoFramework/工具面板`，顶部显示当前平台、Play Mode Script、服务器状态、未提交文件数；每个工具带说明与确认标签。

第一次跑起来时，最容易卡住的是三件事：Unity 打开了错误的目录、表格或协议还没转换、服务器没有以开发模式启动。按上面的步骤逐条检查，通常几分钟内就能看到登录界面。工具面板和开发者面板是后续排查与调试的主要入口；遇到红字时先看完整错误信息，不要只看颜色。

首次导入时请从 Unity Hub 打开 `client/` 目录，确保工程根目录正确；如果 Console 出现包解析或网络相关报错，先检查本机 git 与网络，再确认 `client/Packages/manifest.json` 的依赖可以访问。导入完成后先转换表格和协议，再启动游戏服务器；服务器第一次启动要编译，看到健康检查通过的日志后再按 Play，能少走很多弯路。若修改了服务器代码或共用代码，记得先停服务器、同步并重启，再看客户端日志确认连接状态。

按上面的顺序做事先难后易：先确认目录与网络让包解析通过，再确认表格与协议已转换让编译与读表成功，最后确认服务器处于开发模式并能做健康检查；三步都过了再排查界面与流程，会比一开始就从 Play 里的红字猜原因省很多时间。每一步的完成标志可以记下来：包解析完成时 Console 没有依赖解析报错、菜单栏出现 `JunoFramework`；转换完成时 Console 有 `[Tables]` 与 `[Protocol]` 的完成日志；服务器就绪时菜单日志出现“游戏服务器起来了”且 `/health` 返回 `ok`。换一台机器或重新克隆工程时，按同样的顺序再走一遍即可。

## 2. 日常开发

### 2.1 在 Unity 里试

- 确认 `JunoFramework/测包/Play 时从 Boot 场景开始` 开着（默认开）；接服务器时 `JunoFramework/服务器/进 Play 时自动启动游戏服务器` 也开着（默认开）。
- Play Mode Script：工具面板顶部或 Addressables Groups 窗口选 `Use Asset Database`（直接读工程文件）；`Use Existing Build` 用于测真实资源包；不要用 `Simulate Groups`。
- 改了代码 / 资源保存后，等右下角编译转圈停下再 Play；Play 中改脚本当次不生效。
- 服务器地址在 `Assets/Data/System/SystemSettings.asset`（默认本机 `ws://127.0.0.1:59339/ws`）。
- 表格或协议改了还没转换时，Console 会有 `[Tables]` / `[Protocol]` 的提示，退出 Play 后跑对应转换菜单再试。
- 日志位置：Unity 里看 Console；Windows 开发包在 `%USERPROFILE%\AppData\LocalLow\<company>\<product>\Player.log`；Android 用 adb logcat；WebGL 在浏览器 Console。

在 Editor 里改完资源后，先等导入与编译结束再按 Play；改动代码时退出 Play 再保存，避免改动在本次运行里只生效一半。遇到界面或资源不更新时，先确认 Play Mode Script 与当前场景是否用对了资源加载方式。

### 2.2 开发者面板与性能工具

- 打开开发者面板：画面右上角 DEV；看不到时在左上角 2 秒内连点 5 下，或按键盘 `` ` `` 键打开。
- 常用分组：Status、Screen & Graphics、Input、Audio、Tests & Scenes、Server Time（拨服务器业务时间）、Gameplay（成长与签到动作）、Login & SDK、Network、Benchmarks。每个按钮旁边有一行英文说明；按钮随后端与模块而变。
- 实时性能显示（Perf HUD）：默认关；开法为 DEV 面板 Status 组或启动参数 `-perfHud=1`；每 0.5 秒刷新。
- 性能日志：启动参数 `-perfLog=30` 每 30 秒打一行 `[Perf]`；日志转 CSV：`python -I Tools/perf_log.py <日志> -o perf.csv`。

### 2.3 冒烟测试

本仓库自带测试程序集（`client/Assets/Scripts/Tests/`），覆盖框架、公共示例流程与公共功能；因此开发者面板里有 **Run Smoke Tests**。

- **在 Editor 里跑**：停在登录界面、不要先登录（`JunoFramework/测包/Play 时从 Boot 场景开始` 要开着），从右上角 DEV → Tests & Scenes → Run Smoke Tests。运行器会切到 `Test/SampleScene` 跑排在场景里的自动测试，再按固定顺序跑其余组；每次启动只能跑一次。Unity 要留在前台直到测试开始，之后可以切到别的窗口。
- **需要游戏服务器**：Login、SDK、Growth、Network 这几组要连着开发模式的游戏服务器（默认随进 Play 自动启动；改过服务器代码先停再启动）。同一时间只在一个地方跑。每日签到（DailyReward）组会拨动整台开发服务器的业务时间，因此默认跳过；需要它时给运行器加启动参数 `-allowServerTimeShift`（网页用网址参数 `?allowServerTimeShift`），并在专用开发服务器或没有其它环境连接的时段单独运行。
- **看结果**：弹框标题 `Smoke tests: ALL OK` 是全过，`Smoke tests: PROBLEMS FOUND` 是有未通过项；Console 里有 `[SmokeTestRunner] SUMMARY` 行。Console 里会有几十条故意触发的红字、黄字，是测试在验证出错处理；有没有问题只看汇总行或弹框。
- **设备上**：开发包加启动参数 `-runSmokeTests` 启动后自动跑（WebGL 用网址参数 `?runSmokeTests`）；Windows 包可同时加 `-quitAfterSmokeTests`，退出码 0 表示全部通过；只跑网络组用 `-runNetSmokeTest`。正式包里没有冒烟测试。
- **特殊事项**：一组超过 3 分钟没结束会停下并在汇总里标出；签到组默认以 `SKIP` 跳过，显式开启后结束或异常时都会还原服务器业务时间，运行期间不要在同一台服务器上用其它账号领取签到；冒烟测试用的账号与口令是测试代码里 `PublicTestAccounts` 定义的公开合成常量，只用于本机开发服务器，不是任何线上服务的默认凭据；跑之前确认工具面板的 Play Mode Script 是预期的模式（平时 Use Asset Database；测真实资源包时 Use Existing Build，需要先完整构建并启动资源服务器）。

冒烟测试跑的是真实入口：它真的切场景、点按钮、发请求、收服务器回复，再按预期计数核对结果。因为测试会故意触发错误分支，Console 里出现红黄字是正常的；只以汇总行和弹框为准，失败时按组名去日志里找对应的 FAIL 项。

### 2.4 提交前检查

1. 跑冒烟测试（只改文档可跳过）。
2. `JunoFramework/检查/正式包内容检查（先整理图集）`（确认后 10–30 秒，把正式包要查的检查项跑一遍，黄字"有问题"时逐项照改；查当前平台）。它会先整理图集清单，可能改动图集与分组——和你的改动一起提交。
3. 可选单项检查：都在工具面板的“检查”分类里，常用的是 `JunoFramework/检查/代码规矩`、`界面资源规矩`、`界面文字规矩`、`界面适配规矩`、`Key 和分组校验`、`重复打包`、`资源完备矩阵`、`声音规矩`、`表格规矩`、`协议规矩`、`输入规矩`、`画质规矩`、`SDK 的 Java 代码`。
4. 看工作区改动（用 git 管理版本时看 `git status`；不用 git 可跳过）：常见自动改动按表处理——
   - `Assets/Fonts/JunoFrameworkSans-Main SDF.asset` 是 Unity 往主字体里临时加的字：点 `JunoFramework/资源/清掉字体里 Editor 生成的字形` 还原后不提交。
   - `ProjectSettings/ProjectSettings.asset` 的 `runInBackground: 1` 是运行测试留下的：在 Player Settings 取消 Run In Background 并保存工程，不提交。
   - `Assets/AddressableAssetsData/AddressableAssetSettings.asset` 只有 `Hash` 行变化是无害缓存；新建的分组 / label 要提交；只变 Hosting Service 目录是开过资源服务器，可还原。
   - `AssetGroups/Patch_*` 是热更构建中途失败的残留：不提交，下次构建自动还原。`ContentState/` 下的测试存档不提交。
5. （可选）跑 `JunoFramework/自检工具/正反例：…` 与 `检查：…` 下的只读工具，确认各检查的正反例正常；个别检查依赖特定项目配置或工具时以工具输出为准。
6. 改了协议、共用代码（`Assets/Scripts/Shared/` 下两边都编的代码）或表格且项目有服务器：先停服务器，在 `server/` 下运行 `dotnet run tools/sync-from-client.cs` 同步，再运行 `dotnet test tests/JunoFramework.Server.Tests`；客户端与服务器在同一个仓库里，一起提交即可。

日常开发的核心节奏是：改代码或资源后在 Editor 里直接 Play；需要验证整块功能时跑冒烟测试；提交前跑一次出包前检查。测试包含故意触发的错误日志，不要按 Console 颜色判断成败，只看汇总。发现检查报错时，先修根因再重跑，不要跳过检查直接提交。

排查问题时建议先看 Console 与日志里的完整标签，再对照工具面板里的状态与单项检查；不要只按红黄颜色判断成败，也不要跳过出包前检查直接提交。改动较大的功能可以拆成小步：每完成一步就转换数据、跑检查和冒烟测试，确认没有破坏已有流程后再继续。提交前如果改了服务器共用代码、表格或协议，记得同步服务器并跑一次服务器单元测试，再回到客户端联调。

## 3. 表格、文字与协议

### 3.1 表格（Luban）

- 源在 `Tables/Datas/*.xlsx`（一张表一个 sheet），要先转换；客户端与服务器读同一份表（服务器读 `ServerExport/` 的导出）。示例表有 `Version.xlsx`、`Growth.xlsx`、`DailyReward.xlsx`、`Example.xlsx`、`Text.xlsx` 与登记表。
- **改数据**：Excel 改 → `JunoFramework/资源/转换表格`（先检查，只写变化的文件）→ 有"服务器导出…有变化"时同步服务器并重启 → Play 验证（未转换会提示 `[Tables] 表格改过、还没转换…`；Play 中改表需退出重进）→ 提交 `Tables/`、`Assets/Data/Tables/`、`ServerExport/Tables/`。
- **加一张表**：加 `Tables/Datas/新表.xlsx`，按规则写表头、字段类型、枚举与检查（可参考现有表与 `Tables/Templates`）；在 `__tables__.xlsx` / `__enums__.xlsx` 登记；转换后 `GameTables` 生成类型与数据；跑 `JunoFramework/检查/表格规矩`。
- **只给服务器用的字段**：在表格里标 `s` 分组（例如 `Growth.TbGameplayReward` 只导给服务器），客户端的包里不会带这些列或表。表格与生成的代码、数据都在版本库中；改表后不要手改生成物，改源文件再转换。
- **表格版本**：`Tables/Datas/Version.xlsx` 的 `version` 在发新版本时改；登录请求与回复各带一份，对不上时两边各打一条警告、照常登录。
- 转换依赖 `Tools/Luban/Luban.dll`（需要 .NET 8）。

### 3.2 文本与多语言

- 文本表 `Tables/Datas/Text.xlsx` 按模块分 sheet，一种语言一列；启动阶段要显示的文字另存到 `Assets/Data/Text/BootTexts.json`。运行时 `GameText` / `TextKey` / `UiLocalizedText` 绑定显示。
- **加 / 改文字**：改 `Text.xlsx`（或用 `python Tools/edit_text.py Tables/Datas/Text.xlsx ...`）→ 转换表格 → 用 `收集界面用到的字` 收集 → `python Tools/make_font.py --target main`（`Boot.` 开头用 `--target boot`，中文补充字体用 `--target cjk`）→ `JunoFramework/检查/界面文字规矩` / 出包前检查。
- `edit_text.py` 依赖 openpyxl，用普通 Python 运行（不要加 `-I`）；它整份读写工作簿，表里有公式、图片、图表时会拒绝修改；写之前先写临时文件再替换，中途出错原文件不动。
- **加一种语言**：给每个模块 sheet 加一列（表头语言名），补字体字形，在语言配置里登记；带字的图片按语言换图（如启用）；改完转换并重新生成字体。字体生成只取决于源字体、字表和脚本参数，重复运行结果一致。

### 3.3 协议（protoc）

- 转换：`JunoFramework/服务器/转换协议`（调 `Tools/protoc/bin/protoc.exe`，先检查再写；生成的代码在 `Assets/Scripts/Shared/Protocol/`）。协议文件使用 `junoframework.*` 命名（包名、消息编号选项与 `junoframework.save.*` 存档消息），命名空间为 `JunoFramework.Protocol`。
- **加 / 改消息**：改 `Protocol/*.proto` → 转换协议 → 同步服务器（`dotnet run tools/sync-from-client.cs`）并改服务器逻辑 / 测试 → 客户端服务与界面 → 联调；跑 `JunoFramework/检查/协议规矩`。
- 协议规则：只加字段，不改已有编号和类型，删掉的字段写 `reserved`；给玩家看的文字发文本 key，错误原因发枚举，要两边一致的数值用整数。任何协议改动都要把 `Protocol/VERSION` 加一并与服务器同期发新版本；协议不能热更（热更构建与出包前检查会拦下）。只改服务器逻辑、不改 `.proto` 时不需要改版本。
- 服务器端业务处理见 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md)（添加协议、业务模块与存档消息的步骤）。

表格、文字与协议是客户端和服务器共同的语言：任何改动都先改源文件，再转换，再同步服务器；不要在客户端与服务器各写一份，也不要手改生成物。改完每一类源文件都跑对应检查并让两边版本一致，联调时才能对得上号。

表格、文字与协议源文件都放在版本库里，生成物也一起提交；如果看到生成物与源文件不一致，重新运行转换工具即可，不要手工修改生成目录里的代码或二进制数据。协议字段的编号和类型一旦发出去就按兼容规则维护，删改前先确认客户端与服务器两边都已经同步更新。

## 4. 资源、界面与场景

### 4.1 加声音

- 放入 `Assets/Audio/Sfx/Short/`（短音效）、`Sfx/Long/`（长音效）、`Ambience/`（环境声）、`Music/`（音乐）；导入设置自动套用。
- 在音效表 `Assets/Data/Audio/Sounds.asset` 登记（名字、类别、距离等）；代码用 `SoundName` / `GameAudio`。
- 检查：`JunoFramework/检查/声音规矩`；整理导入设置：`JunoFramework/资源/整理声音导入设置`。
- 声音文件的导入设置由文件夹规则自动套用；配好音效表后在代码里用名字引用，不要直接持有音频资源，这样换文件与调参数都不需要改代码。

### 4.2 加界面图

- 放到 `Assets/Textures/UI/` 下对应目录（`Buttons/`、`Icons/`、`Panels/`、`Large/`、`Loading/` 等）；导入设置自动设为 Sprite（检查 `JunoFramework/检查/界面资源规矩`）。
- 图集由工具维护：构建前 `UiAtlasOrganizer` 自动整理；可手动 `JunoFramework/资源/整理图集清单` 或预览；误改用 `恢复图集整理越界改动`。图集文件在 `Assets/Textures/UI/Atlases/`，不要手建删改。

### 4.3 加资源、新建分组

1. 打开 Addressables Groups：Window → Asset Management → Addressables → Groups。
2. 需要新分组：New → Remote → 重命名为 `Scene_<名字>`、`Shared_<领域>` 等 → `JunoFramework/远程内容/分组套用本地远程模板`。新分组默认按需层；要常驻写进 `JunoFrameworkModules.json` 的 `residentGroups`。
3. 把资源拖进分组，右键 Change Address 填 key（类别 / 名字，或类别 / 子类 / 名字；类别用 `UI`、`Char`、`FX`、`Audio`、`Scene`、`Config`、`Shader`、`Test` 等预置类别）。
4. 在 Labels 列打上预加载标签（`Preload_Main`、`Preload_Login`、`Preload_<场景名>`）。
5. 等 `[AssetKeys] 已生成 …`（或 `JunoFramework/资源/重新生成 Key 常量`）；代码用 `AssetKeys` 常量加载。
6. 跑 `JunoFramework/检查/Key 和分组校验`、`重复打包`。
7. 资源不能放 `Resources` 文件夹；`Config` / `Code` 分组和图集由工具维护。

### 4.4 加一个场景

- 在 `Assets/Scenes/` 新建场景 → 加进 Addressables 对应分组，key 用 `Scene/<名字>`，label 打 `Preload_<名字>` → 在场景入口 / 流程里登记（公共示例层的入口继承 `SceneEntry`；要从主界面进入，在 `Config/MainEntries` 加一条玩法入口）→ 场景检查与测试。
- 框架约定的场景 key：`Scene/Login`、`Scene/Main`；主界面入口配置在 `Assets/Data/Main/MainEntries.asset`（key 为 `Config/MainEntries`）。

### 4.5 换屏幕模式 / 改界面

- 屏幕方向：`JunoFramework/出包/屏幕方向套用到 Player Settings`；适配设置：`JunoFramework/资源/整理屏幕适配设置`；检查：`JunoFramework/检查/界面适配规矩`、`界面适配截图`（截图留在本机输出目录，不提交）。
- 界面工具：`UiPrefabBuilder`（按布局描述生成预制体）、`UiMockupCompare`（与示例图对比）、`UiLayoutPreview`（离线排布）是仓库内部回归用的工具，没有菜单入口、不公开支持；公开项目按 Unity 的常规方式制作界面 Prefab。
- 公共示例层的界面：`UI/GrowthWindow`、`UI/DailyRewardWindow`、`UI/MainHud` 与 `UI/GameplayChrome` 等公共玩法窗口；改文字与样式按第 3.2 节与界面规矩检查。

### 4.6 删除或改名资源

- 在 Unity 里删除 / 改名（不要只在资源管理器操作，否则留 `.meta`）；清掉分组 / key 引用，重跑生成（`JunoFramework/资源/重新生成 Key 常量`）和检查。
- 删改场景、分组或 label 后，同步清理 `ProjectSettings/JunoFrameworkModules.json` 的 `residentGroups` / `onDemandGroups` 与 `MainEntries` 里的引用，否则构建前检查会报。

资源、界面与场景的改动大多是数据驱动的：改配置、换资源、重跑工具和检查即可，不需要动框架代码。记住资源不要放进 Resources 文件夹，分组与 key 要成对维护，删除或改名后一定重新生成常量；界面适配与图集检查在改动界面图后要重跑。

新增资源后先确认 key、label 与分组是否齐全，再跑检查与测试；替换或删除资源时同步清理配置里的引用，避免出现空引用或重复打包。界面工具的回归用例与公开项目无关，平时按 Unity 的常规流程制作 Prefab、调布局与检查适配即可。

## 5. 做一个新功能

1. **写设计文档**：每个界面的状态（正常 / 空 / 请求中 / 失败 / 上限等）、示例图、交互与规则、和服务器往来、文字 / 声音、边界情况（断线、换账号、换语言、横竖屏）、验收条目。
2. **准备切图**：切图放 `Assets/Textures/UI/` 下对应目录（导入设置见第 4.2 节）；界面按 Unity 的常规方式制作。
3. **确认方案**：用哪些控件 / 协议 / 表格、没定情况怎么处理、每张切图的来源。
4. **协议**：需要时加消息、转换、同步服务器并做服务器处理与测试（第 3.3 节）。
5. **表格**：数值进表并转换 / 同步（第 3.1 节）；只给服务器用的数值放 `s` 分组。
6. **服务与文字**：写发请求收结果的服务与事件，文字进文本表。游戏层服务按 `GameplayServices` 的方式在 `Gameplay/Service/` 或功能的 `Service/` 子文件夹登记：`[GameInit(GameInitStage.Install)]` 里向 `GameServices.WhenReady` 登记创建，向 `PlayerSession.Ended` 登记清理；只有服务程序集引用协议，界面与玩法程序集不碰协议类型。
7. **界面**：写界面代码、导入切图、制作窗口 Prefab；界面类继承 `UiPanel`，逻辑尽量放在独立的逻辑类里以便测试。`UiPrefabBuilder` / `UiMockupCompare` / `UiLayoutPreview` 是内部回归工具，没有菜单入口、不公开支持，公开项目不依赖它们。
8. **接入口**：在游戏层入口配置 / 场景代码里接上打开界面的地方（主界面按钮改 `MainEntries`）。
9. **适配与检查**：`界面适配规矩`、`界面适配截图`、`正式包内容检查（先整理图集）`。
10. **测试**：给新功能加一组冒烟测试（在对应测试程序集的 provider 中登记套件、预期通过与预期日志），在目标平台跑到 `ALL OK`。
11. **试玩与提交**：确认效果 → 提交前检查 → 提交；改过共用代码 / 表格 / 协议时同步服务器并跑 `dotnet test`。

做一个新功能时，尽量沿着已有模块的样板走：协议与表格放源文件并转换，服务只负责收发与把回复翻译成事件，界面只订阅数据和事件；这样新功能可以被冒烟测试覆盖，也方便以后热更与替换。

写服务时把协议收发与业务规则分开，界面只订阅数据与事件；这样即使以后更换界面或玩法，服务层与服务器模块也可以直接复用。新增或修改文字后别忘了重新收集字形、生成字体并跑界面文字检查，避免运行时缺字或显示成方块。

## 6. 出包、测包、热更与发布

### 6.1 出开发包并测

1. **切平台**：`JunoFramework/出包/切换平台/Windows|安卓|WebGL`（出包不会自动切平台）。
2. **出开发包**：退出 Play、保存场景；改过表格 / 文字先 `JunoFramework/资源/转换表格`；点 `JunoFramework/出包/Windows 开发包` / `安卓开发包` / `WebGL 开发包` → 确认。成功最后一条 `[Build] 出开发包完成：…`；被拦下是 `[Build] 出开发包中止：<原因>`。
   - 产物：`Builds/<平台>/Development/`（Windows 为 `JunoFramework.exe`、Android 为 `JunoFramework.apk`、WebGL 为目录）；远程内容在 `ServerData/<平台>/`。
3. **开服务器**：`JunoFramework/测包/启动资源服务器（开发包内容）` + `JunoFramework/服务器/启动游戏服务器`（换平台后重开资源服务器；Android 连 USB 会做端口转发；Unity 重启后服务器要重开）。
4. **安装 / 打开**：Windows 双击 exe（要窗口加 `-screen-fullscreen 0 -screen-width 1280 -screen-height 720`）；Android 手动安装 `JunoFramework.apk`（`adb install -r`）或传到手机；WebGL 打开 `http://127.0.0.1:59338/`。
5. **跑测试**：停在登录界面 → DEV → Tests & Scenes → Run Smoke Tests（或启动参数 `-runSmokeTests` / 网址参数 `?runSmokeTests`）；连服务器的组要先确认服务器处于开发模式。
6. **收尾**：`JunoFramework/测包/停止资源服务器`；用 git 时看 `git status` 确认出包副作用（通常无改动）。

切平台会改变当前活动平台与资源分组设置，出包前先确认平台与产品一致；每次出一个平台前都重新转换表格、跑一次出包前检查。安装与测包过程中不要同时改代码或切平台，测完再切回来并还原临时设置。

### 6.2 出离线 Windows 包

- `JunoFramework/出包/Windows 离线开发包`：单机式（C）全内容进包，不联网 / 不热更，用于离线或重启测试。

出包前建议先在 Editor 里把冒烟测试与出包前检查跑通，再切平台出包；出来的包至少手动走一遍登录、主界面、成长、签到与打靶，确认没有只在包里才出现的问题。测完停掉本机服务器，恢复临时改过的设置与 Play Mode Script。

### 6.3 发一次热更

1. 改 Addressables 里的资源（场景、界面、图、字体、表格数据、文字等）；改表格 / 文字先转换。
2. 工具面板确认当前平台正确、active profile 为 `Default`；点 `JunoFramework/远程内容/热更构建（当前平台）` → 确认。成功后 Windows 把变化打成 `Patch_<原分组名>` 放进 `ServerData/<平台>/`。
3. 开资源服务器 + 游戏服务器（已开不用重开）。
4. 重开游戏（WebGL 刷新）：启动时读 `patch_manifest.json`，有补丁时登录前下载、验证、激活，失败重试或回退；进场景按需下载缺的包。
5. 看日志里的 `[Patch]` / `[HotUpdate]` 行确认结果。
- **不能热更（需新安装包）**：Boot 场景及其随包资源、协议任何改动、随包代码、引擎 / Player 设置、加语言 / 新热更程序集等——热更构建会中止并写明原因。出包与热更的边界要分清：随包内容改了必须出新包，资源与热更代码可以走补丁；协议改动、Boot 场景和引擎设置永远需要新包。测试前确认服务器与平台一致，测完记得停掉本机服务器并还原设置。

### 6.4 本地测试正式包 / 正式发布

- **本地测试正式包**：`JunoFramework/出包/…本地测试正式包`（Windows / 安卓 / WebGL）+ `JunoFramework/测包/启动资源服务器（本地测试正式包内容）`；内容指向本机、正式配置、无开发者功能与测试。
- **正式发布**：需要真实 CDN / 发布根、代码签名 / 内容签名密钥与发布审计；未配置时正式包会被构建检查拦下。版本要求用 `JunoFramework/远程内容/版本要求…` 配置（`JunoFrameworkAppUpdate.json`）；强更检查在启动时拦截旧版本。正式发布的平台与部署边界见 [platforms.md](platforms.md) 与 [server-production.md](server-production.md)。
- **内容签名**：`python Tools/content_sign.py sign ...` 生成签名，`audit` 复核，`selftest` 自测；密钥生成与公钥登记的完整步骤（含 `openssl` 命令、`productionKeyId` 说明）见 [release-signing.md](release-signing.md)。

### 6.5 WebGL 本机测试

- 用编辑器资源服务器（`http://127.0.0.1:59338/`），或命令行 `python Tools/serve_webgl.py --build Builds/WebGL/Development --data ServerData/WebGL`（可选 `--port`、`--kbps` 限速、`--offline`、`--log`）。
- 页面与资源同源，不需要 CORS；`serve_webgl.py` 与编辑器的 Hosting Service 共用 59338 端口，不能同时开。浏览器里的开发者工具 Console 能看到 `[Boot]`、`[Scene]`、`[Patch]` 等日志，排查启动与下载问题时以那里为准。
- WebGL 首次打开会下载较大的数据文件，耐心等待加载；测完记得停掉资源服务器，并把 Play Mode Script 切回 Use Asset Database。

出包前先在编辑器里跑通冒烟测试与出包前检查，出包后至少手动走一遍主要流程；热更与整包发布的边界按第 6.3 节执行，协议改动和随包资源改动永远需要新安装包。发布前确认当前平台、产品 id、版本要求与签名配置一致，正式发布所需的密钥、公钥与审计步骤见发布签名文档。

出包与发布类操作最容易出问题的地方，是把不同平台或不同产品的配置混在一起：切平台会改变当前活动平台与资源分组设置，出包前要确认平台、产品与工具面板顶部显示一致；本地测试正式包与正式发布使用不同的配置与密钥要求，正式包需要真实 CDN 或发布根、正式公钥与发布审计，不能把本地测试通过当成正式发布就绪；发布完成后如果改了内容需要重新签名与审计，若只是改文档或示例说明不影响发布根内容，也请确认没有误改发布根里的文件。每次发布保留一份当时使用的平台、产品、密钥 id、序号与索引摘要，下一次发布时对照检查，能减少漏步与用错密钥的可能。

## 7. 用本仓库开始新项目

本仓库可以直接作为新项目起点：框架层、公共示例层（登录、主界面、成长、每日签到、TargetPractice、PlayScene、公共 UI / Loading、`Scene/Login`、`Scene/Main` 与测试）和配套服务器都已就位，可以直接打开运行与测试。逐文件清单与最小可玩配置示例见 [recipes/replacing-demo.md](recipes/replacing-demo.md)。

从本仓库开始自己的项目，按下面步骤改。先想清楚哪些公共示例层要保留、哪些要换掉：保留的部分可以直接改界面与数值表，替换的部分则按同样的接口实现自己的场景入口、服务和界面，再清理旧资源与引用。一次只动一块，改完就转换、生成清单并跑检查，比全部改完再排错要省事得多。

1. **新项目的基本设置**：Player Settings 的公司名、产品名、包名；`SystemSettings.asset` 的服务器地址、屏幕模式、语言、下载与重连参数；Addressables 的 Production profile 远程地址；版本要求与签名配置（`JunoFrameworkAppUpdate.json`、`JunoFrameworkContentSigning.json`）。
2. **保留或替换公共示例层**：
   - 登录、主界面、成长、每日签到、PlayScene、TargetPractice 都在 `Assets/Scripts/Gameplay/`。想继续用，就改界面、文案与表；想替换，则提供自己的场景和场景入口。
   - 沿用 `Scene/Login`（Boot 之后第一个场景、回到登录时切回它）与 `Scene/Main`（登录成功后进入、玩法结束时返回）时，保留 key 与 `Preload_Login` / `Preload_Main` label，并实现 `SceneEntry` 子类。
   - 主界面按钮由 `Config/MainEntries` 配置：可打开界面或切场景；加自己的入口改这份配置与对应资源。
   - 游戏层服务按 `GameplayServices` 的方式登记：`[GameInit(GameInitStage.Install)]` 里 `GameServices.WhenReady(建服务)`，`PlayerSession.Ended` 登记清理；服务用 `GameConnection` 收发协议，界面只认事件与可观察数据。
   - 替换示例表格（`Growth.xlsx`、`DailyReward.xlsx`、`Text.xlsx`、`__tables__.xlsx`、`__enums__.xlsx`）与协议（`Protocol/*.proto`）后，重新转换表格与协议；服务器侧替换 `JunoFramework.Server.Logic` 里的业务模块并登记到 `ServerModules`，再同步共用代码与跑 `dotnet test`。
3. **模块与产品配置**：`ProjectSettings/JunoFrameworkModules.json` 的 `hotOrder`、`residentGroups` / `onDemandGroups`、`codeRules.protocolFreeAssemblies`、`products` 与 `developmentProducts`（字段表与改法示例见 [architecture.md](architecture.md) 第 9 节）。删改模块、分组或场景后同步改掉引用；配置非法时 `ModuleResolver` 会报规则 ID 与修改建议。
4. **分析器登记**：静态状态类型登记到 `Tools/Roslyn/JunoFramework.Analyzers/StaticStateRegistry.cs`；生成到 `Generated/` 以外的输出登记到 `GeneratedCodeRegistry.cs`；改完运行 `python -I Tools/Roslyn/build.py build` 与 `check`。
5. **生成资源路径清单**：`JunoFramework/资源/生成稳定资源路径清单`（生成 `ProjectSettings/JunoFrameworkResourcePaths.json`）。
6. **检查与验证**：`JunoFramework/检查/代码规矩` → `正式包内容检查（先整理图集）` → `自检工具/正反例：…` → 冒烟测试；从 Boot 按 Play 走通登录 → 主界面 → 成长 / 签到 → 打靶（或自己的流程）。
7. **菜单与工具**：继续用 `JunoFramework/` 菜单根最省事；要换自己的菜单根，需要同步改菜单常量、工具清单与相关检查。新增菜单要登记到工具清单，否则检查会报菜单与清单不一致。
8. **服务器改名 / 精简**（如果需要）：保留 `server/` 的四个项目与默认路径最省事；若改解决方案或项目名，同时改同步脚本与客户端 `GameServer` 的默认路径、环境变量、状态与日志路径以及菜单名，保证两边一致。

替换公共示例层时，建议先在本地跑通原有流程与冒烟测试，再逐块替换：先换界面与文案，再换表格与协议，最后换服务器模块；每换一块就重新转换、生成清单并跑检查，问题更容易定位。本仓库的公共示例层是可运行的起点，去掉或替换其中任何一部分后，重新生成资源路径清单、跑检查与冒烟即可确认没有断掉的引用。

改造过程中保留一份能跑通的基线很重要：先记录当前版本的分支或提交，再动手改配置与场景；一旦某一步检查报错，可以对照基线确认是哪个配置项或资源引用被漏掉。替换完成后按第 7 节的检查顺序从代码规矩、出包前检查到冒烟测试逐项确认，再开始做自己的玩法内容。

## 8. 内置工具链速查

以下命令在 `client/` 下执行（服务器命令在 `server/` 下执行）；`Tools/` 里的脚本按需运行，不进安装包。

- **表格与协议转换**：`JunoFramework/资源/转换表格`（`Tools/Luban/Luban.dll`，需 .NET 8）；`JunoFramework/服务器/转换协议`（`Tools/protoc/bin/protoc.exe`，仅 Windows 版）。
- **Python 脚本**：`python Tools/make_font.py --target main|boot|cjk`（fonttools）；`python Tools/edit_text.py Tables/Datas/Text.xlsx ...`（openpyxl，普通 Python）；`python Tools/serve_webgl.py ...`；`python -I Tools/perf_log.py <日志> -o perf.csv`；`python Tools/content_sign.py sign|audit|selftest ...`；`python -I Tools/Roslyn/build.py build` / `check`（分析器，需 .NET SDK 与 NuGet）。
- **服务器命令**（需 .NET 10 SDK）：`dotnet run tools/sync-from-client.cs`（同步）；`dotnet run tools/sync-from-client.cs -- --check`（只检查）；`dotnet run --project src/JunoFramework.Server -- --environment Development`（开发模式启动）；`dotnet test tests/JunoFramework.Server.Tests`（单元测试）。

环境变量与默认路径：

- 客户端找服务器：默认相对 `client/` 的 `../server`；`JUNOFRAMEWORK_SERVER_DIR` 可覆盖；状态与日志在 `Library/JunoFramework/GameServer.json` 与同目录的 `GameServer.log`。
- 服务器找客户端：默认相对 `server/` 的 `../client`；`JUNOFRAMEWORK_CLIENT_DIR` 可覆盖；也可用同步脚本的 `--client <路径>` 参数临时指定。
- 菜单 `JunoFramework/服务器/启动游戏服务器` 会自动检查并同步 `shared/`，然后以开发模式启动服务器；命令行与菜单使用同一套路径与环境变量。

命令速查里的每一项都与工具面板的菜单对应：能用菜单做的优先用菜单，菜单会替你处理确认、同步与状态记录；需要在自动化或命令行里复现时，照着这里的命令执行即可。路径和依赖如果对不上，先回到第 1 节检查环境与目录，再查第 9 节常见问题。遇到不确定的选项时，优先看每个工具的说明与步骤，那里会写清前置条件、改动文件与怎么还原。

如果命令和菜单结果不一致，先确认当前工作目录、平台与活动配置是否正确，再检查环境变量与默认路径；排查服务器问题时同时看客户端日志与服务器日志，两边的时间与版本对齐后再查业务逻辑。平时尽量用同一个终端窗口与相同的 Python、.NET 版本执行命令，避免把环境差异误判成项目问题。

## 9. 常见问题与限制

- **按 Play 停在找不到 `Scene/Login` / `Scene/Main`**：确认两个场景仍在 Addressables 中，key 与 `Preload_Login` / `Preload_Main` label 正确；替换场景时两者要一起更新。
- **`[Tables]` / `[Protocol]` 提示改过未转换**：跑对应转换菜单后再试；Play 中改表需退出重进。
- **构建被拦下**：红字 / 黄字写原因；常见是 key / 分组校验、图集、缺字、协议版本、签名 / 远程地址配置。
- **WebGL 打不开 / 资源 404**：确认资源服务器指向正确的 `Builds/WebGL/Development/` 与 `ServerData/WebGL/`，59338 端口没有被别的程序占用。
- **Android 安装 / 模拟器**：用 Unity 自带的 adb 或手动安装 APK；真机 USB 调试与端口转发由服务器菜单自动处理（先开服务器后插手机时再点一次启动）。
- **登录报"连不上服务器"**：确认游戏服务器已启动并处于开发模式；确认 `client/` 旁边的 `../server` 存在（或设置 `JUNOFRAMEWORK_SERVER_DIR`）；查看 `Library/JunoFramework/GameServer.log` 与 `server/` 下的日志。
- **编译报 `shared/` 和 `MANIFEST.txt` 对不上**：`shared/` 被手改或同步到一半；在 `server/` 下运行 `dotnet run tools/sync-from-client.cs` 重新同步。
- **编译报存档消息和 `SAVES_MANIFEST.txt` 对不上**：改了业务模块的存档 `.proto` 没重新生成，或手改了 `Generated/`；运行同一个同步命令。
- **`dotnet build` 报文件被占用**：服务器正在跑，先停服务器；构建 / 测试一直不退出时运行 `dotnet build-server shutdown`。
- **服务器的 `shared/SOURCE.txt` 里是 `client_commit: unknown`**：直接复制目录、未纳入 git 时会出现；把仓库放进 git、提交后重新同步，会写入真实提交号。这不是错误。
- **首次导入失败或很慢**：先确认本机有 git 且能访问 GitHub（`client/Packages/manifest.json` 的 git URL 依赖需要联网解析），再对照 [getting-started.md](getting-started.md) 的首次导入错误表。
- **登录出现表格版本警告（`table data version differs`）**：客户端与服务器的 `Version.xlsx` 版本不一致；同步表格并重启服务器，两边一起更新。
- **`edit_text.py` 报找不到 `openpyxl`**：用普通 Python（不要加 `-I`），或先 `pip install openpyxl`。
- **Linux / macOS**：`Tools/protoc` 只带 Windows 版；其他系统请换与 `Tools/protoc` 同版本的对应平台包；`Tools/Luban` 仍需要 .NET 8；Unity 与 Python 流程通用。平台支持情况见 [platforms.md](platforms.md)。
- **iOS**：`Assets/Plugins/iOS` 只有存根，需要 Mac 与 Xcode 自行接入验证；详见 [platforms.md](platforms.md)。
- **示例内容范围**：`TargetPractice` 是演示用的小玩法（限时打靶），用于验证公共玩法场景骨架、对象池与结算领奖链路；成长只有等级、经验和金币；每日签到为一轮五天。示例流程之外的关卡与玩法按自己的项目扩展。
- **服务器限制**：`server/` 面向本机开发与测包——SQLite 存储、开发模式可认开发指令、默认监听本机地址；正式部署所需的域名、证书、CDN、生产数据库与限流等由部署方自行准备，边界见 [server-production.md](server-production.md)。开发指令只在开发模式生效，正式配置需要配置令牌签名密钥。
- **git 与大文件**：图片、字体、DLL 等大文件随仓库以普通文件存放，无需 git-lfs；首次导入需要 git 与网络（见第 1 节）；导入后直接复制目录也能运行，但少数功能会降级（见第 1 节）。

遇到问题时先看日志里的标签与完整错误文本，再对照本节；多数问题来自环境版本（.NET 8 与 .NET 10 混淆、Python 隔离模式找不到 openpyxl）、服务器未启动或路径约定不一致，按顺序排查即可。服务器侧的配置、开发指令与接口细节在 [server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md)；架构上的取舍见 [architecture.md](architecture.md)。本章只列出最常见的现象；如果错误信息里出现了明确的类名、路径或配置键，先按那个名字去代码或配置里找，再对照架构文档理解它在哪一层。

遇到文档没覆盖到的问题时，优先以代码、配置与日志里的明确信息为准，再对照模块说明与架构文档理解所属层；修复根因后补一条检查或测试，避免同类问题再次出现。文档与代码不一致时以代码和检查工具的结果为准，并把发现记录下来，方便后续更新文档。

排查问题时可以按一个固定顺序缩小范围：先确认当前平台、产品、Play Mode Script 与服务器状态是否与你要验证的场景一致；再看 Console 或设备日志里第一条与本问题相关的错误，而不是最后一条连带的报错；然后判断问题属于环境（版本、路径、依赖、网络）、配置（key、分组、表格、协议、模块配置）、资源（图集、缺字、预加载、重复打包）、代码（服务、界面、场景入口）还是服务器（未启动、未同步、协议/表格版本不一致、数据错误）。按所属类别跑对应检查，修掉根因后再按完整流程验证一次；不要只修表面现象或临时跳过检查，否则同样的问题会在下一次出包或换环境时再次出现。

## 10. 文档索引

这一节集中列出仓库的公开文档，方便按“先跑起来、再读原理、最后动手改”的顺序查找。新手建议先读起步指引并把示例跑通，再回到本手册查日常操作；遇到设计问题时从架构文档跳到模块说明与决策记录；准备替换示例、补测试或发布上线时再读配方与专题文档。文档之间如有不一致，以代码、配置和实际检查结果为准，并记录发现以便后续修正。

- **入门与总览**：[README.md](../README.md) 讲仓库定位与环境要求；[getting-started.md](getting-started.md) 给出首次导入的检查点、期望日志、首次导入错误表与界面检查点；[highlights.md](highlights.md) 按模块概括亮点；[architecture.md](architecture.md) 讲分层、启动顺序、资源、界面、网络、表格、音频、模块化与服务器架构摘要；[glossary.md](glossary.md) 是架构、手册与模块页共用的完整术语表，遇到不熟悉的词先查这里。
- **模块与决策**：[modules/](modules/) 共 11 篇，按职责说明启动与场景、资源与热更、界面系统、网络与登录、表格/文字与多语言、输入/相机/渲染/画质、音频、模块化与构建、公共示例层、测试与开发工具、服务器实现；[decisions/](decisions/) 共 9 篇，说明图集格式、音频压缩、资源分组与热更、事件与服务、输入与渲染、性能与内存、模块化与确定性构建、协议/表格/服务器、测试与验证等取舍与可复现步骤。
- **配方与专题**：[recipes/replacing-demo.md](recipes/replacing-demo.md) 给出替换公共示例层的逐文件清单、最小可玩配置与每步检查；[recipes/adding-smoke-test.md](recipes/adding-smoke-test.md) 说明怎样新增一组冒烟测试；[release-signing.md](release-signing.md) 说明环境中的 `openssl`、`productionKeyId`、公钥登记、签名、审计与轮换；[platforms.md](platforms.md) 说明 Windows、Android、WebGL 的验证范围与 iOS 存根边界；[server-production.md](server-production.md) 说明服务器参考实现的上线清单、TLS、限流、备份、监控与可观测性扩展点；[license.md](license.md) 用白话解释许可与第三方署名；[resource-loading-handbook/index.html](resource-loading-handbook/index.html) 是结合 Addressables 的资源加载学习手册。
- **服务器与仓库文件**：[server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md) 说明服务器目录、配置、日志、开发指令、同步与 SDK 账号接口；[CONTRIBUTING.md](../CONTRIBUTING.md) 说明贡献与使用约定（不接受外部提交）、问题反馈与安全渠道；[SECURITY.md](../SECURITY.md) 说明安全问题的私密报告渠道与开发服务器限制；[CHANGELOG.md](../CHANGELOG.md) 记录版本变化；[LICENSE](../LICENSE) 与 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md) 是许可原文与第三方组件清单。

读文档时可以按问题类型选择入口：不知道第一步做什么就看起步指引；操作菜单或命令不确定就查本手册对应章节与内置工具链速查；遇到报错先看本手册第 9 节与起步指引的错误表，再按日志标签去模块页找对应系统；想确认某个行为是否设计如此，就查决策记录里的“结论”与“代价、限制与触发条件”。模块页末尾通常列出相关文档，可以顺着继续读；如果文档内容与代码不一致，先在代码、配置与检查工具里确认事实，再按 [CONTRIBUTING.md](../CONTRIBUTING.md) 了解问题反馈方式。

使用手册时建议把章节与场景对应起来：第一次在新机器上跑起来、排查环境与服务器问题用第 1、9 节与起步指引；平时改代码、跑冒烟与提交前检查用第 2 节；改表格、文字或协议用第 3 节；加声音、界面图、资源、场景或删除资源用第 4 节；做新功能按第 5 节的顺序从设计、协议、表格、服务、界面到测试逐项落实；准备出包、测包、热更与发布用第 6 节，并配合发布签名、平台边界与服务器部署边界文档；从仓库开始新项目用第 7 节与替换配方。把这本书当成按任务查阅的操作说明，而不是需要一次读完的线性文章，会更容易在具体工作中找到要做的步骤。
