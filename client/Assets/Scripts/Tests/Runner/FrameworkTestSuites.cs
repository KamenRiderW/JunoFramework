namespace JunoFramework.Tests
{
    /// <summary>
    /// 框架测试的清单：不引用 <c>JunoFramework.Gameplay</c>/<c>Gameplay.Service</c>/主场景的测试都在这里。
    /// 按 ordinal 在完整清单里占位；只拷走框架时这份清单单独成整套（3a-0 测试程序集拆分）。
    /// </summary>
    [TestSuiteProvider]
    public static class FrameworkTestSuites
    {
        public static void Register()
        {
            // 前三组挂在 SampleScene 里、进场景时自己跑（Test 不为 null，供未登记自检用）。
            TestSuiteRegistry.AddFrameworkSuite(10, "[AssetSmokeTest]", 35, typeof(AssetManagerSmokeTest), sceneAttached: true);
            TestSuiteRegistry.AddFrameworkSuite(20, "[PoolSmokeTest]", 56, typeof(PoolSmokeTest), sceneAttached: true);
            TestSuiteRegistry.AddFrameworkSuite(30, "[PreloadSmokeTest]", 40, typeof(PreloadSmokeTest), sceneAttached: true);
            TestSuiteRegistry.AddFrameworkSuite(50, "[DevModeSmokeTest]", 70, typeof(DevModeSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(60, "[PerfHudSmokeTest]", 26, typeof(PerfHudSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(70, "[SceneFlowSmokeTest]", 38, typeof(SceneFlowSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(80, "[RemoteContentSmokeTest]", SmokeTestRunner.RemoteContentPass, typeof(RemoteContentSmokeTest),
                capability: TestCapabilities.RemoteContent);
            TestSuiteRegistry.AddFrameworkSuite(90, "[HotUpdateFlowSmokeTest]", 138, typeof(HotUpdateFlowSmokeTest),
                capability: TestCapabilities.HotUpdate);
            TestSuiteRegistry.AddFrameworkSuite(120, "[EventBusSmokeTest]", SmokeTestRunner.EventBusPass, typeof(EventBusSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(130, "[ObservableSmokeTest]", 17, typeof(ObservableSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(175, "[LoadingInterfaceSmokeTest]", 135, typeof(LoadingInterfaceSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(190, "[GameTimeSmokeTest]", 10, typeof(GameTimeSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(250, "[RecycleListSmokeTest]", 66, typeof(RecycleListSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(260, "[AudioSmokeTest]", 26, typeof(AudioSmokeTest),
                capability: TestCapabilities.MainSceneContent);
            // 可选 Net 测试程序集（JunoFramework.Tests.Framework.Net）在时由它的 provider 绑定真实测试类型；不在时这里只是占位：
            // tag/ordinal/预期 PASS 数保持不变，产品没声明 Server 能力就 SKIP（offline-windows development 仍看到 [NetSmokeTest] SKIP）。
            // 这样框架测试程序集不跨程序集引用 Net 测试类型，check_smoke_counts 也仍从这份 provider 读到这组（3b-B）。
            TestSuiteRegistry.AddFrameworkSuite(280, "[NetSmokeTest]", SmokeTestRunner.NetPass, null,
                capability: TestCapabilities.Server);
            // 框架窗口契约组：UiPanel 的暂停键与光标需求、UiManager 的暂停键路由和光标查询（默认行为不变）。
            TestSuiteRegistry.AddFrameworkSuite(285, "[UiWindowContractSmokeTest]", 35, typeof(UiWindowContractSmokeTest));
            TestSuiteRegistry.AddFrameworkSuite(330, "[ScreenSmokeTest]", 15, typeof(ScreenSmokeTest),
                capability: TestCapabilities.MainSceneContent);

            // ExpectedExtra 的顺序就是匹配顺序；同一行日志只算进第一条匹配项。
            // PreloadSmokeTest 在 SampleScene 里自己跑（9 条），SceneFlowSmokeTest 另外模拟首场景预加载失败（6 条）。
            TestSuiteRegistry.AddFrameworkExtra(10, "[Preload] errors", true, "[Preload] ", 15, 15,
                "PreloadSmokeTest + SceneFlowSmokeTest", TestExtraBucket.Any);
            TestSuiteRegistry.AddFrameworkExtra(20, "expected test exception", true, "expected test exception from a failure handler", 1, 1,
                "PreloadSmokeTest", TestExtraBucket.SceneSuites);
            TestSuiteRegistry.AddFrameworkExtra(30, "simulated init failure", true, "simulated init failure", 2, 2,
                "DevModeSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(40, "missing first scene", true, "Test/MissingFirstScene", 1, 1,
                "DevModeSmokeTest", TestExtraBucket.Suites);
            // DevModeSmokeTest：首场景已经进来之后记账抛异常：只警告、启动仍是 Ready、不弹失败框。
            TestSuiteRegistry.AddFrameworkExtra(50, "[Boot] bookkeeping warning", false, "recording the verified content failed", 1, 1,
                "DevModeSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(60, "[Scene] errors", true, "[Scene] ", 3, 3,
                "SceneFlowSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(70, "[Remote] errors", true, "[Remote] ", 14, 14,
                "RemoteContentSmokeTest", TestExtraBucket.Suites, capability: TestCapabilities.RemoteContent);
            // HotUpdateFlowSmokeTest：用签名源的“announced catalog update / no-op activation”场景替换了旧的
            // “remote catalog changed before activation”错误场景（HotUpdateFlow 的错误站点净 -1），实际故意错误 18 条。
            TestSuiteRegistry.AddFrameworkExtra(80, "[HotUpdate] errors", true, "[HotUpdate] ", 18, 18,
                "HotUpdateFlowSmokeTest", TestExtraBucket.Suites, capability: TestCapabilities.HotUpdate);
            TestSuiteRegistry.AddFrameworkExtra(90, "[HotUpdate] warnings", false, "[HotUpdate] ", 17, 17,
                "HotUpdateFlowSmokeTest", TestExtraBucket.Suites, capability: TestCapabilities.HotUpdate);
            // PoolSmokeTest 的 5 条来自重复归还/空归还等鲁棒性用例（场景组阶段）；第 6 条来自 GameplaySmokeTest：
            // 根粒子全非 Play On Awake 的 PooledEffect 不再首帧自动归还，只打一次警告。
            // 只跑框架时没有 GameplaySmokeTest，所以框架 profile 是 5 条。
            TestSuiteRegistry.AddFrameworkExtra(100, "[Pool] warnings", false, "[Pool] ", 6, 5,
                "PoolSmokeTest + GameplaySmokeTest", TestExtraBucket.Any);
            // PoolSmokeTest：OnSpawn/OnEnable 里反复自归还，Acquire 重试耗尽返回 null。
            TestSuiteRegistry.AddFrameworkExtra(110, "[Pool] errors", true, "[Pool] ", 1, 1,
                "PoolSmokeTest", TestExtraBucket.SceneSuites);
            // AssetManagerSmokeTest：作用域 Dispose 时一个取消回调故意抛异常，必须仍释放其余资源并记一条错误。
            TestSuiteRegistry.AddFrameworkExtra(120, "[Assets] errors", true, "[Assets] ", 1, 1,
                "AssetManagerSmokeTest", TestExtraBucket.SceneSuites);
            TestSuiteRegistry.AddFrameworkExtra(130, "duplicate EventSystem", false, "There can be only one active Event System", 1, 1,
                "DevModeSmokeTest", TestExtraBucket.Suites);
            // DevModeSmokeTest 在 SampleScene 里放一个重复的 EventSystem。示例玩法测试已移除，两个 profile 都是 1 条。
            TestSuiteRegistry.AddFrameworkExtra(140, "[UI] EventSystem removed", false, "[UI] Removed extra EventSystem", 1, 1,
                "DevModeSmokeTest", TestExtraBucket.Suites);
            // PerfHudSmokeTest 故意给 -perfHud 一个不认识的值。
            TestSuiteRegistry.AddFrameworkExtra(150, "[Dev] unknown -perfHud value", false, "unknown value (use 1 or 0)", 1, 1,
                "PerfHudSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(160, "[Remote] warnings", false, "[Remote] ", 16, 16,
                "RemoteContentSmokeTest", TestExtraBucket.Suites, capability: TestCapabilities.RemoteContent);
            // EventBusSmokeTest 2 条错误、1 条警告；ObservableSmokeTest4 条错误（绑定抛异常、通知停不下来、Post 和 PostIf 的 beforeDispatch 抛异常）、1 条警告（对象销毁了没解绑）。
            TestSuiteRegistry.AddFrameworkExtra(180, "[Events] errors", true, "[Events] ", 6, 6,
                "EventBusSmokeTest + ObservableSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(190, "[Events] warnings", false, "[Events] ", 2, 2,
                "EventBusSmokeTest + ObservableSmokeTest", TestExtraBucket.Suites);
            // RecycleListSmokeTest 故意做一个配置不对的列表、用模板上没有的组件 Setup。
            TestSuiteRegistry.AddFrameworkExtra(280, "[UI] recycle list errors", true, "[UI] UiRecycleList", 2, 2,
                "RecycleListSmokeTest", TestExtraBucket.Suites);
            // UiWindowContractSmokeTest 故意让 OnPauseKey 抛异常：由 SafeCall 接住并打 [UI] TestUiPanel.OnPauseKey threw；
            // 专属子串排在游戏 [UI] errors（ordinal 290）之前，框架 profile 和完整 profile 各计 1 条。
            TestSuiteRegistry.AddFrameworkExtra(285, "TestUiPanel.OnPauseKey threw", true, "TestUiPanel.OnPauseKey threw", 1, 1,
                "UiWindowContractSmokeTest", TestExtraBucket.Suites);
            // LoadingInterfaceSmokeTest 故意制造加载界面失败和回退：
            // 13 条加载/打开/绑定/状态应用失败错误（加载失败、缺组件、Awake/Bind/ApplyState/OnWindowShown、
            // 旧界面替换失败、激活窗口 ApplyState、竞态 B 失败、DevHooks 两次、下载大小检查失败、非 scope 取消加载失败）、
            // 1 条外部销毁错误、1 条未知映射错误、1 条测试窗口 Awake 异常日志、
            // 4 条后台下载警告（网络失败、超时、隐藏远程失败、非 scope 取消下载失败）。
            TestSuiteRegistry.AddFrameworkExtra(305, "[Loading] interface failures", true, "Failed to use loading interface", 13, 13,
                "LoadingInterfaceSmokeTest", TestExtraBucket.Suites);
            // LoadingInterfaceSmokeTest 故意外部销毁测试窗口（正式加载界面已移除，LoadingSmokeTest 不再产生第二条）。
            // 完整 profile 和框架-only 都是 1 条。
            TestSuiteRegistry.AddFrameworkExtra(306, "[Loading] interface window lost", true, "destroyed or deactivated outside", 1, 1,
                "LoadingInterfaceSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(307, "[Loading] unknown interface mapping", true, "mapped to unknown loading interface", 1, 1,
                "LoadingInterfaceSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(308, "TestLoadingInterfaceWindow Awake failure", true,
                "simulated TestLoadingInterfaceWindow.Awake failure", 1, 1,
                "LoadingInterfaceSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddFrameworkExtra(309, "[Loading] interface download warnings", false,
                "[Loading] interface failed: downloading", 4, 4,
                "LoadingInterfaceSmokeTest", TestExtraBucket.Suites);
            // RecycleListSmokeTest 故意用代码打开首尾相接、不去掉滚动条（控件不碰滚动条，只提醒）。
            TestSuiteRegistry.AddFrameworkExtra(370, "[UI] recycle list warnings", false, "[UI] UiRecycleList", 1, 1,
                "RecycleListSmokeTest", TestExtraBucket.Suites);
            // AudioSmokeTest 故意播找不到的名字、用错类别、登记重名的表（各一次）；
            // Audio3DSmokeTest 故意用错接口（界面音效给位置、玩法音效不给位置、环境声给位置、玩法音效当环境声放）、放在空物体上（各一次）。
            // 只跑框架时没有 Audio3DSmokeTest，所以框架 profile 是 4 条。
            TestSuiteRegistry.AddFrameworkExtra(380, "[Audio] errors", true, "[Audio] ", 9, 4,
                "AudioSmokeTest + Audio3DSmokeTest", TestExtraBucket.Suites, capability: TestCapabilities.MainSceneContent);
            // GameTimeSmokeTest 故意绕过入口写 timeScale 和 targetFrameRate（第 5 项补充 3）。
            TestSuiteRegistry.AddFrameworkExtra(410, "[Time] errors", true, "[Time] ", 2, 2,
                "GameTimeSmokeTest", TestExtraBucket.Suites);
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
            // ScreenSmokeTest 故意绕过入口改自动旋转（只有原生手机锁方向、核对）。
            TestSuiteRegistry.AddFrameworkExtra(480, "[Screen] errors", true, "[Screen] ", 1, 1,
                "ScreenSmokeTest", TestExtraBucket.Suites, capability: TestCapabilities.MainSceneContent);
#endif
        }
    }
}
