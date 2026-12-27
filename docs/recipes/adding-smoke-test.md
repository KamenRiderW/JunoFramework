# 配方：加一组冒烟测试

这份配方说明怎样给 JunoFramework 写一组冒烟测试：写一个继承 `MonoBehaviour` 的测试类、在测试套件提供者里登记、按需要登记故意触发的日志、最后在编辑器或开发包里跑到 `ALL OK`。测试体系的组成与设计取舍见 [testing-and-dev-tools.md](../modules/testing-and-dev-tools.md) 与 [testing-and-evidence.md](../decisions/testing-and-evidence.md)，运行整套冒烟的操作见 [manual.md](../manual.md) 第 2.3 节。

冒烟测试走真实入口：真的切场景、真的经界面射线点按钮、真的发请求并等待服务器回复，不只在内存里测实现细节。测试代码在 `client/Assets/Scripts/Tests/` 下，分框架测试程序集 `JunoFramework.Tests.Framework`、可选网络测试程序集 `JunoFramework.Tests.Framework.Net` 与游戏测试程序集 `JunoFramework.Tests.Gameplay`。

## 1. 先认识测试清单

- **测试类**：`public class XxxSmokeTest : MonoBehaviour`，类名以 `SmokeTest` 结尾；`Start()` 里用 `SmokeTest.Check(Tag, ok, message)` 记录每一项检查，结束时打一行 `[XxxSmokeTest] DONE` 并销毁自己的物体。
- **套件提供者**：标了 `[TestSuiteProvider]` 的静态类（游戏测试在 `Tests/Gameplay/GameplayTestSuites.cs`，框架测试在 `Tests/Runner/FrameworkTestSuites.cs`），在 `Register()` 里调用 `TestSuiteRegistry.AddGameSuite` 或 `AddFrameworkSuite` 登记组名、序号、预期通过数与测试类型。
- **注册表**：`TestSuiteRegistry` 把各程序集提供者的登记按序号合并成固定顺序；它还会核对顺序清单 `FullTagOrder`（完整清单）或 `FrameworkTagOrder`（只含框架测试）以及重名、重复序号、能力名等问题。
- **运行器**：`SmokeTestRunner` 从开发者面板启动后，先切到 `Test/SampleScene` 跑场景自动测试，再按顺序把每个测试类作为组件挂到新物体上运行；每组最多 180 秒，结束时汇总每组 `PASS/FAIL/DONE`、预期额外日志、未预期的错误与警告，并打一行 `[SmokeTestRunner] SUMMARY`。每次启动只能跑一次。
- **编辑器自检**：在编辑器里跑完时，没在提供者里登记的、类名以 `SmokeTest` 结尾的 MonoBehaviour 会被 `UnregisteredSuites` 报出来；汇总里出现 `PROBLEMS FOUND`。

理解这套清单的最好方式是先看一个现有测试：框架测试看 `ObservableSmokeTest` 或 `GameTimeSmokeTest`，需要切场景与读取玩家状态的测试看 `GameplaySmokeTest`，需要服务器的测试看 `LoginSmokeTest`、`GrowthSmokeTest` 或 `DailyRewardSmokeTest`，需要独立连接与自建服务的测试参考 `DailyRewardSmokeTest` 的服务器部分。它们的共同点是：从真实入口启动、用真实时间等待、把每一项检查交给 `SmokeTest.Check`，并在结束时还原现场与清理账号。新增测试时照着最接近的现有例子改，通常比从空白文件开始更稳妥，也更不容易漏掉还原与日志登记。

## 2. 写一个最小的测试类

在 `client/Assets/Scripts/Tests/Gameplay/` 下新建 `MyFeatureSmokeTest.cs`（放在框架测试程序集就改放 `Tests/Framework/`）：

```csharp
using System;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>冒烟测试的 MyFeature 组：先确认测试环境可用，再检查一项自己的功能。</summary>
    public class MyFeatureSmokeTest : MonoBehaviour
    {
        const string Tag = "[MyFeatureSmokeTest]";

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady)
                {
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first");
                    return;
                }

                bool ready = await SmokeTest.WaitFor(() => Services.IsReady, 5f);
                SmokeTest.Check(Tag, ready, "services are ready");

                bool ok = await SmokeTest.WaitFor(() => true, 1f);
                SmokeTest.Check(Tag, ok, "first check passes");

                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                Destroy(gameObject);
            }
        }
    }
}
```

