using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Game;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using JunoFramework.Gameplay.Main;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 FullDownload 组：用假的资源管理器测全部下载的询问、进度、失败暂停和接着下，换场景不中断。
    /// 用 FlakyAssetManager 模拟剩余大小、进度、失败，
    /// 确认框、飘字、玩家存档、网络状态都换成测试自己的，不弹真的框、不写玩家存档。中间切一次场景（下载不应中断），结束时回到开始的场景。
    /// 预期 25 个 PASS（WebGL 2：只检查不提供）；额外日志正好是 4 条 [FullDownload] 警告（模拟失败时打的），其余不应出现。
    /// 用法同 RemoteContentSmokeTest：从 Boot 启动、SampleScene 的自动测试跑完后由 SmokeTestRunner 挂上。
    /// </summary>
    public class FullDownloadSmokeTest : MonoBehaviour
    {
        const string Tag = "[FullDownloadSmokeTest]";
        const long ThreeMb = 3L * 1024 * 1024;

        FlakyAssetManager _flaky;
        NetworkReachability _net;
        DownloadConsent _consent;
        readonly Queue<bool> _answers = new Queue<bool>();
        bool _dismissNext; // 下一次询问"被关掉"（不是玩家选的：连带关掉、切场景）
        readonly List<(string Title, string Message)> _asked = new List<(string, string)>();
        readonly List<string> _notices = new List<string>();
        string _declined = "";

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
                _flaky = new FlakyAssetManager(Services.Assets);
#if UNITY_WEBGL && !UNITY_EDITOR
                await NotOnWebGL();
#else
                Check(FullDownload.IsSupported, "full download is offered on this platform");
                await RealManager();
                await NothingToDownload();
                await OfferOnceAndLater();
                await StartedOfflineDoesNotAsk();
                await OfferThenDownload();
                await ContinuesAcrossSceneSwitch();
                await NetworkFailurePausesAndResumes();
                await StoragePauses();
                await MobileDataAtStart();
                await OfferOnMobileData();
                await SwitchToMobileDataWhileDownloading();
                OfferDisabled();
                EntryTexts();
#endif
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

        /// <summary>每个用例一个新的 FullDownload（像一次新的运行），共用测试自己的"玩家存档"（_declined），除非 freshStore。</summary>
        FullDownload NewDownload(long remoteBytes, string signature = "v1", bool freshStore = true, NetworkReachability net = NetworkReachability.ReachableViaLocalAreaNetwork)
        {
            _flaky.ResetSimulation();
            _flaky.SimulatedRemoteBytes = remoteBytes;
            _flaky.SimulatedRemoteSignature = signature;
            _net = net;
            _consent = new DownloadConsent(reachability: () => _net);
            _answers.Clear();
            _asked.Clear();
            _notices.Clear();
            if (freshStore) _declined = "";
            return new FullDownload(_flaky, () => _consent)
            {
                NetworkRetryDelays = new[] { 0f, 0f },
                MobileDataCheckSeconds = 0.05f,
                Confirm = (title, message, ok, cancel, ct) =>
                {
                    _asked.Add((title, message));
                    if (_dismissNext)
                    {
                        _dismissNext = false;
                        return UniTask.FromResult(UiConfirmResult.Dismissed);
                    }
                    return UniTask.FromResult(_answers.Count > 0 && _answers.Dequeue() ? UiConfirmResult.Confirmed : UiConfirmResult.Declined);
                },
                Notify = text => _notices.Add(text),
                LoadDeclined = () => _declined,
                SaveDeclined = value => _declined = value,
            };
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        async UniTask NotOnWebGL()
        {
            Debug.Log($"{Tag} -- NotOnWebGL");
            var d = NewDownload(ThreeMb);
            Check(!FullDownload.IsSupported, "WebGL: full download is not offered (the browser cache is unknown to Addressables)");
            var state = await d.RefreshAsync(destroyCancellationToken);
            await d.OfferAsync(destroyCancellationToken);
            Check(state == FullDownloadState.Unsupported && _asked.Count == 0 && _flaky.DownloadAllCalls == 0, $"WebGL: Unsupported, never asks ({state})");
        }
#endif

        async UniTask RealManager()
        {
            Debug.Log($"{Tag} -- RealManager");
            long size = await Services.Assets.GetRemoteRemainingSizeAsync(destroyCancellationToken);
            string signature = Services.Assets.RemoteContentSignature;
            var (_, remote) = Services.Assets.CountBundles();
            Check(size >= 0 && signature != null && (remote > 0 || (size == 0 && signature == "")),
                $"the real manager reports the remaining remote size ({RemoteContent.FormatSize(size)}, {remote} remote bundles, signature '{signature}')");
        }

        async UniTask NothingToDownload()
        {
            Debug.Log($"{Tag} -- NothingToDownload");
            var d = NewDownload(0);
            var state = await d.RefreshAsync(destroyCancellationToken);
            await d.OfferAsync(destroyCancellationToken);
            Check(state == FullDownloadState.NothingToDownload && _asked.Count == 0 && EntryText(d) == null,
                $"nothing remote to download: no prompt, no entry ({state})");
        }

        async UniTask OfferOnceAndLater()
        {
            Debug.Log($"{Tag} -- OfferOnceAndLater");
            var d = NewDownload(ThreeMb, "v1");
            _answers.Enqueue(false); // Later
            await d.OfferAsync(destroyCancellationToken);
            Check(_asked.Count == 1 && _asked[0].Title == FullDownload.OfferTitle && _asked[0].Message.Contains("3.0 MB") && !_asked[0].Message.Contains(FullDownload.MobileDataNote),
                $"after login there is one prompt with the size: '{(_asked.Count > 0 ? _asked[0].Message : "none")}'");
            Check(d.State == FullDownloadState.Available && _declined == "v1" && EntryText(d) == "Download all (3.0 MB)" && _flaky.DownloadAllCalls == 0,
                $"Later: nothing downloads, the choice is saved for this content, the entry stays ({d.State}, saved '{_declined}', entry '{EntryText(d)}')");

            await d.OfferAsync(destroyCancellationToken);
            Check(_asked.Count == 1, "only asked once per run");

            var next = NewDownload(ThreeMb, "v1", freshStore: false);
            await next.OfferAsync(destroyCancellationToken);
            Check(_asked.Count == 0 && next.State == FullDownloadState.Available, "next run, same remote content: not asked again, the entry is still there");

            var changed = NewDownload(ThreeMb, "v2", freshStore: false);
            _answers.Enqueue(false);
            await changed.OfferAsync(destroyCancellationToken);
            Check(_asked.Count == 1, "the remote content changed (hot update): asked again");

            // 询问框被关掉（下面的界面关了连带关掉、切场景；不是玩家选的）：不记"以后再说"，下一次运行照样问。
            var dismissed = NewDownload(ThreeMb, "v3");
            _dismissNext = true;
            await dismissed.OfferAsync(destroyCancellationToken);
            bool notSaved = _asked.Count == 1 && _declined == "" && dismissed.State == FullDownloadState.Available && _flaky.DownloadAllCalls == 0;
            var again = NewDownload(ThreeMb, "v3", freshStore: false);
            _answers.Enqueue(false);
            await again.OfferAsync(destroyCancellationToken);
            Check(notSaved && _asked.Count == 1 && _declined == "v3",
                $"the offer closed without an answer is not saved as Later: the next run asks again (saved '{_declined}', asked {_asked.Count})");
        }

        async UniTask StartedOfflineDoesNotAsk()
        {
            Debug.Log($"{Tag} -- StartedOfflineDoesNotAsk");
            var d = NewDownload(ThreeMb, "v1");
            d.StartedOffline = () => true;
            _answers.Enqueue(true);
            await d.OfferAsync(destroyCancellationToken);
            Check(_asked.Count == 0 && d.State == FullDownloadState.Available && EntryText(d) == "Download all (3.0 MB)" && _declined == "" && _flaky.DownloadAllCalls == 0,
                $"started offline: no prompt, not saved as Later, the entry stays ({d.State}, asked {_asked.Count}, saved '{_declined}', entry '{EntryText(d)}')");

            var next = NewDownload(ThreeMb, "v1", freshStore: false);
            _answers.Enqueue(false);
            await next.OfferAsync(destroyCancellationToken);
            Check(_asked.Count == 1, "next run online, same remote content: asked");
        }

        async UniTask OfferThenDownload()
        {
            Debug.Log($"{Tag} -- OfferThenDownload");
            var d = NewDownload(ThreeMb);
            _flaky.DownloadAllFrames = 8;
            var progress = new List<float>();
            var texts = new List<string>();
            d.Changed += () =>
            {
                progress.Add(d.Progress);
                if (EntryText(d) != null) texts.Add(EntryText(d));
            };
            _answers.Enqueue(true); // Download
            await d.OfferAsync(destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading, 10f);
            Check(d.State == FullDownloadState.Done && d.RemainingBytes == 0 && _flaky.DownloadAllCalls == 1 && _notices.Contains(FullDownload.DoneMessage) && EntryText(d) == null,
                $"Download: downloads everything in the background, then says so and the entry goes away ({d.State}, calls {_flaky.DownloadAllCalls}, notices [{string.Join(" | ", _notices)}])");
            Check(IsMonotonic(progress) && progress.Count >= 4 && d.Progress == 1f && texts.Exists(t => t.StartsWith("Downloading ")),
                $"progress is monotonic and the entry shows the percentage: [{string.Join(", ", texts)}]");
        }

        async UniTask ContinuesAcrossSceneSwitch()
        {
            Debug.Log($"{Tag} -- ContinuesAcrossSceneSwitch");
            string original = Services.Scenes.CurrentSceneKey;
            // 切到主场景（不能切 SampleScene：进去会再跑一遍那里的自动测试）；"全部下载"的提示在冒烟测试期间是关的。
            string other = original == AssetKeys.Scene_Main ? SmokeTestRunner.FlowSceneKey : AssetKeys.Scene_Main;
            var d = NewDownload(ThreeMb);
            _flaky.DownloadAllFrames = 60;
            bool started = await d.StartAsync(destroyCancellationToken);
            await Services.Scenes.LoadAsync(other);
            bool downloadingAfterSwitch = d.State == FullDownloadState.Downloading || d.State == FullDownloadState.Done;
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading, 20f);
            Check(started && downloadingAfterSwitch && d.State == FullDownloadState.Done && _flaky.DownloadAllCalls == 1,
                $"switching scenes does not stop the download ({d.State}, calls {_flaky.DownloadAllCalls})");
            await Services.Scenes.LoadAsync(original);
        }

        async UniTask NetworkFailurePausesAndResumes()
        {
            Debug.Log($"{Tag} -- NetworkFailurePausesAndResumes (expect 3 [FullDownload] warnings)");
            var d = NewDownload(ThreeMb);
            _flaky.DownloadAllFrames = 4;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network), 0.5f);
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network));
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network));
            var progress = new List<float>();
            d.Changed += () => progress.Add(d.Progress);
            await d.StartAsync(destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading, 10f);
            Check(d.State == FullDownloadState.Paused && d.PauseReason == FullDownloadPauseReason.Network && _flaky.DownloadAllCalls == 3
                  && _notices.Contains(FullDownload.PauseMessage(FullDownloadPauseReason.Network)) && EntryText(d) == "Download paused (tap to resume)",
                $"network error: 2 automatic retries, then paused with a notice ({d.State}/{d.PauseReason}, calls {_flaky.DownloadAllCalls}, entry '{EntryText(d)}')");

            await d.StartAsync(destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading, 10f);
            Check(d.State == FullDownloadState.Done && _flaky.DownloadAllCalls == 4, $"tapping the entry resumes and finishes ({d.State}, calls {_flaky.DownloadAllCalls})");
            Check(IsMonotonic(progress) && progress.Count > 0 && progress[progress.Count - 1] == 1f,
                "progress continues from what was already downloaded (never goes back)");
        }

        async UniTask StoragePauses()
        {
            Debug.Log($"{Tag} -- StoragePauses (expect 1 [FullDownload] warning)");
            var d = NewDownload(ThreeMb);
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Storage));
            await d.StartAsync(destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading, 10f);
            Check(d.State == FullDownloadState.Paused && d.PauseReason == FullDownloadPauseReason.Storage && _flaky.DownloadAllCalls == 1
                  && _notices.Contains(FullDownload.PauseMessage(FullDownloadPauseReason.Storage)),
                $"not enough storage: paused right away with a notice ({d.State}/{d.PauseReason}, calls {_flaky.DownloadAllCalls})");
        }

        async UniTask MobileDataAtStart()
        {
            Debug.Log($"{Tag} -- MobileDataAtStart");
            var d = NewDownload(ThreeMb, net: NetworkReachability.ReachableViaCarrierDataNetwork);
            await d.RefreshAsync(destroyCancellationToken);
            _answers.Enqueue(false); // Cancel
            bool started = await d.StartAsync(destroyCancellationToken);
            Check(!started && _asked.Count == 1 && _asked[0].Title == FullDownload.MobileTitle && d.State == FullDownloadState.Available && _flaky.DownloadAllCalls == 0,
                $"on mobile data: asks first; Cancel downloads nothing ({d.State}, asked {_asked.Count})");
            _answers.Enqueue(true);
            started = await d.StartAsync(destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading, 10f);
            Check(started && d.State == FullDownloadState.Done && _consent.Granted, $"Download on mobile data: downloads, and the consent is remembered for this run ({d.State})");
        }

        async UniTask OfferOnMobileData()
        {
            Debug.Log($"{Tag} -- OfferOnMobileData");
            var d = NewDownload(ThreeMb, net: NetworkReachability.ReachableViaCarrierDataNetwork);
            _answers.Enqueue(true);
            await d.OfferAsync(destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading, 10f);
            Check(_asked.Count == 1 && _asked[0].Message.Contains(FullDownload.MobileDataNote) && d.State == FullDownloadState.Done,
                $"the prompt after login says it is mobile data, so there is no second question ({_asked.Count} asked, {d.State})");
        }

        async UniTask SwitchToMobileDataWhileDownloading()
        {
            Debug.Log($"{Tag} -- SwitchToMobileDataWhileDownloading");
            var d = NewDownload(ThreeMb);
            _flaky.DownloadAllFrames = 60;
            await d.StartAsync(destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => d.Progress > 0.1f, 10f);
            _net = NetworkReachability.ReachableViaCarrierDataNetwork;
            _answers.Enqueue(true);
            await SmokeTest.WaitUntil(Tag, () => _asked.Count > 0, 10f);
            bool askedAboutMobile = _asked.Count == 1 && _asked[0].Title == FullDownload.MobileTitle && _asked[0].Message.StartsWith("You are now on mobile data");
            float pausedAt = d.Progress;
            await SmokeTest.WaitUntil(Tag, () => d.State != FullDownloadState.Downloading && d.State != FullDownloadState.Paused, 20f);
            Check(askedAboutMobile && pausedAt > 0.1f && pausedAt < 1f, $"switching to mobile data pauses between batches and asks ({pausedAt:P0})");
            Check(d.State == FullDownloadState.Done && _flaky.DownloadAllCalls == 2 && _consent.Granted, $"Download: continues with what is left and finishes ({d.State}, calls {_flaky.DownloadAllCalls})");
        }

        void OfferDisabled()
        {
            Debug.Log($"{Tag} -- OfferDisabled");
            var d = NewDownload(ThreeMb);
            d.OfferEnabled = false;
            d.OfferAsync(destroyCancellationToken).Forget();
            Check(_asked.Count == 0, "OfferEnabled = false (while the smoke tests run): no prompt");
        }

        void EntryTexts()
        {
            Debug.Log($"{Tag} -- EntryTexts");
            bool ok = FullDownloadEntry.TextFor(FullDownloadState.Available, ThreeMb, 0f) == "Download all (3.0 MB)"
                      && FullDownloadEntry.TextFor(FullDownloadState.Downloading, ThreeMb, 0.456f) == "Downloading 45%"
                      && FullDownloadEntry.TextFor(FullDownloadState.Paused, ThreeMb, 0.5f) == "Download paused (tap to resume)"
                      && FullDownloadEntry.TextFor(FullDownloadState.Done, 0, 1f) == null
                      && FullDownloadEntry.TextFor(FullDownloadState.NothingToDownload, 0, 0f) == null
                      && FullDownloadEntry.TextFor(FullDownloadState.Unsupported, 0, 0f) == null
                      && FullDownloadEntry.TextFor(FullDownloadState.NotChecked, 0, 0f) == null;
            Check(ok, "main screen entry: size / percentage / paused, hidden otherwise");
        }

        // ---- 工具 ----

        static string EntryText(FullDownload d) => FullDownloadEntry.TextFor(d.State, d.RemainingBytes, d.Progress);

        static bool IsMonotonic(List<float> values)
        {
            for (int i = 1; i < values.Count; i++)
                if (values[i] < values[i - 1]) return false;
            return true;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
