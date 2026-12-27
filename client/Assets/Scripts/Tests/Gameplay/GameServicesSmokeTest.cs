using System;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.DailyReward.Service;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.Service;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 GameServices 组（3a-1 GameServices 可选服务与能力契约）：发布的是能力集合，不是"五项全有或全无"。
    /// 在线启动发布全量（IsPublished/IsReady、HasX、TryGetX、GetX 都按全量）；然后逐个构造子集、用完恢复：
    /// - 无广告：其余四项都在，取广告抛"能力未提供"。
    /// - 无登录 SDK：登录界面回到只有账号密码（LoginEntry.ModeFor(null)），TestEnvironment 不换 SDK，SdkRoleReporter 不报、不抛。
    /// - 无连接：GameplayServices 不建（日志、保持未就绪、getter 抛"尚未就绪"），GameFlow.EndLogin 不去碰连接。
    /// - 无玩家数据：GameplayServices 同样不建。
    /// 另外测 ResetOnLoad 清空后 GetX 与 TryGetX 的行为、未发布/能力未提供两种消息、WhenReady 在发布后触发（含发布后才登记的回调）。
    /// 所有平台 25 项 PASS。结果看 Console 里的 [GameServicesSmokeTest] 日志。预期的额外日志：无（子集跳过的日志是 [Boot] Info）。
    /// </summary>
    public class GameServicesSmokeTest : MonoBehaviour
    {
        const string Tag = "[GameServicesSmokeTest]";
        const int Checks = 25; // 进不了 Boot 场景时其余各项不补 FAIL：这组要真的从在线入口跑才有意义

        GameServiceSet _full;
        NetGrowthService _growth;
        NetDailyRewardService _dailyReward;
        bool _captured;
        bool _gameplayCleared;
        int _checked;

        void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady || !GameServices.IsPublished || !GameplayServices.IsReady)
                {
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first (GameServices and the gameplay services are needed)");
                    return;
                }
                var growth = GameplayServices.Growth as NetGrowthService;
                var dailyReward = GameplayServices.DailyReward as NetDailyRewardService;
                if (growth == null || dailyReward == null)
                {
                    Debug.LogError($"{Tag} FAIL: the gameplay services are not the net implementations this test expects");
                    return;
                }

                _full = GameServices.CurrentSet;
                _growth = growth;
                _dailyReward = dailyReward;
                _captured = true;

                FullSet();
                NoAds();
                ResetClears();
                NoLoginSdk();
                NoNet();
                NoPlayerData();
                RestoreFull();
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                try
                {
                    RestoreQuietly();
                }
                catch (Exception e)
                {
                    Debug.LogError($"{Tag} FAIL: restoring the services failed: {e}");
                }
                if (_checked != Checks) Debug.LogError($"{Tag} FAIL: ran {_checked} checks, expected {Checks}");
                Destroy(gameObject);
            }
        }

        /// <summary>在线入口发布的五项全在，TryGetX 和 GetX 给的是同一批实例。</summary>
        void FullSet()
        {
            Debug.Log($"{Tag} -- FullSet");
            Check(GameServices.IsPublished && GameServices.IsReady && GameServices.HasLogin && GameServices.HasLoginSdk && GameServices.HasAds
                  && GameServices.HasNet && GameServices.HasPlayerData,
                "the online entry publishes all five capabilities");
            Check(GameServices.TryGetLogin(out var login) && ReferenceEquals(login, _full.Login)
                  && GameServices.TryGetLoginSdk(out var sdk) && ReferenceEquals(sdk, _full.LoginSdk)
                  && GameServices.TryGetAds(out var ads) && ReferenceEquals(ads, _full.Ads)
                  && GameServices.TryGetNet(out var net) && ReferenceEquals(net, _full.Net)
                  && GameServices.TryGetPlayerData(out var data) && ReferenceEquals(data, _full.PlayerData),
                "every TryGetX is true and gives the published service");
            Check(ReferenceEquals(GameServices.Login, _full.Login) && ReferenceEquals(GameServices.LoginSdk, _full.LoginSdk)
                  && ReferenceEquals(GameServices.Ads, _full.Ads) && ReferenceEquals(GameServices.Net, _full.Net)
                  && ReferenceEquals(GameServices.PlayerData, _full.PlayerData),
                "every GetX gives the published service");
        }

        /// <summary>无广告的子集：发布后 WhenReady 回调马上跑、看得到这次发布的子集；取广告是"能力未提供"，别的照常。</summary>
        void NoAds()
        {
            Debug.Log($"{Tag} -- NoAds");
            GameServices.ResetOnLoad();
            bool ran = false, sawLogin = false, sawNet = false, sawAds = true;
            GameServices.WhenReady(() =>
            {
                ran = true;
                sawLogin = GameServices.HasLogin;
                sawNet = GameServices.HasNet;
                sawAds = GameServices.HasAds;
            });
            GameServices.Publish(new GameServiceSet
            {
                Login = _full.Login,
                LoginSdk = _full.LoginSdk,
                Net = _full.Net,
                PlayerData = _full.PlayerData,
            });
            Check(ran && sawLogin && sawNet && !sawAds, "WhenReady runs right after Publish and sees the published subset (no ads)");
            Check(GameServices.IsPublished && GameServices.IsReady && GameServices.HasLogin && GameServices.HasLoginSdk && !GameServices.HasAds
                  && GameServices.HasNet && GameServices.HasPlayerData,
                "a subset without ads publishes the other four capabilities");
            Check(GameServices.TryGetLogin(out var login) && ReferenceEquals(login, _full.Login)
                  && GameServices.TryGetLoginSdk(out _) && GameServices.TryGetNet(out _) && GameServices.TryGetPlayerData(out _)
                  && !GameServices.TryGetAds(out var ads) && ads == null,
                "TryGetAds is false and gives null; the other TryGetX are true");
            var adsError = ErrorOf(() => GameServices.Ads);
            Check(adsError != null && adsError.Contains("能力未提供") && adsError.Contains("Ads") && ReferenceEquals(GameServices.Login, _full.Login),
                $"Get Ads says the capability was not provided while Get Login still works ('{adsError}')");
            bool laterRan = false;
            GameServices.WhenReady(() => laterRan = true);
            Check(laterRan, "WhenReady called after Publish runs immediately");
        }

        /// <summary>ResetOnLoad 之后：IsPublished/HasX 全 false，TryGetX 全 false 给 null，GetX 抛"未发布"（不是"能力未提供"）。</summary>
        void ResetClears()
        {
            Debug.Log($"{Tag} -- ResetClears");
            GameServices.ResetOnLoad();
            Check(!GameServices.IsPublished && !GameServices.IsReady && !GameServices.HasLogin && !GameServices.HasLoginSdk && !GameServices.HasAds
                  && !GameServices.HasNet && !GameServices.HasPlayerData,
                "ResetOnLoad clears the published state and every capability");
            Check(!GameServices.TryGetLogin(out var login) && login == null
                  && !GameServices.TryGetLoginSdk(out var sdk) && sdk == null
                  && !GameServices.TryGetAds(out var ads) && ads == null
                  && !GameServices.TryGetNet(out var net) && net == null
                  && !GameServices.TryGetPlayerData(out var data) && data == null,
                "every TryGetX is false and gives null before Publish");
            var messages = new[]
            {
                ErrorOf(() => GameServices.Login),
                ErrorOf(() => GameServices.LoginSdk),
                ErrorOf(() => GameServices.Ads),
                ErrorOf(() => GameServices.Net),
                ErrorOf(() => GameServices.PlayerData),
            };
            Check(Array.TrueForAll(messages, m => m != null && m.Contains("未发布") && !m.Contains("能力未提供")),
                "every GetX before Publish says GameServices was not published (a different message from a missing capability)");
        }

        /// <summary>无登录 SDK 的子集：登录入口/HUD、测试环境、SDK 角色上报都不能去取它。</summary>
        void NoLoginSdk()
        {
            Debug.Log($"{Tag} -- NoLoginSdk");
            GameServices.ResetOnLoad();
            GameServices.Publish(new GameServiceSet
            {
                Login = _full.Login,
                Ads = _full.Ads,
                Net = _full.Net,
                PlayerData = _full.PlayerData,
            });
            Check(GameServices.IsPublished && GameServices.HasLogin && !GameServices.HasLoginSdk && GameServices.HasAds && GameServices.HasNet
                  && GameServices.HasPlayerData,
                "a subset without a login SDK publishes the other four capabilities");
            var sdkError = ErrorOf(() => GameServices.LoginSdk);
            Check(!GameServices.TryGetLoginSdk(out var sdk) && sdk == null && sdkError != null && sdkError.Contains("能力未提供")
                  && sdkError.Contains("LoginSdk"),
                $"Get LoginSdk says the capability was not provided ('{sdkError}')");
            var fake = new FakeLoginSdk();
            Check(LoginEntry.ModeFor(null) == LoginHudMode.Account && LoginEntry.ModeFor(fake) == LoginHudMode.AccountAndSdk,
                "the login HUD falls back to account-only when the run has no login SDK");
            var env = TestEnvironment.Prepare(Tag, null, false, false);
            bool noSwap;
            try
            {
                noSwap = env.LoginSdkBefore == null;
            }
            finally
            {
                env.Restore();
            }
            Check(noSwap, "TestEnvironment does not try to replace the login SDK when the run has none");
            var playerBefore = PlayerSession.Player;
            bool viaSdkBefore = PlayerSession.ViaSdk;
            string reportError = null;
            try
            {
                PlayerSession.Begin(new PlayerInfo("gameservices-subset", "test", "Tester", 1, false), viaSdk: true);
                SdkRoleReporting.ReportLevelUp(2);
            }
            catch (Exception e)
            {
                reportError = e.Message;
            }
            Check(reportError == null, "SdkRoleReporting/SdkRoleReporter does nothing and does not throw without a login SDK");
            if (playerBefore != null) PlayerSession.Begin(playerBefore, viaSdkBefore);
            else PlayerSession.End();
        }

        /// <summary>无连接的子集：GameplayServices 不建、GetX 是"能力未提供"、EndLogin 不去碰连接。</summary>
        void NoNet()
        {
            Debug.Log($"{Tag} -- NoNet");
            GameServices.ResetOnLoad();
            GameServices.Publish(new GameServiceSet
            {
                Login = _full.Login,
                LoginSdk = _full.LoginSdk,
                Ads = _full.Ads,
                PlayerData = _full.PlayerData,
            });
            Check(GameServices.IsPublished && GameServices.IsReady && GameServices.HasLogin && GameServices.HasLoginSdk && GameServices.HasAds
                  && !GameServices.HasNet && GameServices.HasPlayerData,
                "a subset without a connection publishes the other four capabilities and is still ready");
            var netError = ErrorOf(() => GameServices.Net);
            Check(!GameServices.TryGetNet(out var net) && net == null && netError != null && netError.Contains("能力未提供") && netError.Contains("Net"),
                $"Get Net says the capability was not provided ('{netError}')");
            GameplayServices.ResetOnLoad();
            _gameplayCleared = true;
            using (var logs = new SmokeTest.LogScope())
            {
                GameplayServices.Create();
                Check(!GameplayServices.IsReady && ErrorOf(() => GameplayServices.Growth)?.Contains("尚未就绪") == true,
                    "GameplayServices.Create leaves the gameplay services unbuilt without a connection");
                Check(logs.Count("[Boot] Gameplay services not created") == 1 && logs.Count("without Net") == 1,
                    "GameplayServices.Create logs why it skipped the services");
            }
            var playerBefore = PlayerSession.Player;
            bool viaSdkBefore = PlayerSession.ViaSdk;
            string endLoginError = null;
            try
            {
                GameFlow.EndLogin();
            }
            catch (Exception e)
            {
                endLoginError = e.Message;
            }
            if (playerBefore != null) PlayerSession.Begin(playerBefore, viaSdkBefore);
            Check(endLoginError == null, "GameFlow.EndLogin does not touch the connection when Net is not published");
        }

        /// <summary>无玩家数据的子集：GameplayServices 同样不建（日志写明缺的是 PlayerData）。</summary>
        void NoPlayerData()
        {
            Debug.Log($"{Tag} -- NoPlayerData");
            GameServices.ResetOnLoad();
            GameServices.Publish(new GameServiceSet
            {
                Login = _full.Login,
                LoginSdk = _full.LoginSdk,
                Ads = _full.Ads,
                Net = _full.Net,
            });
            Check(GameServices.IsPublished && GameServices.IsReady && GameServices.HasLogin && GameServices.HasLoginSdk && GameServices.HasAds
                  && GameServices.HasNet && !GameServices.HasPlayerData,
                "a subset without player data publishes the other four capabilities and is still ready");
            var dataError = ErrorOf(() => GameServices.PlayerData);
            Check(!GameServices.TryGetPlayerData(out var data) && data == null && dataError != null && dataError.Contains("能力未提供")
                  && dataError.Contains("PlayerData"),
                $"Get PlayerData says the capability was not provided ('{dataError}')");
            using (var logs = new SmokeTest.LogScope())
            {
                GameplayServices.Create();
                Check(!GameplayServices.IsReady && logs.Count("[Boot] Gameplay services not created") == 1 && logs.Count("without PlayerData") == 1,
                    "GameplayServices.Create also skips when PlayerData is missing, and says which dependency is missing");
            }
        }

        /// <summary>恢复在线入口发布的全量服务和原来的游戏层服务实例（重建会重复订阅）。</summary>
        void RestoreFull()
        {
            Debug.Log($"{Tag} -- RestoreFull");
            GameServices.ResetOnLoad();
            GameServices.Publish(_full);
            GameplayServices.DevRestoreServices(_growth, _dailyReward);
            _gameplayCleared = false;
            Check(GameServices.IsPublished && GameServices.HasLogin && GameServices.HasLoginSdk && GameServices.HasAds && GameServices.HasNet
                  && GameServices.HasPlayerData && GameplayServices.IsReady
                  && ReferenceEquals(GameplayServices.Growth, _growth) && ReferenceEquals(GameplayServices.DailyReward, _dailyReward)
                  && ReferenceEquals(GameServices.Login, _full.Login),
                "the original full set and the gameplay service instances are restored");
        }

        /// <summary>异常/提前结束时的兜底：只有拿到了原集合才恢复，别把本来就不在的状态也改掉。</summary>
        void RestoreQuietly()
        {
            if (!_captured) return;
            if (GameServices.IsPublished) GameServices.ResetOnLoad();
            GameServices.Publish(_full);
            if (_gameplayCleared)
            {
                GameplayServices.DevRestoreServices(_growth, _dailyReward);
                _gameplayCleared = false;
            }
        }

        /// <summary>取 GetX 抛出的 InvalidOperationException 的消息；没抛返回 null。别的异常照常往上抛（是真 bug）。</summary>
        static string ErrorOf(Func<object> get)
        {
            try
            {
                get();
                return null;
            }
            catch (InvalidOperationException e)
            {
                return e.Message;
            }
        }

        void Check(bool ok, string message)
        {
            _checked++;
            SmokeTest.Check(Tag, ok, message);
        }
    }
}
