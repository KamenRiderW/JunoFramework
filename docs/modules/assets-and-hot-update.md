# 资源管理与热更

资源管理与热更模块把加载、释放、分组、远程下载、补丁激活与内容签名收在统一入口后面。业务代码只按 key 取资源、按作用域释放，不需要关心资源来自安装包还是远程缓存，也不需要手动记录引用次数。设计取舍见 [资源分组、分发与热更决策](../decisions/asset-groups-distribution-hot-update.md) 与 [图集格式决策](../decisions/atlas-format.md)，整体架构见 [architecture.md](../architecture.md)。

## 职责

- 提供统一的加载、预加载与释放接口，资源生命周期跟随场景、窗口与其他作用域。
- 用 Addressables 管理资源分组、key 与预加载标签，并在编辑器里生成常量、检查重复打包与缺漏。
- 管理三种分发方式与远程内容：目录检查、按需下载、全部下载、热更补丁清单、下载校验、激活与回退。
- 对正式发布的远程内容与热更代码做签名验证、防篡改与密钥轮换，失败时只回退到已验证版本或安装包基线。
- 提供对象池与资源调试登记，减少高频创建销毁带来的分配与卡顿。

## 程序集与代码位置

以下路径均相对 `client/Assets/Scripts/`：

| 路径 | 主要内容 |
|---|---|
| `Core/Assets/` | `IAssetManager`、`AddressablesAssetManager`、`AssetScope`、`AssetHandle<T>`、`AddressableKeyAttribute`、`AssetDebugRegistry`、`PrefabPool`、`Download`、`Preload`、`VerifiedContentRuntime`、`VerifiedContentCache`、`VerifiedMemoryBundleStore`、`ContentRotationStore` |
| `Core/Assets/Signing/` | 内容签名契约与校验：`ContentIndex`、`ContentPointer`、`ContentRotation`、`ContentSigningContract`、`IndexVerifier`、`ContentContractJson` |
| `Core/Pooling/` | `PrefabPool`、`PooledInstance`、`PooledEffect`、`PoolOptions` |
| `Game/HotUpdate/` | `HotUpdateFlow`、`HotUpdateGuard`、`CodeLoader`、`CodeManifest`、`PatchManifest`、`PatchManifestLoader`、`HotUpdateCatalogStorage`、`HotUpdatePrompts`、`SignedContentSource` |
| `Game/Loading/` | `RemoteContent`、`CatalogUpdateProbe`、`FullDownload`、`SceneLoader`、`SceneEntry` |
| `Editor/DesignTime/` | `UiAtlasOrganizer`、`UiAtlasOrganizeGuard`、`UiFontTools`、`AudioImportRules` 等资源整理工具 |
| `Editor/Groups/` | `AssetConventions`、`AssetKeyValidator`、`AssetKeysGenerator`、`KeyedContentValidator` |
| `Editor/Build/` | `AddressablesBuild`、`ContentDistribution`、`ContentPatch`、`PatchManifestBuild`、`ContentSigningBuild`、`ContentBudgetConfig` |

内容签名的契约与校验代码单独放在签名子目录，运行时验证与缓存放在资源目录，热更流程与补丁清单位于热更目录，各自职责清晰，便于替换与测试。

## 分组、key 与标签

- 分组是“一起打包、一起下载、一起卸载”的单位，按生命周期与内容子类划分，不把不同用途的资源混在一组。分组分三层：启动层（`Boot`、`Code`，固定进包且默认不热更，变了的走补丁）、常驻层（由模块配置的 `residentGroups` 声明，登录与主界面要用的内容）、按需层（其余分组，用到时才下载）。
- key 采用“类别 / 名字”或“类别 / 子类 / 名字”，每段首字母大写、只用字母和数字。预置类别包括 `UI`、`Char`、`FX`、`Env`、`Prop`、`Anim`、`Timeline`、`Audio`、`Input`、`Scene`、`Config`、`Shader`、`Test`、`Code`。key 不包含分组名与文件路径，发布后尽量保持稳定。
- 标签只用于批量预加载：`Boot` 与 `Preload_<场景名>`。进入场景前，`SceneLoader` 根据场景上的预加载标签下载缺失的远程内容，再预加载进场景作用域；没有打标签的远程资源会在实际使用时才隐式下载，容易没有进度提示。
- 编辑器会在分组、条目或标签变化时自动生成 `AssetKeys` 与 `AssetLabels` 常量，也可以手动执行 `JunoFramework/资源/重新生成 Key 常量`。随包代码与框架约定的关键资源使用手写的 `FrameworkKeys`，不依赖生成常量。
- 配置或场景上存 key 的字段可以用 `[AddressableKey]` 标注，出包前检查会核对 key 是否存在；`Required = true` 的字段还会检查空值。

