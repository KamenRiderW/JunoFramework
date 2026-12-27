# 模块化与构建

模块化与构建模块用一份项目配置声明“这个项目需要哪些能力、要做哪些产品”，再由解析器算出一份确定性的构建计划，出包、资源分组、热更顺序、分发方式、检查与测试范围都读这份计划。这样剪裁能力、切换平台、调整分发方式时主要改配置，不需要逐个地方维护写死的名单。整体位置见 [architecture.md](../architecture.md) 第 9 节，取舍见 [modularity-and-deterministic-build.md](../decisions/modularity-and-deterministic-build.md)，分发与热更见 [asset-groups-distribution-hot-update.md](../decisions/asset-groups-distribution-hot-update.md)。

## 职责

- 维护框架默认模块目录与项目配置的合并规则，解析模块、产品、热更顺序、能力与代码规矩。
- 校验配置的合法性、依赖关系、平台与后端组合、更新组合与原生插件，出错时停下并给出规则编号与修改建议。
- 生成确定性的构建计划，让构建、资源、热更、检查与测试都使用同一份计划快照。
- 提供产品构建入口、构建前检查、包内容审计与内置分析器构建工具。
- 说明配置夹具、测试范围与内容预算等辅助配置的用途，避免把测试夹具误当成发布产品。

## 程序集与代码位置

以下路径均相对 `client/Assets/Scripts/`：

| 路径 | 主要内容 |
|---|---|
| `Editor/Modules/` | `JunoFrameworkModuleCatalog`、`ModuleResolver`、`ModuleDefinition`、`BuildPlan`、`ResolutionReport`、`JunoFrameworkModulesConfig`、`ProductBuildCli` |
| `Editor/Build/` | `ProductBuildRunner`、`PlayerBuild`、`AddressablesBuild`、`CodeBuild`、`BuildArtifactAudit`、`BuildCheckDefinitions`、`BuildCheckRunner`、`BuildCheckTable`、`ContentBudgetConfig`、`ContentDistribution`、`ContentPatch`、`BuildPlanScope` |
| `Editor/Groups/` | `AssetConventions`：读取当前构建计划中的分组与约定 |
| `Editor/Rules/` | `CodeRules` 等代码规矩检查 |
| `Assets/Scripts/Analyzers/` | 编译期分析器程序集与元数据文件 |
| `Tools/Roslyn/` | 分析器源码工程、构建与核对脚本、静态状态登记与生成代码登记 |
| `ProjectSettings/` | `JunoFrameworkModules.json` 与 `JunoFrameworkContentBudget.json` 等项目配置 |

框架默认模块目录写在 `JunoFrameworkModuleCatalog`，不进入项目配置：核心模块 `core` 提供基础程序集、常驻分组与热更入口；`protocol` 与 `tables` 分别提供协议与读表能力并依赖核心；`dev` 提供开发者面板；`tests-framework` 只用于测试。项目配置 `client/ProjectSettings/JunoFrameworkModules.json` 的 `schemaVersion` 当前为 2，使用 `modules`、`products`、`developmentProducts`、`hotOrder`、`codeRules` 五个顶层字段声明项目自己的模块、产品、允许开发构建的产品、热更加载顺序与代码规矩常量。旧版本的 `schemaVersion` 或顶层默认产品字段会被解析器拒绝，按迁移说明改到第二版即可。

## 模块与产品