写测试时要记住：冒烟测试运行在真实的编辑器或开发包里，它的价值在于验证“玩家真的这样做时系统是否正常”，而不是追求把每个私有方法都覆盖一遍。因此测试里尽量走真实入口与真实界面，少直接调用内部实现；需要构造失败或边界条件时，优先通过公开入口、开发指令或测试替身触发，并在结束时清理。单个检查组保持在能解释的范围内，每组测试控制在可接受的运行时间之内；如果某个场景需要等网络或服务器回复，用等待条件配合明确超时，不要用固定睡眠碰运气。

几个容易出错的点：

- `SmokeTest.Check` 每调用一次就输出一行 `[组名] PASS: …` 或 `[组名] FAIL: …`；汇总里的预期通过数必须等于这组会调用 `Check` 的总次数（成功与失败都算一次），少一项、多一项都会让这组变成 `BAD`。
- 等待使用真实时间：`SmokeTest.WaitUntil(tag, condition, seconds, ct)` 超时会自己打一条 FAIL 并返回 `false`；如果还要把返回值放进 `Check`，用不会自动打日志的 `SmokeTest.WaitFor(condition, seconds, ct)`，避免重复计数或双报。不要按帧数等待。
- 点按钮请用 `await SmokeTest.PressAsync(button)`（经 EventSystem 射线，和玩家点一样；被过渡挡板、Loading 或正在打开的窗口挡住时会等到最多 3 秒）；不要直接调 `onClick.Invoke()`，那样测不出按钮被盖住。
- 结束时必须打 `[Tag] DONE` 并 `Destroy(gameObject)`；`finally` 里还原自己改过的全局开关（输入设备、弹窗开关、`Application.runInBackground` 等）。
- 中途抛异常要在 `catch` 里打 `FAIL` 并走到 `finally`，否则运行器会等到 180 秒超时并停下后面的组。

## 3. 在提供者里登记套件与顺序

打开 `client/Assets/Scripts/Tests/Gameplay/GameplayTestSuites.cs`，在 `Register()` 里加一行：

```csharp
TestSuiteRegistry.AddGameSuite(350, "[MyFeatureSmokeTest]", 2, typeof(MyFeatureSmokeTest));
```

- 第一个参数是这个组在清单里的序号（现有游戏组已占用 40–340，选一个未被占用的序号，例如 350）。
- 第二个参数是组标签，带方括号，和测试类里的 `Tag` 一致；不能与其他组重名。
- 第三个参数是预期通过数（本样例调用了两次 `Check`，所以填 2）。引用 `SmokeTestRunner` 里已有常量（例如 `CodePass`、`InputPass`）的组可以继续沿用常量。
- 第四个参数是测试类型。
- 如果这组依赖某个产品能力（例如需要连接游戏服务器），在最后加命名参数：`capability: TestCapabilities.Server`；其它能力见 `TestCapabilities`（`Server`、`RemoteContent`、`HotUpdate`、`MainSceneContent`）。产品没有声明该能力时，这组在汇总里标为 `SKIP`；产品声明了能力却缺少提供能力的模块，是配置错误，会以 `BAD` 报出来。
- 框架测试程序集用 `TestSuiteRegistry.AddFrameworkSuite(序号, 标签, 预期通过数, typeof(...))`；挂在 `SampleScene` 里自动跑的组还要传 `sceneAttached: true`，并放在清单最前面。

然后打开 `client/Assets/Scripts/Tests/Runner/TestSuiteRegistry.cs`，把 `"[MyFeatureSmokeTest]"` 加到 `FullTagOrder` 的对应位置（游戏组只进完整清单）；框架测试组要同时或酌情加到 `FrameworkTagOrder`。运行器启动时会比较按序号排好的登记表与这份顺序清单，顺序不一致会在汇总里报 schema 问题。序号不能重复，标签不能重复。

