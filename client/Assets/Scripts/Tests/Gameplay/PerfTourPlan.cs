using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.UI;
using JunoFramework.Game.Localization;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.Main;
using JunoFramework.Gameplay.PlayScene;
using JunoFramework.Gameplay.TargetPractice;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 这个游戏的性能巡检清单和预算：走哪些场景和窗口、怎么进、量多久、每段允许花多少时间和内存。
    /// 跑巡检的是 PerfTour。新项目照着写自己的：要走哪些场景和窗口、怎么进、量多久、预算多少。
    /// 走法：登录场景静置 → 空场景（只有相机，量框架常驻的东西本身） → 登录（测试账号） → 主场景静置 30 秒（看周期性分配） →
    /// 第一遍（冷，每处都量）：成长、签到窗口（点主界面的按钮）、演示背包（面板按钮）各打开、静置、关掉，背包自动滚动；打靶（自动射击）；试验场景（测试手柄跑动、转镜头）；
    /// 往返 5 轮（热，只记过渡的用时），每轮回到主场景做一次检查点（回收、卸资源、对象个数、资源包、订阅数、内存、静置 3 秒） →
    /// 最后单独一段探余量：主场景静置、演示背包、打靶（重新开一局，自动射击）、试验场景（跑动）、空场景，每处之间静置冷却；
    /// 自检时空场景再探一遍、多固定忙等 4 ms 当正面对照。结束时删掉测试账号、留在主场景。
    /// 预算按"最低支持 3 GB 内存、单核约为测试机三分之一的入门安卓机（30 帧稳），测试机 60 帧稳"推出来（docs/decisions/performance-and-memory.md 的「结论」）。
    /// </summary>
    public static class PerfTourPlan
    {
        public const string Account = PublicTestAccounts.PerfTour;
        const string Password = PublicTestAccounts.Password;

        public const float SettleSeconds = 1f;
        public const float MeasureSeconds = 6f;
        public const float MainIdleSeconds = 30f;
        public const float LeakIdleSeconds = 3f;
        public const float AfterTransitionSeconds = 1f;
        public const int LeakRounds = 5;
        const float TransitionTimeout = 30f;
        /// <summary>两处余量探测之间静置冷却几秒；打靶那一局剩不到几秒时停探；自检的正面对照多固定忙等几毫秒。</summary>
        const float ProbeCooldownSeconds = 10f;
        const float ProbeMinRoundSeconds = 10f;
        const double SelfCheckExtraMs = 4;

        public const string MainIdle = "Main idle";
        public const string EmptyScene = "Empty scene";

        public static readonly PerfTourBudget Budget = new PerfTourBudget
        {
            FullSpeedMainMs = 10,               // 满频主线程（余量探测）：入门机慢 3 倍还在 30 帧（33 ms）以内；各段的主线程 95 分位降频时被放大，只记录
            RenderP95Ms = 10,
            JankyRatio = 0.01,                  // 卡顿帧（超过 1.5 个目标帧长）不超过 1%
            PeriodicAllocBytesPerSecond = 1024, // 每帧都有的分配为 0；周期性的每秒不超过 1 KB
            SystemMemoryMb = 1024,              // 正式包的峰值（3 GB 的机器上被杀的风险线以下）；开发包的数会多一些
            SceneSwitchSeconds = 2,
            WindowOpenSeconds = 0.3,
            LoginSeconds = 3,
            HeapGrowthMbPerRound = 0.5,
        };

        static readonly Vector2[] FirePoints =
        {
            new Vector2(0.5f, 0.6f), new Vector2(0.35f, 0.7f), new Vector2(0.65f, 0.55f), new Vector2(0.45f, 0.45f), new Vector2(0.6f, 0.75f),
        };

        public static async UniTask RunAsync(PerfTour tour, CancellationToken ct)
        {
            // 测试账号先删干净（上次没跑完留下的）。
            await NetTestCommands.DevCommandAsync(PerfTour.Tag, GameServices.Net, "delete-account", Account);

            if (!PerfTour.InScene(AssetKeys.Scene_Login)) await GameFlow.ReturnToLoginAsync();
            if (PerfTour.InScene(AssetKeys.Scene_Login)) await tour.Measure("Login idle", MeasureSeconds, null, ct);
            else tour.Skip("Login idle", "not in the login scene");

            if (await tour.Transition("Enter empty scene", () => GameFlow.EnterGameplayAsync(AssetKeys.Test_PerfEmpty).Forget(),
                    () => PerfTour.InScene(AssetKeys.Test_PerfEmpty), TransitionTimeout, tour.Budget.SceneSwitchSeconds, ct))
                await tour.Measure(EmptyScene, MeasureSeconds, null, ct);
            // dev-only 工具开销控制：空场景能进就在空场景跑，进不去就在当前场景（登录）跑；普通巡检不带这个参数。
            if (tour.ToolControl) await tour.RunToolControlsAsync(ct);
            await GameFlow.ReturnToLoginAsync();

            if (!await Login(tour, ct))
            {
                tour.Skip("Everything after login", "could not log in (is the dev game server running?)");
                return;
            }
            await tour.Measure(MainIdle, MainIdleSeconds, tour.SelfCheck ? SelfCheckAllocations : (Func<CancellationToken, UniTask>)null, ct);

            tour.Round = 0;
            await RoundAsync(tour, true, ct);
            for (int round = 1; round <= LeakRounds; round++)
            {
                tour.Round = round;
                await RoundAsync(tour, false, ct);
                if (tour.SelfCheck) tour.SelfCheckLeakOne();
                await tour.CheckpointAsync(round, ct);
            }

            await ProbesAsync(tour, ct);
            await NetTestCommands.DevCommandAsync(PerfTour.Tag, GameServices.Net, "delete-account", Account);
        }

        /// <summary>余量探测：放在最后单独一段（探的时候 CPU 压满、发热，夹在中间会弄脏后面的段）。在主场景开始、回到主场景结束。</summary>
        static async UniTask ProbesAsync(PerfTour tour, CancellationToken ct)
        {
            if (!PerfTour.InScene(AssetKeys.Scene_Main))
            {
                tour.Skip("Headroom probes", "not back in the main scene");
                return;
            }
            await tour.ProbeHeadroom(MainIdle, null, null, ct);
            await PerfTour.Wait(ProbeCooldownSeconds, ct);

            var ui = UiManager.Instance;
            DevOverlay.Instance.ClickAction(TestBackpackPanel.DevAction);
            if (await SmokeTest.WaitFor(() => ui.Find(AssetKeys.Test_TestBackpack) is UiPanel p && !p.IsClosed && !ui.IsOpeningWindow, 10f, ct))
            {
                await tour.ProbeHeadroom("Backpack", null, null, ct);
                ui.Find(AssetKeys.Test_TestBackpack).Close();
                await SmokeTest.WaitFor(() => ui.Find(AssetKeys.Test_TestBackpack) == null, 5f, ct);
            }
            else tour.Skip("Backpack headroom", "the backpack did not open");
            await PerfTour.Wait(ProbeCooldownSeconds, ct);

            if (await EnterAsync(AssetKeys.Scene_TargetPractice, () => PressMainButton("Target Practice", ct).Forget(), ct))
            {
                var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
                await tour.ProbeHeadroom("Target practice", AutoFire, () => entry != null && entry.Remaining > ProbeMinRoundSeconds, ct);
                await EnterAsync(AssetKeys.Scene_Main, () => GameFlow.ReturnToMainAsync().Forget(), ct);
            }
            else tour.Skip("Target practice headroom", "could not enter target practice");
            await PerfTour.Wait(ProbeCooldownSeconds, ct);

            if (await EnterAsync(AssetKeys.Test_Sandbox, () => DevOverlay.Instance.ClickAction(SandboxEntry.ActionLabel), ct))
            {
                await tour.ProbeHeadroom("Sandbox", RunAround, null, ct);
                await EnterAsync(AssetKeys.Scene_Main, () => GameFlow.ReturnToMainAsync().Forget(), ct);
            }
            else tour.Skip("Sandbox headroom", "could not enter the sandbox");
            await PerfTour.Wait(ProbeCooldownSeconds, ct);

            if (await EnterAsync(AssetKeys.Test_PerfEmpty, () => GameFlow.EnterGameplayAsync(AssetKeys.Test_PerfEmpty).Forget(), ct))
            {
                var plain = await tour.ProbeHeadroom("Empty scene", null, null, ct);
                if (tour.SelfCheck)
                {
                    await PerfTour.Wait(ProbeCooldownSeconds, ct);
                    var withExtra = await tour.ProbeHeadroom($"Empty scene + {SelfCheckExtraMs:F0} ms", null, null, ct, SelfCheckExtraMs);
                    tour.CheckHeadroomControl(plain, withExtra, SelfCheckExtraMs);
                }
                await EnterAsync(AssetKeys.Scene_Main, () => GameFlow.ReturnToMainAsync().Forget(), ct);
            }
            else tour.Skip("Empty scene headroom", "could not enter the empty scene");
        }

        /// <summary>发起切场景、等它进完（不记进过渡的用时：探余量这一段不量过渡）。</summary>
        static async UniTask<bool> EnterAsync(string key, Action trigger, CancellationToken ct)
        {
            trigger();
            return await SmokeTest.WaitFor(() => PerfTour.InScene(key), TransitionTimeout, ct);
        }

        /// <summary>和玩家一样：在登录界面输入账号密码、点登录（开发服务器上没有的账号会自动建），量到进完主场景。</summary>
        static async UniTask<bool> Login(PerfTour tour, CancellationToken ct)
        {
            var login = Services.Scenes.CurrentEntry as LoginEntry;
            if (login == null || login.Hud == null) return false;
            return await tour.Transition("Login", () =>
            {
                login.Hud.AccountField.text = Account;
                login.Hud.PasswordField.text = Password;
                SmokeTest.PressAsync(login.Hud.LoginButton, ct).Forget();
            }, () => PerfTour.InScene(AssetKeys.Scene_Main), TransitionTimeout, tour.Budget.LoginSeconds, ct);
        }

        /// <summary>一轮：三个窗口、打靶、试验场景，都回到主场景。measure：每处都量一段（第一遍）；否则只记过渡的用时（往返）。</summary>
        static async UniTask RoundAsync(PerfTour tour, bool measure, CancellationToken ct)
        {
            await Window(tour, "Growth window", AssetKeys.UI_GrowthWindow, () => PressMainButton("Growth", ct), measure, null, ct);
            await Window(tour, "Daily reward window", AssetKeys.UI_DailyRewardWindow, () => PressMainButton("Daily Reward", ct), measure, null, ct);
            await Window(tour, "Backpack", AssetKeys.Test_TestBackpack, () => { DevOverlay.Instance.ClickAction(TestBackpackPanel.DevAction); return UniTask.FromResult(true); },
                measure, async panel =>
                {
                    if (panel is TestBackpackPanel backpack)
                    {
                        backpack.SetAutoScroll(true);
                        await tour.Measure("Backpack auto-scroll", MeasureSeconds, null, ct);
                        backpack.SetAutoScroll(false);
                    }
                }, ct);

            if (await tour.Transition("Enter target practice", () => PressMainButton("Target Practice", ct).Forget(),
                    () => PerfTour.InScene(AssetKeys.Scene_TargetPractice), TransitionTimeout, tour.Budget.SceneSwitchSeconds, ct))
            {
                if (measure) await tour.Measure("Target practice", MeasureSeconds, AutoFire, ct);
                await BackToMain(tour, "Target practice back to main", ct);
            }

            if (await tour.Transition("Enter sandbox", () => DevOverlay.Instance.ClickAction(SandboxEntry.ActionLabel),
                    () => PerfTour.InScene(AssetKeys.Test_Sandbox), TransitionTimeout, tour.Budget.SceneSwitchSeconds, ct))
            {
                if (measure) await tour.Measure("Sandbox", MeasureSeconds, RunAround, ct);
                await BackToMain(tour, "Sandbox back to main", ct);
            }

        }

        static async UniTask Window(PerfTour tour, string name, string key, Func<UniTask<bool>> open, bool measure, Func<UiPanel, UniTask> extra, CancellationToken ct)
        {
            var ui = UiManager.Instance;
            bool pressed = false;
            bool opened = await tour.Transition($"Open {name}", () => open().ContinueWith(ok => pressed = ok).Forget(),
                () => ui.Find(key) is UiPanel p && !p.IsClosed && !ui.IsOpeningWindow, 10f, tour.Budget.WindowOpenSeconds, ct);
            if (!opened)
            {
                if (!pressed) tour.Skip($"Open {name}", "the button was not found or could not be clicked");
                return;
            }
            var panel = ui.Find(key);
            if (measure) await tour.Measure(name, MeasureSeconds, null, ct);
            if (measure && extra != null) await extra(panel);
            panel.Close();
            await SmokeTest.WaitFor(() => ui.Find(key) == null, 5f, ct);
            await PerfTour.Wait(0.3f, ct);
        }

        static async UniTask BackToMain(PerfTour tour, string name, CancellationToken ct)
        {
            await tour.Transition(name, () => GameFlow.ReturnToMainAsync().Forget(), () => PerfTour.InScene(AssetKeys.Scene_Main), TransitionTimeout,
                tour.Budget.SceneSwitchSeconds, ct);
        }

        static async UniTask<bool> PressMainButton(string label, CancellationToken ct)
        {
            var hud = (Services.Scenes.CurrentEntry as MainEntry)?.Hud;
            var button = hud != null ? hud.FindButton(label) : null;
            if (button == null)
            {
                Debug.LogError($"{PerfTour.Tag} No main screen button '{label}' (the tour switches the language to English).");
                return false;
            }
            return await SmokeTest.PressAsync(button, ct);
        }

        /// <summary>打靶：每 0.25 秒往几个固定的位置开一枪（打中打不中都行，子弹、特效、对象池都在动）。不分配内存。</summary>
        static async UniTask AutoFire(CancellationToken ct)
        {
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            if (entry == null) return;
            int i = 0;
            while (!ct.IsCancellationRequested && entry != null)
            {
                var p = FirePoints[i++ % FirePoints.Length];
                entry.FireAt(new Vector2(p.x * Screen.width, p.y * Screen.height));
                float next = Time.realtimeSinceStartup + 0.25f;
                while (Time.realtimeSinceStartup < next && !ct.IsCancellationRequested) await UniTask.NextFrame();
            }
        }

        /// <summary>试验场景：加一个测试手柄，左摇杆绕圈跑、右摇杆慢慢转镜头；结束时去掉手柄。</summary>
        static async UniTask RunAround(CancellationToken ct)
        {
            var gamepad = InputSystem.AddDevice<Gamepad>("PerfTourGamepad");
            try
            {
                float start = Time.realtimeSinceStartup;
                while (!ct.IsCancellationRequested)
                {
                    float t = Time.realtimeSinceStartup - start;
                    InputSystem.QueueStateEvent(gamepad, new GamepadState
                    {
                        leftStick = new Vector2(Mathf.Cos(t), Mathf.Sin(t)),
                        rightStick = new Vector2(0.3f, 0f),
                    });
                    await UniTask.NextFrame();
                }
            }
            finally
            {
                if (gamepad != null && gamepad.added) InputSystem.RemoveDevice(gamepad);
            }
        }

        /// <summary>自检：主场景静置时每 2 秒分配 8 KB（应该被标成周期性分配超预算）。</summary>
        static async UniTask SelfCheckAllocations(CancellationToken ct)
        {
            byte[] keep = null;
            while (!ct.IsCancellationRequested)
            {
                keep = new byte[8 * 1024];
                float next = Time.realtimeSinceStartup + 2f;
                while (Time.realtimeSinceStartup < next && !ct.IsCancellationRequested) await UniTask.NextFrame();
            }
            GC.KeepAlive(keep);
        }
    }
}
