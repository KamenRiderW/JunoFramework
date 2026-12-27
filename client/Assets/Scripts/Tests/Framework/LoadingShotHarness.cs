#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 加载界面截图钩子：只在 Editor 和开发包里编译，命令行参数 -loadingShots [目录] 启动。
    /// 监听真实 SceneLoader.LoadAsync 路径触发的加载界面激活事件，用 ScreenCapture 截图并写 manifest.tsv；
    /// 可带 -loadingShotsScene [场景 key] 额外走一次真实场景切换（默认 Editor 下走 Test/LoadingInterfaceFixture，临时登记测试映射并在结束撤销）。
    /// 不依赖登录；WebGL 不用这个（外部 CDP 截图）。
    /// </summary>
    public sealed class LoadingShotHarness : MonoBehaviour
    {
        const string Tag = "[LoadingShotHarness]";
        const string TestInterfaceId = "TestInterface";
        const string ManifestFileName = "manifest.tsv";
        const string ManifestHeader = "utc\tplatform\tcommit\tscene\tinterface\tstate\tlang\tresolution\tscreen_mode\tprogress\tdisplayed\tstage\tfile\tsha256\tnote";

        static LoadingShotHarness _instance;
        static bool _beginRequested;
        static string _pendingDir;
        static string _pendingScene;

        string _dir;
        string _sceneKey;
        string _commit;
        string _manifestPath;
        bool _keepOpen;
        bool _started;
        bool _active;
        int _pendingCaptures;
        int _sequence;

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            _instance = null;
            _beginRequested = false;
            _pendingDir = null;
            _pendingScene = null;
        }

        [GameInit(GameInitStage.Install)]
        static void InstallFromCommandLine()
        {
            string dir = null;
            string scene = null;
            string commit = "";
            bool keepOpen = false;
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                int index = Array.IndexOf(args, "-loadingShots");
                if (index < 0) return;
                if (index + 1 < args.Length && !args[index + 1].StartsWith("-", StringComparison.Ordinal))
                    dir = args[index + 1];
                scene = ArgumentValue(args, "-loadingShotsScene");
                commit = ArgumentValue(args, "-loadingShotsCommit") ?? "";
                keepOpen = Array.IndexOf(args, "-loadingShotsKeepOpen") >= 0;
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Application.persistentDataPath, "loadingShots");
            StartHarness(dir, scene, commit, keepOpen);
        }

        static string ArgumentValue(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            if (index < 0 || index + 1 >= args.Length) return null;
            string value = args[index + 1];
            return value.StartsWith("-", StringComparison.Ordinal) ? null : value;
        }

        static void StartHarness(string dir, string scene, string commit, bool keepOpen)
        {
            if (_instance != null) return;
            var go = new GameObject("LoadingShotHarness");
            DontDestroyOnLoad(go);
            var harness = go.AddComponent<LoadingShotHarness>();
            harness.Begin(dir, scene, commit, keepOpen);
        }

        /// <summary>开始截图流程（命令行自动调用；Editor 里也可由自动化代码直接调用）。</summary>
        public void Begin(string dir, string sceneKey = null, string commit = "", bool keepOpen = false)
        {
            if (_started) return;
            _started = true;
            _instance = this;
            _active = true;
            _dir = string.IsNullOrEmpty(dir) ? Path.Combine(Application.persistentDataPath, "loadingShots") : Path.GetFullPath(dir);
            _sceneKey = sceneKey;
#if UNITY_EDITOR
            if (string.IsNullOrEmpty(_sceneKey)) _sceneKey = AssetKeys.Test_LoadingInterfaceFixture;
#endif
            _commit = commit ?? "";
            _keepOpen = keepOpen;
            RunAsync().Forget();
        }

#if UNITY_EDITOR
        static bool _pumpInstalled;
        static void EditorPump() => UnityEditor.EditorApplication.QueuePlayerLoopUpdate();

        static void InstallEditorPump()
        {
            if (_pumpInstalled) return;
            _pumpInstalled = true;
            UnityEditor.EditorApplication.update += EditorPump;
        }

        static void RemoveEditorPump()
        {
            if (!_pumpInstalled) return;
            _pumpInstalled = false;
            UnityEditor.EditorApplication.update -= EditorPump;
        }