如果新测试需要 `TestSuiteRegistry` 现有逻辑之外的可选测试类型绑定，参照 `NetSmokeTest` 的写法使用 `AddOptionalSuiteTest`；普通测试不需要。

登记完成之后，先在编辑器里跑一次整套测试，确认汇总里出现你这一组的 `OK` 行。如果出现 `schema` 问题，通常是因为顺序清单与序号不一致、序号或标签重复、能力名拼错，或者预期额外日志的名称/级别/子串重复；如果出现 `UnregisteredSuites`，说明测试类没有登记或类名以 `SmokeTest` 结尾但拼写与登记类型不一致；如果出现 `BAD ... not DONE`，通常是测试中途抛异常或忘了打印结束行。把汇总里本组的行、FAIL 行与未预期日志放在一起看，基本就能定位问题在测试代码还是登记表里。

## 4. 故意触发的日志与预期额外日志

冒烟测试为了验证失败路径，常会故意触发错误或警告日志。运行器会把运行期间所有 Error、Exception、Assert 与 Warning 日志，减去测试自己标签的行与已登记的预期额外日志后，算成“未预期错误/警告”；未预期数量不为 0 时汇总失败。因此每一类故意触发的日志都要在提供者里登记：

```csharp
// 游戏测试：在 GameplayTestSuites.Register() 里
TestSuiteRegistry.AddGameExtra(
    490, "[MyFeature] errors", true, "[MyFeature] ", 1,
    "MyFeatureSmokeTest", TestExtraBucket.Suites);
```

参数依次是：登记序号（与套件序号分开，也别与已有额外日志序号重复，例如现有游戏额外日志用到 170–483，可选 490 这样的空号）、名称、是否错误级别（`true` 为错误，`false` 为警告）、匹配子串（按日志第一行包含关系匹配）、预期条数、来源说明、出现阶段（`PreRun` / `SceneSuites` / `Suites` / `Any`）。框架测试提供者用 `AddFrameworkExtra(序号, 名称, 是否错误, 子串, 完整清单条数, 框架清单条数, 来源, 阶段, capability: …)`。

注意：

- 同一条日志只会计入第一个匹配的登记项；登记项之间不要用重复的级别加子串。
- 匹配子串要稳定、能区分这条故意日志，不要把普通日志也包进来；条数必须与测试实际打出的条数完全一致。
- 测试代码里不要用 `Debug.LogError` 打正常的检查结果；检查一律用 `SmokeTest.Check`。只有真正要验证错误分支的刻意错误才登记为额外日志。
- 需要服务器的组在汇总里会按产品能力显示 `OK` 或 `SKIP`；依赖能力的额外日志在对应能力跳过时也不会被期待。
- 如果测试会拨动整台开发服务器的业务时间（像每日签到组那样），它属于默认跳过的可选组：没有显式 `-allowServerTimeShift`（网页用 `?allowServerTimeShift`）时不运行，汇总里标为 `SKIP (opt-in)`，不计入产品配置的 `expectedSkip` 能力核对。普通功能测试不要依赖这种全局时间拨动；确实需要时在专用开发服务器上单独运行，并在结束或异常时还原。

编写额外日志登记时，还要注意日志的级别与出现时机：同一段逻辑在编辑器或不同产品能力下可能不会执行，测试开头与清理阶段抛出的错误也要算进对应阶段的桶；如果一条日志只会在某个能力被声明时出现，登记时带上相同的 `capability`，这样能力跳过时它也不会被期待。不要在测试里通过关闭日志或捕获异常来绕开登记，否则汇总虽然可能变绿，但真正的未预期错误会被掩盖，后续排查会失去意义。

## 5. 需要服务器或公共示例层的测试

