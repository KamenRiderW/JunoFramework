# 界面系统

界面系统负责窗口的打开与关闭、层级与遮挡、返回键与暂停键的处理、确认框与提示，以及屏幕适配、控件、字体和图集这些界面相关能力。它的目标是让界面代码只关心显示什么与把用户操作翻译成服务请求，不自己管理生命周期，也不直接触碰协议类型。界面图的图集格式与整理策略见 [atlas-format.md](../decisions/atlas-format.md)，公共示例层的窗口见 [public-demo-layer.md](public-demo-layer.md)，整体架构见 [architecture.md](../architecture.md)。

## 职责

- 提供统一的窗口管理入口：界面窗口栈、系统栈、层级顺序、打开与关闭、重复打开回到原窗口、打开途中的取消与过渡挡板。
- 管理界面生命周期：打开、关闭、重新打开时绑定与解绑事件、可观察数据、逻辑类与资源作用域。
- 统一处理返回键与暂停键的路由，以及确认框、提示、全局通知与断线等系统界面。
- 提供屏幕模式、安全区、画面区域与界面相机的适配规则，并在出包前检查界面资源、文字排版与适配设置。
- 提供常用界面控件与字体支持，让文字、按钮音效、滚动复用列表与本地化文字在多个窗口间保持一致。

## 程序集与代码位置

以下路径均相对 `client/Assets/Scripts/`：

| 路径 | 主要内容 |
|---|---|
| `Game/UI/` | `UiManager`、`UiStack`、`UiPanel`、`UiConfirmResult`、`ConfirmPopup`、`Toast`、`UiTransitionBlocker`、`UiRaycastBlocker`、`UiCanvasBinder`、`PersistentEventSystem`、`UiFonts`、`CommonTexts` |
| `Game/UI/Controls/` | `SafeAreaFitter`、`UiButtonLook`、`UiButtonSound`、`UiLocalizedText`、`UiModeLayout`、`UiRecycleList`、`UiRecycleListClip`、`UiScreenFit`、`UiTextOverflowCheck`、`UiTextStyle`、`UiTextStyleSheet` |
| `Game/Screen/` | `GameScreen`、`CameraFit`、`ScreenFrame`、`GameScreenRunner` |
| `Game/Loading/` | `LoadingScreen`、`LoadingView`、`LoadingInterfaceHost`、`LoadingInterfaceWindow` 等加载界面相关部分 |
| `Editor/DesignTime/` | `UiAtlasOrganizer`、`UiAtlasOrganizeGuard`、`UiFontTools`、`UiLayoutSpec`、`UiLayoutPreview`、`UiPrefabBuilder`、`UiMockupCompare` |
| `Editor/Rules/` | `UiAssetRules`、`UiLayoutRules`、`UiTextRules` |
| `Editor/CheckTests/` | `UiAssetRulesCheckTest`、`UiLayoutRulesCheckTest`、`UiTextRulesCheckTest` 等检查的正反例 |

## 窗口与生命周期

`UiManager` 是界面系统的统一入口，由 `Services.Ui` 持有。它维护两个栈：界面窗口栈与系统栈。界面窗口栈给业务窗口使用，显示顺序就是栈里的顺序；系统栈只给框架的全局界面使用，例如断线遮罩与加载相关窗口，业务代码不直接往里放窗口。窗口打开时进入栈顶，关闭就是出栈；如果关闭的窗口上面还有其他窗口，会先把上面的窗口依次关闭。同一个界面再次打开时不会重复创建，而是回到已经在栈里的那个窗口，并触发重新打开回调。