- `modules` 数组里的每个模块可以声明随包程序集、热更程序集、常驻与按需分组、测试程序集、依赖、冲突、平台限制、能提供的能力、原生插件与能力探针入口等。能力不是自动汇总的：产品需要在 `products[].capabilities` 里明确写出自己需要哪些能力，测试会按能力决定跳过哪些套件；提供能力与测试套件的对应表由同一份配置生成到测试目录，不再各处手写。
- `products` 数组里的每个产品必须显式写出平台、脚本后端、分发方式与更新方式：分发方式取 `Web`、`Mobile`、`Standalone`，更新方式取 `None`、`Resources`、`CodeAndResources`，缺字段直接报规则错误，没有默认回退。不支持组合会被拒绝，例如网页平台使用单线程脚本后端，或要求代码热更却选择不支持解释执行的组合。
- 本仓库配置包含四个出包产品：`offline-windows`、`online-windows`、`online-android`、`online-webgl`；一个用于远程内容验证的测试产品 `test-windows-web`；以及八个模块化与能力开关的夹具产品：`l2-appupdate-off`、`l2-appupdate-on`、`l2-appupdate-webgl-off`、`l2-appupdate-webgl-on`、`l2-login-only`、`l2-net-only`、`l2-ads-off`、`l2-ads-on`。`developmentProducts` 列出允许开发构建的产品，本仓库是四个出包产品；不在列表里的产品请求开发构建会被作用域检查拒绝。八个夹具产品只用于模块解析、裁剪与探针测试，不在开发产品列表里，也不参与正式产品发布。
- `l3Strip` 是模块上的布尔标记，本仓库标在场景模块与测试模块上；启用剥离过滤时，这些模块及其分组、能力会从计划里去掉并记录一条规则警告，普通产品不过滤。
- `testProfile` 决定产品的测试范围：`FrameworkOnly` 只跑框架测试，`Full` 同时跑框架与公共示例层测试；`expectedSkip` 按测试套件标签前缀列出这个产品预期跳过的测试项，测试汇总会与产品能力缺口造成的实际跳过集合核对，跳过属于预期结果，不算失败；默认需要显式开启才运行的组（如拨动整台开发服务器时间的每日签到组）单独记为跳过，不参与 `expectedSkip` 核对。
- `hotOrder` 显式列出热更程序集的加载顺序，被引用的程序集要排在引用者前面，只给开发包使用的项单独标注；`codeRules` 放项目自己的代码规矩常量，例如不引用协议的程序集、游戏层目录与按游戏层规矩检查的测试程序集。

## 解析、构建计划与检查

- `ModuleResolver` 合并框架默认目录与项目配置，检查缺字段、未知字段、重复模块、缺失依赖、依赖环、冲突、平台不符、更新组合不支持与原生插件问题；失败时返回带规则编号与修改建议的报告，构建、菜单与命令行直接停下。常见规则编号以 `MOD-` 开头，例如 `MOD-SCHEMA`、`MOD-UNKNOWN`、`MOD-DUPLICATE`、`MOD-MISSING-DEP`、`MOD-CYCLE`、`MOD-PLATFORM`、`MOD-UPDATE`、`MOD-BACKEND`、`MOD-PRODUCT-MISSING`；开发构建限制使用 `BUILD-DEV-FULL-ONLY`。
- 解析成功得到的 `BuildPlan` 是确定性结果：集合按规范顺序排序，热更顺序保持显式顺序，同一份源码状态与同一份配置两次输出逐字节相同。构建过程中只有一份当前计划快照，产品构建、播放器构建、热更代码、资源分发、代码规矩与测试范围都从这份快照读取，不各自重复解析配置。
- 产品构建入口是 `ProductBuildRunner` 与命令行 `ProductBuildCli`。命令行提供解析、构建与补丁三个子命令，需要指定产品编号、目标平台与输出文件；成功后退出码为零，失败不留下有效计划。Unity 的出包菜单各自绑定产品编号，同一平台的其它产品使用命令行构建。
- 构建前检查由检查定义表统一登记，包含签名配置、版本要求、资源 key、分组与图集、缺字、分发方式等；改动检查项时要同时更新冻结的检查矩阵与对应测试，保证表格与实现一致。构建完成后由包内容审计组件核对产物与能力裁剪结果，确认不该进包的内容没有进入安装包。产物在 `Builds/<平台>/` 下，远程内容与发布根在 `ServerData/` 下，发布根结构见发布签名文档。
- 内置工具链里的 Roslyn 分析器源码在 `Tools/Roslyn/`，编译出的规则程序集放在分析器目录并随仓库提交，只在编辑器与构建时工作、不进安装包。规则包括命名空间约定、异步安全、静态可变状态登记、分配敏感路径中的装箱与闭包检查等。修改分析器源码后在 `client/` 下运行 `python -I Tools/Roslyn/build.py build` 重建并更新元数据，再运行 `python -I Tools/Roslyn/build.py check` 核对源码、程序集、元数据与哈希一致；新增静态状态类型登记进静态状态登记表，生成在标准生成目录之外的文件登记进生成代码登记表。