## 加载与释放

- `Services` 持有全局资源管理实例；业务代码优先通过 `AssetScope` 加载，作用域结束时统一释放名下句柄。场景入口与界面系统各自持有作用域，所以进入场景或打开窗口时加载、离开或关闭时释放，不需要手动计数。
- `AssetHandle<T>` 是加载句柄，`PrefabPool` 按预热与复用规则管理高频实例；对象池的取还与回调也有分配约束，见 [performance-and-memory.md](../decisions/performance-and-memory.md)。
- 需要热更代码加载的资源或脚本化对象，业务代码仍通过统一接口加载，不直接调用 Addressables 的底层加载方法；资源管理器会处理热更类型与普通类型之间的差异。

## 分发、下载与热更

每个产品在 `ProjectSettings/JunoFrameworkModules.json` 的 `products[]` 中显式声明 `distribution`（`Web`、`Mobile`、`Standalone`）与 `update`（`None`、`Resources`、`CodeAndResources`）：

- 网页式（`Web`）：启动层进包，常驻层与按需层远程，更新时下载变化的包。
- 移动式（`Mobile`）：启动层与常驻层进包，按需层远程；进包内容变化时打成远程补丁包。
- 单机式（`Standalone`）：启动层、常驻层、按需层都进包，内容变化时打成远程补丁包。

启动时三种方式都会检查远程目录，最多等待设置里的时限；超时或失败就用本机内容继续。补丁在登录前处理：读取补丁清单、暂存新目录、提示下载大小、只下载清单中的资源包、校验后激活；失败自动重试，仍失败时提供“重试”或“用旧版本继续”，没有可用旧版本时只提供重试。补丁按原分组命名，只包含内容变化的分组；场景或预制体内部硬引用的动画、角色、材质不能只靠补丁替换，需要重新组织资源或重打场景包，具体规则见决策文档。

## 内容签名与发布根

- 发布根位于 `ServerData/Release/<product>/<platform>/`，包含目录、远程资源包、版本要求文件、补丁清单、签名索引、分离的签名文件、指针文件与发布台账。
- 客户端内置公钥，先验证签名索引再解析目录与装载资源；索引绑定产品、平台、分发方式、安装基线、内容代际与序号，失败时拒绝并回退到已验证旧版本或安装包基线，不会静默接受无签名内容。
- 签名是发布步骤而不是 Unity 构建步骤：构建完成后由 `client/Tools/content_sign.py` 读取最终字节签名，改动任意字节都要重新签名。密钥生成、公钥登记与轮换步骤见 [release-signing.md](../release-signing.md)。
- 签名不提供加密或防反编译，不承诺阻止客户端被修改；它解决的是远程内容的来源与完整性校验。

## 扩展步骤

1. **新增资源**：把资源放入合适目录，在 Addressables 分组窗口拖进对应分组，修改 Address 为合法 key，等待常量生成；在场景或配置中引用，跑 `JunoFramework/检查/Key 和分组校验` 与 `JunoFramework/检查/重复打包`。不要使用 Resources 文件夹。
2. **新增分组**：从 `Remote` 模板新建并按规则命名（如 `Scene_<名字>`、`Shared_<领域>`），执行 `JunoFramework/远程内容/分组套用本地远程模板`；要常驻就写进模块配置的 `residentGroups`。
3. **新增场景资源**：把场景加入 Addressables 分组，key 用 `Scene/<名字>`，在场景与所需资源上打 `Preload_<名字>` 标签，放一个 `SceneEntry` 子类作为入口；具体步骤见 [manual.md](../manual.md) 第 4.4 节。
4. **发一次热更**：在编辑器确认平台与活动配置，执行 `JunoFramework/远程内容/热更构建（当前平台）`，上传时按“新的包、补丁清单、目录”的顺序发布；改动协议、随包代码或 Boot 场景时热更构建会中止并提示需要出新安装包。
5. **配置内容签名**：按 [release-signing.md](../release-signing.md) 生成密钥、登记公钥并执行签名与审计；未配置正式公钥时正式包会被构建检查拦下。

