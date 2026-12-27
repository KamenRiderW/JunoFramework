# 亮点速览

这一页用一页篇幅汇总这套框架解决哪些常见问题、各模块有哪些值得先看的做法，以及每项做法对应哪份说明与决策记录。它不是操作步骤的替代品：第一次接触建议先看 [getting-started.md](getting-started.md) 把工程跑起来，再按 [manual.md](manual.md) 做日常操作；想理解整体结构看 [architecture.md](architecture.md)；每个系统怎么用看 [modules/](modules/)；为什么这样设计看 [decisions/](decisions/)；术语不熟时查 [glossary.md](glossary.md)。

## 这套框架想解决什么

做 Unity 项目时，很多工作不是玩法本身，而是反复出现的“地基”：启动顺序与更新检查怎么安排、资源怎么分组与释放、窗口怎么管理生命周期、表格与文字怎么在客户端和服务器之间保持一致、断线重连后请求怎么不重复扣钱、剪裁模块与切换平台怎么不靠人记、测试怎么走真实流程而不是只测孤立函数。这套框架把这些环节收进固定的入口与清晰的约定，并配上一套可本地联调的游戏服务器与可重复的编辑器检查。它同时自带一条可运行的公共示例流程（登录、主界面、成长、每日签到、打靶），既可以当完整起始工程直接使用，也可以逐块替换成自己的内容。

## 资源与更新

- **分组、key 与标签各管一件事**：分组决定一起打包、一起下载与一起卸载的范围；key 按资源类别命名，与文件和分组解耦；标签只用于进入场景前的预加载。新增资源后常量自动生成，检查会拦截重复打包、非法 key 与缺失条目。详见 [assets-and-hot-update.md](modules/assets-and-hot-update.md)。
- **图集格式按统一策略选择**：移动端使用 ASTC 六乘六，桌面与网页使用 DXT5 加 Crunch，图集里的碎图导入成不压缩以避免二次压缩；构建前按分组自动整理图集，并带有越界改写守卫与人工恢复入口。详见 [atlas-format.md](decisions/atlas-format.md)。
- **三种分发方式由产品配置决定**：网页式、移动式、单机式分别决定哪些内容进安装包、哪些放远程；同一份项目配置按产品临时切换构建路径，构建后还原。详见 [asset-groups-distribution-hot-update.md](decisions/asset-groups-distribution-hot-update.md)。
- **补丁只下载变化的分组**：补丁在登录前统一下载、校验并激活，失败回退到已验证旧版本或安装包基线；补丁粒度与场景硬引用的边界写清楚，不夸大能力。
- **正式发布带内容签名**：客户端先验证签名索引再装载远程内容，索引绑定产品、平台、安装基线、内容代际与序号，支持密钥轮换与降级拒绝。发布签名步骤见 [release-signing.md](release-signing.md)。
- **边学边练的资源手册**：仓库附带一份结合 Addressables 与框架约定的学习手册，六节短课加一节复习与速查表，适合边读边练，入口见 [resource-loading-handbook/index.html](resource-loading-handbook/index.html)。

## 启动与场景

- **固定启动顺序与明确的兜底**：全局入口、界面系统与资源管理先就绪，再检查更新、准备补丁与热更代码、创建业务服务，最后进入登录场景；目录检查超时或失败时使用本机内容继续，版本过旧时停在更新页，连不上服务器时在登录界面提示并允许重试。详见 [startup-and-scenes.md](modules/startup-and-scenes.md)。
- **加载界面常驻且可回退**：框架公共加载界面始终可用，也支持按即将进入的场景映射多套对等的加载界面窗口；加载失败时确定性回退公共界面，不会因为某个界面出问题卡死启动。
- **场景与窗口跟着作用域释放**：进入场景或打开窗口时加载的资源挂在对应作用域上，离开或关闭时统一释放，不需要业务手动记录引用次数。

## 界面与公共功能

