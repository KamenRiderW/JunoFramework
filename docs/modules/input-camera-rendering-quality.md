# 输入、相机、渲染与画质

这个模块把玩法输入、触屏控件、相机、渲染分辨率与画质分档收在统一入口后面。它的原则是业务代码不直接读取输入设备、不直接修改相机参数、也不直接切换画质等级：输入都经过 `GameInput`，镜头都经过虚拟相机与 `CameraFit`，画质都经过 `GameQuality`。这样窗口、暂停、切后台与不同屏幕形状下的行为可以保持一致。取舍见 [input-and-rendering.md](../decisions/input-and-rendering.md)，性能测量方法见 [performance-and-memory.md](../decisions/performance-and-memory.md)，架构概览见 [architecture.md](../architecture.md) 第 5 节。

## 职责

- 提供跨平台统一的输入入口：玩法动作、框架用的返回键与暂停键、指针、触屏控件、镜头输入与挡住玩法输入的机制。
- 用虚拟相机与 `CameraFit` 完成镜头切换、视角适配、不穿墙与画面区域修正。
- 用数据驱动的画质档位管理渲染管线资源、阴影、后处理开关、三维渲染比例与界面相机的结构。
- 提供输入规矩、画质规矩与场景相机检查等出包前检查，避免绕过入口的写法破坏一致性。
- 管理渲染调试界面的开关与调试手势，避免在正常游玩时误触发。

## 程序集与代码位置

以下路径均相对 `client/Assets/Scripts/`：

| 路径 | 主要内容 |
|---|---|
| `Game/Input/` | `GameInput`、`GameInputConfig`、`GameInputActions`、`GameInputRunner`、`GameInputAxisController`、`SingleTouchFilter`、`HeldPointer` |
| `Game/Input/` 触屏控件 | `TouchControlsPanel`、`TouchControlsDevice`、`TouchStick`、`TouchButton`、`TouchLookArea` |
| `Game/Camera/` | `ICameraRig`、`ThirdPersonCameraRig` |
| `Game/Screen/` | `GameScreen`、`CameraFit`、`ScreenFrame` |
| `Game/Quality/` | `GameQuality`、`GameQualitySettings`、`GameQualityRunner`、`RenderingDebugger` |
| `Game/Native/` | `NativeBridge`、`NativeBackKey`、`NativeSdk`、`AndroidNativeSdk`、`IosNativeSdk`、`NullNativeSdk` |
| `Assets/Data/Input/` | 输入配置与输入动作资源 |
| `Assets/Data/System/` | `SystemSettings` 与 `GameQuality` 设置资源 |
| `Assets/Scripts/Editor/Rules/` | `InputRules`、`QualityRules`；场景相机检查在 `Editor/Build/` 的构建检查定义与 `Editor/CheckTests/SceneCameraCheckTest` |
| `Assets/Prefabs/UI/TouchControls.prefab` | 触屏控件预制体 |

## 输入

- 只使用新版 Input System，旧输入接口一调用就会抛异常。业务代码、测试与开发者功能都不直接读取设备，而是通过 `GameInput` 读取输入动作。这样在安卓上不会因为存在多个键盘设备而读错按键，手机同一帧内按下又松开也能被识别，而且所有读取都会遵守“挡住玩法输入”的规则。直接读设备的写法由代码规矩拦住。
- 输入配置资源 `GameInputConfig` 放在 `Common` 分组，可以热更，在第一次进场景前由场景流程加载并常驻；它引用输入动作资源，里面是玩法动作组与键鼠、手柄、触屏的绑定。框架预先放好的动作有移动、转镜头、跳跃、攻击、交互与暂停，其他动作按名字读取；输入动作的名字写成常量并放进标了 `[InputActionNames]` 的静态类，出包前检查会核对它们都存在于动作资源里。
- `GameInput.Block` 用来挡住玩法输入，必须绑定生命周期，结束时自动撤销；加载界面、阻挡玩法的窗口、玩法暂停与结算、切到后台、开发者面板盖住画面时都会自动申请挡住。正在输入框里打字时更严格：暂停键、返回键与开发者按键都不响应，Esc 只结束编辑。挡住时玩法动作归零，放开后按键需要重新按下才算一次按下。
- 返回键与暂停键分开：Editor、Windows 与 WebGL 上 Esc 是返回键；Android 包上默认不转发返回键，防止误触退出或触发 SDK 的返回，需要时在 Player Settings 中启用编译符号 `JUNOFRAMEWORK_ANDROID_BACK_KEY` 编入原生转发层；Android 包上 Esc 无论开关都不算返回键。暂停键是玩法动作，不受挡住影响，再由界面系统或场景入口处理。
- 触屏控件预制体放在操作层，由需要它的玩法场景在场景入口打开。摇杆是固定位置，只有从摇杆范围开始的触摸控制它；铺满屏幕的转镜头区域负责其余触摸，按钮与摇杆优先；支持单指触控模式，第一根手指按着时后来按下的手指整段丢弃。触屏控件按下后会每帧自己读取对应的手指，避免界面输入模块在鼠标或笔有输入时丢掉触摸而导致摇杆卡住。镜头输入由 `GameInputAxisController` 从 `GameInput.Look` 读取，不使用 Cinemachine 自带的输入轴控制器。

## 相机与画面区域

