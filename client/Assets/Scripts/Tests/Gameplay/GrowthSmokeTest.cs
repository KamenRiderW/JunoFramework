using JunoFramework.Game.Hot;
using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Dev;
using JunoFramework.Dev.Hot;
using JunoFramework.Game.Login;
using JunoFramework.Game.Net;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.PlayScene;
using JunoFramework.Generated;
using JunoFramework.Gameplay.Growth;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Service;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.Main;
using JunoFramework.Gameplay.TargetPractice;
using JunoFramework.Shared;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Growth 组：测成长的升级规则、游戏服务器上的买经验包和领奖，和界面上的真实流程。
    /// 交互成长系统；起连本机的游戏服务器。三部分：
    /// 1. 数值规则（纯函数）：升级所需经验、连升几级、经验带到下一级、满级时多出的经验作废；和服务器共用的规则（SharedRuleCases，服务器的单元测试跑同一组）。
    /// 2. 服务器（自建的连接和事件总线，NetLoginService + NetGrowthService，不碰正在用的连接）：没登录、金币不够、参数不对被拒绝；
    ///    请求排队按顺序处理、不丢、忙不忙（Busy）；奖励由服务器算；timeScale 为 0 时结果照样回来；一局只能领一次；满级；服务器存着数值（新连接再登录还在）；开发者重置；断线恢复、回复丢了重发以后服务器推的全量（原因 Resumed、Replayed）。
    /// 3. 真实流程（通过界面操作）：登录进主场景、状态条；成长窗口（金币不够时灰色能点、飘字不发请求；开发者加金币后自动刷新；请求在路上时锁住、
    ///    关了再开也锁着；大包确认、返回键取消；升级飘字；返回键关窗口）；窗口关着时升级、被拒照样有提示（全局提示处理，第 6 项补充 2）；打靶结算领奖（结算时时间停住、奖励行）、结果回来前离开也不丢；
    ///    满级时按钮不可用；重新登录后数值还在。
    /// 打靶结算的两局（GameplayReward、RewardNotLostWhenLeaving）注入内存假最高分存储（HighScoreTestSupport），
    /// 不写玩家真实的 PlayerPrefs；结束时断言真实 key 跑前跑后一致。
    /// **要开着本机的游戏服务器（开发模式）**：数值用开发指令改（add-gold、set-level、reset-growth），"请求在路上"用开发指令 delay 让服务器晚点回。
    /// 不挂在场景里：它会切场景。用法：从 Boot 启动后 new GameObject("GrowthSmokeTest").AddComponent&lt;GrowthSmokeTest&gt;()
    /// （Run Smoke Tests 会自动跑）；测试结束时停在通用主场景（以测试账号登录，服务器上的账号已删除）。
    /// 用测试专用的账号，开始和结束时用开发指令删掉。结果看 Console 里的 [GrowthSmokeTest] 日志。不应有额外的错误和警告。
    /// </summary>
    public class GrowthSmokeTest : MonoBehaviour
    {
        const string Tag = "[GrowthSmokeTest]";

        const string Account = PublicTestAccounts.Growth;
        const string DirectAccount = PublicTestAccounts.GrowthDirect;
        const string Password = PublicTestAccounts.Password;

        NetGrowthService _growth;
        UiManager _ui;
        GameConnection _direct;
        HighScoreIsolation _highScores;
        bool _manualTick; // 测"结果已经收到、还没分发时会话结束"：自己一帧一帧推进连接

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool autoPause = GameplayEntry.AutoPauseEnabled;
            bool cleanedUp = false;
            GameplayEntry.AutoPauseEnabled = false;
            // 打靶结算会写最高分（本组不测它）：换内存假 store，真实 key 跑前跑后要一样（见 CheckHighScoreIsolation）。
            _highScores = new HighScoreIsolation();
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                _ui = UiManager.Instance;
                if (!Services.IsReady || _ui == null || DevOverlay.Instance == null)
                {
                    Debug.LogError("[GrowthSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }
                _growth = GameplayServices.Growth as NetGrowthService;
                if (_growth == null || !(GameServices.Login is NetLoginService))
                {
                    Debug.LogError("[GrowthSmokeTest] FAIL: the login / growth services are not NetLoginService / NetGrowthService");
                    return;
                }
                await DevCommand(GameServices.Net, "delete-account", Account);
                await DevCommand(GameServices.Net, "delete-account", DirectAccount);

                Rules();
                await ServerDirectly();

                await LoginShowsStatusBar();
                await WindowNotEnoughGold();
                await DevGoldRefreshes();
                await BuySmallLocksButtons();
                await BuyLargeWithConfirm();
                await BackClosesWindow();
                await NoticesWithoutWindow();
                await GameplayReward();
                await RewardNotLostWhenLeaving();
                await MaxLevelDisablesButtons();
                await ReloginKeepsGrowth();
                CheckHighScoreIsolation();

                // 在 DONE 之前清理完：Run Smoke Tests 看到 DONE 就开始下一组，finally 里不能再有要等的事。
                await DevCommand(GameServices.Net, "delete-account", Account);
                cleanedUp = true;
                Debug.Log("[GrowthSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[GrowthSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                if (_direct != null)
                {
                    _direct.Close();
                    _direct.Dispose();
                    _direct = null;
                }
                if (_growth != null && !cleanedUp)
                {
                    // 中途出了异常：服务器那边的延迟关掉、测试账号删掉（不等回复）。
                    GameServices.Net.DevServerCommand("delay", null, "0");
                    GameServices.Net.DevServerCommand("delete-account", null, Account);
                }
                if (_ui != null) _ui.CloseSceneUi();
                GameplayEntry.AutoPauseEnabled = autoPause;
                _highScores?.Dispose();
                Destroy(gameObject);
            }
        }

        // ---- 1. 数值规则 ----

        static void Rules()
        {
            Debug.Log("[GrowthSmokeTest] -- Rules");
            Check(GrowthRules.ExpToNext(1) == 100 && GrowthRules.ExpToNext(19) == 1900 && GrowthRules.ExpToNext(GrowthRules.MaxLevel) == 0,
                "leveling from N to N+1 needs 100 x N exp; none at the max level (20)");

            int level = 1, exp = 10;
            int one = GrowthRules.AddExp(ref level, ref exp, 100);
            bool carry = one == 1 && level == 2 && exp == 10;
            level = 1;
            exp = 0;
            int two = GrowthRules.AddExp(ref level, ref exp, 500);
            bool multi = two == 2 && level == 3 && exp == 200;
            Check(carry && multi, "enough exp levels up and carries the rest over (10 + 100 → Lv.2 10); a lot at once gains several levels (500 → Lv.3 200)");

            level = 19;
            exp = 1850;
            int toMax = GrowthRules.AddExp(ref level, ref exp, 100);
            int atMax = GrowthRules.AddExp(ref level, ref exp, 1000);
            Check(toMax == 1 && atMax == 0 && level == GrowthRules.MaxLevel && exp == 0,
                "reaching the max level discards the rest of the exp (Lv.19 1850 + 100 → Lv.20 0); more exp at the max does nothing");

            var failures = SharedRuleCases.Run();
            Check(failures.Count == 0,
                $"the rules shared with the server (integer math, GrowthMath, AccountName) pass all {SharedRuleCases.Count} cases, the same ones the server's unit tests run{(failures.Count == 0 ? "" : ": " + string.Join("; ", failures))}");
        }

        // ---- 2. 服务器（自建的连接和事件总线）----

        async UniTask ServerDirectly()
        {
            Debug.Log("[GrowthSmokeTest] -- ServerDirectly");
            var bus = new EventBus("GrowthTest");
            // 连接的日志打成这个测试自己的（故意的断线、被踢不算额外的 [Net] 警告；复审）
            _direct = new GameConnection(ConnectionSettings.FromSystemSettings(SystemSettings.Current), bus,
                log: (type, message) => Debug.Log($"{Tag} (connection log, {type}) {message}"));
            var playerData = new PlayerDataFeed();
            var login = new NetLoginService(_direct, bus, 10f, playerData);
            var growth = new NetGrowthService(_direct, bus, playerData);
            var changed = new List<GrowthChangedEvent>();
            var failed = new List<GrowthRequestFailedEvent>();
            var entered = new List<EnterGameEvent>();
            bool busyInHandler = true;
            using var s1 = bus.Subscribe<GrowthChangedEvent>(e =>
            {
                if (NetTestCommands.IsTimeSync(e.SyncReason)) return; // 到点、拨时间推的全量什么时候都可能来：不数
                changed.Add(e);
                busyInHandler = growth.Busy.Value;
            });
            using var s2 = bus.Subscribe<GrowthRequestFailedEvent>(e => failed.Add(e));
            using var s3 = bus.Subscribe<EnterGameEvent>(e => entered.Add(e));
            string tp = GrowthRules.TargetPracticeId;

            growth.BuyExpPack(GrowthRules.SmallPackId);
            await SmokeTest.WaitUntil(Tag, () => failed.Count == 1, 10f);
            Check(failed.Count == 1 && failed[0].Reason == GrowthFailureReason.NotLoggedIn && failed[0].Request == GrowthRequest.BuyExpPack,
                $"without a logged-in player the server rejects the request (NotLoggedIn) ({(failed.Count > 0 ? failed[0].Message : _direct.LastError)})");

            login.Login(DirectAccount, Password);
            await SmokeTest.WaitUntil(Tag, () => entered.Count == 1, 10f);
            var player = entered.Count == 1 ? entered[0].Player : null;
            var start = growth.Growth.Value;
            Check(player != null && player.IsNewPlayer && start != null && start.Level == 1 && start.Exp == 0 && start.Gold == 0,
                $"a new player starts at Lv.1, 0 exp, 0 gold ({player}, {start})");

            growth.BuyExpPack(GrowthRules.SmallPackId);
            growth.BuyExpPack("no-such-pack");
            growth.ClaimGameplayReward("NoSuchGame", 3);
            growth.StartGameplay(tp);
            growth.ClaimGameplayReward(tp, -1);
            growth.ClaimGameplayReward(tp, int.MaxValue);
            await SmokeTest.WaitUntil(Tag, () => failed.Count == 6, 10f);
            Check(failed.Count == 6 && failed[1].Reason == GrowthFailureReason.NotEnoughGold && changed.Count == 0,
                "buying without enough gold is rejected (NotEnoughGold) and changes nothing");
            Check(failed.Count == 6 && failed[2].Reason == GrowthFailureReason.InvalidRequest && failed[3].Reason == GrowthFailureReason.InvalidRequest
                  && failed[4].Reason == GrowthFailureReason.InvalidRequest && failed[5].Reason == GrowthFailureReason.InvalidRequest,
                "an unknown pack, an unknown gameplay, a negative score and a score over the per-round limit are rejected (InvalidRequest)");

            await DevCommand(_direct, "add-gold", "1000");
            await SmokeTest.WaitUntil(Tag, () => changed.Count == 1, 10f);
            GrowthState atUnbusy = null; // "忙"变回 false 那一刻的数值：要已经是最后一个结果的
            using var unbusy = growth.Busy.Bind(busy =>
            {
                if (!busy) atUnbusy = growth.Growth.Value;
            }, CancellationToken.None);
            int first = growth.BuyExpPack(GrowthRules.SmallPackId);
            int second = growth.BuyExpPack(GrowthRules.LargePackId);
            int third = growth.ClaimGameplayReward(tp, 7); // 上面开的那一局（被拒的两次没有消耗它）
            bool busyWhileQueued = growth.Busy.Value;
            await SmokeTest.WaitUntil(Tag, () => changed.Count == 4, 10f);
            bool inOrder = changed.Count == 4 && changed[0].Cause == GrowthRequest.Dev && changed[1].RequestId == first && changed[2].RequestId == second
                           && changed[3].RequestId == third && second > first && third > second;
            var last = changed.Count == 4 ? changed[3].Growth : null;
            Check(busyWhileQueued && inOrder && !busyInHandler && !growth.Busy.Value && last != null && ReferenceEquals(atUnbusy, last),
                "requests sent back to back are all processed in order (none dropped); Busy until the last result, false when its event is dispatched, " +
                "and at that moment the value is already the new one");
            Check(changed.Count == 4 && changed[2].LevelsGained == 1 && changed[2].GoldDelta == -90 && changed[3].GoldDelta == 70
                  && last != null && last.Level == 2 && last.Exp == 10 && last.Gold == 1000 - 10 - 90 + 70,
                $"buying spends gold and adds exp (Lv.2 with 10 carried over); the reward is computed by the server (+70 for 7 hits) ({last})");

            using (var pauseLifetime = new CancellationTokenSource())
            {
                GameTime.Pause("GrowthSmokeTest: results must arrive while the game is paused", pauseLifetime.Token);
                await UniTask.NextFrame();
                bool paused = Time.timeScale == 0f;
                growth.StartGameplay(tp);
                growth.ClaimGameplayReward(tp, 1);
                bool arrived = await SmokeTest.WaitFor(() => changed.Count == 5, 10f);
                pauseLifetime.Cancel();
                Check(paused && arrived && changed[4].GoldDelta == 10, "with timeScale 0 (a finished round) the result still arrives (real-time network)");
            }

            growth.ClaimGameplayReward(tp, 1);
            await SmokeTest.WaitUntil(Tag, () => failed.Count == 7, 10f);
            Check(failed.Count == 7 && failed[6].Reason == GrowthFailureReason.InvalidRequest && changed.Count == 5,
                "a round's reward can be claimed only once: claiming again without starting a new round is rejected");

            await DevCommand(_direct, "set-level", "19", "1850");
            await SmokeTest.WaitUntil(Tag, () => changed.Count == 6, 10f);
            growth.BuyExpPack(GrowthRules.LargePackId);
            await SmokeTest.WaitUntil(Tag, () => changed.Count == 7, 10f);
            growth.BuyExpPack(GrowthRules.SmallPackId);
            await SmokeTest.WaitUntil(Tag, () => failed.Count == 8, 10f);
            var max = changed.Count == 7 ? changed[6].Growth : null;
            Check(max != null && max.Level == GrowthRules.MaxLevel && max.Exp == 0 && max.IsMaxLevel && changed[6].LevelsGained == 1
                  && failed.Count == 8 && failed[7].Reason == GrowthFailureReason.MaxLevel,
                "the purchase that reaches Lv.20 discards the extra exp (Lv.19 1850 + 100); buying at the max level is rejected (MaxLevel)");

            long gold = max != null ? max.Gold : -1;
            _direct.Close();
            login.Login(DirectAccount, Password);
            await SmokeTest.WaitUntil(Tag, () => entered.Count == 2, 10f);
            var again = entered.Count == 2 ? entered[1].Player : null;
            var kept = growth.Growth.Value;
            Check(again != null && !again.IsNewPlayer && again.LoginCount == 2 && kept != null && kept.Level == GrowthRules.MaxLevel && kept.Gold == gold,
                $"the server keeps the growth: logging in again on a new connection brings back the level and gold ({again}, {kept})");

            await DevCommand(_direct, "reset-growth");
            await SmokeTest.WaitUntil(Tag, () => changed.Count == 8, 10f);
            var reset = changed.Count == 8 ? changed[7].Growth : null;
            Check(reset != null && reset.Level == 1 && reset.Exp == 0 && reset.Gold == 0 && changed[7].Cause == GrowthRequest.Dev,
                "the developer reset puts the player back to Lv.1, 0 exp, 0 gold (pushed as a change)");

            // ---- 断线恢复的全量同步；回到登录界面以后的结果作废（B14） ----
            var synced = new List<string>();
            var syncReasons = new List<FullSyncReason>();
            using var s4 = bus.Subscribe<PlayerSyncedEvent>(e =>
            {
                if (NetTestCommands.IsTimeSync(e.Reason)) return;
                var last = changed[changed.Count - 1];
                synced.Add($"{e.Reason} {last.Cause} {last.SyncReason} {growth.Growth.Value}");
                syncReasons.Add(e.Reason);
            });
            int changedBeforeSync = changed.Count;
            _direct.DevDropConnection();
            await SmokeTest.WaitUntil(Tag, () => synced.Count == 1, 10f);
            var afterSync = growth.Growth.Value;
            Check(synced.Count == 1 && changed.Count == changedBeforeSync + 1 && changed[changed.Count - 1].Cause == GrowthRequest.Sync
                  && afterSync != null && afterSync.Level == 1 && afterSync.Gold == 0
                  && synced[0] == $"{FullSyncReason.Resumed} {GrowthRequest.Sync} {FullSyncReason.Resumed} {afterSync}",
                $"after the connection drops and the session resumes, the server's full sync (reason Resumed) sets the value and sends a Sync change (reason Resumed) before PlayerSyncedEvent ({string.Join("; ", synced)})");

            await DevCommand(_direct, "add-gold", "1000");
            await SmokeTest.WaitUntil(Tag, () => changed.Count == changedBeforeSync + 2, 10f);

            // 回复丢了：超时重连、恢复会话（全量，原因 Resumed）→ 原编号重发 → 服务器回缓存的旧回复，再推一次全量（原因 Replayed；第 22 项补充 B13）
            int reasonsBeforeReplay = syncReasons.Count, changedBeforeReplay = changed.Count;
            _direct.DevIgnoreNextReply();
            await DevCommand(_direct, "echo", "replayed");
            await SmokeTest.WaitUntil(Tag, () => syncReasons.Count >= reasonsBeforeReplay + 2, 10f);
            var replayReasons = syncReasons.GetRange(reasonsBeforeReplay, Math.Max(0, syncReasons.Count - reasonsBeforeReplay));
            var lastChange = changed.Count > changedBeforeReplay ? changed[changed.Count - 1] : null;
            Check(replayReasons.Count == 2 && replayReasons[0] == FullSyncReason.Resumed && replayReasons[1] == FullSyncReason.Replayed
                  && lastChange != null && lastChange.Cause == GrowthRequest.Sync && lastChange.SyncReason == FullSyncReason.Replayed && growth.Growth.Value?.Gold == 1000,
                $"a lost reply: the connection is re-established (full sync, reason Resumed), the request is resent and answered from the server's cache, " +
                $"then the server pushes another full sync (reason Replayed) ({string.Join(", ", replayReasons)})");
            var beforeQueued = growth.Growth.Value;
            int changedBeforeQueued = changed.Count, failedBeforeQueued = failed.Count;
            bool queued = false;
            _manualTick = true;
            try
            {
                growth.BuyExpPack(GrowthRules.SmallPackId);
                float deadline = Time.realtimeSinceStartup + 10f;
                while (!queued && Time.realtimeSinceStartup < deadline)
                {
                    _direct.Tick();
                    // 回复到了、结果排进了队列（下一帧才分发）：请求不在等了才算，正好过 0 点时排进来的到点全量不算
                    queued = _direct.PendingCount == 0 && bus.PendingPostCount > 0;
                    if (!queued) await UniTask.Yield();
                }
                _direct.Close(); // 同一帧里回到登录界面：这一次登录结束
            }
            finally
            {
                _manualTick = false;
            }
            await UniTask.DelayFrame(3);
            Check(queued && ReferenceEquals(growth.Growth.Value, beforeQueued) && changed.Count == changedBeforeQueued && failed.Count == failedBeforeQueued
                  && !growth.Busy.Value,
                "a result already received but not yet dispatched when the session ends (back to the login screen in the same frame) is dropped: the value stays, no event, not busy");

            login.Login(DirectAccount, Password);
            await SmokeTest.WaitUntil(Tag, () => entered.Count == 3, 10f);
            int changedBeforeFlight = changed.Count, failedBeforeFlight = failed.Count;
            growth.BuyExpPack(GrowthRules.SmallPackId);
            bool busyInFlight = growth.Busy.Value;
            _direct.Close();
            await UniTask.DelayFrame(3);
            Check(entered.Count == 3 && busyInFlight && !growth.Busy.Value && changed.Count == changedBeforeFlight && failed.Count == failedBeforeFlight,
                "a request still in flight when the session ends is settled (not busy afterwards) and its failure (connection closed) is dropped instead of reported");

            // 被踢（服务器那边结束会话，EndSession 那条）：成长的回复和被踢在同一次推进里处理
            login.Login(DirectAccount, Password);
            await SmokeTest.WaitUntil(Tag, () => entered.Count == 4, 10f);
            var beforeKick = growth.Growth.Value;
            int changedBeforeKick = changed.Count, failedBeforeKick = failed.Count, epochBeforeKick = _direct.SessionEpoch, pendingBeforeKick = bus.PendingPostCount;
            bool kickQueued = false, kickedInSameTick = false;
            _manualTick = true;
            try
            {
                growth.BuyExpPack(GrowthRules.SmallPackId);
                _direct.DevServerCommand("kick", null); // 服务器先回成长的请求、再回这条、最后踢
                await UniTask.Delay(TimeSpan.FromSeconds(2), DelayType.Realtime); // 不推进连接：三条消息都到了
                _direct.Tick(); // 一次处理完：成长的结果排进队列，接着被踢
                kickQueued = bus.PendingPostCount > pendingBeforeKick;
                kickedInSameTick = _direct.State == ConnectionState.Disconnected && !_direct.HasSession;
            }
            finally
            {
                _manualTick = false;
            }
            await UniTask.DelayFrame(3);
            bool sameTick = kickQueued && kickedInSameTick;
            Check(sameTick && ReferenceEquals(growth.Growth.Value, beforeKick) && changed.Count == changedBeforeKick && failed.Count == failedBeforeKick
                  && !growth.Busy.Value && _direct.SessionEpoch != epochBeforeKick,
                sameTick
                    ? "a result received in the same tick as being kicked (the server ended the session) is dropped: the value stays, no event, not busy"
                    : $"(timing, not the logic) the reply and the kick were not handled in one tick (result queued {kickQueued}, kicked {kickedInSameTick})");

            await DevCommand(_direct, "delete-account", DirectAccount);
            _direct.Close();
            _direct.Dispose();
            _direct = null;
        }

        // ---- 3. 真实流程 ----

        async UniTask LoginShowsStatusBar()
        {
            Debug.Log("[GrowthSmokeTest] -- LoginShowsStatusBar");
            await GameFlow.ReturnToLoginAsync();
            var login = Services.Scenes.CurrentEntry as LoginEntry;
            if (login == null || login.Hud == null)
            {
                Check(false, "entered the login scene");
                return;
            }
            login.Hud.AccountField.text = Account;
            login.Hud.PasswordField.text = Password;
            await SmokeTest.PressAsync(login.Hud.LoginButton);
            bool entered = await WaitForMain();
            var status = MainHud()?.Status;
            Check(entered && Current != null && Current.Level == 1 && status != null && status.DetailsVisible
                  && status.PlayerText == $"{Account}    Lv.1" && status.ExpText == "EXP 0 / 100" && status.GoldText == "Gold 0" && status.ExpFill == 0f,
                $"after login the main scene's status bar shows level, exp and gold ('{status?.PlayerText}', '{status?.ExpText}', '{status?.GoldText}')");
        }

        async UniTask WindowNotEnoughGold()
        {
            Debug.Log("[GrowthSmokeTest] -- WindowNotEnoughGold");
            var window = await OpenFromMain();
            Check(window != null && window.TitleText == "Growth" && window.LevelText == "Lv.1" && window.ExpText == "EXP 0 / 100" && window.GoldText == "Gold 0"
                  && window.SmallPackButton.interactable && window.LooksUnaffordable(window.SmallPackButton) && window.LooksUnaffordable(window.LargePackButton),
                "the main scene's Growth button opens the growth window; without gold both packs look greyed out but stay clickable");
            if (window == null) return;

            int requests = GameServices.Net.SentRequestCount;
            await SmokeTest.PressAsync(window.SmallPackButton);
            var toast = await WaitForToast(GrowthTexts.NotEnoughGold);
            Check(toast != null && GameServices.Net.SentRequestCount == requests && !_growth.Busy.Value,
                "clicking a pack without enough gold shows 'Not enough gold.' and sends no request");
        }

        async UniTask DevGoldRefreshes()
        {
            Debug.Log("[GrowthSmokeTest] -- DevGoldRefreshes");
            var window = CurrentWindow();
            DevOverlay.Instance.ClickAction(GrowthDevActions.AddGoldAction);
            await SmokeTest.WaitUntil(Tag, () => Current != null && Current.Gold == 1000 && window.GoldText == "Gold 1,000", 5f);
            var status = MainHud()?.Status;
            Check(window.GoldText == "Gold 1,000" && status != null && status.GoldText == "Gold 1,000" && !window.LooksUnaffordable(window.SmallPackButton)
                  && Current.Gold == 1000,
                "developer panel 'Growth: +1000 Gold': the window, the status bar and the growth service's value all refresh from the pushed change");
        }

        async UniTask BuySmallLocksButtons()
        {
            Debug.Log("[GrowthSmokeTest] -- BuySmallLocksButtons");
            var window = CurrentWindow();
            bool locked, stillLocked;
            GrowthWindow reopened;
            // 服务器晚 1 秒回：保证关窗口、再打开的时候结果还没回来（手机、浏览器上打开窗口可能要几帧）。服务器按顺序处理，不用等这条的回复。
            GameServices.Net.DevServerCommand("delay", null, "1000");
            try
            {
                await SmokeTest.PressAsync(window.SmallPackButton);
                locked = _growth.Busy.Value && !window.SmallPackButton.interactable && !window.LargePackButton.interactable && window.HintText == GrowthWindow.BusyHint;

                window.Close();
                await UniTask.NextFrame();
                reopened = await OpenFromMain();
                stillLocked = reopened != null && _growth.Busy.Value && !reopened.SmallPackButton.interactable;
            }
            finally
            {
                await DevCommand(GameServices.Net, "delay", "0");
            }
            Check(locked && stillLocked, "while a purchase is in flight the pack buttons are locked, also after closing and reopening the window");

            await SmokeTest.WaitUntil(Tag, () => Current.Exp == 10 && reopened != null && reopened.ExpText == "EXP 10 / 100", 5f);
            var status = MainHud()?.Status;
            Check(reopened != null && reopened.SmallPackButton.interactable && reopened.ExpText == "EXP 10 / 100" && reopened.GoldText == "Gold 990"
                  && Mathf.Approximately(reopened.ExpFill, 0.1f) && status != null && status.ExpText == "EXP 10 / 100" && status.GoldText == "Gold 990",
                "when the result arrives the buttons unlock; the window and the status bar show 10 / 100 exp, 990 gold");
        }

        async UniTask BuyLargeWithConfirm()
        {
            Debug.Log("[GrowthSmokeTest] -- BuyLargeWithConfirm");
            var window = CurrentWindow();
            int requests = GameServices.Net.SentRequestCount;
            await SmokeTest.PressAsync(window.LargePackButton);
            var popup = await WaitForConfirm();
            bool asked = popup != null && popup.TitleText == GrowthWindowLogic.ConfirmTitle && popup.MessageText.Contains("90");
            bool cancelled = _ui.HandleBack() && !_ui.IsOpen(UiManager.ConfirmPopupKey);
            await UniTask.NextFrame();
            Check(asked && cancelled && GameServices.Net.SentRequestCount == requests && _ui.IsOpen(AssetKeys.UI_GrowthWindow) && window.LargePackButton.interactable,
                "the large pack asks for confirmation first; the back key cancels it without a request and the window stays");

            await SmokeTest.PressAsync(window.LargePackButton);
            popup = await WaitForConfirm();
            if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
            var toast = await WaitForToast(GrowthTexts.LevelUp(2));
            var status = MainHud()?.Status;
            Check(toast != null && window.LevelText == "Lv.2" && window.ExpText == "EXP 10 / 200" && window.GoldText == "Gold 900"
                  && status != null && status.PlayerText == $"{Account}    Lv.2" && GameServices.Net.SentRequestCount == requests + 1,
                "confirming buys it: level up with the rest carried over (Lv.2, 10 / 200), 'Level up!' toast, the status bar follows");
        }

        async UniTask BackClosesWindow()
        {
            Debug.Log("[GrowthSmokeTest] -- BackClosesWindow");
            await UniTask.NextFrame();
            bool handled = _ui.HandleBack();
            await UniTask.NextFrame();
            Check(handled && !_ui.IsOpen(AssetKeys.UI_GrowthWindow) && !_ui.IsOpen(UiManager.ConfirmPopupKey)
                  && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main,
                "the back key closes the growth window (the window first, the main scene's quit prompt is not shown)");
        }

        /// <summary>
        /// 全局提示处理（第 6 项补充 2）：成长窗口关着时，升级和买经验包被拒照样有提示（原来这两个提示写在窗口里，窗口不开就没有）。
        /// 这时是 Lv.2、10 / 200 经验、900 金币：直接向成长服务买两个大包（210 经验）升到 Lv.3，再买一个不存在的包被拒。
        /// </summary>
        async UniTask NoticesWithoutWindow()
        {
            Debug.Log("[GrowthSmokeTest] -- NoticesWithoutWindow");
            bool windowClosed = !_ui.IsOpen(AssetKeys.UI_GrowthWindow);
            _growth.BuyExpPack(GrowthRules.LargePack.Id);
            _growth.BuyExpPack(GrowthRules.LargePack.Id);
            var levelUp = await WaitForToast(GrowthTexts.LevelUp(3));
            Check(windowClosed && levelUp != null && Current.Level == 3 && !_ui.IsOpen(AssetKeys.UI_GrowthWindow),
                $"with the growth window closed, leveling up still shows '{GrowthTexts.LevelUp(3)}' (the global notice handler)");

            _growth.BuyExpPack("no-such-pack");
            var failed = await WaitForToast(GrowthTexts.PurchaseFailed);
            Check(failed != null && !_ui.IsOpen(AssetKeys.UI_GrowthWindow),
                $"with the growth window closed, a purchase rejected by the server still shows '{GrowthTexts.PurchaseFailed}'");
            _ui.Find(UiManager.ToastKey)?.Close();
            await UniTask.NextFrame();
        }

        async UniTask GameplayReward()
        {
            Debug.Log("[GrowthSmokeTest] -- GameplayReward");
            var entry = await EnterPractice();
            if (entry == null) return;
            await Hit(entry);
            await Hit(entry);
            long goldBefore = Current.Gold;
            entry.EndRoundSoon();
            await SmokeTest.WaitUntil(Tag, () => entry.State == GameplayState.Finished, 2f);
            string ResultReward() => entry.ResultPanel != null ? entry.ResultPanel.RewardText : "";
            bool claiming = entry.State == GameplayState.Finished && Time.timeScale == 0f && entry.RewardRequestId != 0
                            && ResultReward() == GameplayEntry.ClaimingRewardText;
            await SmokeTest.WaitUntil(Tag, () => ResultReward() != GameplayEntry.ClaimingRewardText, 5f);
            Check(claiming && entry.Score == 2 && ResultReward() == "+20 Gold" && Time.timeScale == 0f && Current.Gold == goldBefore + 20,
                $"the round result claims the reward: 'Claiming reward...' while time is stopped, then '+20 Gold' for 2 hits ('{ResultReward()}')");

            await SmokeTest.PressAsync(entry.ResultPanel != null ? entry.ResultPanel.BackButton : null);
            bool back = await WaitForMain();
            var status = MainHud()?.Status;
            Check(back && status != null && status.GoldText == "Gold " + GrowthFormat.Number(goldBefore + 20),
                $"back in the main scene the status bar shows the new gold ('{status?.GoldText}')");
        }

        async UniTask RewardNotLostWhenLeaving()
        {
            Debug.Log("[GrowthSmokeTest] -- RewardNotLostWhenLeaving");
            var entry = await EnterPractice();
            if (entry == null) return;
            await Hit(entry);
            long goldBefore = Current.Gold;
            GameServices.Net.DevServerCommand("delay", null, "1500"); // 服务器晚 1.5 秒回：保证结果在离开之后才回来
            try
            {
                entry.EndRoundSoon();
                await SmokeTest.WaitUntil(Tag, () => entry.State == GameplayState.Finished, 2f);
                bool pending = entry.ResultPanel != null && entry.ResultPanel.RewardText == GameplayEntry.ClaimingRewardText && _growth.Busy.Value;
                bool handled = Services.Ui.HandleBack(); // 结算面板上按返回键 = 回主场景
                await WaitForMain();
                await SmokeTest.WaitUntil(Tag, () => Current.Gold == goldBefore + 10, 5f);
                await UniTask.NextFrame();
                var status = MainHud()?.Status;
                Check(pending && handled && Current.Gold == goldBefore + 10 && status != null
                      && status.GoldText == "Gold " + GrowthFormat.Number(goldBefore + 10),
                    "leaving the result before the reward arrives does not lose it: the growth service's value and the status bar get it later");
            }
            finally
            {
                await DevCommand(GameServices.Net, "delay", "0");
            }
        }

        async UniTask MaxLevelDisablesButtons()
        {
            Debug.Log("[GrowthSmokeTest] -- MaxLevelDisablesButtons");
            await DevCommand(GameServices.Net, "set-level", GrowthRules.MaxLevel.ToString()); // 服务器改完推一次完整的数值
            await SmokeTest.WaitUntil(Tag, () => Current.IsMaxLevel, 5f);
            var window = await OpenFromMain();
            var label = window != null ? window.SmallPackButton.GetComponentInChildren<TMPro.TMP_Text>().text : null;
            var status = MainHud()?.Status;
            Check(window != null && !window.SmallPackButton.interactable && !window.LargePackButton.interactable && label == "MAX"
                  && window.ExpText == "EXP MAX" && window.HintText == GrowthWindow.MaxLevelHint && status != null && status.ExpText == "EXP MAX"
                  && Mathf.Approximately(status.ExpFill, 1f),
                "at the max level both packs are disabled and show MAX; exp shows MAX in the window and the status bar");
            window?.Close();
            await UniTask.NextFrame();
        }

        async UniTask ReloginKeepsGrowth()
        {
            Debug.Log("[GrowthSmokeTest] -- ReloginKeepsGrowth");
            long gold = Current.Gold;
            await GameFlow.ReturnToLoginAsync();
            bool cleared = Current == null && PlayerSession.Player == null;
            var login = Services.Scenes.CurrentEntry as LoginEntry;
            if (login == null || login.Hud == null)
            {
                Check(false, "entered the login scene again");
                return;
            }
            login.Hud.AccountField.text = Account;
            login.Hud.PasswordField.text = Password;
            await SmokeTest.PressAsync(login.Hud.LoginButton);
            bool entered = await WaitForMain();
            var player = PlayerSession.Player;
            Check(cleared && entered && player != null && player.LoginCount == 2 && Current != null && Current.Level == GrowthRules.MaxLevel && Current.Gold == gold
                  && MainHud()?.PlayerText == $"{Account}    Lv.{GrowthRules.MaxLevel}",
                $"back on the login screen the growth is cleared; logging in again brings back the saved level and gold ({player})");
        }

        // ---- 工具 ----

        /// <summary>当前玩家的成长数值（成长服务上的）。</summary>
        static GrowthState Current => GameplayServices.Growth.Growth.Value;

        static MainHud MainHud() => (Services.Scenes.CurrentEntry as MainEntry)?.Hud;

        /// <summary>发开发指令，等回复（没连着会先连上）；失败算一项 FAIL。</summary>
        static UniTask<(bool Ok, string Message)> DevCommand(IProtocolConnection connection, string name, params string[] args) =>
            NetTestCommands.DevCommandAsync(Tag, connection, name, args);

        void Update()
        {
            if (!_manualTick) _direct?.Tick();
        }

        GrowthWindow CurrentWindow() => _ui.Find(AssetKeys.UI_GrowthWindow) as GrowthWindow
                                        ?? throw new InvalidOperationException("The growth window is not open.");

        /// <summary>和玩家一样：点主界面上的 Growth 按钮。</summary>
        async UniTask<GrowthWindow> OpenFromMain()
        {
            var button = MainHud()?.FindButton("Growth");
            if (button == null) return null;
            await SmokeTest.PressAsync(button);
            GrowthWindow window = null;
            await SmokeTest.WaitFor(() => (window = _ui.Find(AssetKeys.UI_GrowthWindow) as GrowthWindow) != null, 5f);
            return window;
        }

        async UniTask<TargetPracticeEntry> EnterPractice()
        {
            EnsureHighScoreIsolation();
            bool ok = await GameFlow.EnterGameplayAsync(AssetKeys.Scene_TargetPractice);
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            if (!ok || entry == null)
            {
                Check(false, "entered the target practice scene");
                return null;
            }
            entry.SpawningEnabled = false;
            return entry;
        }

        void EnsureHighScoreIsolation()
        {
            if (_highScores == null) _highScores = new HighScoreIsolation();
            else _highScores.EnsureInjected();
        }

        /// <summary>
        /// 隔离断言：两局打靶分数只进内存假 store（第一局 2 分写一次，第二局 1 分不覆盖），
        /// 真实 PlayerPrefs key（当前进程所在的根：Editor 或 Windows 包）跑前跑后完全一致。
        /// </summary>
        void CheckHighScoreIsolation()
        {
            var writes = _highScores.Store.Writes;
            Check(writes.Count == 1 && writes[0] == 2 && _highScores.RealKeyUnchanged,
                $"the target practice rounds write only the injected in-memory best score (writes [{string.Join(", ", writes)}]); the real PlayerPrefs key is unchanged: {_highScores.RealKeyUnchanged}");
        }

        static async UniTask Hit(TargetPracticeEntry entry)
        {
            int score = entry.Score;
            var target = entry.SpawnTarget(new Vector3(0f, 2f, 0f), Vector3.zero);
            var screen = entry.Camera.WorldToScreenPoint(target.transform.position);
            entry.FireAt(new Vector2(screen.x, screen.y));
            await SmokeTest.WaitUntil(Tag, () => entry.Score == score + 1, 3f);
        }

        /// <summary>等到这段文字的提示出现（提示层可能同时有好几条）；5 秒内没出现返回 null。</summary>
        async UniTask<Toast> WaitForToast(string text)
        {
            Toast toast = null;
            await SmokeTest.WaitFor(() => (toast = _ui.Find(UiManager.ToastKey) as Toast) != null && toast.VisibleTexts.Contains(text), 5f);
            return toast != null && toast.VisibleTexts.Contains(text) ? toast : null;
        }

        async UniTask<ConfirmPopup> WaitForConfirm()
        {
            ConfirmPopup popup = null;
            await SmokeTest.WaitFor(() => (popup = _ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup) != null, 5f);
            return popup;
        }

        static UniTask<bool> WaitForMain() =>
            SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