- **运行前提**：Login、SDK、Growth、Net 等组要连接处于开发模式的游戏服务器；在编辑器里默认随进 Play 自动启动。测试账号与口令统一使用测试程序集里 `PublicTestAccounts` 定义的公开合成常量（只用于本机开发服务器，不是任何线上服务的默认凭据）；测试结束后用开发指令 `delete-account`、`delete-sdk-account` 清理自己创建的账号。
- **复用现有连接**：要测登录后的主流程，可以从 `Services.Net`、`GameServices.PlayerData`、`GameplayServices` 取已经就绪的服务；要测独立的服务器交互，可以参照 `DailyRewardSmokeTest` 自建连接与服务，避免干扰当前登录状态。
- **测试入口**：需要切场景的测试不挂在场景里，而是在 `Start()` 里通过 `Services.Scenes.LoadAsync` 或 `GameFlow` 的入口进入，测试结束时停在自己预期的场景（通常是主场景）；界面检查先恢复到预期状态（关掉自己不用的弹窗、切到测试语言）。
- **公共示例层**：测试类放在 `Tests/Gameplay/`；测试套件提供者还要先登记测试环境钩子（`TestEnvironmentHooks.Register(new GameplayTestEnvironmentHooks())`，已有提供者里已经登记）。替换或删除示例玩法后，同步更新 `GameplayTestSuites.cs` 与相关测试类，见 [replacing-demo.md](replacing-demo.md)。

## 6. 在编辑器与设备上运行

在设备或包里运行时，测试的运行环境与编辑器不同：输入设备、屏幕尺寸、语言、后台运行与平台能力都可能变化。为让同一组测试在编辑器、Windows、Android 与 WebGL 上尽量保持一致，运行器会在测试期间临时关闭挡路弹窗、打开后台运行、把本机真实输入设备隔开，并在结束或异常时按相反顺序还原；测试代码自己改过的全局状态也要在 `finally` 里还原。需要某个平台能力的测试请声明能力或按平台条件跳过，不要假设所有平台都具备同样的输入方式、内存上限与返回键行为；如果确实要在真机上验证，应把实际运行结果单独记录下来，而不是用编辑器结果代替。

1. 在 Unity 里打开 `client/`，从 `Assets/Scenes/Boot.unity` 按 Play，停在登录界面、不要先登录。
2. 从右上角 DEV → Tests & Scenes → Run Smoke Tests 启动整套测试。运行器会先切到 `Test/SampleScene` 跑自动测试，再按顺序运行各游戏组。
3. 观察 Console 与汇总弹框：通过时弹框标题 `Smoke tests: ALL OK`，Console 出现 `[SmokeTestRunner] SUMMARY ALL OK: … PASS, 0 FAIL`，并且本组那一行类似 `OK [MyFeatureSmokeTest] 2/2 PASS, 0 FAIL`；失败时标题为 `Smoke tests: PROBLEMS FOUND`，汇总里有 `BAD` 行、`FAIL lines`、未预期日志或 schema 问题。
4. Console 里会出现几十条故意触发的红字、黄字，这是测试在验证错误处理；判断是否通过只看汇总行或弹框，不看颜色。
5. 在开发包上：启动参数 `-runSmokeTests`（WebGL 用网址参数 `?runSmokeTests`）自动运行；Windows 包可再加 `-quitAfterSmokeTests`，退出码 0 表示全部通过；只跑网络组用 `-runNetSmokeTest`。正式包不包含测试程序集。
6. 测试真实资源包时先把 Play Mode Script 切到 `Use Existing Build` 并启动资源服务器；平时用 `Use Asset Database`，不要用 `Simulate Groups`。

如果测试只在某些平台上表现不同（例如网页平台的内存限制、安卓的返回键或原生桥、编辑器独有功能），请把平台相关的预期写清楚，并让测试按能力或条件跳过不适用部分，而不是让整套测试在某个平台上随机失败。需要真机或特定系统的验证，应如实写明哪些条件下跑过、哪些没有跑过；不要用模拟结果代替真机结果，也不要把跳过说成通过。

冒烟测试维护起来也要像功能代码一样认真：当功能改动了预期行为，就同步更新测试的检查项与预期通过数；当界面或入口改名，就更新测试里用到的 key、按钮查找与文案；当新增了故意触发的日志，就同步更新额外日志登记。每次修改后先让新测试在旧行为上失败一次，确认它真的能发现回归，再改实现让测试通过；如果测试无论实现怎样都通过，它就没有在保护功能。失败时的信息尽量写清楚“期望是什么、实际是什么”，方便以后的人不用重新读测试代码就能定位。