- **窗口栈加系统栈**：业务窗口与框架全局界面分开，关闭就是出栈，重复打开回到原窗口，打开途中被关闭或切场景会自动作废；过渡挡板防止连续点击，确认框区分确定、取消与被关闭三种结果，全局提示最多同时显示三条。详见 [ui-system.md](modules/ui-system.md)。
- **状态与事件分工**：界面显示的当前值用可观察数据绑定，“发生了什么”用按类型区分的事件；服务把状态更新与结果事件放在同一时刻生效，回到登录界面后迟到的结果不会写坏新玩家数据。详见 [events-and-services.md](decisions/events-and-services.md)。
- **屏幕模式与界面相机**：横屏与竖屏各有设计区与适配规则，主相机上的画面适配组件保证设计视野完整显示；界面相机在横屏模式下单独绘制保持原分辨率，在竖屏模式下叠加并跟随三维一起降但有下限。详见 [input-and-rendering.md](decisions/input-and-rendering.md)。
- **输入只有一个入口**：只用新版输入系统，业务代码不直接读设备；返回键与暂停键分开，打字时只结束编辑；触屏摇杆固定位置，触屏控件按下后每帧自己读取手指，安卓返回键转发由编译开关控制且默认关闭。详见 [input-camera-rendering-quality.md](modules/input-camera-rendering-quality.md)。
- **数据驱动的画质档位**：档位由设置资源与渲染管线资源定义，所有平台默认高档，不靠硬件参数猜性能；三维渲染比例只降低三维主相机，环境光遮蔽因移动端代价较高默认关闭，渲染调试界面的快捷手势默认关闭。
- **音频规则由目录自动执行**：五秒以内的短音效加载时解压，长音效、环境声与音乐压缩着放内存；四类声音各有声音源池，全游戏只有一个听者；网页平台无需额外点击开始画面即可在解锁后出声。详见 [audio.md](modules/audio.md) 与 [audio-compression.md](decisions/audio-compression.md)。

## 表格、文字与多语言

- **一份表格两边用**：表格源文件在客户端维护，经固定版本的转换工具生成客户端读表代码与数据、服务器导出以及服务器存档消息；只给服务器使用的字段标分组，不进入客户端包。详见 [tables-text-and-localization.md](modules/tables-text-and-localization.md)。
- **需要两边一致的计算用整数**：小数用万分比或千分比，除法的舍入方向与溢出行为显式定义，共用规则与共用测试数据在客户端与服务器各跑一遍。详见 [protocol-tables-and-server.md](decisions/protocol-tables-and-server.md)。
- **文字与字体同一条管线**：文本表按模块分工作表、一种语言一列，启动阶段文字随包携带；切换语言立即刷新界面，出包前按语言预排文字并在截断或缺字时中止构建；字体由脚本从思源黑体生成固定字重的子集。
- **确认语言优先级**：首发支持简体中文与英文，第一次启动跟随系统语言，玩家选择会存档；新增语言需要补文本列、字形与配置，并可能需要新安装包。

## 网络、登录与服务器

- **客户端与服务器同仓库、同一份协议与规则**：协议、共用规则与表格只在客户端修改，同步到服务器的只读目录并带文件清单与来源记录，编译时核对，手改副本会编译失败。详见 [network-and-login.md](modules/network-and-login.md) 与 [server-implementation.md](modules/server-implementation.md)。
- **协议版本严格一致**：只加字段不改编号，删字段写保留声明；任何协议改动都要提升版本并与服务器一起发布，协议不走热更，握手不接受不同版本。
- **断线重连与请求去重**：按递增间隔重连并恢复会话，未收到结果的请求按原编号重发，服务器按编号去重并回放原回复，随后再推一次全量玩家数据；同一个会话纪元之前的结果在回到登录界面后作废。
- **服务器逻辑线程与两段式外部等待**：业务核心是纯 C#，全部业务在一个逻辑线程上顺序执行、不加锁；需要等渠道验证等外部结果的请求分两段处理，不阻塞逻辑线程，等待有超时且同一会话的后续请求排队。
- **玩家数据按模块存档**：框架字段一个玩家一行，各业务模块存档一个模块一行并使用独立命名空间的存档消息；解析失败的存档不会被默认值覆盖；业务时间按配置时区由服务器到点推送全量，客户端不按本地钟换天。
- **自带账号 SDK 服务**：运行在同一个进程里，发放长期令牌与一次性票据，数据库只存哈希，游戏登录验证一次票据即作废；换真实渠道只替换验证器。
- **服务器定位诚实**：`server/` 面向本机开发与测包，是参考实现；正式部署需要的加密、限流、备份与监控不在本仓库内，边界见 [server-production.md](server-production.md)。

## 模块化与构建

