using System;
using System.Collections.Generic;
using System.Reflection;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Pooling;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.PlayScene;
using JunoFramework.Generated;
using JunoFramework.Gameplay.TargetPractice;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Gameplay 组：测玩法场景的暂停、返回键、结算和退出，从对象池取的特效，和打靶的命中流程。
    /// GameplayEntry 骨架（暂停、自动暂停、返回键（第 5 项补充 2）、结算（没登录时不领奖，第 6 项）、退出、timeScale 还原）、
    /// PooledEffect（粒子 / 拖尾 / 动画在取出时重置，粒子播完自动回池）、演示玩法"点击打靶"的命中流程。
    /// 不挂在场景里：它会切场景。用法：从 Boot 启动后执行 new GameObject("GameplaySmokeTest").AddComponent&lt;GameplaySmokeTest&gt;()
    /// （Run Smoke Tests 会在最后自动跑）；测试结束时停在通用主场景。测试期间关掉自动暂停（窗口失焦会打断测试），用例里直接调 HandleBackground。
    /// 结果看 Console 里的 [GameplaySmokeTest] 日志。不应有额外的错误和警告（离开时场上的对象由 OnExit 收回，池不会警告）。
    /// </summary>
    public class GameplaySmokeTest : MonoBehaviour
    {
        const string Tag = "[GameplaySmokeTest]";

        const string SceneKey = AssetKeys.Scene_TargetPractice;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool autoPause = GameplayEntry.AutoPauseEnabled;
            GameplayEntry.AutoPauseEnabled = false;
            // 最高分（3a-3b）：这一组都用内存假 store（HighScoreTestSupport），不碰玩家真实的 PlayerPrefs；StartingBest 让第一局是低分（不写）。
            var store = new MemoryHighScoreStore(StartingBest);
            TargetPracticeEntry.HighScoreStore = store;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady)
                {
                    Debug.LogError("[GameplaySmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }

                HighScoreStoreRules();
                var entry = await EnterAsync(store);
                if (entry == null) return;
                await ReturnSeam();
                await PooledEffectResets(entry);
                await NonPlayOnAwakeEffect(entry);
                await HitFlow(entry);
                await PauseAndAutoPause(entry);
                await BackKey(entry);
                await FinishAndBack(entry, store);
                await HighScoreRounds();
                await HighScoreContentFailure();
                await QuitFromPause();
                await LeaveWhilePausedRestoresTimeScale();
                await BackKeyOnResult();

                Debug.Log("[GameplaySmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[GameplaySmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                TargetPracticeEntry.HighScoreStore = null;
                TargetPracticeEntry.FailContentLoads = false;
                // timeScale 不用手动还原：暂停是 GameTime 的申请，绑定了玩法场景的生命周期（第 5 项补充 3）。
                GameplayEntry.AutoPauseEnabled = autoPause;
                Destroy(gameObject);
            }
        }

        const int StartingBest = 3;

        /// <summary>
        /// 基础 GameplayChrome 窗口（TargetPractice）保持 CC0 公共样式：暂停按钮窗口是非阻塞 UiPanel，精灵只有公共 UI 图（IconPauseSquare），
        /// 没有 kit 资源，也没有死亡面板。
        /// </summary>
        static bool HasBaseChrome(GameplayChrome chrome, out string detail)
        {
            detail = "chrome=null";
            if (chrome == null) return false;
            var allowed = new HashSet<string> { "IconPauseSquare" };
            int sprites = 0;
            string bad = "";
            foreach (Image image in chrome.GetComponentsInChildren<Image>(true))
            {
                if (image.sprite == null) continue;
                sprites++;
                string n = image.sprite.name;
                if (!allowed.Contains(n) && string.IsNullOrEmpty(bad)) bad = image.name + ":" + n;
            }
            bool contract = !chrome.BlocksGameplayInput && !chrome.HandlesBack && !chrome.NeedsCursor && !chrome.AllowMultiple;
            detail = $"sprites={sprites} bad='{bad}' contract={contract} pauseButton={chrome.PauseButton != null}";
            return sprites >= 1 && bad.Length == 0 && contract && chrome.PauseButton != null;
        }

        /// <summary>打开着的基础窗口（暂停/结算面板也是 CC0 公共样式）：精灵只能来自公共 UI 图。</summary>
        static bool BaseWindowSprites(Component root, params string[] allowedNames)
        {
            if (root == null) return false;
            var allowed = new HashSet<string>(allowedNames);
            foreach (Image image in root.GetComponentsInChildren<Image>(true))
            {
                if (image.sprite == null) continue;
                if (!allowed.Contains(image.sprite.name)) return false;
            }
            return true;
        }

        /// <summary>
        /// 默认 PlayerPrefs 实现（3a-3b）：缺失/损坏/版本不认识/负数回退 0，超大截到最大值；存的是带版本前缀的数，存完立刻落盘。
        /// 用测试自己的 key，不碰玩家真实的最高分。
        /// </summary>
        static void HighScoreStoreRules()
        {
            Debug.Log("[GameplaySmokeTest] -- HighScoreStoreRules");
            const string key = "JunoFramework.Tests.HighScore";
            var store = new PlayerPrefsHighScoreStore(key);
            try
            {
                PlayerPrefs.DeleteKey(key);
                Check(store.Load() == 0, "a missing best score reads as 0");
                PlayerPrefs.SetString(key, "garbage");
                Check(store.Load() == 0, "a corrupt best score reads as 0");
                PlayerPrefs.SetString(key, "v2:42");
                Check(store.Load() == 0, "a best score with an unknown version reads as 0");
                PlayerPrefs.SetString(key, "v1:-7");
                Check(store.Load() == 0, "a negative best score reads as 0");
                PlayerPrefs.SetString(key, "v1:9999999");
                Check(store.Load() == PlayerPrefsHighScoreStore.MaxScore, $"an oversized best score is clamped to the maximum ({PlayerPrefsHighScoreStore.MaxScore})");
                Check(store.Save(-3) == 0 && PlayerPrefs.GetString(key, "") == "v1:0" && store.Load() == 0, "saving a negative score clamps it to 0");
                Check(store.Save(PlayerPrefsHighScoreStore.MaxScore + 7) == PlayerPrefsHighScoreStore.MaxScore
                      && PlayerPrefs.GetString(key, "") == "v1:" + PlayerPrefsHighScoreStore.MaxScore && store.Load() == PlayerPrefsHighScoreStore.MaxScore,
                    "saving an oversized score clamps it to the maximum");
                store.Save(42);
                Check(store.Load() == 42 && PlayerPrefs.GetString(key, "") == "v1:42", "a saved best score round-trips with its version prefix");
                Check(PlayerPrefsHighScoreStore.DefaultKey == "JunoFramework.TargetPractice.Best", "the default key is JunoFramework.TargetPractice.Best");
            }
            finally
            {
                PlayerPrefs.DeleteKey(key);
                PlayerPrefs.Save();
            }
        }

        static async UniTask<TargetPracticeEntry> EnterAsync(MemoryHighScoreStore store)
        {
            Debug.Log("[GameplaySmokeTest] -- Enter");
            bool ok = await GameFlow.EnterGameplayAsync(SceneKey);
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            Check(ok && entry != null && Services.Scenes.CurrentSceneKey == SceneKey && entry.HasEntered,
                "GameFlow enters Scene/TargetPractice; its entry is a GameplayEntry and has entered");
            if (entry == null) return null;
            entry.SpawningEnabled = false; // 只打测试自己放的靶子
            Check(entry.PreloadLabels.Count == 1 && entry.PreloadLabels[0] == AssetLabels.Preload_TargetPractice,
                $"the preload label comes from the scene file ([{string.Join(", ", entry.PreloadLabels)}])");
            string baseChromeDetail = "chrome=null";
            bool baseChrome = HasBaseChrome(entry.Chrome, out baseChromeDetail);
            Check(entry.State == GameplayState.Playing && Time.timeScale == 1f && entry.Chrome != null && entry.Chrome.IsPauseButtonVisible
                  && entry.PausePanel == null && baseChrome,
                $"the round is playing: timeScale 1, only the pause button window is shown; base GameplayChrome stays CC0 ({baseChromeDetail})");
            Check(Total(entry.TargetPool) >= 8 && Total(entry.BulletPool) >= 16 && Total(entry.HitPool) >= 16,
                "LoadAsync created and prewarmed the three pools (8 / 16 / 16)");
            Check(store.Reads == 1 && entry.Best == StartingBest && entry.HudScoreText.Contains($"Best {StartingBest}"),
                $"the round reads the best score exactly once and the HUD shows it ('{entry.HudScoreText.Replace('\n', ' ')}')");
            return entry;
        }

        /// <summary>
        /// 3a-2 的返回缝：QuitAsync 走 protected virtual ReturnAsync；联网不覆盖（仍回 Scene/Main）、离线覆盖为重载 TargetPractice（3a-3a）；
        /// 默认实现按 SceneFlow.MainAvailable 分流。只建测试入口、不切场景。
        /// </summary>
        static async UniTask ReturnSeam()
        {
            Debug.Log("[GameplaySmokeTest] -- ReturnSeam");
            var declared = typeof(GameplayEntry).GetMethod("ReturnAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            var overridden = typeof(TargetPracticeEntry).GetMethod("ReturnAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
#if JUNOFRAMEWORK_OFFLINE
            Check(declared != null && declared.IsVirtual && declared.IsFamily && overridden != null,
                "offline: ReturnAsync is a protected virtual seam on GameplayEntry; TargetPracticeEntry overrides it to reload TargetPractice (this build has no Scene/Main)");
#else
            Check(declared != null && declared.IsVirtual && declared.IsFamily && overridden == null,
                "ReturnAsync is a protected virtual seam on GameplayEntry; TargetPracticeEntry does not override it (online still returns to Scene/Main)");
#endif

            var seamGo = new GameObject("ReturnSeamEntry");
            var seam = seamGo.AddComponent<ReturnSeamEntry>();
            try
            {
                seam.NextResult = false;
                bool first = await seam.QuitAsync();
                seam.NextResult = true;
                bool second = await seam.QuitAsync();
                Check(!first && second && seam.ReturnCalls == 2,
                    "QuitAsync goes through the overridden ReturnAsync; a failed return resets the busy state so the player can retry");
            }
            finally
            {
                UnityEngine.Object.Destroy(seamGo);
            }

            var defaultGo = new GameObject("DefaultReturnEntry");
            var defaultEntry = defaultGo.AddComponent<DefaultReturnEntry>();
            var calls = new List<string>();
            SceneFlow.SceneLoader = key =>
            {
                calls.Add(key);
                return UniTask.FromResult(true);
            };
            try
            {
                SceneFlow.MainAvailable = false;
                bool unavailable = await defaultEntry.QuitAsync();
                SceneFlow.MainAvailable = true;
                bool loaded = await defaultEntry.QuitAsync();
                Check(!unavailable && loaded && calls.Count == 1 && calls[0] == SceneFlow.MainSceneKey,
                    $"the default ReturnAsync follows MainAvailable: false stays in the scene, true loads Scene/Main through the hook ([{string.Join(", ", calls)}])");
            }
            finally
            {
                SceneFlow.MainAvailable = true;
                SceneFlow.SceneLoader = null;
                UnityEngine.Object.Destroy(defaultGo);
            }
        }

        static async UniTask PooledEffectResets(TargetPracticeEntry entry)
        {
            Debug.Log("[GameplaySmokeTest] -- PooledEffectResets");
            // 火花：取出时从头播放，播完（含子粒子系统 Flash）自动回池；再取出时是清空后重新播放的。
            var hit = entry.HitPool.Get(new Vector3(0f, 1f, 0f), Quaternion.identity);
            var ps = hit.GetComponent<ParticleSystem>();
            Check(ps.isPlaying && ps.particleCount == 0, "a hit effect starts playing from scratch when taken from the pool");
            await SmokeTest.WaitUntil(Tag, () => ps.particleCount > 0, 1f);
            bool returned = await SmokeTest.WaitFor(() => hit.GetComponent<PooledInstance>().IsInPool, 3f);
            Check(returned && entry.HitPool.CountActive == 0, "the hit effect released itself to the pool after all particles (including the child system) finished");
            var again = entry.HitPool.Get(new Vector3(1f, 1f, 0f), Quaternion.identity);
            var ps2 = again.GetComponent<ParticleSystem>();
            Check(ps2.isPlaying && ps2.particleCount == 0 && again.transform.GetChild(0).GetComponent<ParticleSystem>().isPlaying,
                "taken again: cleared and playing, the child system plays too");
            await SmokeTest.WaitUntil(Tag, () => again.GetComponent<PooledInstance>().IsInPool, 3f);

            // 子弹：拖尾在取出时清空（不会从上一次的位置拉一条线过来）。
            var bullet = entry.BulletPool.Get(new Vector3(-2f, 0f, 0f), Quaternion.identity);
            var trail = bullet.GetComponent<TrailRenderer>();
            for (int i = 0; i < 8; i++)
            {
                bullet.transform.position += new Vector3(0.5f, 0f, 0f);
                await UniTask.NextFrame();
            }
            int drawn = trail.positionCount;
            entry.BulletPool.Release(bullet);
            var bullet2 = entry.BulletPool.Get(new Vector3(2f, -3f, 0f), Quaternion.identity);
            Check(drawn > 0 && bullet2.GetComponent<TrailRenderer>().positionCount == 0,
                $"a bullet's trail is cleared when taken from the pool (had {drawn} points before release)");
            entry.BulletPool.Release(bullet2);

            // 靶子：Visual 上的晃动动画在取出时回到第 0 帧。
            var target = entry.SpawnTarget(new Vector3(0f, 2f, 0f), Vector3.zero);
            var animator = target.GetComponentInChildren<Animator>();
            await SmokeTest.WaitUntil(Tag, () => animator.GetCurrentAnimatorStateInfo(0).normalizedTime > 0.3f, 2f);
            float before = animator.GetCurrentAnimatorStateInfo(0).normalizedTime;
            entry.TargetPool.Release(target.gameObject);
            var target2 = entry.SpawnTarget(new Vector3(0f, 2f, 0f), Vector3.zero);
            float after = target2.GetComponentInChildren<Animator>().GetCurrentAnimatorStateInfo(0).normalizedTime;
            Check(before > 0.3f && after < 0.05f, $"a target's animation is reset to the first frame when taken from the pool ({before:F2} → {after:F2})");
            entry.TargetPool.Release(target2.gameObject);
        }

        static async UniTask NonPlayOnAwakeEffect(TargetPracticeEntry entry)
        {
            Debug.Log("[GameplaySmokeTest] -- NonPlayOnAwakeEffect (expect 1 [Pool] warning)");
            // 先取一个实例、马上还回池（inactive），在再次 Get 之前把它的所有根粒子改成非 Play On Awake：
            // 池不能因为“没有活着的粒子”在第一帧就把它收回，而要留在活动列表里并打一条 [Pool] 警告。
            var probe = entry.HitPool.Get(new Vector3(0f, 1f, 0f), Quaternion.identity);
            var systems = probe.GetComponentsInChildren<ParticleSystem>(true);
            var playOnAwake = new bool[systems.Length];
            for (int i = 0; i < systems.Length; i++) playOnAwake[i] = systems[i].main.playOnAwake;
            entry.HitPool.Release(probe);

            GameObject again = null;
            bool stayedActive = false;
            int warnings = 0;
            try
            {
                for (int i = 0; i < systems.Length; i++)
                {
                    var main = systems[i].main;
                    main.playOnAwake = false;
                }

                using (var logs = new SmokeTest.LogScope())
                {
                    again = entry.HitPool.Get(new Vector3(0f, 1f, 0f), Quaternion.identity);
                    await UniTask.NextFrame();
                    await UniTask.NextFrame();
                    var inst = again.GetComponent<PooledInstance>();
                    stayedActive = again.activeSelf && !inst.IsInPool && entry.HitPool.CountActive == 1;
                    warnings = logs.Count(LogType.Warning, "[Pool] ");
                }
                Check(stayedActive, "an effect whose root particles are all not Play On Awake is not returned on the first frame; it stays in the active list");
                Check(warnings == 1, $"it logs exactly one [Pool] warning, actual={warnings}");
            }
            finally
            {
                for (int i = 0; i < systems.Length; i++)
                {
                    var main = systems[i].main;
                    main.playOnAwake = playOnAwake[i];
                }
                if (again != null)
                {
                    var inst = again.GetComponent<PooledInstance>();
                    if (inst != null && !inst.IsInPool) entry.HitPool.Release(again);
                }
            }
        }

        static async UniTask HitFlow(TargetPracticeEntry entry)
        {
            Debug.Log("[GameplaySmokeTest] -- HitFlow");
            int score = entry.Score;
            var target = entry.SpawnTarget(new Vector3(1f, 2f, 0f), Vector3.zero);
            var screen = entry.Camera.WorldToScreenPoint(target.transform.position);
            var aimed = entry.FireAt(new Vector2(screen.x, screen.y));
            Check(aimed == target && entry.BulletPool.CountActive == 1, "clicking on a target aims at it (raycast) and fires a pooled bullet");
            bool hit = await SmokeTest.WaitFor(() => entry.Score == score + 1, 2f);
            Check(hit && !target.IsActive && entry.BulletPool.CountActive == 0 && entry.HitPool.CountActive == 1,
                "the bullet hits: score +1, target and bullet back in their pools, a hit effect is playing");

            var miss = entry.FireAt(entry.Camera.WorldToScreenPoint(new Vector3(-1f, -2f, 0f)));
            await SmokeTest.WaitUntil(Tag, () => entry.BulletPool.CountActive == 0, 2f);
            Check(miss == null && entry.Score == score + 1 && entry.Shots >= 2, "clicking on empty space fires but scores nothing");
            await SmokeTest.WaitUntil(Tag, () => entry.HitPool.CountActive == 0, 3f);
        }

        static async UniTask PauseAndAutoPause(TargetPracticeEntry entry)
        {
            Debug.Log("[GameplaySmokeTest] -- PauseAndAutoPause");
            await SmokeTest.PressAsync(entry.Chrome.PauseButton);
            float remaining = entry.Remaining;
            for (int i = 0; i < 10; i++) await UniTask.NextFrame();
            bool pauseCc0 = BaseWindowSprites(entry.PausePanel, "PanelBlue", "ButtonGreen", "ButtonBlue");
            Check(entry.State == GameplayState.Paused && Time.timeScale == 0f && GameTime.TimeScaleRequestCount == 1
                  && entry.PausePanel != null && entry.PausePanel.ResumeButton != null && pauseCc0
                  && entry.Remaining == remaining,
                "the pause button pauses: timeScale 0 through one GameTime request, pause panel window shown (CC0 sprites), the timer stops");
            await SmokeTest.PressAsync(entry.PausePanel.ResumeButton);
            for (int i = 0; i < 5; i++) await UniTask.NextFrame();
            Check(entry.State == GameplayState.Playing && Time.timeScale == 1f && GameTime.TimeScaleRequestCount == 0 && entry.PausePanel == null
                  && entry.Remaining < remaining,
                "Resume continues: timeScale 1 (request released), panel closed, the timer runs again");

            GameplayEntry.AutoPauseEnabled = false;
            entry.HandleBackground();
            bool ignored = entry.State == GameplayState.Playing;
            GameplayEntry.AutoPauseEnabled = true;
            entry.HandleBackground(); // 相当于切到后台 / 失焦
            GameplayEntry.AutoPauseEnabled = false;
            Check(ignored && entry.State == GameplayState.Paused && entry.PausePanel != null,
                "going to the background auto-pauses and waits on the pause panel (ignored while auto-pause is off)");
            await SmokeTest.PressAsync(entry.PausePanel.ResumeButton);
        }

        /// <summary>返回键（第 5 项补充 2）：对局中暂停、暂停时继续；对局上面开着窗口时先关窗口，对局照常。</summary>
        static async UniTask BackKey(TargetPracticeEntry entry)
        {
            Debug.Log("[GameplaySmokeTest] -- BackKey");
            var ui = Services.Ui;
            await UniTask.NextFrame();
            var calls = new List<string>();
            SceneFlow.SceneLoader = key =>
            {
                calls.Add(key);
                return UniTask.FromResult(true);
            };
            try
            {
                bool paused = ui.HandleBack() && entry.State == GameplayState.Paused && Time.timeScale == 0f && entry.PausePanel != null;
                bool resumed = ui.HandleBack() && entry.State == GameplayState.Playing && Time.timeScale == 1f && entry.PausePanel == null;
                Check(paused && resumed && calls.Count == 0,
                    "the back key pauses a running round and resumes a paused one, without going through the return seam (no scene switch)");
            }
            finally
            {
                SceneFlow.SceneLoader = null;
            }

            var window = await ui.OpenAsync(AssetKeys.Test_TestUiWindow);
            bool windowFirst = window != null && ui.HandleBack() && window.IsClosed && entry.State == GameplayState.Playing && Time.timeScale == 1f;
            Check(windowFirst, "with a window open over the round, the back key closes the window first and the round keeps playing");
        }

        static async UniTask FinishAndBack(TargetPracticeEntry entry, MemoryHighScoreStore store)
        {
            Debug.Log("[GameplaySmokeTest] -- FinishAndBack");
            // 场上留一个靶子、一发飞行中的子弹：离开时要由 OnExit 收回，池不能打 "still in use" 警告。
            entry.SpawnTarget(new Vector3(-2f, 3f, 0f), Vector3.zero);
            entry.EndRoundSoon();
            await SmokeTest.WaitUntil(Tag, () => entry.State == GameplayState.Finished, 1f);
            bool resultCc0 = BaseWindowSprites(entry.ResultPanel, "PanelBlue", "ButtonBlue");
            string resultSummary = entry.ResultPanel != null ? entry.ResultPanel.Summary : "";
            Check(entry.State == GameplayState.Finished && Time.timeScale == 0f && entry.ResultPanel != null && entry.Chrome != null
                  && !entry.Chrome.IsPauseButtonVisible && resultCc0
                  && resultSummary.Contains($"Score: {entry.Score}") && resultSummary.Contains($"Best: {StartingBest}"),
                $"the round ends: timeScale 0, result panel window (CC0 sprites) with the score and the best ('{resultSummary.Replace('\n', ' ')}')");
            Check(store.Writes.Count == 0 && entry.Best == StartingBest,
                $"a lower score does not overwrite the best: no write after the round (writes [{string.Join(", ", store.Writes)}], reads {store.Reads})");
            entry.HandleBackground();
            Check(entry.State == GameplayState.Finished, "auto-pause does nothing after the round ended");
            // 领奖：Run Smoke Tests 里这一组在登录之前跑，没登录不领；登录后单独跑这一组时会领（发出请求）。
            string rewardText = entry.ResultPanel != null ? entry.ResultPanel.RewardText : "";
            Check(PlayerSession.IsActive
                    ? entry.RewardRequestId != 0 && rewardText == GameplayEntry.ClaimingRewardText
                    : entry.RewardRequestId == 0 && rewardText == "",
                PlayerSession.IsActive
                    ? "logged in: finishing the round claims its reward"
                    : "not logged in (a development path): finishing the round claims no reward and the reward line stays empty");

            await SmokeTest.PressAsync(entry.ResultPanel != null ? entry.ResultPanel.BackButton : null);
            bool back = await SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);
            Check(back && Time.timeScale == 1f, "Back returns to the main scene and timeScale is 1 again");
            Check(GlobalRef(AssetKeys.Char_PracticeTarget) == 0 && GlobalRef(AssetKeys.FX_PracticeHit) == 0 && GlobalRef(AssetKeys.FX_PracticeBullet) == 0,
                "the gameplay scene's assets were released");
        }

        /// <summary>
        /// 最高分的完整一局（3a-3b）：破了最高分只写一次；下一局读到写进去的值，低分不覆盖（还是那一次写）。
        /// 场景切换用门面直接进打靶，不依赖结算面板的返回按钮。
        /// </summary>
        static async UniTask HighScoreRounds()
        {
            Debug.Log("[GameplaySmokeTest] -- HighScoreRounds");
            var store = new MemoryHighScoreStore(0);
            TargetPracticeEntry.HighScoreStore = store;

            await GameFlow.EnterGameplayAsync(SceneKey);
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            if (entry == null)
            {
                Check(false, "entered the gameplay scene with a counting high-score store");
                return;
            }
            entry.SpawningEnabled = false;
            Check(entry.Best == 0 && entry.HudScoreText.Contains("Best 0"),
                $"a new round starts with the stored best (0) on the HUD ('{entry.HudScoreText.Replace('\n', ' ')}')");

            var target = entry.SpawnTarget(new Vector3(1f, 2f, 0f), Vector3.zero);
            var screen = entry.Camera.WorldToScreenPoint(target.transform.position);
            entry.FireAt(new Vector2(screen.x, screen.y));
            bool hit = await SmokeTest.WaitFor(() => entry.Score == 1, 2f);
            entry.EndRoundSoon();
            await SmokeTest.WaitUntil(Tag, () => entry.State == GameplayState.Finished, 1f);
            Check(hit && store.Writes.Count == 1 && store.Writes[0] == 1 && store.Reads == 1,
                $"finishing a round with a new best writes exactly once (writes [{string.Join(", ", store.Writes)}], reads {store.Reads})");
            string bestSummary = entry.ResultPanel != null ? entry.ResultPanel.Summary : "";
            Check(entry.Best == 1 && bestSummary.Contains("Best: 1"),
                $"the result shows the new best ('{bestSummary.Replace('\n', ' ')}')");

            // 第二局：开局读到 1；这一局 0 分，不覆盖。
            await GameFlow.EnterGameplayAsync(SceneKey);
            var second = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            if (second == null)
            {
                Check(false, "re-entered the gameplay scene for the second round");
                return;
            }
            second.SpawningEnabled = false;
            second.EndRoundSoon();
            await SmokeTest.WaitUntil(Tag, () => second.State == GameplayState.Finished, 1f);
            Check(store.Reads == 2 && second.Best == 1 && second.Score == 0 && second.HudScoreText.Contains("Best 1"),
                $"the next round reads the saved best and the HUD shows it (reads {store.Reads}, best {second.Best})");
            string secondSummary = second.ResultPanel != null ? second.ResultPanel.Summary : "";
            Check(store.Writes.Count == 1 && secondSummary.Contains("Best: 1"),
                $"a lower score does not overwrite the best: still one write after the second round ('{secondSummary.Replace('\n', ' ')}')");

            await GameFlow.ReturnToMainAsync();
        }

        /// <summary>内容失败（3a-3b）：开局直接结算，没有成绩就不写最高分。</summary>
        static async UniTask HighScoreContentFailure()
        {
            Debug.Log("[GameplaySmokeTest] -- HighScoreContentFailure");
            var store = new MemoryHighScoreStore(100);
            TargetPracticeEntry.HighScoreStore = store;
            TargetPracticeEntry.FailContentLoads = true;
            try
            {
                await GameFlow.EnterGameplayAsync(SceneKey);
                var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
                if (entry == null)
                {
                    Check(false, "entered the gameplay scene with a content failure");
                    return;
                }
                bool finished = entry.State == GameplayState.Finished && entry.ResultPanel != null;
                Check(finished && entry.Best == 100 && store.Reads == 1 && store.Writes.Count == 0,
                    $"a content failure finishes the round without writing the best (writes [{string.Join(", ", store.Writes)}], reads {store.Reads})");
                string failedSummary = entry.ResultPanel != null ? entry.ResultPanel.Summary : "";
                Check(!failedSummary.Contains("Best"),
                    $"the content-failure result has no score line to show a best ('{failedSummary.Replace('\n', ' ')}')");
                await GameFlow.ReturnToMainAsync();
            }
            finally
            {
                TargetPracticeEntry.FailContentLoads = false;
            }
        }

        static async UniTask QuitFromPause()
        {
            Debug.Log("[GameplaySmokeTest] -- QuitFromPause");
            await GameFlow.EnterGameplayAsync(SceneKey);
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            if (entry == null)
            {
                Check(false, "re-entered the gameplay scene");
                return;
            }
            entry.Pause();
            await SmokeTest.PressAsync(entry.PausePanel != null ? entry.PausePanel.QuitButton : null);
            bool back = await SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);
            Check(back && Time.timeScale == 1f, "Quit on the pause panel returns to the main scene; timeScale is 1 again");
        }

        static async UniTask LeaveWhilePausedRestoresTimeScale()
        {
            Debug.Log("[GameplaySmokeTest] -- LeaveWhilePausedRestoresTimeScale");
            await GameFlow.EnterGameplayAsync(SceneKey);
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            if (entry == null)
            {
                Check(false, "re-entered the gameplay scene");
                return;
            }
            entry.SpawnTarget(new Vector3(0f, 0f, 0f), Vector3.zero);
            entry.Pause();
            // 不走退出按钮（例如开发者面板的 Back to Main）：场景销毁时也要还原 timeScale。
            bool ok = await GameFlow.ReturnToMainAsync();
            Check(ok && Time.timeScale == 1f && GameTime.TimeScaleRequestCount == 0 && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main,
                "leaving while paused by another path (GameFlow directly) still restores timeScale to 1 (the pause request went with the scene)");
        }

        /// <summary>结算面板上按返回键 = 点"返回"：回主场景（第 5 项补充 2）。</summary>
        static async UniTask BackKeyOnResult()
        {
            Debug.Log("[GameplaySmokeTest] -- BackKeyOnResult");
            await GameFlow.EnterGameplayAsync(SceneKey);
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            if (entry == null)
            {
                Check(false, "re-entered the gameplay scene");
                return;
            }
            entry.SpawningEnabled = false;
            entry.EndRoundSoon();
            await SmokeTest.WaitUntil(Tag, () => entry.State == GameplayState.Finished, 1f);
            bool handled = entry.State == GameplayState.Finished && Services.Ui.HandleBack();
            bool back = await SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);
            Check(handled && back && Time.timeScale == 1f, "on the result panel the back key returns to the main scene");
        }

        static int Total(PrefabPool pool) => pool == null ? 0 : pool.CountActive + pool.CountInactive;

        static int GlobalRef(string key)
        {
            int total = 0;
            foreach (var info in Services.Assets.Snapshot())
                if (info.Key == key) total += info.RefCount;
            return total;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
