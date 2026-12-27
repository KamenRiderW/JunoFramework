using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.Net;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.DailyReward;
using JunoFramework.Gameplay.DailyReward.Service;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.Main;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 DailyReward 组：测每日签到在游戏服务器上的规则和界面上的真实流程。会拨动整台开发服务器的业务时间，默认跳过；只在专用开发服务器上用启动参数（网页为同名网址参数）显式开启后才运行（见 SmokeTestRunner.ServerTimeShiftAllowed）。
    /// 界面功能自动化的试点；设计文档的验收逐条。两部分：
    /// 1. 服务器（自建的连接和事件总线，NetLoginService + NetGrowthService + NetDailyRewardService，不碰正在用的连接）：没登录被拒；新账号第 1 天能领、
    ///    金币 +50（成长的推送跟在后面）；同一天领两次只发一次；拨到第二天（time-skip，服务器推原因 DevTime 的全量）第 2 天 +100；漏签不补；一轮领完从第 1 天重来；
    ///    断线时点领取、重连后只领一次；拨到离换天 3 秒（time-to-switch），先收到 DevTime、到点再收到 TimeSwitch 的全量、变成能领，客户端没发请求；
    ///    开发指令 daily-reset 的推送和结果一样排队、分发前那一刻状态已经是新的。
    /// 2. 真实流程（界面）：登录后今天能领自动弹一次（"要不要弹"用掉以后不再弹；开着别的窗口时不弹；今天领过时登录不弹）；主界面的入口打开；点领取（飘字、金币音效、
    ///    卡片变领过、按钮变灰显示倒计时）；点窗口里的空白处不关、点窗口外面关、再开还是领过；请求在路上按钮锁住、关了窗口结果照样到账、照样提示；
    ///    同一天再领提示"今天已经领过"；开着窗口到了换天自动变成能领；换账号看到新账号的状态。
    ///   **点击都和玩家一样经 EventSystem 的射线**（按钮、入口、关闭、空白处、外面；直接调 onClick 测不出按钮被盖住）。
    /// 中英文、两种屏幕模式不出框由界面适配检查管（设计文档验收第 11 条）。
    /// **要开着本机的游戏服务器（开发模式）**。**会拨动整台服务器的业务时间**（默认跳过，只在专用开发服务器上显式开启）：开始和结束各发一次 time-reset（结束的等它带来的全量分发完）；
    /// 连服务器的冒烟测试一次只跑一个环境。用测试专用的账号，开始和结束时删掉。不挂在场景里：它会切场景。所有平台 24 项。
    /// </summary>
    public class DailyRewardSmokeTest : MonoBehaviour
    {
        const string Tag = "[DailyRewardSmokeTest]";
        const string Account = PublicTestAccounts.Daily;
        const string OtherAccount = PublicTestAccounts.DailyOther;
        const string DirectAccount = PublicTestAccounts.DailyDirect;
        const string OfferAccount = PublicTestAccounts.DailyOffer;
        const string Password = PublicTestAccounts.Password;
        static readonly Regex CountdownPattern = new Regex(@"^\d\d:\d\d:\d\d$");

        /// <summary>故障注入：服务器那部分跑完、业务时间已经拨过之后抛异常，用来验证失败路径也会等清理（不污染全服时间）。只由测试进程设置。</summary>
        internal static bool ThrowAfterTimeSkip;

        UiManager _ui;
        GameConnection _direct;
        GameConnection _offerConnection;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool cleanedUp = false;
            bool reachedServer = false;
            bool autoOpen = DailyRewardPopup.AutoOpenEnabled;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                _ui = UiManager.Instance;
                if (!Services.IsReady || _ui == null || !GameplayServices.IsReady || !(GameplayServices.DailyReward is NetDailyRewardService))
                {
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first (the daily reward service is NetDailyRewardService)");
                    return;
                }
                if (!SmokeTestRunner.ServerTimeShiftAllowed)
                {
                    Check(false, "server time shift is off by default; run this suite alone on a dedicated dev server with -allowServerTimeShift / ?allowServerTimeShift");
                    return;
                }
                await Cleanup();
                reachedServer = true;

                await ServerDirectly();
                if (ThrowAfterTimeSkip)
                {
                    ThrowAfterTimeSkip = false;
                    throw new InvalidOperationException("expected test exception: DailyRewardSmokeTest.ThrowAfterTimeSkip");
                }
                await AutoOpenAfterLogin();
                await OpenAndClaim();
                await BackdropAndReopen();
                await ClaimInFlight();
                await AlreadyClaimedNotice();
                await NoAutoOpenWhenClaimed();
                await NewDayWithWindowOpen();
                await AutoOpenSkippedWithAnotherWindow();
                await SwitchAccount();

                await Cleanup();
                cleanedUp = true;
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                DailyRewardPopup.AutoOpenEnabled = autoOpen;
                foreach (var connection in new[] { _direct, _offerConnection })
                {
                    if (connection == null) continue;
                    connection.Close();
                    connection.Dispose();
                }
                _direct = _offerConnection = null;
                if (_ui != null) _ui.CloseSceneUi();
            }
            // 中途出了异常：时间拨回来、延迟关掉、测试账号删掉；等每一条的回复（真拨过全服时间，不能不等就走）。
            if (!cleanedUp && reachedServer && Services.IsReady)
            {
                Debug.Log($"{Tag} cleanup after the test failed: time-reset, delay 0, delete the test accounts");
                try
                {
                    await Cleanup();
                }
                catch (Exception e)
                {
                    Debug.LogError($"{Tag} FAIL: cleanup after the test failed did not finish ({e.Message})");
                }
            }
            Destroy(gameObject);
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);

        /// <summary>业务时间拨回来（等它带来的全量分发完：不落到下一组）、延迟关掉、测试账号删掉。</summary>
        static async UniTask Cleanup()
        {
            await DevCommand(GameServices.Net, "time-reset");
            await DevCommand(GameServices.Net, "delay", "0");
            foreach (string account in new[] { Account, OtherAccount, DirectAccount, OfferAccount })
                await DevCommand(GameServices.Net, "delete-account", account);
            await UniTask.NextFrame();
            await UniTask.NextFrame();
        }

        // ---- 1. 服务器 ----

        /// <summary>自建的一套：连接、事件总线、玩家数据、登录、成长、签到。</summary>
        sealed class Direct
        {
            public EventBus Bus;
            public NetLoginService Login;
            public NetGrowthService Growth;
            public NetDailyRewardService Daily;
            public readonly List<DailyRewardClaimedEvent> Claimed = new List<DailyRewardClaimedEvent>();
            public readonly List<DailyRewardClaimFailedEvent> Failed = new List<DailyRewardClaimFailedEvent>();
            public readonly List<GrowthChangedEvent> Grants = new List<GrowthChangedEvent>();
            public readonly List<FullSyncReason> Syncs = new List<FullSyncReason>();
            public readonly List<EnterGameEvent> Entered = new List<EnterGameEvent>();

            /// <summary>收到的推送，和分发那一刻签到服务的 State 是不是已经是推送里的那份。</summary>
            public readonly List<(DailyRewardPushedEvent Pushed, bool StateSet)> Pushed = new List<(DailyRewardPushedEvent, bool)>();
        }

        Direct CreateDirect(GameConnection connection, string busName)
        {
            var d = new Direct { Bus = new EventBus(busName) };
            var feed = new PlayerDataFeed();
            d.Login = new NetLoginService(connection, d.Bus, 10f, feed);
            d.Growth = new NetGrowthService(connection, d.Bus, feed);
            d.Daily = new NetDailyRewardService(connection, d.Bus, feed);
            d.Bus.Subscribe<DailyRewardClaimedEvent>(e => d.Claimed.Add(e));
            d.Bus.Subscribe<DailyRewardClaimFailedEvent>(e => d.Failed.Add(e));
            d.Bus.Subscribe<GrowthChangedEvent>(e =>
            {
                if (e.Cause == GrowthRequest.Grant) d.Grants.Add(e);
            });
            d.Bus.Subscribe<PlayerSyncedEvent>(e => d.Syncs.Add(e.Reason));
            d.Bus.Subscribe<EnterGameEvent>(e => d.Entered.Add(e));
            d.Bus.Subscribe<DailyRewardPushedEvent>(e => d.Pushed.Add((e, ReferenceEquals(d.Daily.State.Value, e.State))));
            return d;
        }

        GameConnection NewConnection() =>
            new GameConnection(ConnectionSettings.FromSystemSettings(SystemSettings.Current), new EventBus("DailyRewardTestConnection"),
                log: (type, message) => Debug.Log($"{Tag} (connection log, {type}) {message}")); // 故意的断线不算额外的 [Net] 警告

        async UniTask ServerDirectly()
        {
            Debug.Log($"{Tag} -- ServerDirectly");
            _direct = NewConnection();
            var d = CreateDirect(_direct, "DailyRewardTest");

            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Failed.Count == 1, 10f);
            Check(d.Failed.Count == 1 && d.Failed[0].Reason == DailyRewardFailureReason.NotLoggedIn,
                $"without a logged-in player the server refuses (NotLoggedIn) ({(d.Failed.Count > 0 ? d.Failed[0].Message : _direct.LastError)})");

            d.Login.Login(DirectAccount, Password);
            await SmokeTest.WaitUntil(Tag, () => d.Entered.Count == 1 && d.Daily.State.Value != null, 10f);
            var start = d.Daily.State.Value;
            bool offered = d.Daily.TakeAutoOffer();
            Check(start != null && start.ClaimedDays == 0 && start.CanClaim && start.TodayDay == 1 && offered && !d.Daily.TakeAutoOffer(),
                $"a new player: day 1 can be claimed, the rest not yet; 'open after login' is offered once ({start})");

            // 验收第 2 条：第 1 天 +50，成长的推送跟在后面
            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Claimed.Count == 1 && d.Grants.Count == 1, 10f);
            var claimed = d.Claimed.Count == 1 ? d.Claimed[0] : null;
            Check(claimed != null && claimed.Day == 1 && claimed.Gold == 50 && d.Daily.State.Value.ClaimedToday && d.Daily.State.Value.ClaimedDays == 1 && !d.Daily.Busy.Value,
                $"claiming day 1 gives 50 gold; the state is 'claimed today' and not busy ({claimed})");
            Check(d.Grants.Count == 1 && d.Grants[0].GoldDelta == 50 && d.Growth.Growth.Value?.Gold == 50,
                $"the gold comes as the growth service's own change (cause Grant) right after the reply ({d.Growth.Growth.Value})");

            // 验收第 6 条：同一天领两次只发一次（同一个账号不能同时在两处登录：同一条连接上连发）
            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Failed.Count == 2, 10f);
            await UniTask.Delay(300, DelayType.Realtime);
            Check(d.Failed.Count == 2 && d.Failed[1].Reason == DailyRewardFailureReason.AlreadyClaimed && d.Claimed.Count == 1 && d.Grants.Count == 1
                  && d.Growth.Growth.Value?.Gold == 50 && d.Daily.State.Value.ClaimedToday,
                "claiming twice on the same day: the second is refused (AlreadyClaimed), the gold is given once");

            // 验收第 3 条：拨到第二天
            await NextDay(d, 86400);
            var day2 = d.Daily.State.Value;
            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Claimed.Count == 2 && d.Grants.Count == 2, 10f);
            Check(day2 != null && day2.CanClaim && day2.TodayDay == 2 && d.Claimed.Count == 2 && d.Claimed[1].Day == 2 && d.Claimed[1].Gold == 100
                  && d.Growth.Growth.Value?.Gold == 150,
                $"after time-skip one day (the server pushes a full sync, DevTime) day 2 can be claimed and gives 100 ({day2})");

            // 验收第 4 条：漏签不补
            await NextDay(d, 172800);
            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Claimed.Count == 3, 10f);
            Check(d.Claimed.Count == 3 && d.Claimed[2].Day == 3, "after skipping two days the next claim is day 3 (missed days are not made up or reset)");

            // 验收第 5 条：一轮领完、换天从第 1 天重来
            for (int day = 4; day <= 5; day++)
            {
                await NextDay(d, 86400);
                d.Daily.Claim();
                await SmokeTest.WaitUntil(Tag, () => d.Claimed.Count == day, 10f);
            }
            var done = d.Daily.State.Value;
            await NextDay(d, 86400);
            var fresh = d.Daily.State.Value;
            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Claimed.Count == 6, 10f);
            Check(done != null && done.ClaimedDays == 5 && done.ClaimedToday && fresh != null && fresh.ClaimedDays == 0 && fresh.CanClaim
                  && d.Claimed.Count == 6 && d.Claimed[5].Day == 1,
                $"after five days the cycle is done; the next day starts again at day 1 ({done}; {fresh})");

            // 验收第 9 条：断线时点领取，重连后领上、只发一次
            await NextDay(d, 86400);
            long goldBefore = d.Growth.Growth.Value?.Gold ?? -1;
            _direct.DevDropConnection();
            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Claimed.Count == 7, 15f);
            await UniTask.Delay(500, DelayType.Realtime);
            Check(d.Claimed.Count == 7 && d.Claimed[6].Day == 2 && d.Growth.Growth.Value?.Gold == goldBefore + 100 && _direct.State == ConnectionState.Connected,
                $"claiming while the connection is down: it is sent again after reconnecting and claimed once ({d.Growth.Growth.Value})");

            // 验收第 8 条（服务层）：到了换天由服务器推，客户端不发请求
            int syncs = d.Syncs.Count;
            int requests = _direct.SentRequestCount;
            await DevCommand(_direct, "time-to-switch", "3");
            await SmokeTest.WaitUntil(Tag, () => d.Syncs.Count >= syncs + 1, 10f);
            var beforeSwitch = d.Daily.State.Value;
            double left = beforeSwitch != null ? beforeSwitch.SecondsUntilReset(Time.realtimeSinceStartupAsDouble) : -1;
            await SmokeTest.WaitUntil(Tag, () => d.Syncs.Count >= syncs + 2, 10f);
            Check(d.Syncs.Count >= syncs + 2 && d.Syncs[syncs] == FullSyncReason.DevTime && d.Syncs[syncs + 1] == FullSyncReason.TimeSwitch
                  && beforeSwitch != null && beforeSwitch.ClaimedToday && left > 1 && left <= 3.5 && d.Daily.State.Value.CanClaim
                  && _direct.SentRequestCount == requests + 1, // 只有那条开发指令
                $"time-to-switch 3: first a full sync (DevTime) with about 3 s left, then at the switch another (TimeSwitch) and it can be claimed; the client sent no request ({left:0.0} s)");

            // 推送（开发指令 daily-reset）：和结果一样排进队列，分发前那一刻状态已经是新的
            d.Daily.Claim();
            await SmokeTest.WaitUntil(Tag, () => d.Claimed.Count == 8, 10f);
            await DevCommand(_direct, "daily-reset");
            await SmokeTest.WaitUntil(Tag, () => d.Pushed.Count == 1, 10f);
            var pushed = d.Pushed.Count == 1 ? d.Pushed[0] : default;
            Check(pushed.Pushed != null && pushed.StateSet && pushed.Pushed.State.ClaimedDays == 0 && pushed.Pushed.State.CanClaim && d.Daily.State.Value.CanClaim,
                $"the server's push (dev command daily-reset) is queued like a result: when it is dispatched the state is already the reset one ({(pushed.Pushed != null ? pushed.Pushed.ToString() : "no push")})");
        }

        /// <summary>拨业务时间（整台服务器的；本组只在显式开启时运行），等服务器推的全量（原因 DevTime）分发完。</summary>
        async UniTask NextDay(Direct d, int seconds)
        {
            int syncs = d.Syncs.Count;
            await DevCommand(_direct, "time-skip", seconds.ToString());
            await SmokeTest.WaitUntil(Tag, () => d.Syncs.Count > syncs, 10f);
        }

        // ---- 2. 真实流程 ----

        async UniTask AutoOpenAfterLogin()
        {
            Debug.Log($"{Tag} -- AutoOpenAfterLogin");
            DailyRewardPopup.AutoOpenEnabled = true;
            bool entered = await LoginAs(Account);
            DailyRewardWindow window = null;
            await SmokeTest.WaitFor(() => (window = _ui.Find(AssetKeys.UI_DailyRewardWindow) as DailyRewardWindow) != null, 10f);
            DailyRewardPopup.AutoOpenEnabled = false;
            Check(entered && window != null && window.TitleText == "Daily Reward" && LooksToday(window, 0) && window.ClaimButton.interactable,
                "after logging in with a reward to claim today, the daily reward window opens by itself: day 1 glows, the button can be clicked");
            bool pressed = window != null && await SmokeTest.PressAsync(window.CloseButton);
            await UniTask.NextFrame();
            bool closed = !_ui.IsOpen(AssetKeys.UI_DailyRewardWindow);
            bool again = DailyRewardPopup.TryAutoOpen(destroyCancellationToken);
            Check(pressed && closed && !again && !_ui.IsOpen(AssetKeys.UI_DailyRewardWindow),
                "the close button (clicked through the EventSystem) closes it; asking again (back to the main screen) does not open it a second time");
        }

        async UniTask OpenAndClaim()
        {
            Debug.Log($"{Tag} -- OpenAndClaim");
            var window = await OpenFromMain();
            Check(window != null && window.TitleText == "Daily Reward" && LooksToday(window, 0) && window.ClaimButton.interactable && window.ClaimText == "Claim",
                "the main screen's 'Daily Reward' entry opens the window");
            if (window == null) return;
            bool pressed = await SmokeTest.PressAsync(window.ClaimButton);
            var toast = await WaitForToast("+50 Gold");
            bool coin = GameAudio.CountPlaying("Coin") > 0;
            await SmokeTest.WaitFor(() => GameplayServices.Growth.Growth.Value?.Gold == 50, 5f);
            Check(pressed && toast != null && coin, "clicking Claim (through the EventSystem) shows '+50 Gold' and plays the coin sound (the window is open)");
            Check(window.Card(0).CheckShown && window.Card(0).Background == window.CardSprite(DailyRewardCardLook.Claimed) && window.Card(0).ChestAlpha < 1f
                  && window.ButtonLooksInactive && !window.ClaimButton.interactable && CountdownPattern.IsMatch(window.ClaimText)
                  && GameplayServices.Growth.Growth.Value?.Gold == 50,
                $"after claiming: day 1 looks claimed (faded, checked), the button is grey with the countdown ({window.ClaimText}); the gold is 50");
        }

        async UniTask BackdropAndReopen()
        {
            Debug.Log($"{Tag} -- BackdropAndReopen");
            var window = _ui.Find(AssetKeys.UI_DailyRewardWindow) as DailyRewardWindow;
            var panel = window != null ? window.transform.Find("SafeArea/Panel") as RectTransform : null;
            if (panel == null)
            {
                Check(false, "the daily reward window is open (with SafeArea/Panel)");
                return;
            }
            // 和玩家点一样走 EventSystem 的射线：面板左下角的空白处（卡片、按钮都不在那）、面板下面的外面
            var inside = SmokeTest.RaycastClick(panel, new Vector2(-190f, -130f));
            await UniTask.NextFrame();
            bool stayed = _ui.IsOpen(AssetKeys.UI_DailyRewardWindow);
            Check(inside == panel.gameObject && stayed, $"clicking a blank spot inside the window does not close it (hit {(inside != null ? inside.name : "nothing")})");
            var backdrop = window.BackdropButton.gameObject;
            var outside = SmokeTest.RaycastClick(panel, new Vector2(0f, -panel.rect.height / 2f - 50f));
            bool outsideIsBackdrop = outside != null && ReferenceEquals(outside, backdrop); // 关掉后会被销毁：比引用，不用 Unity 的 ==
            await UniTask.NextFrame();
            bool closed = !_ui.IsOpen(AssetKeys.UI_DailyRewardWindow);
            var again = await OpenFromMain();
            Check(outsideIsBackdrop && closed && again != null && again.Card(0).CheckShown && again.ButtonLooksInactive,
                "clicking outside the window closes it; opened again it still shows today as claimed");
        }

        async UniTask ClaimInFlight()
        {
            Debug.Log($"{Tag} -- ClaimInFlight");
            var window = _ui.Find(AssetKeys.UI_DailyRewardWindow) as DailyRewardWindow;
            var daily = GameplayServices.DailyReward;
            await DevCommand(GameServices.Net, "time-skip", "86400");
            await SmokeTest.WaitFor(() => daily.State.Value != null && daily.State.Value.CanClaim, 10f);
            bool ready = window != null && window.ClaimButton.interactable && LooksToday(window, 1);
            await DevCommand(GameServices.Net, "delay", "1500");
            int requests = GameServices.Net.SentRequestCount;
            bool pressed = window != null && await SmokeTest.PressAsync(window.ClaimButton);
            await UniTask.NextFrame();
            bool locked = window != null && !window.ClaimButton.interactable && daily.Busy.Value;
            if (window != null) await SmokeTest.PressAsync(window.ClaimButton); // 和玩家一样再点一下：按钮锁着，什么都不发
            int sent = GameServices.Net.SentRequestCount;
            window?.Close();
            await SmokeTest.WaitFor(() => daily.State.Value != null && daily.State.Value.ClaimedToday && !daily.Busy.Value, 10f);
            var toast = await WaitForToast("+100 Gold");
            await SmokeTest.WaitFor(() => GameplayServices.Growth.Growth.Value?.Gold == 150, 5f);
            await DevCommand(GameServices.Net, "delay", "0");
            Check(ready && pressed && locked && sent == requests + 1 && daily.State.Value.ClaimedDays == 2 && GameplayServices.Growth.Growth.Value?.Gold == 150 && toast != null,
                "the next day (time-skip) day 2 glows; while the claim is on its way the button is locked (a second click sends nothing); " +
                "closing the window before the result does not lose it (day 2 claimed, gold 150, '+100 Gold' still shown)");
        }

        /// <summary>验收第 6 条：同一天再领，提示"今天已经领过"（全局提示，窗口关着也有）。按钮这时锁着，直接调服务（别的设备领过、请求重复的那种情况）。</summary>
        async UniTask AlreadyClaimedNotice()
        {
            Debug.Log($"{Tag} -- AlreadyClaimedNotice");
            var daily = GameplayServices.DailyReward;
            daily.Claim();
            var toast = await WaitForToast("Already claimed today. Come back tomorrow.");
            await SmokeTest.WaitFor(() => !daily.Busy.Value, 5f);
            Check(toast != null && daily.State.Value != null && daily.State.Value.ClaimedToday && daily.State.Value.ClaimedDays == 2 && GameplayServices.Growth.Growth.Value?.Gold == 150,
                "claiming again on the same day shows 'Already claimed today. Come back tomorrow.'; nothing else changes");
        }

        /// <summary>验收第 10 条：今天领过时登录不自动弹。</summary>
        async UniTask NoAutoOpenWhenClaimed()
        {
            Debug.Log($"{Tag} -- NoAutoOpenWhenClaimed");
            DailyRewardPopup.AutoOpenEnabled = true;
            bool entered = await LoginAs(Account);
            await UniTask.Delay(TimeSpan.FromSeconds(1.5), DelayType.Realtime); // 主场景的入口在"全部下载"的询问之后才问要不要弹
            bool opened = _ui.IsOpen(AssetKeys.UI_DailyRewardWindow);
            DailyRewardPopup.AutoOpenEnabled = false;
            var state = GameplayServices.DailyReward.State.Value;
            Check(entered && !opened && state != null && state.ClaimedToday,
                "logging in when today's reward was already claimed does not open the daily reward window");
        }

        async UniTask NewDayWithWindowOpen()
        {
            Debug.Log($"{Tag} -- NewDayWithWindowOpen");
            var window = await OpenFromMain();
            if (window == null)
            {
                Check(false, "opened the window again");
                return;
            }
            int requestsBefore = GameServices.Net.SentRequestCount;
            await DevCommand(GameServices.Net, "time-to-switch", "3");
            bool counting = await SmokeTest.WaitFor(() => window.ClaimText.StartsWith("00:00:0"), 5f);
            bool turned = await SmokeTest.WaitFor(() => window.ClaimButton.interactable && LooksToday(window, 2), 8f);
            Check(counting && turned && window.ClaimText == "Claim" && GameServices.Net.SentRequestCount == requestsBefore + 1,
                "with the window open, time-to-switch 3: the countdown shows the last seconds, then the server's full sync turns day 3 claimable; " +
                "the client sent no request (only the dev command)");
            window.Close();
            await UniTask.NextFrame();
        }

        async UniTask AutoOpenSkippedWithAnotherWindow()
        {
            Debug.Log($"{Tag} -- AutoOpenSkippedWithAnotherWindow");
            _offerConnection = NewConnection();
            var d = CreateDirect(_offerConnection, "DailyRewardOfferTest");
            d.Login.Login(OfferAccount, Password);
            await SmokeTest.WaitUntil(Tag, () => d.Entered.Count == 1 && d.Daily.State.Value != null, 10f);
            var growthWindow = await _ui.OpenAsync(AssetKeys.UI_GrowthWindow, default(TextKey));
            DailyRewardPopup.AutoOpenEnabled = true;
            bool opened = DailyRewardPopup.TryAutoOpen(destroyCancellationToken, d.Daily);
            DailyRewardPopup.AutoOpenEnabled = false;
            await UniTask.NextFrame();
            Check(growthWindow != null && !opened && !_ui.IsOpen(AssetKeys.UI_DailyRewardWindow) && !d.Daily.TakeAutoOffer(),
                "logged in with a reward to claim but another window is open: the daily reward window does not open, and the offer is used up");
            growthWindow?.Close();
            await UniTask.NextFrame();
        }

        async UniTask SwitchAccount()
        {
            Debug.Log($"{Tag} -- SwitchAccount");
            var daily = GameplayServices.DailyReward;
            bool before = daily.State.Value != null && daily.State.Value.ClaimedDays >= 2;
            await GameFlow.ReturnToLoginAsync();
            bool cleared = daily.State.Value == null;
            bool entered = await LoginAs(OtherAccount);
            await SmokeTest.WaitFor(() => daily.State.Value != null, 5f);
            var window = await OpenFromMain();
            Check(before && cleared && entered && daily.State.Value != null && daily.State.Value.ClaimedDays == 0 && daily.State.Value.CanClaim
                  && window != null && LooksToday(window, 0),
                "back on the login screen the state is cleared; another account sees its own (day 1 can be claimed)");
            window?.Close();
            await UniTask.NextFrame();
        }

        // ---- 工具 ----

        /// <summary>和玩家一样：在登录界面输入账号密码、点登录，等进主场景。</summary>
        static async UniTask<bool> LoginAs(string account)
        {
            await GameFlow.ReturnToLoginAsync();
            var login = Services.Scenes.CurrentEntry as LoginEntry;
            if (login == null || login.Hud == null) return false;
            login.Hud.AccountField.text = account;
            login.Hud.PasswordField.text = Password;
            if (!await SmokeTest.PressAsync(login.Hud.LoginButton)) return false;
            return await SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);
        }

        /// <summary>和玩家一样：点主界面上的 Daily Reward 按钮。</summary>
        async UniTask<DailyRewardWindow> OpenFromMain()
        {
            var button = ((Services.Scenes.CurrentEntry as MainEntry)?.Hud)?.FindButton("Daily Reward");
            if (button == null || !await SmokeTest.PressAsync(button)) return null;
            DailyRewardWindow window = null;
            await SmokeTest.WaitFor(() => (window = _ui.Find(AssetKeys.UI_DailyRewardWindow) as DailyRewardWindow) != null, 5f);
            return window;
        }

        static bool LooksToday(DailyRewardWindow window, int index) => window.Card(index).Background == window.CardSprite(DailyRewardCardLook.Today);

        async UniTask<Toast> WaitForToast(string text)
        {
            Toast toast = null;
            await SmokeTest.WaitFor(() => (toast = _ui.Find(UiManager.ToastKey) as Toast) != null && toast.VisibleTexts.Contains(text), 5f);
            return toast != null && toast.VisibleTexts.Contains(text) ? toast : null;
        }

        static UniTask<(bool Ok, string Message)> DevCommand(IProtocolConnection connection, string name, params string[] args) =>
            NetTestCommands.DevCommandAsync(Tag, connection, name, args);

        void Update()
        {
            _direct?.Tick();
            _offerConnection?.Tick();
        }
    }
}
