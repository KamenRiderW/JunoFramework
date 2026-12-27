# 启动与场景

启动与场景模块负责让游戏从打开到进入第一个界面、再到各个玩法场景之间的切换始终处于可控状态。它把“先准备好什么、失败怎么办、旧场景什么时候释放”这些顺序固定下来，业务代码只需要在场景入口里声明自己需要哪些资源与界面。架构全貌见 [architecture.md](../architecture.md)，日常操作见 [manual.md](../manual.md)，资源分组与更新见 [assets-and-hot-update.md](assets-and-hot-update.md)，公共示例流程见 [public-demo-layer.md](public-demo-layer.md)。

## 职责

- 按固定顺序初始化系统设置、界面系统、资源管理、更新检查、热更代码与业务服务，然后进入登录场景。
- 提供场景切换的统一入口：下载缺少的资源、显示加载界面、预加载、切换场景、释放旧场景资源。
- 管理登录生命周期与退出确认：进入主场景、返回主场景、结束一次登录、回到登录场景。
- 在启动早期完成目录检查、补丁准备和热更代码加载，失败时给出可用的回退路径。
- 为每个场景提供入口基类，让场景自己声明预加载标签、音效表、主界面入口与返回键处理。

## 程序集与代码位置

以下路径均相对 `client/Assets/Scripts/`：

| 路径 | 主要内容 |
|---|---|
| `Game/Hot/` | `GameEntry`、`GameServices`、`GameFlow`（兼容门面）、`LoginFlow`、`QuitFlow`、`NoticeCenter`、`OfflineGameEntry` |
| `Game/Flow/` | `SceneFlow`：决定下一个场景并处理切换中的重复点击与失败 |
| `Game/Loading/` | `SceneLoader`、`SceneEntry`、`LoadingScreen`、`LoadingView`、`LoadingInterfaceHost`、`LoadingInterfaceWindow`、`FullDownload`、`RemoteContent`、`CatalogUpdateProbe` |
| `Game/HotUpdate/` | `HotUpdateFlow`、`HotUpdateGuard`、`CodeLoader`、`PatchManifest`、`GameInitAttribute`、`SignedContentSource` |
| `Game/AppUpdate/` | `AppUpdate`、`AppVersionPolicy`、`AppUpdateProvider` 等版本要求与更新提示 |
| `Game/Screen/`、`Game/Time/` | `GameScreen`、`CameraFit`、`ScreenFrame`；`GameTime` 与 `GameTimeRunner` |
| `Core/Assets/` | 资源作用域与句柄：`IAssetManager`、`AssetScope`、`AssetHandle` 等 |

## 启动顺序

主入口由 Boot 场景里的启动脚本驱动，关键对象是 `Bootstrap`、`Services`、`SceneLoader` 与 `GameEntry`。顺序如下：

1. 建立全局入口：系统设置、文字、帧率、屏幕模式与画质先就绪；时间、声音、输入在 Boot 场景加载之前已经自建，这里按系统设置完成初始化。
2. 建立界面系统：界面相机、各层界面与框架公共加载界面先准备好，后续下载进度与错误提示才有地方显示。
3. 资源管理就绪：之后所有资源都通过 `Services` 持有的资源管理实例加载与释放。
4. 检查更新：向资源服务器查询目录与版本要求，最多等待设置里的时限（默认 5 秒）；连不上或超时就用本机已有内容继续，下一次启动再检查。
5. 准备补丁与加载热更代码：有远程补丁清单时在登录前按清单下载、校验并激活；随后由 `CodeLoader` 读取代码清单并加载热更程序集。Windows 上代码随包，不执行远程代码热更；Android、WebGL 上热更代码来自 `Code` 分组。
6. 创建业务服务：热更代码加载后创建连接、登录、玩家数据以及游戏层服务，此时还没有连接游戏服务器。
7. 进入第一个场景：默认是登录场景（`Scene/Login`）。场景流程先下载该场景缺少的资源并读表，再预加载并进入场景；进入前显示加载界面，离开时释放旧场景资源。
8. 玩家在登录界面点击登录后才连接游戏服务器；登录成功后切到主场景（`Scene/Main`）。

每一步都尽量把失败限制在自身范围内：目录检查超时用本机内容继续，补丁失败回退到已验证的旧版本或安装包基线，热更代码加载失败按发生阶段决定是当场卸载暂存内容重新加载旧代码，还是提示重启并依靠下一次启动回退。具体规则见 [assets-and-hot-update.md](assets-and-hot-update.md)。

## 场景调度与生命周期

