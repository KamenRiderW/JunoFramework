using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.Login;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 AppUpdate 组：测强更检查的版本号比较、版本要求文件的读取和判断，和要更新时的提示、弹框。
    /// 所有平台 25 项：版本号的解析和比较；版本要求文件的解析（坏文件、不认识的字段）、判断；
    /// 启动时实际的检查结果（没有远程 catalog 时 NoRemote，有时从资源服务器取到文件、UpToDate）；取文件的失败处理（服务器上没有、内容不对、
    /// 失败重试、不回话时到时间放弃）和开发包的模拟；Loading 上的提示（有新版本：两个按钮；要更新：一个按钮、收起进度条、停在那里）；
    /// 服务器说"需要更新"之后的弹框（协议不走热更，一律去更新：太旧、不旧又有新内容、取不到版本要求）。打开网址、刷新、取文件都换成假的，不会真的打开商店。
    /// 用法：从 Boot 启动后 new GameObject("AppUpdateSmokeTest").AddComponent&lt;AppUpdateSmokeTest&gt;()（Run Smoke Tests 会自动跑）。
    /// 预期的额外日志：5 条 [Update] 警告（取不到 3 次、要更新 1 次、NeedUpdate 对话框里再取一次仍取不到 1 次）、
    /// 1 条 [Update] 错误（文件内容不对）。
    /// </summary>
    public class AppUpdateSmokeTest : MonoBehaviour
    {
        const string Tag = "[AppUpdateSmokeTest]";
        const string FakeCatalogUrl = "http://update-test.invalid/content/catalog_0.1.0.hash";
        const string FakePolicyUrl = "http://update-test.invalid/content/app_version.json";
        const string UpdateUrl = "https://example.com/junoframework-update-smoke-test";

        LoadingScreen _screen;
        FlakyAssetManager _flaky;
        string _next;
        int _fetches;
        string _opened;
        int _reloads;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            var fetch = AppUpdate.Fetch;
            var openUrl = AppUpdate.OpenUrlAction;
            var reload = AppUpdate.ReloadAction;
            var simulated = AppUpdate.DevSimulatedPolicy;
            var bootStatus = AppUpdate.Status;
            bool finished = false;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                _screen = LoadingScreen.Instance;
                if (!Services.IsReady || _screen == null)
                {
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first");
                    return;
                }
                _next = AppUpdateDevActions.NextVersion(Application.version);
                AppUpdate.OpenUrlAction = url => _opened = url;
                AppUpdate.ReloadAction = () => _reloads++;
                _flaky = new FlakyAssetManager(Services.Assets);

                Versions();
                Policies();
                await BootResult(bootStatus, fetch);
                await FetchFailures();
                await StartupPrompts();
                await NeedUpdateDialogs();
                finished = true;
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                AppUpdate.Fetch = fetch;
                AppUpdate.OpenUrlAction = openUrl;
                AppUpdate.ReloadAction = reload;
                AppUpdate.DevSimulatePolicy(simulated);
                if (_screen != null && _screen.IsVisible) _screen.Hide();
                if (Services.IsReady)
                {
                    Services.Ui.CloseSceneUi(); // 没就绪时 Services.Ui 会抛异常
                    Services.Ui.DevCloseSystem(); // "要更新"的框在系统栈
                }
                try
                {
                    // 检查结果还原成真实的（这一次只打 Info）。要在 DONE 之前等完：SmokeTestRunner 看到 DONE 就开始下一组。
                    if (Services.IsReady) await AppUpdate.CheckAsync(Services.Assets, default);
                }
                catch (Exception e)
                {
                    Debug.LogError($"{Tag} FAIL: restoring the real check threw {e}");
                    finished = false;
                }
                if (finished) Debug.Log($"{Tag} DONE");
                Destroy(gameObject);
            }
        }

        // ---- 版本号、版本要求 ----

        void Versions()
        {
            Debug.Log($"{Tag} -- Versions");
            string[] good = { "1", "1.2", "1.2.3", "1.2.3.4", "0.1.0", "10.0.200" };
            string[] bad = { "", null, "1.", ".1", "1..2", "1.2.3.4.5", "v1", "1.2a", " 1.2", "1.-2", "1.2 " };
            bool goodOk = Array.TrueForAll(good, v => AppVersion.TryParse(v, out _));
            bool badOk = Array.TrueForAll(bad, v => !AppVersion.TryParse(v, out _));
            Check(goodOk && badOk, "1–4 dot-separated numbers parse; empty, extra dots, more than 4 parts, letters and spaces do not");

            bool compare = V("1.2") == V("1.2.0") && V("1.2").GetHashCode() == V("1.2.0").GetHashCode() && V("1.2.0") < V("1.10.0") && V("2") > V("1.99.99")
                           && V("0.1.0") < V("0.1.0.1") && V("0.1.0") <= V("0.1") && V("1.10").ToString() == "1.10";
            Check(compare, "versions compare part by part as numbers, missing parts count as 0 (1.2 == 1.2.0 < 1.10.0)");
        }

        static AppVersion V(string text) => AppVersion.TryParse(text, out var v) ? v : throw new ArgumentException(text);

        void Policies()
        {
            Debug.Log($"{Tag} -- Policies");
            var good = AppVersionPolicy.Parse("{\"minVersion\":\"1.0\",\"latestVersion\":\"1.2.0\",\"updateUrl\":\"https://x\"}", out string goodError);
            Check(good != null && goodError == null && good.minVersion == "1.0" && good.latestVersion == "1.2.0" && good.updateUrl == "https://x",
                $"a valid requirement file parses ({good})");

            bool allBad = true;
            foreach (string json in new[] { "", "not json", "{\"minVersion\":\"x\"}", "{\"latestVersion\":\"1.2.\"}", "{\"minVersion\":\"2.0\",\"latestVersion\":\"1.0\"}" })
            {
                var p = AppVersionPolicy.Parse(json, out string error);
                allBad &= p == null && !string.IsNullOrEmpty(error);
            }
            Check(allBad, "empty, non-JSON, bad version numbers and min > latest are rejected with a reason");

            var future = AppVersionPolicy.Parse("{\"minVersion\":\"1.0\",\"futureField\":3,\"futureObject\":{\"a\":1}}", out string futureError);
            Check(future != null && futureError == null && future.minVersion == "1.0" && future.latestVersion == "",
                "fields an old client does not know are ignored (the format can only grow)");

            var current = V("1.0.0");
            bool judged = P("1.1", "").Evaluate(current) == AppUpdateStatus.UpdateRequired
                          && P("", "1.1").Evaluate(current) == AppUpdateStatus.UpdateAvailable
                          && P("1.0", "1.0").Evaluate(current) == AppUpdateStatus.UpToDate
                          && P("", "").Evaluate(current) == AppUpdateStatus.UpToDate
                          && P("1.0.0.1", "2.0").Evaluate(current) == AppUpdateStatus.UpdateRequired
                          && P("0.9", "1.0.1").Evaluate(current) == AppUpdateStatus.UpdateAvailable;
            Check(judged, "below min → UpdateRequired, below latest → UpdateAvailable, otherwise (or empty) → UpToDate");

            Check(AppUpdate.PolicyUrlFor("http://127.0.0.1:59338/catalog_0.1.0.hash") == "http://127.0.0.1:59338/app_version.json"
                  && AppUpdate.PolicyUrlFor("https://cdn.example.com/game/Android/catalog_1.2.hash") == "https://cdn.example.com/game/Android/app_version.json",
                "the requirement file sits next to the remote catalog");
        }

        static AppVersionPolicy P(string min, string latest) => new AppVersionPolicy { minVersion = min, latestVersion = latest, updateUrl = UpdateUrl };

        AppVersionPolicy Required() => new AppVersionPolicy { minVersion = _next, latestVersion = _next, updateUrl = UpdateUrl };
        AppVersionPolicy Available() => new AppVersionPolicy { minVersion = "", latestVersion = _next, updateUrl = UpdateUrl };
        AppVersionPolicy Current() => new AppVersionPolicy { minVersion = Application.version, latestVersion = Application.version, updateUrl = UpdateUrl };

        // ---- 启动时的检查、取文件 ----

        async UniTask BootResult(AppUpdateStatus bootStatus, Func<string, CancellationToken, UniTask<string>> realFetch)
        {
            Debug.Log($"{Tag} -- BootResult");
            AppUpdate.Fetch = realFetch;
            bool remote = !string.IsNullOrEmpty(Services.Assets.RemoteCatalogUrl);
            // 没有远程 catalog（Editor 的 Use Asset Database）：不检查；有（包里、Use Existing Build）：构建时写的 app_version.json 从资源服务器取到（项目里的要求是空的）。
            var expected = remote ? AppUpdateStatus.UpToDate : AppUpdateStatus.NoRemote;
            Check(bootStatus == expected, $"the check at boot: {bootStatus} (remote catalog: {remote}; {AppUpdate.Detail})");
            var again = await AppUpdate.CheckAsync(Services.Assets, destroyCancellationToken);
            Check(again == expected && (remote ? AppUpdate.Policy != null && AppUpdate.PolicyUrl == AppUpdate.PolicyUrlFor(Services.Assets.RemoteCatalogUrl) : AppUpdate.PolicyUrl == null),
                $"checking again against the real server gives the same result ({again}, {AppUpdate.PolicyUrl ?? "no file"})");
        }

        async UniTask FetchFailures()
        {
            Debug.Log($"{Tag} -- FetchFailures (expect 3 [Update] warnings, 1 [Update] error)");
            _flaky.SimulatedRemoteCatalogUrl = FakeCatalogUrl;

            var before = AppUpdate.Policy; // 取不到、取到坏的都不碰上一次取到的版本要求（"去更新"还要用里面的地址）；没取到过时是 null
            Fake(_ => null); // 服务器上没有（404）
            var status = await AppUpdate.CheckAsync(_flaky, destroyCancellationToken);
            Check(status == AppUpdateStatus.Unavailable && AppUpdate.PolicyUrl == FakePolicyUrl && _fetches == 1 && AppUpdate.Policy == before,
                $"no file on the server: Unavailable, no retry, the game goes on, the last policy is kept ({AppUpdate.Detail})");

            Fake(_ => "{\"minVersion\":\"not a version\"}");
            status = await AppUpdate.CheckAsync(_flaky, destroyCancellationToken);
            Check(status == AppUpdateStatus.Unavailable && AppUpdate.Policy == before, $"an invalid file is ignored and logged as an error, the last policy is kept ({AppUpdate.Detail})");

            string requiredJson = JsonUtility.ToJson(Required());
            Fake(n => n <= 2 ? throw new InvalidOperationException("simulated fetch failure") : requiredJson);
            float start = Time.realtimeSinceStartup;
            status = await AppUpdate.CheckAsync(_flaky, destroyCancellationToken);
            Check(status == AppUpdateStatus.UpdateRequired && _fetches == 3 && AppUpdate.Policy?.updateUrl == UpdateUrl,
                $"two failures, then the third try within the time budget gets the file: {status} ({_fetches} fetches, {Time.realtimeSinceStartup - start:F1} s)");

            AppUpdate.Fetch = (url, ct) =>
            {
                _fetches++;
                return UniTask.Never<string>(ct);
            };
            _fetches = 0;
            start = Time.realtimeSinceStartup;
            status = await AppUpdate.CheckAsync(_flaky, destroyCancellationToken);
            float elapsed = Time.realtimeSinceStartup - start;
            float budget = SystemSettings.Current.CatalogTimeBudgetSeconds;
            Check(status == AppUpdateStatus.Unavailable && elapsed >= budget - 0.5f && elapsed < budget + 1.5f,
                $"a server that never answers is given up when the {budget:0.#} s budget runs out ({elapsed:F1} s), the game goes on");

            AppUpdate.DevSimulatePolicy(Available());
            _flaky.SimulatedRemoteCatalogUrl = null;
            Fake(_ => throw new InvalidOperationException("should not be fetched"));
            status = await AppUpdate.CheckAsync(_flaky, destroyCancellationToken);
            AppUpdate.DevSimulatePolicy(null);
            Check(status == AppUpdateStatus.UpdateAvailable && _fetches == 0, $"a simulated requirement (developer build) is used without fetching, even without a remote catalog ({status})");
        }

        void Fake(Func<int, string> answer)
        {
            _fetches = 0;
            AppUpdate.Fetch = (url, ct) =>
            {
                _fetches++;
                try
                {
                    return UniTask.FromResult(answer(_fetches));
                }
                catch (Exception e)
                {
                    return UniTask.FromException<string>(e);
                }
            };
        }

        // ---- Loading 上的提示 ----

        async UniTask StartupPrompts()
        {
            Debug.Log($"{Tag} -- StartupPrompts (expect 1 [Update] warning)");
            await SetStatusAsync(Current());
            _screen.Begin();
            var task = AppUpdate.PromptAsync(_screen, destroyCancellationToken);
            await UniTask.NextFrame();
            Check(task.Status == UniTaskStatus.Succeeded && !_screen.IsPrompting, "up to date: no prompt, boot goes on");

            await SetStatusAsync(Available());
            ResetRecords();
            task = AppUpdate.PromptAsync(_screen, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 3f);
            Check(_screen.Message == AppUpdate.AvailableMessage && _screen.PromptButtonText == AppUpdate.UpdateButton && _screen.SecondaryButtonText == AppUpdate.LaterButton
                  && _screen.IsBarVisible,
                $"a newer version: '{_screen.Message}' [{_screen.PromptButtonText}] [{_screen.SecondaryButtonText}], the progress bar stays");
            _screen.ClickPromptButton(0);
            await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 3f);
            Check(Updated() && _screen.IsPrompting && task.Status == UniTaskStatus.Pending, $"Update opens the update ({Recorded()}) and the prompt stays for a player who comes back");
            _screen.ClickPromptButton(1);
            await SmokeTest.WaitUntil(Tag, () => task.Status != UniTaskStatus.Pending, 3f);
            Check(task.Status == UniTaskStatus.Succeeded && !_screen.IsPrompting, "Later closes the prompt and boot goes on");

            await SetStatusAsync(Required());
            ResetRecords();
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken))
            {
                task = AppUpdate.PromptAsync(_screen, cts.Token);
                await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 3f);
                Check(_screen.Message == AppUpdate.RequiredMessage && _screen.PromptButtonText == AppUpdate.UpdateButton && _screen.SecondaryButtonText == null
                      && !_screen.IsBarVisible,
                    $"too old: '{_screen.Message}' with only [{_screen.PromptButtonText}], the progress bar is hidden");
                _screen.ClickPromptButton(0);
                await UniTask.NextFrame();
                await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 3f);
                Check(Updated() && _screen.IsPrompting && task.Status == UniTaskStatus.Pending, $"Update opens the update ({Recorded()}) and the game still does not go on");
                cts.Cancel();
                bool cancelled = false;
                try
                {
                    await task;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Check(cancelled && !_screen.IsPrompting && _screen.IsBarVisible, "cancelling (leaving the boot scene) closes the prompt and brings the progress bar back");
            }
            await _screen.EndAsync();
        }

        async UniTask SetStatusAsync(AppVersionPolicy policy)
        {
            AppUpdate.DevSimulatePolicy(policy);
            await AppUpdate.CheckAsync(_flaky, destroyCancellationToken);
            AppUpdate.DevSimulatePolicy(null);
        }

        // ---- 服务器说"需要更新" ----

        // 协议不走热更：服务器回"需要更新"一律弹"去更新"（不管版本要求怎么说、有没有新内容、取不取得到）。
        async UniTask NeedUpdateDialogs()
        {
            Debug.Log($"{Tag} -- NeedUpdateDialogs");
            var ui = Services.Ui;
            AppUpdate.DevSimulatePolicy(Required());
            ResetRecords();
            var task = AppUpdate.ShowNeedUpdateAsync(destroyCancellationToken, _flaky);
            var popup = await WaitForPopup(ui);
            bool texts = popup != null && popup.TitleText == AppUpdate.UpdateTitle && popup.MessageText == AppUpdate.RequiredMessage
                         && ButtonText(popup.OkButton) == AppUpdate.UpdateButton && !popup.CancelButton.gameObject.activeSelf;
            if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
            bool update = await task;
            Check(texts && update && Updated() && !ui.IsOpen(UiManager.ConfirmPopupKey),
                $"too old: a one-button dialog '{popup?.MessageText}' [{(popup != null ? ButtonText(popup.OkButton) : null)}]; OK opens the update ({Recorded()})");

            // 服务器先切了新协议、最低版本还没提高（这时即使有新的热更内容，重新启动也拿不到新协议）：照样去更新
            AppUpdate.DevSimulatePolicy(Current());
            ResetRecords();
            task = AppUpdate.ShowNeedUpdateAsync(destroyCancellationToken, _flaky);
            popup = await WaitForPopup(ui);
            string message = popup?.MessageText;
            string button = popup != null ? ButtonText(popup.OkButton) : null;
            if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
            update = await task;
            Check(update && message == AppUpdate.RequiredMessage && button == AppUpdate.UpdateButton && Updated(),
                $"not below the minimum version: still '{message}' [{button}], OK opens the update ({Recorded()})");

            // 版本要求取不到：照样弹框，"去更新"用上一次取到的地址
            AppUpdate.DevSimulatePolicy(null);
            _flaky.SimulatedRemoteCatalogUrl = FakeCatalogUrl;
            Fake(_ => null);
            ResetRecords();
            task = AppUpdate.ShowNeedUpdateAsync(destroyCancellationToken, _flaky);
            popup = await WaitForPopup(ui);
            if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
            update = await task;
            _flaky.SimulatedRemoteCatalogUrl = null;
            Check(update && Updated() && AppUpdate.Status == AppUpdateStatus.Unavailable,
                $"the requirement cannot be fetched: still the update dialog, OK opens the last known update ({AppUpdate.Status}, {Recorded()})");

            Check(LoginEntry.MessageFor(LoginFailureReason.NeedUpdate) == AppUpdate.RequiredMessage,
                "the login screen's error line for 'needs an update' uses the same text as the dialog");
        }

        static string ButtonText(UnityEngine.UI.Button button) => button.GetComponentInChildren<TMPro.TMP_Text>(true)?.text;

        static async UniTask<ConfirmPopup> WaitForPopup(UiManager ui)
        {
            ConfirmPopup popup = null;
            await SmokeTest.WaitFor(() => (popup = ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup) != null, 8f);
            return popup;
        }

        // ---- 工具 ----

        void ResetRecords()
        {
            _opened = null;
            _reloads = 0;
        }

        /// <summary>"去更新"做了：WebGL 刷新页面，其他平台打开了更新地址。</summary>
        bool Updated() =>
#if UNITY_WEBGL && !UNITY_EDITOR
            _reloads == 1 && _opened == null;
#else
            _opened == UpdateUrl && _reloads == 0;
#endif

        string Recorded() => $"opened {_opened ?? "nothing"}, reloads {_reloads}";

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