- **一份配置驱动构建计划**：项目用 `JunoFrameworkModules.json` 声明模块与产品，解析器合并框架默认目录并校验全部关系，产出确定性的构建计划；同一输入两次解析逐字节相同，出包、资源分组、热更顺序、分发、检查与测试范围都读这份计划。详见 [modularity-and-build.md](modules/modularity-and-build.md) 与 [modularity-and-deterministic-build.md](decisions/modularity-and-deterministic-build.md)。
- **配置错误失败即停**：解析失败返回带规则编号与修改建议的报告，构建、菜单与命令行直接停下；开发构建只允许开发产品列表里的产品；测试能力表由配置生成并核对是否过期。
- **产品与夹具分开说明**：仓库有四个出包产品、一个远程验证测试产品与八个模块化夹具产品；夹具只参与解析、探针与检查测试，不参与正式发布；内容预算配置只警告不阻断。
- **编译期分析器与工具链**：命名空间、异步安全、静态可变状态登记、分配敏感路径的装箱与闭包检查由分析器在编辑器与构建时执行；内置工具链包含表格与协议转换、网页本地服务器、性能日志、内容签名、字体生成、文本表编辑与分析器构建。

## 测试、性能与开发者工具

- **真实入口的冒烟测试**：从登录界面进入，真实切场景、点按钮、发请求、等回复，按检查点核对结果；每个套件登记预期通过与预期日志，条数多出、少掉或出现未登记日志都算问题。详见 [testing-and-dev-tools.md](modules/testing-and-dev-tools.md) 与 [testing-and-evidence.md](decisions/testing-and-evidence.md)。
- **检查与正反例成对**：每类规则检查都有坏输入负例与好输入正例，负例断言预期的规则说明；只读的正反例工具集中在 `JunoFramework/自检工具/`。
- **性能测量看目标与分布**：开发者面板提供实时性能显示与定期记录，性能巡检按清单自动走流程并检查泄漏与余量，单项对比采用短段交替并要求差值超过两倍标准误；`[AllocCritical]` 标注热路径并由分析器与冒烟测试共同守住分配。详见 [performance-and-memory.md](decisions/performance-and-memory.md)。
- **结果可复核**：验证输出保留运行时间、命令、退出码与关键数字，失败与最终通过记录都保留或注明；无法验证的平台与条件如实列出影响与复查触发条件。

## 作为新项目起点

- 公共示例层（登录、主界面、成长、每日签到、打靶与公共玩法窗口）可以整体保留、改造或逐块替换；替换场景时保留关键 key 与预加载标签，主界面入口改配置资源，服务按同一骨架登记。详见 [public-demo-layer.md](modules/public-demo-layer.md) 与 [recipes/replacing-demo.md](recipes/replacing-demo.md)。
- 新增功能沿已有样板走：协议与表格改源文件再转换，服务只负责收发与把结果翻译成事件，界面只订阅状态与事件，最后补冒烟测试与出包前检查。
- 平台与部署边界先看清楚：Windows、Android 与 WebGL 是主要验证平台，iOS 只有存根、未验证；协议转换工具只带 Windows 版；服务器是本地参考实现。详见 [platforms.md](platforms.md) 与 [server-production.md](server-production.md)。

## 决策记录索引

| 决策 | 主要内容 |
|---|---|
| [atlas-format.md](decisions/atlas-format.md) | 图集格式、碎图不压缩、自动整理与越界改写守卫 |
| [audio-compression.md](decisions/audio-compression.md) | 五秒分界、短音效解压与长音频压缩、采样率不改、声音源池与听者 |
| [asset-groups-distribution-hot-update.md](decisions/asset-groups-distribution-hot-update.md) | 分组与 key、三种分发方式、补丁粒度与限制、内容签名与回滚 |
| [events-and-services.md](decisions/events-and-services.md) | 类型化事件、可观察数据、状态与结果同一时刻生效、按能力发布服务 |
| [input-and-rendering.md](decisions/input-and-rendering.md) | 只用新输入系统、触屏控件、安卓返回键、画面适配、画质档位与渲染比例 |
| [performance-and-memory.md](decisions/performance-and-memory.md) | 性能巡检、交替对比、分配约束、满频主线程与预算推法 |
| [modularity-and-deterministic-build.md](decisions/modularity-and-deterministic-build.md) | 模块与产品配置、确定性构建计划、失败即停、检查矩阵与分析器 |
| [protocol-tables-and-server.md](decisions/protocol-tables-and-server.md) | 协议与表格单源、版本一致、逻辑线程、两段式外部等待、模块存档与业务时间 |
| [testing-and-evidence.md](decisions/testing-and-evidence.md) | 真实入口冒烟、预期日志登记、正反例、在可复核记录上的约定 |

想直接开始改项目，按这个顺序读最省时间：先看 [getting-started.md](getting-started.md) 跑通示例流程，再读 [manual.md](manual.md) 熟悉日常操作，接着按 [recipes/replacing-demo.md](recipes/replacing-demo.md) 替换示例内容；遇到设计疑问时回到对应的模块说明与决策记录。术语与缩写在 [glossary.md](glossary.md) 中统一解释。