- 相机使用 Cinemachine 3 的虚拟相机体系：虚拟相机负责位置、朝向与设计宽高比下的视野，`CinemachineBrain` 负责选择与过渡，主相机上的 `CameraFit` 在每帧最后按实际画面区域修正视野，保证设计视野总是完整显示。玩法只摆放虚拟相机，不直接修改主相机的视口或视野；镜头输入通过 `GameInputAxisController` 读取，挡住玩法输入时镜头随之停止。
- 不穿墙由虚拟相机上的遮挡组件处理，查询哪些层、忽略什么标签设在虚拟相机上，不设成全局。多个虚拟相机之间用启用状态或优先级切换，过渡由相机的混合设置决定。
- 屏幕模式、画面区域与安全区由 `GameScreen` 与 `ScreenFrame` 管理，换屏幕模式或修改适配后要跑界面适配相关检查，具体操作见 [manual.md](../manual.md) 第 4.5 节与 [ui-system.md](ui-system.md)。

## 画质与渲染

- 画质分档只通过 `GameQuality`：档位由 Quality 设置里的等级与一份设置资源配置而成，名字、顺序与 Quality 设置一致，每个档位有三维渲染比例、像素上限、阴影、后处理、LOD、贴图精度等设置。默认档在所有平台都是高档，不按内存、核心数或显存猜测设备性能；需要更高画质的项目可以另加最高档，默认档不变。
- 三维渲染比例只作用在三维主相机上：每台相机开始绘制前按档位比例、像素上限、保底比例与界面是否跟随一起降算出实际比例，绘制后还原资源里的值，所以资源文件里始终是一。比例不低于设置的保底值；界面跟着三维一起降时不低于叠加时的下限；结果与一相差不到零点零五时直接取一。界面相机与加载相机保持原分辨率，除非处于竖屏叠加结构而跟随三维一起降。
- 中档与高档的渲染器都保留环境光遮蔽效果，但目前默认关闭，因为在中端安卓真机上实测其每帧占用明显偏高，等正式美术内容稳定后再按场景重新评估。额外光源的 Cookie 图格式使用支持度更好的格式，避免在部分移动图形接口上退回普通格式并产生警告。
- URP 自带的渲染调试界面有三个快捷手势，默认会盖住触屏摇杆或被输入法误触，因此框架默认关闭它们，改由开发者面板里的按钮打开；切场景、打开开发者面板或关闭调试界面时会恢复默认关闭。绕过 `GameQuality` 修改渲染管线、渲染比例或调试开关的代码由代码规矩拦住。
- 画质检查入口是 `JunoFramework/检查/画质规矩`，输入检查入口是 `JunoFramework/检查/输入规矩`，场景相机会在出包前检查里核对是否挂了 `CameraFit`。

## 扩展步骤

1. **新增玩法动作**：打开 `Assets/Data/Input/GameplayActions.inputactions` 在玩法动作组里加动作并配置绑定；把动作名写成标了 `[InputActionNames]` 的常量；玩法里通过 `GameInput` 读取；需要挡住时也能用的动作加进输入配置的不受挡列表；最后跑输入规矩。动作资源在 `Common` 分组，只改绑定与灵敏度可以热更。
2. **新增触屏按钮**：在触屏控件预制体里复制一个按钮并摆好位置，把控制路径改成未使用的触屏按钮编号，在动作资源里给对应动作加绑定；按钮放在安全区下并由界面适配检查核对。
3. **新玩法场景使用触屏控件**：在场景入口重写开启触屏控件的属性，进入场景时由界面系统打开操作层控件，离开时自动关闭。
4. **新增画质档位**：在 Quality 设置里加一个等级并准备对应的 URP 资源与渲染器，界面渲染器放在与其他档相同的位置；在 `GameQuality` 设置资源里增加一项并填写渲染比例与像素上限；跑画质规矩后在开发者面板里切换验证，不需要改代码。
5. **新增相机**：主相机挂 `CameraFit`，要使用虚拟相机时加 `CinemachineBrain`；摆放虚拟相机时按设计宽高比填视野，转镜头加 `GameInputAxisController`，防穿墙加遮挡组件；不要使用 Cinemachine 自带的输入轴控制器。

## 测试与验证

- 冒烟测试中的 Input、Camera、Quality、Audio3D 等组会进入灰盒试验场景 `Test/Sandbox`，覆盖配置与动作读取、挡住与放开、触屏控件、单指触控、返回键、镜头修正、画质档位、渲染比例与界面相机结构；设备上的手动试玩与各项检查说明见 [manual.md](../manual.md) 第 2 节。
- 编辑器检查项包括 `JunoFramework/检查/输入规矩`、`画质规矩`、`界面适配规矩` 与出包前检查；正反例工具在 `JunoFramework/自检工具/` 下。改了输入动作、预制体、画质资源或渲染器后要重跑对应检查与冒烟测试。
- 性能测量、帧率与垂直同步设置见 [performance-and-memory.md](../decisions/performance-and-memory.md) 与 `GameTime` 的说明。

## 性能与限制

- 只支持新版 Input System，依赖旧输入的第三方插件需要替换或改造。真手柄没有实机验证，手机浏览器里的 WebGL 触屏只在桌面环境模拟过；Android 返回键转发默认关闭，部分系统的返回回调路径未验证；iOS 全部未验证。
- 画质目前不支持按档位关闭单个后处理效果，也不支持首次启动自动测性能定档；环境光遮蔽在真实美术场景下的开销与效果留待后续评估。图形调试界面的快捷手势只能一起关闭或开启。
- 截图模糊目前只在测试程序集里验证了做法，不是正式功能；界面没有实时后处理。单个相机缩放的构图在屏幕比设计宽高比更窄时会稍微靠中间，精确构图应在设计宽高比下调整。
- 平台支持与未验证范围见 [platforms.md](../platforms.md)；iOS 只有存根，需要 Mac、Xcode 与真机自行接入验证。
