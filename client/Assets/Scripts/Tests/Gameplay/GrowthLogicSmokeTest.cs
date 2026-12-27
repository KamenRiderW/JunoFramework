using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.Growth;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated;
using JunoFramework.Generated.Growth;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 GrowthLogic 组：用假的界面和成长服务测成长窗口的逻辑，再测打开窗口时带的参数类型对不对。
    /// "被动界面 + 逻辑类"的样板。成长窗口的逻辑类（GrowthWindowLogic）用假的界面、假的成长服务测，不加载预制体：
    /// 没登录、金币不够（提示、不发请求）、能买、请求在路上锁住、结果回来解锁、大包的确认（取消、确定、确认时金币变少了）、满级、换语言、
    /// 界面关了以后（确认框之后才回"确定"不买、换语言不刷新）、确认框开着时窗口被关（真的确认框，审查 C1）。
    /// 最后用真的 UI 系统测带类型的打开参数（UiPanel&lt;TArgs&gt;）：按类型打开、已经开着时再打开只换标题、按 object 打开时参数类型不对按打不开处理（不实例化）、
    /// 正在打开时另一处参数不对。经验包的价格用真的表格（Growth.TbExpPack）。Run Smoke Tests 自动跑。
    /// 预期的额外日志：4 条 [UI] 错误（参数类型不对：再次打开、第一次打开、正在打开时等着的、先开的各一次）。所有平台 19 项。
    /// </summary>
    public class GrowthLogicSmokeTest : MonoBehaviour
    {
        const string Tag = "[GrowthLogicSmokeTest]";

        sealed class FakeView : IGrowthWindowView
        {
            public event Action<GrowthPackSlot> PackClicked;
            public int Calls;
            public int TitleCalls;
            public TextKey Title;
            public GrowthState Growth;
            public GrowthWindowHint Hint;
            public readonly Dictionary<GrowthPackSlot, GrowthPackLook> Looks = new Dictionary<GrowthPackSlot, GrowthPackLook>();
            public bool HasClickHandler => PackClicked != null;

            public void Click(GrowthPackSlot slot) => PackClicked?.Invoke(slot);

            public void ShowTitle(TextKey title)
            {
                Calls++;
                TitleCalls++;
                Title = title;
            }

            public void ShowGrowth(GrowthState growth)
            {
                Calls++;
                Growth = growth;
            }

            public void ShowPack(GrowthPackSlot slot, ExpPack pack, GrowthPackLook look)
            {
                Calls++;
                Looks[slot] = look;
            }

            public void ShowHint(GrowthWindowHint hint)
            {
                Calls++;
                Hint = hint;
            }

            public bool Both(GrowthPackLook look) => Looks.TryGetValue(GrowthPackSlot.Small, out var s) && s == look
                                                    && Looks.TryGetValue(GrowthPackSlot.Large, out var l) && l == look;
        }

        sealed class FakeGrowthService : IGrowthService
        {
            public readonly ObservableValue<GrowthState> GrowthValue = new ObservableValue<GrowthState>(null, "FakeGrowth.Growth");
            public readonly ObservableValue<bool> BusyValue = new ObservableValue<bool>(false, "FakeGrowth.Busy");
            public readonly List<string> Bought = new List<string>();

            public IReadOnlyObservableValue<GrowthState> Growth => GrowthValue;
            public IReadOnlyObservableValue<bool> Busy => BusyValue;

            public int BuyExpPack(string packId)
            {
                Bought.Add(packId);
                BusyValue.Value = true;
                return Bought.Count;
            }

            public int StartGameplay(string gameplayId) => 0;
            public int ClaimGameplayReward(string gameplayId, int score) => 0;

            /// <summary>像真的服务那样：结果回来时先改数值、再清"忙"。</summary>
            public void Settle(GrowthState state)
            {
                GrowthValue.Value = state;
                BusyValue.Value = false;
            }
        }

        FakeView _view;
        FakeGrowthService _growth;
        ObservableValue<PlayerInfo> _player;
        readonly List<string> _notices = new List<string>();
        readonly List<string> _confirmTitles = new List<string>();
        UniTaskCompletionSource<bool> _confirm;
        CancellationTokenSource _lifetime;
        GrowthWindowLogic _logic;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady || UiManager.Instance == null || GrowthRules.SmallPack == null || GrowthRules.LargePack == null)
                {
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first (services and the growth tables are needed)");
                    return;
                }

                CreateLogic();
                NotLoggedIn();
                await NotEnoughGold();
                await BuyAndBusy();
                await LargePackConfirm();
                await MaxLevel();
                await LanguageChange();
                await AfterClose();
                await CloseWhileConfirming();
                await TypedOpenArgs();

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

        static ExpPack Small => GrowthRules.SmallPack;
        static ExpPack Large => GrowthRules.LargePack;

        void CreateLogic()
        {
            _view = new FakeView();
            _growth = new FakeGrowthService();
            _player = new ObservableValue<PlayerInfo>(null, "FakePlayer");
            _lifetime = new CancellationTokenSource();
            _logic = new GrowthWindowLogic(_view, _growth, _player, (title, message, ok, ct) =>
            {
                _confirmTitles.Add(title);
                _confirm = new UniTaskCompletionSource<bool>();
                return _confirm.Task;
            }, text => _notices.Add(text), _lifetime.Token);
            _logic.SetTitle(default);
        }

        void LogIn(GrowthState growth)
        {
            _growth.GrowthValue.Value = growth;
            _player.Value = new PlayerInfo("test-1", "test", "Tester", 1, false);
        }

        void NotLoggedIn()
        {
            Debug.Log($"{Tag} -- NotLoggedIn");
            Check(_view.Growth == null && _view.Hint == GrowthWindowHint.NotLoggedIn && _view.Both(GrowthPackLook.Locked) && _view.TitleCalls == 1 && _view.Title.IsEmpty,
                "not logged in: no numbers, the 'not logged in' hint, both packs locked, the default title");
            _view.Click(GrowthPackSlot.Small);
            Check(_growth.Bought.Count == 0 && _notices.Count == 0, "clicking a pack while not logged in does nothing");
        }

        async UniTask NotEnoughGold()
        {
            Debug.Log($"{Tag} -- NotEnoughGold");
            var start = new GrowthState(1, 0, 0);
            LogIn(start);
            Check(_view.Growth == start && _view.Hint == GrowthWindowHint.None && _view.Both(GrowthPackLook.Unaffordable),
                "logging in (bound values change) refreshes the view at once: the numbers, no hint, both packs grey but clickable (0 gold)");
            _view.Click(GrowthPackSlot.Small);
            await UniTask.NextFrame();
            Check(_growth.Bought.Count == 0 && _notices.Count == 1 && _notices[0] == GrowthTexts.NotEnoughGold,
                "clicking a pack without enough gold shows 'not enough gold' and sends no request");
        }

        async UniTask BuyAndBusy()
        {
            Debug.Log($"{Tag} -- BuyAndBusy");
            _growth.GrowthValue.Value = new GrowthState(1, 0, 1000);
            bool usable = _view.Both(GrowthPackLook.Usable);
            _view.Click(GrowthPackSlot.Small);
            await UniTask.NextFrame();
            Check(usable && _growth.Bought.Count == 1 && _growth.Bought[0] == GrowthRules.SmallPackId && _view.Both(GrowthPackLook.Locked)
                  && _view.Hint == GrowthWindowHint.Busy && !_logic.CanBuy,
                "with enough gold the small pack is bought at once; while the request is in flight both packs are locked with the 'busy' hint");

            _view.Click(GrowthPackSlot.Small);
            await UniTask.NextFrame();
            var after = new GrowthState(1, Small.Exp, 1000 - Small.Price);
            int callsBefore = _view.Calls;
            _growth.Settle(after);
            Check(_growth.Bought.Count == 1 && _view.Growth == after && _view.Both(GrowthPackLook.Usable) && _view.Hint == GrowthWindowHint.None
                  && _view.Calls > callsBefore && _logic.CanBuy,
                "clicks while busy are ignored; when the result arrives (numbers, then not busy) the view shows the new numbers and unlocks");
        }

        async UniTask LargePackConfirm()
        {
            Debug.Log($"{Tag} -- LargePackConfirm");
            int bought = _growth.Bought.Count;
            _view.Click(GrowthPackSlot.Large);
            await UniTask.NextFrame();
            bool asking = _confirm != null && _confirmTitles.Count == 1 && _confirmTitles[0] == GrowthWindowLogic.ConfirmTitle && _logic.IsConfirming
                          && _view.Both(GrowthPackLook.Locked);
            _confirm?.TrySetResult(false);
            await UniTask.NextFrame();
            Check(asking && !_logic.IsConfirming && _growth.Bought.Count == bought && _view.Both(GrowthPackLook.Usable),
                "the large pack asks first (packs locked while asking); cancelling buys nothing and unlocks");

            _view.Click(GrowthPackSlot.Large);
            await UniTask.NextFrame();
            _confirm?.TrySetResult(true);
            await UniTask.NextFrame();
            Check(_growth.Bought.Count == bought + 1 && _growth.Bought[bought] == GrowthRules.LargePackId && _growth.Busy.Value,
                "confirming buys the large pack");
            _growth.Settle(new GrowthState(1, Small.Exp, Large.Price + 5));

            int notices = _notices.Count;
            _view.Click(GrowthPackSlot.Large);
            await UniTask.NextFrame();
            _growth.GrowthValue.Value = new GrowthState(1, Small.Exp, Large.Price - 1); // 等确认的时候别的结果回来了，金币变少
            _confirm?.TrySetResult(true);
            await UniTask.NextFrame();
            Check(_growth.Bought.Count == bought + 1 && _notices.Count == notices + 1 && _notices[notices] == GrowthTexts.NotEnoughGold,
                "if the gold dropped below the price while asking, confirming shows 'not enough gold' instead of buying");
        }

        async UniTask MaxLevel()
        {
            Debug.Log($"{Tag} -- MaxLevel");
            _growth.GrowthValue.Value = new GrowthState(GrowthRules.MaxLevel, 0, 100000);
            int bought = _growth.Bought.Count;
            _view.Click(GrowthPackSlot.Small);
            await UniTask.NextFrame();
            Check(_view.Both(GrowthPackLook.Max) && _view.Hint == GrowthWindowHint.MaxLevel && _growth.Bought.Count == bought,
                "at the max level both packs show MAX (not clickable) with the max-level hint; clicking does nothing");
        }

        async UniTask LanguageChange()
        {
            Debug.Log($"{Tag} -- LanguageChange");
            var title = new TextKey("Growth.Title");
            _logic.SetTitle(title);
            int titles = _view.TitleCalls, calls = _view.Calls;
            string before = GameText.Language;
            string other = before == "zh" ? "en" : "zh";
            bool switched = GameText.SetLanguage(other, false);
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            int titlesAfter = _view.TitleCalls, callsAfter = _view.Calls;
            GameText.SetLanguage(before, false);
            await UniTask.NextFrame();
            Check(switched && titlesAfter > titles && callsAfter > calls + 1 && _view.Title.Equals(title),
                "changing the language makes the logic show the title and everything else again (the view formats the texts)");
        }

        async UniTask AfterClose()
        {
            Debug.Log($"{Tag} -- AfterClose");
            _growth.GrowthValue.Value = new GrowthState(1, 0, 1000);
            int bought = _growth.Bought.Count;
            _view.Click(GrowthPackSlot.Large); // 大包：先问，确认框开着
            await UniTask.NextFrame();
            bool asking = _logic.IsConfirming;
            _lifetime.Cancel();
            await UniTask.NextFrame();
            int calls = _view.Calls;
            _growth.GrowthValue.Value = new GrowthState(2, 0, 1000);
            _player.Value = null;
            _view.Click(GrowthPackSlot.Small);
            await UniTask.NextFrame();
            Check(_view.Calls == calls && !_view.HasClickHandler && _growth.GrowthValue.BindingCount == 0 && _growth.BusyValue.BindingCount == 0
                  && _player.BindingCount == 0 && !_logic.CanBuy,
                "after the window closes (lifetime cancelled) the logic unbinds everything, stops listening to clicks and never touches the view again");

            // 审查 B14 ④⑤：界面结束以后，确认框才回"确定"不发请求；换语言不再刷新
            _confirm?.TrySetResult(true);
            string before = GameText.Language;
            GameText.SetLanguage(before == "zh" ? "en" : "zh", false);
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            GameText.SetLanguage(before, false);
            await UniTask.NextFrame();
            Check(asking && _growth.Bought.Count == bought && _view.Calls == calls && !_logic.IsConfirming,
                "a large-pack confirm that answers yes after the window ended buys nothing, and a language change no longer refreshes the closed window");
        }

        /// <summary>
        /// 审查 C1：大包的确认框（真的 UI 系统）开着时，代码关掉了窗口，同一帧玩家点了确定：确认框跟着窗口一起关了（连带关掉上面的），
        /// 逻辑类的生命周期当场结束，不发请求。窗口用测试界面代替（逻辑类挂在它的 Lifetime 上），界面、成长服务用假的。
        /// </summary>
        async UniTask CloseWhileConfirming()
        {
            Debug.Log($"{Tag} -- CloseWhileConfirming");
            var ui = UiManager.Instance;
            ui.CloseSceneUi();
            var host = await ui.OpenAsync<TestUiPanel>(AssetKeys.Test_TestUiWindow, "growth window stand-in");
            var view = new FakeView();
            var growth = new FakeGrowthService();
            var player = new ObservableValue<PlayerInfo>(new PlayerInfo("test-2", "test", "Tester", 1, false), "FakePlayer.C1");
            growth.GrowthValue.Value = new GrowthState(1, 0, 100000);
            var logic = new GrowthWindowLogic(view, growth, player, GrowthWindowLogic.UiConfirm, _ => { }, host.Lifetime);
            view.Click(GrowthPackSlot.Large);
            ConfirmPopup popup = null;
            await SmokeTest.WaitFor(() => (popup = ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup) != null, 5f);
            bool asking = popup != null && logic.IsConfirming && ui.TopWindow == popup;
            host.Close();
            popup?.OkButton.onClick.Invoke(); // 玩家的点击在同一帧到了
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            Check(asking && popup.IsClosed && growth.Bought.Count == 0 && growth.GrowthValue.BindingCount == 0 && !logic.CanBuy && ui.WindowCount == 0,
                "closing the window while its confirm is open closes the confirm with it (the stack above it) and ends the logic at once: an OK in the same frame buys nothing");
        }

        async UniTask TypedOpenArgs()
        {
            Debug.Log($"{Tag} -- TypedOpenArgs (expect 4 [UI] errors)");
            var ui = UiManager.Instance;
            ui.CloseSceneUi();
            var title = new TextKey("Growth.BuyTitle");
            var window = await ui.OpenAsync<GrowthWindow, TextKey>(AssetKeys.UI_GrowthWindow, title);
            Check(window != null && window.Logic != null && window.TitleText == GameText.Get(title),
                "OpenAsync<TPanel, TArgs> opens a typed panel and its OnOpen(TArgs) gets the key (the growth window shows it as the title)");

            // 审查 B14 ①：已经开着时用正确的参数再打开：换标题，逻辑类还是那一个，绑定没有叠一层（OnReopen 默认不再调 OnOpen）
            var logic = window != null ? window.Logic : null;
            var growthValue = GameplayServices.Growth.Growth as ObservableValue<GrowthState>;
            int bindings = growthValue != null ? growthValue.BindingCount : -1;
            var other = new TextKey("Growth.Title");
            var same = await ui.OpenAsync<GrowthWindow, TextKey>(AssetKeys.UI_GrowthWindow, other);
            Check(same == window && window.Logic == logic && window.TitleText == GameText.Get(other) && (growthValue == null || growthValue.BindingCount == bindings),
                $"re-opening it with a new title just changes the title: same logic, no extra bindings ({bindings} → {(growthValue != null ? growthValue.BindingCount : -1)})");
            window.Logic.SetTitle(title);

            bool devMode = DevMode.Enabled;
            DevMode.Enabled = false;
            try
            {
                var reopened = await ui.OpenAsync(AssetKeys.UI_GrowthWindow, "not a text key");
                Check(reopened == null && window != null && ui.IsOpen(AssetKeys.UI_GrowthWindow) && window.TitleText == GameText.Get(title),
                    "re-opening a typed panel with args of the wrong type (as object) fails: null, a [UI] error, OnReopen not called");

                if (window != null) window.Close();
                await UniTask.NextFrame();
                var wrong = await ui.OpenAsync(AssetKeys.UI_GrowthWindow, 42);
                bool noInstance = FindObjectsOfType<GrowthWindow>(true).Length == 0; // 审查 B14 ②：参数不对时不实例化
                await UniTask.NextFrame();
                var byObject = await ui.OpenAsync(AssetKeys.UI_GrowthWindow, (object)title) as GrowthWindow;
                Check(wrong == null && noInstance && byObject != null && byObject.TitleText == GameText.Get(title),
                    "opening it with args of the wrong type fails before creating it (null, a [UI] error); a boxed TextKey through the object path works (main scene entries)");
                if (byObject != null) byObject.Close();
                await UniTask.NextFrame();

                // 审查 B14 ③、B2：正在打开时另一处传错类型——那一处打不开，先开的照常；先开的传错、等着的传对——等着的自己开
                ui.DevSimulateOpenDelay(0.3f);
                var rightTask = ui.OpenAsync<GrowthWindow, TextKey>(AssetKeys.UI_GrowthWindow, title);
                var wrongWhileOpening = ui.OpenAsync(AssetKeys.UI_GrowthWindow, 42);
                ui.DevSimulateOpenDelay(0f);
                var right = await rightTask;
                var wrongResult = await wrongWhileOpening;
                bool firstCase = right != null && wrongResult == null && ui.IsOpen(AssetKeys.UI_GrowthWindow) && right.TitleText == GameText.Get(title);
                if (right != null) right.Close();
                await UniTask.NextFrame();
                ui.DevSimulateOpenDelay(0.3f);
                var wrongFirst = ui.OpenAsync(AssetKeys.UI_GrowthWindow, 42);
                var rightAfterTask = ui.OpenAsync<GrowthWindow, TextKey>(AssetKeys.UI_GrowthWindow, title);
                ui.DevSimulateOpenDelay(0f);
                var wrongFirstResult = await wrongFirst;
                var rightAfter = await rightAfterTask;
                Check(firstCase && wrongFirstResult == null && rightAfter != null && rightAfter.TitleText == GameText.Get(title),
                    "while it is opening, a call with the wrong args fails and the first one opens; when the first call has the wrong args, the waiting one with the right args opens it");
                if (rightAfter != null) rightAfter.Close();
            }
            finally
            {
                DevMode.Enabled = devMode;
                ui.DevSimulateOpenDelay(0f);
            }
        }
    }
}