- `UiPanel` 是窗口基类，声明窗口的层级、是否阻塞玩法输入、是否处理返回键、是否处理暂停键、是否需要光标、是否允许多个实例等属性。打开参数可以使用带类型的 `UiPanel<TArgs>`，参数类型不匹配或窗口已关闭时，按明确的失败结果处理而不是让调用方拿到半开的窗口。
- 打开和关闭都会取消窗口的生命周期绑定：窗口关闭的那一刻，绑定在窗口生命周期上的事件订阅、可观察数据绑定、逻辑类与资源作用域都会一起取消或释放。界面打开途中如果下面的窗口被关闭或场景切换，本次打开会作废，不会留下孤立窗口。
- `UiTransitionBlocker` 是防连点用的过渡挡板：从调用打开的那一刻立起，挡到新窗口打开完成后的下一帧；它位于窗口栈之上、系统栈之下。超过设置时间仍未完成时显示转圈，并可通过返回键取消本次打开。按钮本身不额外加冷却。
- `ConfirmPopup` 是标准确认框，结果分为确定、取消、被关闭三种；`Toast` 是短暂提示；`NoticeCenter` 是全局通知入口，界面不直接调用提示接口，通知层位于加载界面之上，多条提示会叠放，最多同时显示三条，相同文字只保留一条并放在最新位置。
- 返回键与暂停键由 `UiManager` 统一分发：先交给最上面的窗口或系统界面处理，没有界面处理时再交给当前场景入口。打开阻塞玩法的窗口、暂停或加载时，玩法输入会被挡住；界面上的键盘与手柄导航只在玩法输入被挡住时接收，玩法运行时不接收，避免手指或鼠标点过的界面按钮保持选中而被手柄再次触发。
- 每次打开窗口都会记录五个阶段的耗时与结果类型，超过阈值的慢打开会写入日志，便于排查窗口过慢的问题。

## 屏幕模式与适配

- 屏幕模式由 `SystemSettings` 配置，一个项目选横屏或竖屏：横屏设计区为 1280×720，竖屏设计区为 720×1280。横屏时所有设备锁横屏并铺满，设计区完整显示在安全区里，多出来的区域露出背景，不加黑边；竖屏时手机锁竖屏并铺满，平板等非手机设备在中间显示竖条、两边用可替换的填充图，网页在竖屏模式下也按竖条处理。
- `GameScreen` 负责屏幕模式、画面区域、安全区与旋转提示；`CameraFit` 挂在主相机上，按画面区域修正相机视野，保证设计视野总是完整显示；`ScreenFrame` 画出竖条两侧的填充。别的代码不要直接改主相机的视口或视野。
- 界面相机按屏幕模式选择结构：横屏模式优先使用单独的基础相机直接画到屏幕，界面保持原分辨率，三维画面按画质档位降渲染比例；竖屏模式使用叠加相机，界面跟着三维画面一起降，但不低于设置里的下限。平台不支持单独绘制或画面带填充时，运行时会自动退回叠加结构。
- 界面适配检查会核对场景主相机、画布、安全区与界面元素；适配设置可以由菜单 `JunoFramework/资源/整理屏幕适配设置` 补齐，检查入口是 `JunoFramework/检查/界面适配规矩`。界面适配截图可以从编辑器菜单生成，截图留在本机输出目录，不提交到版本库。

## 控件、文字与字体

- `UiRecycleList` 是滚动复用列表，支持竖向、横向列表与网格，项数少时不循环，循环与翻页吸附是独立可选项；`UiRecycleListClip` 负责视口裁剪，静止时按固定间隔做安全网检查。等高格子以外的变高列表不在这个控件的能力内。
- `UiTextStyle` 与 `UiTextStyleSheet` 统一文字样式，界面文字使用文字控件显示，不把字画进图片里；`UiLocalizedText` 把本地化文字绑定到界面，`GameText` 与 `TextKey` 的机制见 [tables-text-and-localization.md](tables-text-and-localization.md)。
- `UiButtonSound` 给按钮挂统一音效，并且有“不出声”选项；`UiButtonLook` 只挂在需要亮灰状态的按钮上。`UiTextOverflowCheck` 在运行时检查文字是否溢出，出包前检查会按每种语言预排文字，放不下或会被截断时中止构建；文字超过表里写的最大长度只提醒，不中止。
- 字体由 `Tools/make_font.py` 从随仓库的思源黑体生成三份固定字重的子集：随包启动字体、主字体与中文补充字体。启动阶段的文字使用启动字体随包携带，保证加载界面也能显示中文；中文补充字体在登录界面出来后在后台下载，进入主场景前如果没有下完会在加载界面等待。新增文字后要重新收集界面用到的字并生成字体，缺字会在出包前检查时中止构建。

## 图集与界面资源