- `SceneLoader` 是真正执行切换的对象：它根据场景 key 反查场景上的预加载标签，下载标签里本机还没有的远程内容，显示加载界面并报告进度，预加载场景资源，切换场景，最后释放旧场景的作用域。
- `SceneFlow` 决定下一个场景，并处理“切换中再次点击”和切换失败；`GameFlow` 是兼容门面，把进入主场景、返回主场景、进入玩法场景、结束登录、回到登录场景等调用转发给 `SceneFlow`、`LoginFlow`、`QuitFlow`。
- `SceneEntry` 是场景入口基类。场景入口可以声明预加载标签、场景自己的音效表、场景音乐与场景资源作用域；打开窗口、加载场景专属资源都挂在它自己的作用域上，离开场景时统一释放。
- 加载界面保持常驻并拥有自己的相机。框架公共加载界面始终可用，作为默认兜底；框架也支持按即将进入的场景映射多套对等的加载界面窗口。目标界面不可用或下载失败时，本次显示公共界面，下一次再尝试；已有界面与新界面之间可以完整交接显示状态，失败确定性回退公共界面。
- 登录生命周期由 `LoginFlow` 管理：登录成功时开始一次登录，回到登录场景时结束这一次登录；结束时连接会关闭，在路上的请求与已经排队的旧结果作废。`QuitFlow` 处理退出确认与登录 SDK 的退出框。

## 数据与配置约定

- 本仓库自带场景在 `client/Assets/Scenes/`：`Boot`、`Login`、`Main`、`TargetPractice`，以及 `Test/` 下仅测试与开发使用的场景。除 Boot 在 Build Settings 里，其余场景都通过 Addressables 管理并带预加载标签。
- 框架约定的场景 key 写在 `FrameworkKeys`：`Scene/Login`（Boot 之后进入的第一个场景，回到登录界面时切回它）与 `Scene/Main`（登录成功后进入，玩法结束时返回它）。替换这两个场景时保留 key 与 `Preload_Login`、`Preload_Main` 标签。
- 主界面入口由配置资源 `Config/MainEntries`（`Assets/Data/Main/MainEntries.asset`）声明：可以打开界面，也可以切换场景；出包前检查会核对其中引用的 key。
- 远程内容与版本要求的配置文件包括 `ProjectSettings/JunoFrameworkAppUpdate.json`，签名配置为 `ProjectSettings/JunoFrameworkContentSigning.json`，均在应用更新与发布签名相关文档中说明。

## 扩展步骤

1. **新增一个场景**：在 `Assets/Scenes/` 创建场景并加入对应的 Addressables 分组，key 使用 `Scene/<名字>`，label 使用 `Preload_<名字>`；场景里放一个 `SceneEntry` 子类作为入口；主相机挂 `CameraFit`。需要从主界面进入时，在 `Config/MainEntries` 增加一条入口。
2. **替换登录或主场景**：保留 `Scene/Login`、`Scene/Main` 两个 key 与对应预加载标签，实现自己的 `SceneEntry`；如果同时替换了公共示例层的其他内容，按 [public-demo-layer.md](public-demo-layer.md) 与替换配方一起调整。
3. **新增按场景的加载界面**：准备实现加载界面契约的窗口预制体并登记映射；映射按即将进入的场景 key 配置，不建议把登录状态当成选择条件。没有映射或加载失败时自动回退框架公共加载界面。
4. **调整启动行为**：优先改 `SystemSettings` 里的时限、开关与版本要求配置；需要改代码时从 `Bootstrap` 与 `GameEntry` 的初始化顺序入手，避免在资源与界面系统就绪前依赖它们的接口。

## 测试与验证

- 冒烟测试中的 SceneFlow、Loading、LoadingInterface、HotUpdateFlow、AppUpdate、DevMode 等组覆盖启动顺序、场景切换、加载界面回退、更新检查与补丁流程；在编辑器里从开发者面板运行整套冒烟测试，或在开发包上使用启动参数执行，详见 [testing-and-dev-tools.md](testing-and-dev-tools.md)。
- 改动场景或加载流程后，至少要通过冒烟测试和出包前检查；改了协议、表格或共用代码时还要同步服务器并运行服务器单元测试。
- 真机与浏览器上的平台验证范围见 [platforms.md](../platforms.md)；首次运行检查点与排错见 [getting-started.md](../getting-started.md)。

## 性能与限制

- 启动时会检查远程目录，最长等待设置里的时限；超时后使用本机内容，不会无限阻塞启动。首次启动且本机没有缓存远程内容时，只能使用安装包内的内容，这是分发方式的固有限制。
- 加载界面与场景切换的耗时主要来自资源下载、解包与场景激活；已下载场景再次进入会快很多。加载期间不会暂停正在播放的旧场景音乐与循环音，旧场景退出时才淡出，避免下载失败后留在原场景却没有声音。
- 本仓库的加载流程面向单进程、单活动场景；同时异步加载多个场景或自定义复杂转场不属于默认支持范围。Android 返回键在包上默认不转发，界面与玩法需要提供可见的返回或暂停入口，详见 [input-camera-rendering-quality.md](input-camera-rendering-quality.md)。
- iOS 仅有存根、未验证；其他平台边界以 [platforms.md](../platforms.md) 为准。
