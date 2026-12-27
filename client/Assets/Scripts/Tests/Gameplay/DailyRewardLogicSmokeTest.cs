using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.DailyReward;
using JunoFramework.Gameplay.DailyReward.Service;
using JunoFramework.Generated.DailyReward;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 DailyRewardLogic 组：用假的界面、服务和时钟测签到窗口的逻辑和签到表，不加载界面、不连服务器。
    /// 签到窗口的逻辑类（DailyRewardWindowLogic）用假的界面、假的签到服务、假的时钟测，不加载预制体、不连服务器：
    /// 表格（5 天、金币图）；没登录；今天能领；点领取、请求在路上锁住；领到以后倒计时（只在秒数变了时改字）；到 0 停在 00:00:00、不自己换天、
    /// 太久没收到新状态打一次警告；服务器推来新的一天；一轮领完；领到时窗口开着才播音效（别的玩家的不播）；换语言；关了以后不再刷新、不再发请求；
    /// 表格的天数和卡片数对不上；倒计时的格式；签到状态的几个算法。Run Smoke Tests 自动跑。
    /// 预期的额外日志：1 条 [DailyReward] 错误（天数和卡片数对不上）、2 条 [DailyReward] 警告（到 0 以后太久没收到新状态：一直走帧的、切后台回来以后的）。所有平台 18 项。
    /// </summary>
    public class DailyRewardLogicSmokeTest : MonoBehaviour
    {
        const string Tag = "[DailyRewardLogicSmokeTest]";

        sealed class FakeView : IDailyRewardWindowView
        {
            public event Action ClaimClicked;
            public int Cards = 5;
            public int TitleCalls;
            public TextKey Title;
            public readonly DailyRewardCardLook?[] Looks = new DailyRewardCardLook?[8];
            public readonly bool[] Hidden = new bool[8];
            public DailyRewardButtonLook Button;
            public string Countdown;
            public int ButtonCalls;
            public int Sounds;

            public int CardCount => Cards;
            public void Click() => ClaimClicked?.Invoke();

            public void ShowTitle(TextKey title)
            {
                TitleCalls++;
                Title = title;
            }

            public void ShowCard(int index, DailyRewardDay day, DailyRewardCardLook look)
            {
                Looks[index] = look;
                Hidden[index] = false;
            }

            public void HideCard(int index) => Hidden[index] = true;

            public void ShowButton(DailyRewardButtonLook look, string countdown)
            {
                ButtonCalls++;
                Button = look;
                Countdown = countdown;
            }

            public void PlayClaimedSound() => Sounds++;

            /// <summary>前 n 张卡片的样子，比如 "CTFFF"（C 领过、T 今天、F 以后）。</summary>
            public string LooksText(int n = 5)
            {
                var chars = new char[n];
                for (int i = 0; i < n; i++) chars[i] = Looks[i] == DailyRewardCardLook.Claimed ? 'C' : Looks[i] == DailyRewardCardLook.Today ? 'T' : Looks[i] == DailyRewardCardLook.Future ? 'F' : '?';
                return new string(chars);
            }
        }

        sealed class FakeService : IDailyRewardService
        {
            public readonly ObservableValue<DailyRewardState> StateValue = new ObservableValue<DailyRewardState>(null, "FakeDaily.State");
            public readonly ObservableValue<bool> BusyValue = new ObservableValue<bool>(false, "FakeDaily.Busy");
            public int Claims;

            public IReadOnlyObservableValue<DailyRewardState> State => StateValue;
            public IReadOnlyObservableValue<bool> Busy => BusyValue;

            public int Claim()
            {
                Claims++;
                BusyValue.Value = true;
                return Claims;
            }

            public bool TakeAutoOffer() => false;

            /// <summary>像真的服务那样：结果回来时先改状态、再清"忙"。</summary>
            public void Settle(DailyRewardState state)
            {
                StateValue.Value = state;
                BusyValue.Value = false;
            }
        }

        FakeView _view;
        FakeService _service;
        ObservableValue<PlayerInfo> _player;
        CancellationTokenSource _lifetime;
        DailyRewardWindowLogic _logic;
        double _now = 1000;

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
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first (services and the tables are needed)");
                    return;
                }
                Table();
                CreateLogic();
                NotLoggedIn();
                CanClaim();
                ClaimAndBusy();
                Countdown();
                AtZeroWaitsForTheServer();
                NewDayFromTheServer();
                FullCycle();
                Sound();
                await LanguageChange();
                AfterClose();
                Mismatch();
                Formats();

                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                _lifetime?.Cancel();
                _lifetime?.Dispose();
                Destroy(gameObject);
            }
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);

        DailyRewardState State(int claimed, bool today, double secondsLeft) => new DailyRewardState(claimed, today, _now + secondsLeft);

        void Table()
        {
            Debug.Log($"{Tag} -- Table");
            var days = DailyRewardDay.FromTable();
            bool ok = days.Count == 5;
            for (int i = 0; ok && i < 5; i++) ok = days[i].Day == i + 1 && days[i].Icon == (i < 2 ? RewardIcon.Coin : RewardIcon.CoinStack);
            Check(ok, $"the table DailyReward.TbDailyReward has days 1-5 in order, one coin on days 1-2 and a stack on days 3-5 ({days.Count} day(s))");
        }

        void CreateLogic()
        {
            _view = new FakeView();
            _service = new FakeService();
            _player = new ObservableValue<PlayerInfo>(null, "FakePlayer");
            _lifetime = new CancellationTokenSource();
            _logic = new DailyRewardWindowLogic(_view, _service, _player, DailyRewardDay.FromTable(), () => _now, _lifetime.Token);
            _logic.SetTitle(default);
        }

        void NotLoggedIn()
        {
            Debug.Log($"{Tag} -- NotLoggedIn");
            Check(_view.LooksText() == "FFFFF" && _view.Button == DailyRewardButtonLook.NotLoggedIn && _view.TitleCalls == 1 && _view.Title.IsEmpty,
                $"not logged in: all five cards look like later days, the button says 'not logged in', the default title ({_view.LooksText()}, {_view.Button})");
            _view.Click();
            Check(_service.Claims == 0, "clicking claim while not logged in sends nothing");
        }

        void CanClaim()
        {
            Debug.Log($"{Tag} -- CanClaim");
            _service.StateValue.Value = State(0, false, 3600);
            _player.Value = new PlayerInfo("daily-1", "test", "Tester", 1, false);
            Check(_view.LooksText() == "TFFFF" && _view.Button == DailyRewardButtonLook.Claim,
                $"a new player: day 1 glows, the rest are later days, the button is yellow and can be clicked ({_view.LooksText()}, {_view.Button})");
        }

        void ClaimAndBusy()
        {
            Debug.Log($"{Tag} -- ClaimAndBusy");
            _view.Click();
            bool busy = _view.Button == DailyRewardButtonLook.Busy && _view.LooksText() == "TFFFF";
            _view.Click();
            Check(_service.Claims == 1 && busy, "clicking claim sends one request; while it is on its way the button cannot be clicked (looks the same) and a second click sends nothing");
        }

        void Countdown()
        {
            Debug.Log($"{Tag} -- Countdown");
            _service.Settle(State(1, true, 3661));
            bool afterClaim = _view.LooksText() == "CFFFF" && _view.Button == DailyRewardButtonLook.Countdown && _view.Countdown == "01:01:01";
            Check(afterClaim, $"after claiming: day 1 claimed, the others later days, the button is grey with the countdown ({_view.LooksText()}, {_view.Button} {_view.Countdown})");
            int calls = _view.ButtonCalls;
            _now += 0.4;
            _logic.Tick(_now);
            bool same = _view.ButtonCalls == calls;
            _now += 0.6;
            _logic.Tick(_now);
            Check(same && _view.ButtonCalls == calls + 1 && _view.Countdown == "01:01:00",
                $"the countdown text changes only when the shown second changes ({_view.Countdown})");
        }

        void AtZeroWaitsForTheServer()
        {
            Debug.Log($"{Tag} -- AtZeroWaitsForTheServer");
            var state = _service.State.Value;
            _now = state.ResetAt + 0.5;
            _logic.Tick(_now);
            Check(_view.Countdown == "00:00:00" && _view.Button == DailyRewardButtonLook.Countdown && _view.LooksText() == "CFFFF" && _service.Claims == 1,
                "at 0 the countdown stops at 00:00:00 and nothing changes by itself (no new day, no request): it waits for the server's full sync");
            int warnings = 0;
            Application.LogCallback onLog = (message, _, type) =>
            {
                if (type == LogType.Warning && message.Contains("[DailyReward] The countdown reached 0")) warnings++;
            };
            Application.logMessageReceived += onLog;
            try
            {
                // 一帧一帧地走（每帧 0.5 秒）：10 秒从看到 0 的那一帧算
                double zeroAt = _now;
                Frames(zeroAt + DailyRewardWindowLogic.StuckWarnSeconds - 1);
                int before = warnings;
                Frames(zeroAt + DailyRewardWindowLogic.StuckWarnSeconds + 6);
                Check(before == 0 && warnings == 1, $"no new state {DailyRewardWindowLogic.StuckWarnSeconds:0} s after 0: one [DailyReward] warning (once per state; {warnings})");

                // 切后台（中间 30 秒没走帧）以后回来：恢复会话的全量还在路上，回来的那一帧不误报，10 秒重新算
                _service.StateValue.Value = State(1, true, 1);
                Frames(_now + 2);
                int beforeGap = warnings;
                _now += 30;
                _logic.Tick(_now);
                bool quietAfterGap = warnings == beforeGap;
                Frames(_now + DailyRewardWindowLogic.StuckWarnSeconds - 1);
                bool quietBefore10 = warnings == beforeGap;
                Frames(_now + 2);
                Check(quietAfterGap && quietBefore10 && warnings == beforeGap + 1,
                    $"after a gap with no frames (back from the background) the {DailyRewardWindowLogic.StuckWarnSeconds:0} s start again: no warning on the first frame back, one after {DailyRewardWindowLogic.StuckWarnSeconds:0} s of frames");
            }
            finally
            {
                Application.logMessageReceived -= onLog;
            }
        }

        /// <summary>一帧一帧地走到 until（每帧 0.5 秒），每帧调一次 Tick。</summary>
        void Frames(double until)
        {
            while (_now < until)
            {
                _now += 0.5;
                _logic.Tick(_now);
            }
        }

        void NewDayFromTheServer()
        {
            Debug.Log($"{Tag} -- NewDayFromTheServer");
            _service.StateValue.Value = State(1, false, 86400);
            Check(_view.LooksText() == "CTFFF" && _view.Button == DailyRewardButtonLook.Claim,
                $"the server's full sync for the new day: day 1 claimed, day 2 glows, the button is yellow again ({_view.LooksText()}, {_view.Button})");
        }

        void FullCycle()
        {
            Debug.Log($"{Tag} -- FullCycle");
            _service.StateValue.Value = State(5, true, 100);
            bool done = _view.LooksText() == "CCCCC" && _view.Button == DailyRewardButtonLook.Countdown;
            _service.StateValue.Value = State(0, false, 86400);
            Check(done && _view.LooksText() == "TFFFF" && _view.Button == DailyRewardButtonLook.Claim,
                $"the day a cycle is done all five are claimed with the countdown; the next day starts again at day 1 ({_view.LooksText()})");
        }

        void Sound()
        {
            Debug.Log($"{Tag} -- Sound");
            var state = State(1, true, 100);
            EventBus.Global.Publish(new DailyRewardClaimedEvent("someone-else", 1, 1, 50, state));
            int other = _view.Sounds;
            EventBus.Global.Publish(new DailyRewardClaimedEvent("daily-1", 2, 1, 50, state));
            Check(other == 0 && _view.Sounds == 1, "a claim of the current player plays the coin sound while the window is open; another player's does not");
        }

        async UniTask LanguageChange()
        {
            Debug.Log($"{Tag} -- LanguageChange");
            int titles = _view.TitleCalls, buttons = _view.ButtonCalls;
            string before = GameText.Language;
            bool switched = GameText.SetLanguage(before == "zh" ? "en" : "zh", false);
            await UniTask.NextFrame();
            int titlesAfter = _view.TitleCalls, buttonsAfter = _view.ButtonCalls;
            GameText.SetLanguage(before, false);
            await UniTask.NextFrame();
            Check(switched && titlesAfter > titles && buttonsAfter > buttons, "changing the language shows the title, the cards and the button again (the view formats the texts)");
        }

        void AfterClose()
        {
            Debug.Log($"{Tag} -- AfterClose");
            _service.StateValue.Value = State(0, false, 100);
            _lifetime.Cancel();
            int buttons = _view.ButtonCalls;
            _service.StateValue.Value = State(3, true, 100);
            _logic.Tick(_now + 1);
            _view.Click();
            Check(_view.ButtonCalls == buttons && _view.LooksText() == "TFFFF" && _service.Claims == 1 && !_logic.CanClaim,
                "after the window is closed nothing is refreshed, the countdown stops and clicking sends nothing");
        }

        void Mismatch()
        {
            Debug.Log($"{Tag} -- Mismatch");
            var view = new FakeView();
            var service = new FakeService();
            var player = new ObservableValue<PlayerInfo>(new PlayerInfo("daily-2", "test", "Tester", 1, false), "FakePlayer2");
            service.StateValue.Value = State(1, false, 100);
            var days = new List<DailyRewardDay> { new DailyRewardDay(1, RewardIcon.Coin), new DailyRewardDay(2, RewardIcon.Coin), new DailyRewardDay(3, RewardIcon.CoinStack) };
            int errors = 0;
            Application.LogCallback onLog = (message, _, type) =>
            {
                if (type == LogType.Error && message.Contains("[DailyReward] The window has 5 card(s) but the table")) errors++;
            };
            Application.logMessageReceived += onLog;
            using (var lifetime = new CancellationTokenSource())
            {
                try
                {
                    _ = new DailyRewardWindowLogic(view, service, player, days, () => _now, lifetime.Token);
                }
                finally
                {
                    Application.logMessageReceived -= onLog;
                }
                Check(errors == 1 && view.LooksText(3) == "CTF" && view.Hidden[3] && view.Hidden[4],
                    $"the table has fewer days than the window has cards: one [DailyReward] error, the extra cards hidden ({errors}, {view.LooksText(3)})");
            }
        }

        static void Formats()
        {
            Debug.Log($"{Tag} -- Formats");
            Check(DailyRewardWindowLogic.FormatCountdown(0) == "00:00:00" && DailyRewardWindowLogic.FormatCountdown(59) == "00:00:59"
                  && DailyRewardWindowLogic.FormatCountdown(86399) == "23:59:59" && DailyRewardWindowLogic.FormatCountdown(-3) == "00:00:00",
                "the countdown is hh:mm:ss (never negative)");
            var claimed = new DailyRewardState(2, true, 10);
            var open = new DailyRewardState(2, false, 10);
            Check(claimed.TodayDay == 2 && !claimed.CanClaim && open.TodayDay == 3 && open.CanClaim
                  && Math.Abs(open.SecondsUntilReset(4) - 6) < 1e-9 && open.SecondsUntilReset(12) == 0 && new DailyRewardState(-1, false, 0).ClaimedDays == 0,
                "the state: today's day is the claimed count (claimed) or the next one; seconds until the reset count down to 0 and stay there");
        }
    }
}