## 内容预算与配置夹具

- `JunoFrameworkContentBudget.json` 是内容预算配置：`schemaVersion` 当前为 1，`warnBytes` 为阈值字节数（默认 83886080，即 80 MB），`groupPrefixes` 为受监视的组名前缀（本仓库为空，即不监视任何组），`exemptGroupPrefixes` 与 `exemptGroups` 是豁免名单（本仓库为 `Scene_` 前缀与 `Shared_Shaders` 组）。补丁组由代码固定排除，不参与预算警告。配置缺失或格式错误时按默认阈值与“不监视任何组”继续，并打一条降级警告，不会阻断构建；超阈值只警告，不阻断构建。
- 八个 `l2-*` 夹具产品成对出现，用来验证应用更新、登录、网络与广告的启用与裁剪行为；它们只给模块解析与检查测试使用，不参与正式产品发布。`developmentProducts`、`testProfile` 与 `expectedSkip` 也一样是产品与测试范围配置，不需要为了让正式产品更“干净”而删除。

## 扩展步骤

1. **加一个模块**：在 `JunoFrameworkModules.json` 的 `modules` 里增加一项，填写编号、程序集，按需要填写热更程序集、分组、测试程序集、提供能力、依赖与平台；有热更程序集的，在 `hotOrder` 按依赖顺序加一行并在模块的热更程序集列表里写同一个名字；把模块编号加入要用它的产品；如果填写了提供能力，重新生成测试能力表；跑模块解析、构建接入、边界消费者与测试能力映射等检查。
2. **改一个产品**：只改配置里的产品字段；改平台、后端、分发方式或更新方式后，对照支持组合表核对；同一平台有多个产品时，菜单只出它自己绑定的那个，其它产品用命令行指定产品编号构建。
3. **加一个热更程序集**：在 `hotOrder` 加一行并保证被引用者在前，程序集定义的文件名与程序集名一致并关闭自动引用，只在开发包使用的标为开发专用；随包程序集不能引用热更程序集。
4. **改热更顺序**：只调整 `hotOrder`，保持被引用者在前；不要用删减成员的方式绕过顺序检查。
5. **改代码规矩或分析器**：优先把项目常量放进配置的代码规矩字段；需要新增编译期规则时改分析器源码、登记例外、重建并核对，最后跑代码规矩与出包前检查。

## 测试与验证

- 编辑器检查与正反例工具覆盖模块解析、检查矩阵、构建接入、构建恢复、构建事务、分发组合与内容预算；其中 `ModuleResolverCheckTest` 包含缺字段、未知引用、重复、环、平台不符与更新组合错误等负例，用来证明解析器失败时会停下并给出规则编号。
- 冒烟测试按产品的测试范围与能力执行；构建产物用包内容审计核对，产品构建入口可以用命令行重复解析两次比较计划输出是否逐字节一致。
- 出包前至少通过正式包内容检查与对应产品的冒烟测试；改协议、表格或共用代码后还要同步服务器并运行服务器单元测试。具体操作见 [manual.md](../manual.md) 第 6 节与 [testing-and-dev-tools.md](testing-and-dev-tools.md)。

## 性能与限制

- 模块化配置证明的是“配置到构建计划到构建、测试与边界”的一致性，并不代替对最终安装包内容的运行时验证；原生插件目前只记录与核对，不做按产品的原生裁剪；模块的测试专用与可选语义只有有限支持。
- 一次剥离过滤只在解析时发生，不重新构建全部剥离组合；编辑器合成本不是产品，也不产出安装包。产品配置里的预期通过数与额外日志数只是记录，当前实际计数基线由测试清单与核对工具维护。
- 本仓库没有持续集成配置；命令行构建与检查需要本机安装对应 Unity 版本、.NET SDK 与必要组件，首次环境准备见 [getting-started.md](../getting-started.md) 与 [platforms.md](../platforms.md)。iOS 产品目前不在本仓库的产品矩阵内，只有存根、未验证。