## 测试与验证

- 框架冒烟测试中的 Asset、Pool、Preload、RemoteContent、HotUpdateFlow、FullDownload 等组，分别覆盖作用域释放、对象池、预加载、目录检查与下载、补丁激活与回退；游戏测试覆盖热更代码加载与业务服务。
- 编辑器检查项包括 `JunoFramework/检查/Key 和分组校验`、`重复打包`、`资源完备矩阵`、`稳定资源路径清单`、`正式包内容检查（先整理图集）`；每项检查都配有正反例工具，位于 `JunoFramework/自检工具/`。
- 发布前用 `python -I Tools/content_sign.py audit --product <产品> --platform <平台> --mode release` 审计签名与发布根，用 `selftest` 跑签名工具自测。测试与工具说明见 [testing-and-dev-tools.md](testing-and-dev-tools.md)。

## 性能与限制

- 预加载会同时发出标签下的加载请求，没有单独的限流；下载阶段不能暂停，全量下载也不支持断点续传，中断时当前资源包需要重新下载。
- 远程资源包使用内容哈希命名以便长期缓存，目录与清单不应被 CDN 长期缓存；WebGL 使用浏览器缓存，发新安装包版本时浏览器缓存会整体清空，需要重新下载资源。
- 补丁只对按地址加载的整预制体安全；场景内部硬引用的动画、角色、材质需要另做资源组织或重新打包。WebGL 没有持久化的已验证缓存存储，多代密钥轮换在页面重载后只能恢复第一代。
- 真实 CDN、上传工具与生产环境的发布合并流程不在本仓库内；正式部署边界见 [server-production.md](../server-production.md) 与 [platforms.md](../platforms.md)。iOS 仅有存根、未验证。

## 设计要点

资源管理与热更的核心是把“内容从哪里来、什么时候加载、什么时候释放、出问题怎么退回”这四件事分开处理，又用同一套接口串起来。普通业务只面对加载句柄与作用域这两个概念：谁打开的场景或窗口，谁就持有对应的作用域；场景或窗口关闭时，作用域里的资源一起释放，不需要业务自己记住加载过多少份、有没有成对释放。资源分组、key 与标签则把打包和下载的粒度交给内容组织者决定：分组决定一起打包与一起卸载的范围，key 决定代码怎么找到资源，标签决定进入场景前要先准备好哪些远程内容。三者各自独立，所以挪动文件位置或调整分组时，业务代码不需要跟着改 key。

分发方式与更新策略放在产品配置里，而不是写在某一套平台代码里。同一套构建与运行逻辑按产品的声明决定哪些分组进安装包、哪些放远程、有没有补丁和代码热更。这样单机式、移动式与网页式可以共用一份项目设置，出包时只临时切换构建路径并在完成后还原。远程内容在正式发布时还要经过签名索引验证，验证失败的资源不会被解析、注册或装载；客户端宁可回退到已验证的旧版本或安装包自带内容，也不会接受来源不明或已经被改动的文件。需要特别注意的是，签名只解决来源与完整性问题，不加密内容、不做混淆；补丁也只适合按地址加载的整预制体，场景或预制体内部直接引用的动画、角色与材质，仍然需要重新组织资源或重打场景包。

## 相关文档

- [architecture.md](../architecture.md) 第 3 节：资源、分发与签名的整体位置。
- [decisions/asset-groups-distribution-hot-update.md](../decisions/asset-groups-distribution-hot-update.md)：分组、分发、补丁与签名的取舍与可复现步骤。
- [decisions/atlas-format.md](../decisions/atlas-format.md)：图集格式、自动整理与越界守卫。
- [resource-loading-handbook/index.html](../resource-loading-handbook/index.html)：结合 Addressables 的学习手册。
- [glossary.md](../glossary.md)：分组、标签、分发方式、热更构建、内容签名等术语。