#endif

        async UniTask RunAsync()
        {
            bool ok = false;
            string failure = null;
            bool fixtureMapped = false;
            string fixtureScene = null;
            try
            {
#if UNITY_EDITOR
                InstallEditorPump();
#endif
                Application.runInBackground = true;
                Directory.CreateDirectory(_dir);
                _manifestPath = Path.Combine(_dir, ManifestFileName);
                File.WriteAllText(_manifestPath, ManifestHeader + "\n", new UTF8Encoding(false));
                Log($"START dir={_dir} scene={(_sceneKey ?? "(listen only)")} platform={Application.platform} " +
                    $"screen={Screen.width}x{Screen.height} lang={GameText.Language}");

                await WaitOrThrow("loading screen ready", () => LoadingScreen.Instance != null && Services.IsReady, 120f);
                LoadingScreen screen = LoadingScreen.Instance;
                screen.InterfaceActivated += OnInterfaceActivated;

                bool scripted = !string.IsNullOrEmpty(_sceneKey);
                if (!scripted)
                {
                    // 离线包里启动时已显示公共界面：先拍一张当前状态，再等真实首场景加载的界面激活/进入。
                    if (screen.IsVisible)
                        await CaptureCurrentAsync("loading-boot", "boot public loading visible when the harness started");
                    await WaitOrThrow("first scene entered",
                        () => Services.Scenes.CurrentEntry != null && !Services.Scenes.IsLoading && Services.Scenes.CurrentSceneKey != null, 180f);
                    await WaitPendingCapturesAsync();
                    await CaptureCurrentAsync("entered", "after the first scene entered");
                }
                else
                {
                    await WaitOrThrow("scene loader idle",
                        () => LoadingScreen.Instance != null && Services.IsReady && !Services.Scenes.IsLoading
                              && Services.Scenes.CurrentEntry != null && LoadingScreen.Instance.IsVisible == false, 180f);
                    string key = _sceneKey;
                    if (string.Equals(key, AssetKeys.Test_LoadingInterfaceFixture, StringComparison.Ordinal))
                    {
                        fixtureScene = key;
                        // 先不带映射走一次公共界面，再临时登记测试第三套界面走一次并撤销（生产 Test/* 不映射）。
                        LoadingInterfaceRegistry.RemoveMapping(key);
                        LoadingInterfaceRegistry.Unregister(TestInterfaceId);
                        await LoadFixtureSceneAsync(key);
                        await WaitPendingCapturesAsync();
                        LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
                        LoadingInterfaceRegistry.MapScene(key, TestInterfaceId);
                        fixtureMapped = true;
                        await LoadFixtureSceneAsync(key);
                        await WaitPendingCapturesAsync();
                    }
                    else
                    {
                        await WaitOrThrow("scene loader idle",
                            () => !Services.Scenes.IsLoading, 30f);
                        await Services.Scenes.LoadAsync(key);
                        await WaitOrThrow("scene entered", () => Services.Scenes.CurrentSceneKey == key && !Services.Scenes.IsLoading, 60f);
                        await WaitPendingCapturesAsync();
                    }
                    await CaptureCurrentAsync("entered", "after the fixture scene entered");
                }
                ok = true;
                Log("DONE");
                File.WriteAllText(Path.Combine(_dir, "done.txt"), "ok " + UtcNow() + "\n", new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                failure = e.ToString();
                Log($"FAIL {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
                try
                {
                    if (!string.IsNullOrEmpty(_dir))
                    {
                        Directory.CreateDirectory(_dir);
                        File.WriteAllText(Path.Combine(_dir, "failed.txt"), failure + "\n", new UTF8Encoding(false));
                    }
                }
                catch (Exception)
                {
                }
            }
            finally
            {
                if (fixtureScene != null)
                {
                    LoadingInterfaceRegistry.RemoveMapping(fixtureScene);
                    if (fixtureMapped) LoadingInterfaceRegistry.Unregister(TestInterfaceId);
                }
                LoadingScreen screen = LoadingScreen.Instance;
                if (screen != null) screen.InterfaceActivated -= OnInterfaceActivated;
                _active = false;
#if UNITY_EDITOR
                RemoveEditorPump();
#endif
                bool autoQuit = !_keepOpen;
                if (ok && autoQuit)
                {
#if !UNITY_EDITOR
                    await UniTask.Delay(400);
                    Application.Quit(failure == null ? 0 : 1);
#else
                    await UniTask.Yield();
#endif
                }
            }
        }

        async UniTask LoadFixtureSceneAsync(string key)
        {
            await WaitOrThrow("scene loader idle", () => !Services.Scenes.IsLoading, 30f);
            await Services.Scenes.LoadAsync(key);
            await WaitOrThrow("fixture scene entered", () => Services.Scenes.CurrentSceneKey == key && !Services.Scenes.IsLoading, 60f);
        }

        void OnInterfaceActivated(LoadingScreen.InterfaceActivation activation)
        {
            if (!_active) return;
            if (!activation.Visible) return;
            CaptureActivationAsync(activation).Forget();
        }

        async UniTaskVoid CaptureActivationAsync(LoadingScreen.InterfaceActivation activation)
        {
            _pendingCaptures++;
            try
            {
                await CaptureAsync(activation.InterfaceId, activation.SceneKey, "loading", activation.ProgressValue,
                    activation.DisplayedProgress, activation.Stage, "interface activated");
            }
            finally
            {
                _pendingCaptures--;
            }
        }

        async UniTask CaptureCurrentAsync(string state, string note)
        {
            _pendingCaptures++;
            try
            {
                LoadingScreen screen = LoadingScreen.Instance;
                if (screen == null) return;
                string scene = Services.IsReady && Services.Scenes != null ? Services.Scenes.CurrentSceneKey : null;
                if (string.IsNullOrEmpty(scene)) scene = screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic ? "boot" : screen.TargetInterfaceId;
                float progress = screen.Progress.Value;
                await CaptureAsync(screen.ActiveInterfaceId, scene, state, progress, screen.DisplayedValue, screen.Progress.Stage, note);
            }
            finally
            {
                _pendingCaptures--;
            }
        }

        async UniTask CaptureAsync(string interfaceId, string sceneKey, string state, float progress, float displayed, string stage, string note)
        {
            int seq = ++_sequence;
            string utc = UtcNow();
            string safeScene = Sanitize(string.IsNullOrEmpty(sceneKey) ? "scene" : sceneKey);
            string safeInterface = Sanitize(string.IsNullOrEmpty(interfaceId) ? "interface" : interfaceId);
            string safeState = Sanitize(state);
            string fileName = $"{DateTime.UtcNow:yyyyMMddTHHmmssfff}Z-{seq:00}-{safeScene}-{safeInterface}-{safeState}.png";
            string fullPath = Path.GetFullPath(Path.Combine(_dir, fileName));
            ScreenCapture.CaptureScreenshot(fullPath);
            float deadline = Time.realtimeSinceStartup + 5f;
            FileInfo info = null;
            while (Time.realtimeSinceStartup < deadline)
            {
                await UniTask.Yield();
                info = new FileInfo(fullPath);
                if (info.Exists && info.Length > 0) break;
            }
            if (info == null || !info.Exists || info.Length == 0)
            {
                Log($"WARN screenshot not written: {fullPath}");
                return;
            }
            string sha = Sha256File(fullPath);
            string line = string.Join("\t", new[]
            {
                utc,
                Application.platform.ToString(),
                Escape(_commit),
                Escape(sceneKey ?? ""),
                Escape(interfaceId ?? ""),
                Escape(state ?? ""),
                Escape(GameText.Language ?? ""),
                $"{Screen.width}x{Screen.height}",
                Escape(CurrentScreenMode()),
                progress.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                displayed.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                Escape(stage ?? ""),
                fileName,
                sha,
                Escape(note ?? ""),
            });
            File.AppendAllText(_manifestPath, line + "\n", new UTF8Encoding(false));
            Log($"captured state={state} interface={interfaceId} scene={sceneKey} progress={progress:0.###} displayed={displayed:0.###} file={fileName} sha256={sha}");
        }

        async UniTask WaitPendingCapturesAsync()
        {
            float deadline = Time.realtimeSinceStartup + 15f;
            while (_pendingCaptures > 0 && Time.realtimeSinceStartup < deadline)
                await UniTask.Yield();
            await UniTask.Yield();
        }

        static string CurrentScreenMode()
        {
            try
            {
                return SystemSettings.Current != null ? SystemSettings.Current.ScreenMode.ToString() : "";
            }
            catch (Exception)
            {
                return "";
            }
        }

        static async UniTask WaitOrThrow(string what, Func<bool> condition, float timeoutSeconds)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            while (!condition() && Time.realtimeSinceStartup < deadline)
                await UniTask.Yield();
            if (!condition()) throw new TimeoutException($"timed out after {timeoutSeconds:0.#} s waiting for {what}");
        }

        static string UtcNow() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        static string Sanitize(string value)
        {
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
                else if (c == '/' || c == ' ' || c == '.') sb.Append('-');
            }
            return sb.Length > 0 ? sb.ToString() : "x";
        }

        static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        static string Sha256File(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        static void Log(string message) => Debug.Log($"{Tag} {message}");
    }
}
#endif