## 7. 提交前的核对清单

- [ ] 测试类名以 `SmokeTest` 结尾，放在正确的测试程序集目录；`Tag` 与登记标签一致。
- [ ] 在对应的 `TestSuiteProvider` 的 `Register()` 里登记了套件与预期通过数；预期通过数等于该组 `Check` 调用总数。
- [ ] 在 `TestSuiteRegistry.FullTagOrder`（框架组还要看 `FrameworkTagOrder`）里加了对应标签，位置与序号顺序一致；没有重复的序号、标签、额外日志匹配项。
- [ ] 每个故意触发的错误/警告都通过 `AddGameExtra` 或 `AddFrameworkExtra` 登记了准确的级别、子串、条数与阶段；没有多余的未预期日志。
- [ ] 测试结束时会打 `DONE`、销毁自己的物体，并还原改过的全局设置；需要的测试账号与临时数据会被清理。
- [ ] 在编辑器里从 Boot 跑过整套测试，汇总为 `Smoke tests: ALL OK`，且没有 `UnregisteredSuites` 或 schema 问题。
- [ ] 如果改了协议、共用代码或表格：已转换、同步服务器并运行 `dotnet test tests/JunoFramework.Server.Tests`。

## 8. 常见问题

| 现象 | 原因与处理 |
|---|---|
| 汇总提示 `smoke test classes not registered in a test suite provider` | 测试类名以 `SmokeTest` 结尾但没有在提供者里登记，或登记的 `typeof` 与实际类名不一致；补上登记并确认类放在正确的测试程序集 |
| 汇总提示 `suite order is ...; expected ...` | 登记序号排出的顺序与 `FullTagOrder` 或 `FrameworkTagOrder` 不一致，或新增测试组后忘了把标签加到顺序清单；按序号顺序补齐标签，保证序号不重复 |
| 本组显示 `BAD ... 2/3 PASS` | 预期通过数与实际 `Check` 调用数不一致；数一遍测试里会走到的 `Check` 分支，确认失败路径不会多调或少调，或者把预期数改成实际总数 |
| 本组显示 `BAD ... not DONE` 或运行器报 `did not finish within 180 s` | 测试中途抛异常、卡在等待、或忘记打印 `DONE` 并销毁物体；查看 FAIL 行与 Console 堆栈，给等待加明确超时并在 `finally` 里完成清理 |
| 汇总出现 `Unexpected errors / warnings` | 测试故意触发了日志但没有登记，或登记的子串、级别、条数、阶段不符；给这类日志补 `AddGameExtra` / `AddFrameworkExtra`，并确认测试没有非预期地打印错误 |
| 本组在某个产品里显示 `SKIP` 而预期应运行 | 组的 `capability` 在产品配置里没有声明，或产品缺少提供能力的模块；按需要补产品 `capabilities` 与模块，或把不需要能力的测试拆开 |
| 服务器相关组偶发超时 | 先确认开发模式服务器在运行、共享代码已同步、表格与协议版本一致；再看服务器日志的卡顿警告与测试是否受到了别的全服状态（如业务时间拨动）影响 |

遇到自己不确定的问题时，先把运行器输出的汇总全文保留下来，按组名找它对应的测试类，对照上面的结构与检查清单逐项核对；多数问题都能在“是否登记正确、预期数是否匹配、是否有未登记的故意日志、清理是否执行”这四项里找到答案。

## 相关文档

- [testing-and-dev-tools.md](../modules/testing-and-dev-tools.md)：冒烟测试、开发者面板与编辑器检查的整体说明。
- [manual.md](../manual.md) 第 2.3 节：运行整套冒烟测试、查看汇总、设备参数与结果判读。
- [testing-and-evidence.md](../decisions/testing-and-evidence.md)：测试方法、验证环境与可复核记录的取舍。
- [replacing-demo.md](replacing-demo.md)：替换示例玩法后如何同步测试与界面布局用例。
- [getting-started.md](../getting-started.md)：首次导入、启动服务器与检查点。
