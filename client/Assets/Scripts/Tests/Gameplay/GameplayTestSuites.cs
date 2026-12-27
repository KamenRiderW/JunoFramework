namespace JunoFramework.Tests
{
    /// <summary>
    /// 游戏测试的清单：引用 <c>JunoFramework.Gameplay</c>/<c>Gameplay.Service</c>/主场景的测试都在这里。
    /// 完整项目里和 <see cref="FrameworkTestSuites"/> 按 ordinal 合并；只拷走框架时这个程序集不存在。
    /// </summary>
    [TestSuiteProvider]
    public static class GameplayTestSuites
    {
        public static void Register()
        {
            // 先登记测试环境的游戏侧钩子：签到弹窗和玩法失焦暂停只在有 Gameplay 时存在。
            TestEnvironmentHooks.Register(new GameplayTestEnvironmentHooks());

            TestSuiteRegistry.AddGameSuite(40, "[CodeSmokeTest]", SmokeTestRunner.CodePass, typeof(CodeSmokeTest));
            TestSuiteRegistry.AddGameSuite(100, "[FullDownloadSmokeTest]", SmokeTestRunner.FullDownloadPass, typeof(FullDownloadSmokeTest));
            TestSuiteRegistry.AddGameSuite(110, "[GameplaySmokeTest]", 48, typeof(GameplaySmokeTest));
            TestSuiteRegistry.AddGameSuite(140, "[LoginSmokeTest]", 29, typeof(LoginSmokeTest));
            // 玩法界面迁入窗口管理前的旧 API 特征化基线：TargetPractice/Level01Slice 的键位/光标/HUD 显隐/死亡重生/结算/奖励行；
            // 迁后同一组改写为新窗口断言，和本组迁前 raw 前后对照。
            TestSuiteRegistry.AddGameSuite(145, "[GameplayUiWindowSmokeTest]", 56, typeof(GameplayUiWindowSmokeTest));
            TestSuiteRegistry.AddGameSuite(150, "[SdkSmokeTest]", SmokeTestRunner.SdkPass, typeof(SdkSmokeTest));
            TestSuiteRegistry.AddGameSuite(160, "[UiSmokeTest]", 72, typeof(UiSmokeTest));
            // LoadingSmokeTest 原 14 项公共 Loading 断言（正式加载界面已移除）。
            TestSuiteRegistry.AddGameSuite(170, "[LoadingSmokeTest]", 14, typeof(LoadingSmokeTest));
            TestSuiteRegistry.AddGameSuite(180, "[AppUpdateSmokeTest]", 25, typeof(AppUpdateSmokeTest));
            TestSuiteRegistry.AddGameSuite(200, "[TablesSmokeTest]", 27, typeof(TablesSmokeTest));
            TestSuiteRegistry.AddGameSuite(210, "[GrowthSmokeTest]", 37, typeof(GrowthSmokeTest));
            TestSuiteRegistry.AddGameSuite(220, "[GrowthLogicSmokeTest]", 19, typeof(GrowthLogicSmokeTest));
            TestSuiteRegistry.AddGameSuite(230, "[DailyRewardSmokeTest]", 24, typeof(DailyRewardSmokeTest));
            TestSuiteRegistry.AddGameSuite(240, "[DailyRewardLogicSmokeTest]", 18, typeof(DailyRewardLogicSmokeTest));
            TestSuiteRegistry.AddGameSuite(270, "[TextSmokeTest]", 30, typeof(TextSmokeTest));
            TestSuiteRegistry.AddGameSuite(290, "[InputSmokeTest]", SmokeTestRunner.InputPass, typeof(InputSmokeTest));
            TestSuiteRegistry.AddGameSuite(300, "[CameraSmokeTest]", 14, typeof(CameraSmokeTest));
            TestSuiteRegistry.AddGameSuite(310, "[QualitySmokeTest]", 17, typeof(QualitySmokeTest));
            TestSuiteRegistry.AddGameSuite(320, "[Audio3DSmokeTest]", 33, typeof(Audio3DSmokeTest));
            // 3a-1：GameServices 可选服务与能力契约。放在最后：它要 Reset/Publish 全局服务，结束时恢复全量。
            TestSuiteRegistry.AddGameSuite(340, "[GameServicesSmokeTest]", 25, typeof(GameServicesSmokeTest));

#if !UNITY_WEBGL || UNITY_EDITOR
            // FullDownloadSmokeTest 模拟下载失败：网络 2 次自动重试 + 暂停 1 条、存储空间暂停 1 条。
            TestSuiteRegistry.AddGameExtra(170, "[FullDownload] warnings", false, "[FullDownload] ", 4,
                "FullDownloadSmokeTest", TestExtraBucket.Suites);
#endif
            // GameKitLogicSmokeTest 故意用缺 EnemyAnimatorBase、controller key 未预加载、既无 controller 又无 controller key 的敌人 prefab
            // 验证“跳过整波”的语义，EnemySpawner 各打一条错误日志（3 条）；
            // 同一个组还用缺 session/缺计数器/重复 state id/缺目标门/目标不实现 IDoorTarget/flag 未置位等负例
            // 验证开关/计数器的配置错误分支，各一条错误日志；武器台用缺 session/缺 PlayerCombat/重复 id 验证同样的分支。
            // HUD 开关行用“Bind 前传数据源/重复数据源/启用行但缺计数器”三条错误；入口绑定用“缺会话/重复绑定”
            // 和 `"1"`/`"switch:1"` 归一冲突审计各一条错误。
            // GameplayUiWindowSmokeTest 的失败出口（Pause 缺 key / OnOpen 抛异常 / 空 key / Death 与 Result 错误类型窗口）各一条 [Gameplay] 错误；
            // 同一组还在错误状态下重复调用 Respawn/EnterDeath 触发两条既有 [Gameplay] 警告。
            TestSuiteRegistry.AddGameExtra(482, "[Gameplay] errors", true, "[Gameplay] ", 5,
                "GameplayUiWindowSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddGameExtra(483, "[Gameplay] warnings", false, "[Gameplay] ", 2,
                "GameplayUiWindowSmokeTest", TestExtraBucket.Suites);
            // LoginSmokeTest 让服务器不回下一次登录，客户端登录超时。
            TestSuiteRegistry.AddGameExtra(200, "[Login] warnings", false, "[Login] ", 1,
                "LoginSmokeTest", TestExtraBucket.Suites);
            // SdkSmokeTest 的三条回登录失败路径（/登录时切换账号、游戏里切换账号、退出登录）：每次先重试一次，
            // 所以各一条 [GameFlow] 警告 + 最终错误；退出登录那条自己再记一条失败。
            TestSuiteRegistry.AddGameExtra(210, "[GameFlow] warnings", false, "[GameFlow] ", 3,
                "SdkSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddGameExtra(220, "[GameFlow] errors", true, "[GameFlow] ", 4,
                "SdkSmokeTest", TestExtraBucket.Suites);
            // LoginEntry 和 SdkAccountWatcher 在回登录失败两次时各自记一条。
            TestSuiteRegistry.AddGameExtra(230, "[Login] errors", true, "[Login] ", 2,
                "SdkSmokeTest", TestExtraBucket.Suites);
            // LoginSmokeTest 在服务器等 SDK 验证的结果时断开连接，测重连后只进一次游戏。
            TestSuiteRegistry.AddGameExtra(240, "[Net] warnings", false, "[Net] ", 1,
                "LoginSmokeTest", TestExtraBucket.Suites);
            // LoginSmokeTest 挂一个会抛异常的 PlayerSession.Began 订阅者，SdkSmokeTest 挂一个会抛异常的 Ended 订阅者。
            TestSuiteRegistry.AddGameExtra(250, "[Session] errors", true, "[Session] ", 2,
                "LoginSmokeTest + SdkSmokeTest", TestExtraBucket.Suites);
            // SdkSmokeTest 测原生桥：一条种类对不上的回复、一次等不到回复的超时、一条没人登记的通知（警告），一条读不了的消息（错误）。
            TestSuiteRegistry.AddGameExtra(260, "[Native] warnings", false, "[Native] ", 3,
                "SdkSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddGameExtra(270, "[Native] errors", true, "[Native] ", 1,
                "SdkSmokeTest", TestExtraBucket.Suites);
            // UiSmokeTest 13 条（不存在的 key 两次、类型不对两次、OnOpen 抛异常、按窗口打开提示层的界面；
            // 加上 SlowOpenLog 的失败三行：不存在的 key、OnOpen 抛异常、类型不对；
            // 加上 SlowOpenBranches 的三行：重开类型不对、_assets 未绑定的 Failed、首开类型不对， G6；
            // 加上 CreateScopeFailure 的建作用域失败， G5）；
            // GrowthLogicSmokeTest 4 条（带类型的界面参数类型不对：再次打开、第一次打开、正在打开时等着的、先开的各一次）。
            // GameplayUiWindowSmokeTest 失败注入（错误 key / OnOpen 抛异常 / 错误类型的死亡与结果窗）另加 4 条 [UI] 错误。
            TestSuiteRegistry.AddGameExtra(290, "[UI] errors", true, "[UI] ", 21,
                "UiSmokeTest + GrowthLogicSmokeTest + GameplayUiWindowSmokeTest", TestExtraBucket.Suites);
            // UiSmokeTest 的 SlowOpenLog 和 SlowOpenBranches：假时钟把测量耗时推到阈值以上，前者 9 行 11 条、后者 7 行 9 条。
            TestSuiteRegistry.AddGameExtra(300, "[UI] slow opens", false, "[UI] Slow open", 20,
                "UiSmokeTest", TestExtraBucket.Suites);
            // UiSmokeTest 故意从外部销毁一个界面（没经过 Close 时打警告）。
            TestSuiteRegistry.AddGameExtra(310, "[UI] destroyed without Close", false, "without Close()", 1,
                "UiSmokeTest", TestExtraBucket.Suites);
            // UiSmokeTest 打开不存在的 key：Addressables 自己先打一条 InvalidKeyException（普通模式、开发者模式、SlowOpenLog 各一次）。
            // UiSmokeTest 三次 + GameplayUiWindowSmokeTest 的 PausePanel 错误 key 失败注入一次。
            TestSuiteRegistry.AddGameExtra(320, "missing UI key (Addressables)", true, "No Location found for Key=Test/MissingPanel", 4,
                "UiSmokeTest + GameplayUiWindowSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddGameExtra(330, "[Loading] errors", true, "[Loading] ", 2,
                "LoadingSmokeTest", TestExtraBucket.Suites);
            // AppUpdateSmokeTest：版本要求取不到 3 次、要更新的提示 1 次（警告），文件内容不对 1 次（错误）；
            // 起服务器回 NeedUpdate 的 Editor/开发例外路径走 ResolveNeedUpdateAsync，会再记一次取不到版本要求的结果（第 5 条警告）。
            TestSuiteRegistry.AddGameExtra(340, "[Update] warnings", false, "[Update] ", 5,
                "AppUpdateSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddGameExtra(350, "[Update] errors", true, "[Update] ", 1,
                "AppUpdateSmokeTest", TestExtraBucket.Suites);
            // UiSmokeTest 故意显示两个字体里都没有的字（缺字警告）。
            TestSuiteRegistry.AddGameExtra(360, "[UI] missing glyph", false, "[UI] Missing glyph", 1,
                "UiSmokeTest", TestExtraBucket.Suites);
            // DailyRewardLogicSmokeTest 故意让表格的天数和卡片数对不上（错误）、到 0 以后不给新状态（警告两次：一直走帧的、切后台回来以后的、补充 B16）。
            TestSuiteRegistry.AddGameExtra(390, "[DailyReward] errors", true, "[DailyReward] ", 1,
                "DailyRewardLogicSmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddGameExtra(400, "[DailyReward] warnings", false, "[DailyReward] ", 2,
                "DailyRewardLogicSmokeTest", TestExtraBucket.Suites);
            // TablesSmokeTest 故意找两个不存在的 key、Reset 阶段清掉以后同一个 key 再找一次。
            TestSuiteRegistry.AddGameExtra(420, "[Table] errors", true, "[Table] ", 3,
                "TablesSmokeTest", TestExtraBucket.Suites);
            // TextSmokeTest 故意用不存在的 key、少给参数、切到没上线的语言（各一次）。
            TestSuiteRegistry.AddGameExtra(430, "[Text] errors", true, "[Text] ", 3,
                "TextSmokeTest", TestExtraBucket.Suites);
            // TextSmokeTest 故意把很长的文字放进很小的框。
            TestSuiteRegistry.AddGameExtra(440, "[UI] text overflow", false, "[UI] Text overflow", 1,
                "TextSmokeTest", TestExtraBucket.Suites);
            // InputSmokeTest 故意按不认识的名字取动作。
            TestSuiteRegistry.AddGameExtra(450, "[Input] errors", true, "[Input] ", 1,
                "InputSmokeTest", TestExtraBucket.Suites);
            // QualitySmokeTest 故意绕过入口切 Quality 等级（错误）、存档里放一个不存在的档（警告）。
            TestSuiteRegistry.AddGameExtra(460, "[Quality] errors", true, "[Quality] ", 1,
                "QualitySmokeTest", TestExtraBucket.Suites);
            TestSuiteRegistry.AddGameExtra(470, "[Quality] warnings", false, "[Quality] ", 1,
                "QualitySmokeTest", TestExtraBucket.Suites);
        }
    }
}