界面图放在 `Assets/Textures/UI/` 下的对应子目录。构建前 `UiAtlasOrganizer` 会按 Addressables 分组自动整理图集清单：两个以上分组用到的图进入公共图集，只有一个分组用到的图进入该分组图集；没有图的分组图集会被删除，公共图集保留；图集设置、碎图不压缩与各平台格式也会一并校正。整理过程带有越界改写守卫：整理时如果发现整理计划之外的文件被改写，只报告并留下材料，不当场修改；确认其他任务结束后，可以通过 `JunoFramework/资源/恢复图集整理越界改动` 手动恢复。图集格式的选择依据与限制见 [atlas-format.md](../decisions/atlas-format.md)，日常操作见 [manual.md](../manual.md) 第 4.2 节。

## 界面制作工具与边界

编辑器里的 `UiPrefabBuilder`（按布局描述生成预制体）、`UiMockupCompare`（与示例图对比）与 `UiLayoutPreview`（离线排布）是仓库内部回归用的工具，没有菜单入口，也不公开支持。公开项目制作界面时按 Unity 的常规方式创建和编辑 Prefab，不依赖这三件工具，也不需要为它们准备额外的布局描述或示例图目录。本仓库的手册与配方只描述通用做法：窗口类继承 `UiPanel`，界面图片按目录与格式规则导入，文字使用文字控件与样式表，适配用界面适配检查核对。

## 扩展步骤

1. **新增一个窗口**：准备界面预制体并放进 Addressables 的界面分组，key 用 `UI/<名字>` 或 `UI/<模块>/<名字>`；写一个继承 `UiPanel` 的窗口类，按需要声明阻塞输入、返回键、暂停键、光标与多实例属性；逻辑尽量放进独立的逻辑类，便于用假界面测试；打开时用带类型的参数传入数据，关闭时生命周期自动取消绑定与释放。
2. **新增一个控件或样式**：通用控件放 `Game/UI/Controls/`，随包发布；只有个别窗口用的辅助组件放在窗口自己的目录。新增文字样式时改样式表资源，不要在预制体里单独写颜色或材质。
3. **新增界面图**：把图放进 `Assets/Textures/UI/` 对应目录，导入为 Sprite 并按需要设置九宫格边框；图集由构建前整理自动处理。新增图片后跑 `JunoFramework/检查/界面资源规矩`，必要时先执行 `JunoFramework/资源/预览图集整理` 或 `整理图集清单`。
4. **切换屏幕模式或改适配**：在 `SystemSettings` 里选择屏幕模式，使用 `JunoFramework/出包/屏幕方向套用到 Player Settings` 与 `JunoFramework/资源/整理屏幕适配设置`，然后跑 `JunoFramework/检查/界面适配规矩`。
5. **加文字或语言**：按 [tables-text-and-localization.md](tables-text-and-localization.md) 改文本表、收集字形并生成字体，再跑 `JunoFramework/检查/界面文字规矩`。

## 测试与验证

- 冒烟测试中的 Ui、RecycleList、UiWindowContract、GameplayUiWindow、Input 与 Text 等组覆盖窗口栈、确认框与提示、滚动列表、窗口暂停键与光标契约、公共示例窗口、键盘手柄导航和文字溢出；在编辑器里从开发者面板运行，或用开发包启动参数运行。
- 编辑器检查项包括 `JunoFramework/检查/界面资源规矩`、`界面文字规矩`、`界面适配规矩`、`界面适配截图` 与 `正式包内容检查（先整理图集）`；对应的正反例工具在 `JunoFramework/自检工具/` 下，改动规则文件或预制体后要跑一遍。
- 界面图集、文字排版与适配的边界在 [platforms.md](../platforms.md) 与 [manual.md](../manual.md) 中说明；新增窗口的完整流程见手册第 5 节。

## 性能与限制

- 界面系统不提供完整的 MVC 框架，也不做窗口缓存、弹窗排队、被盖住时隐藏下层窗口、界面内粒子跟随、每窗口独立焦点等高级能力；复杂界面用被动界面加逻辑类的方式组织。
- 界面不做实时后处理；弹窗背景模糊目前只验证了截图模糊的做法，尚未作为正式功能开放。滚动复用列表只支持等高的格子；循环滚动时滚动条需要在设计阶段避开，控件运行时只提醒、不替业务隐藏。
- 自动测试与出包前检查只能覆盖确定的问题，例如文字被截断、缺字与适配设置错误；界面看起来是否清楚、操作是否顺手仍需要人工试玩确认。
- WebGL 上浏览器内存有限，界面图片与字体应控制体积并及时释放不用的窗口资源；iOS 未验证，详见 [platforms.md](../platforms.md)。
