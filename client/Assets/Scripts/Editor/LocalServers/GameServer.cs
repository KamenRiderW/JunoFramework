using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JunoFramework.Game;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 本机的游戏服务器：一键启动、停止、看状态，进 Play 时自动启动，开发和测包时用。
    /// 用法见 docs/modules/testing-and-dev-tools.md、server/ 的 SERVER_GUIDE.md。在 server/ 里后台 dotnet run，开发和测包时用
    /// （Editor、Windows 包、安卓真机、WebGL 连的都是这台电脑；电脑关机就停）。菜单 JunoFramework/服务器/：
    /// - 启动游戏服务器：先查 server/shared/ 和 client/ 的共用代码一不一样，不一样就同步（server/ 会多出要提交的改动）；再在后台启动
    ///   （cmd 把输出写进 Library/JunoFramework/GameServer.log；开发环境，开发指令能用；端口和 SystemSettings 里的服务器地址一致）；
    ///   安卓连着手机时顺带 adb reverse；之后在后台等健康检查（/health），通了打一条日志（第一次要编译十几秒）。
    /// - 停止游戏服务器：结束进程树、去掉 adb reverse。Unity 退出时也会停。
    /// - 游戏服务器状态：进程、健康检查、server/ 的位置、共用代码是否同步。
    /// - 进 Play 时自动启动（开关，默认开，存在本机的 EditorPrefs）：服务器地址是本机、又没开时，进 Play 自动启动（不等它起来，第一次连接会等）。
    /// server/ 默认在 client/ 的同仓库目录（../server），可以用环境变量 JUNOFRAMEWORK_SERVER_DIR 改（改了要重启 Unity）。状态记录在 Library/JunoFramework/GameServer.json。
    /// </summary>
    [InitializeOnLoad]
    public static class GameServer
    {
        const string Tag = "[GameServer]";
        const string StatePath = "Library/JunoFramework/GameServer.json";
        public const string LogPath = "Library/JunoFramework/GameServer.log";
        public const string DirEnvironmentVariable = "JUNOFRAMEWORK_SERVER_DIR";
        const string AutoStartPrefKey = "JunoFramework.GameServerAutoStart";
        const string ServerProject = "src/JunoFramework.Server";
        const string SyncScript = "tools/sync-from-client.cs";
        const int HealthWaitSeconds = 120;

        [Serializable]
        class State
        {
            public int pid;
            public string processName;
            public long processStartTicks;
            public int port;
            public string serverDir;
            public string[] adbDevices;
            public string startedAt;
        }

        static double _waitUntil;
        static int _waitPort;

        // ---- 后台启动 ----
        // 检查/同步共用代码要跑 dotnet，一次几十秒到两分钟。这些放在后台线程，编辑器不卡；
        // 起进程、写状态记录也在后台做完（只动文件），adb reverse 和健康检查轮询回到编辑器主线程做。

        static readonly object StartLock = new object();
        static int _startToken;          // Stop 时加一：之前排队的后台结果作废
        static bool _starting;           // 后台启动进行中（再点启动不重复起）
        static BackgroundStartResult _background;

        /// <summary>正反例注入：检查共用代码（参数服务器目录，返回退出码；null 用真的 dotnet run --check）。</summary>
        internal static Func<string, int> SyncCheckForTest;

        /// <summary>正反例注入：同步共用代码（同上；null 用真的 dotnet run）。</summary>
        internal static Func<string, int> SyncForTest;

        /// <summary>正反例注入：健康检查轮询之间的额外等待（毫秒），模拟慢检查；0 正常。</summary>
        internal static int HealthPollDelayMsForTest;

        sealed class BackgroundStartResult
        {
            public int Token;
            public State State;
            public string Error;
            public string Note; // 不用启动但也不是失败（比如检查期间已经有服务器在跑）
        }

        static string _syncStatus = "还没检查（点状态时在后台查）";
        static bool _syncChecking;

        static GameServer()
        {
            EditorApplication.quitting += () => Stop(quiet: true);
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        /// <summary>server/ 的目录。</summary>
        public static string ServerDir
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable(DirEnvironmentVariable);
                return Path.GetFullPath(!string.IsNullOrEmpty(custom) ? custom : Path.Combine(LocalMachine.ProjectRoot, "..", "server"));
            }
        }

        public static bool AutoStart => EditorPrefs.GetBool(AutoStartPrefKey, true);

        [MenuItem(JunoFrameworkTools.MenuGameServerAutoStart, false, 363)]
        public static void ToggleAutoStart() => EditorPrefs.SetBool(AutoStartPrefKey, !AutoStart);

        [MenuItem(JunoFrameworkTools.MenuGameServerAutoStart, true, 363)]
        static bool ToggleAutoStartValidate()
        {
            Menu.SetChecked(JunoFrameworkTools.MenuGameServerAutoStart, AutoStart);
            return true;
        }

        internal static void StartMenu() => Start(quiet: false);

        internal static void StopMenu() => Stop(quiet: false);

        internal static void StatusMenu() => Debug.Log($"{Tag} {Describe()}");

        // ---- 启动 ----

        /// <summary>
        /// 启动（已经开着就不动）。返回是否开始启动了；失败时 Console 里有原因。不等服务器起来：健康检查通了另打一条日志。
        /// 检查、同步共用代码、起进程都在后台做，编辑器（包括进 Play）不会被 dotnet 卡住。
        /// </summary>
        public static bool Start(bool quiet)
        {
            if (!TryGetLocalPort(out int port, out string problem))
            {
                Debug.LogError($"{Tag} 启动中止：{problem}");
                return false;
            }
            var state = LoadState();
            bool stateAlive = state != null && IsAlive(state);
            if (state != null && !stateAlive) ClearStaleState(state);
            if (stateAlive)
            {
                // 先开服务器后插手机的：再点一次启动补上转发（停止时按记下的设备去掉）。
                string[] devices = LocalMachine.AdbReverse(state.port);
                var added = devices.Where(d => state.adbDevices == null || !state.adbDevices.Contains(d)).ToArray();
                if (added.Length > 0)
                {
                    state.adbDevices = (state.adbDevices ?? new string[0]).Concat(added).ToArray();
                    if (!SaveState(state, out string saveError))
                        Debug.LogError($"{Tag} 补上的 adb reverse 没记进状态记录：{saveError}");
                }
                if (!quiet) Debug.Log($"{Tag} 已经开着（进程 {state.pid}，端口 {state.port}）。{(IsHealthy(state.port) ? "健康检查通过。" : "健康检查还没通（可能还在编译），日志 " + LogPath)}" +
                                      (added.Length > 0 ? $"补上了 adb reverse tcp:{state.port}：{string.Join("、", added)}。" : ""));
                return true;
            }
            if (LocalMachine.IsPortInUse(port))
            {
                if (IsHealthy(port))
                {
                    if (!quiet) Debug.Log($"{Tag} 端口 {port} 上已经有一个游戏服务器在跑（不是这个菜单启动的，比如在命令行里 dotnet run 的），直接用它。");
                    return true;
                }
                Debug.LogError($"{Tag} 启动中止：端口 {port} 被别的程序占着，先关掉它。");
                return false;
            }
            string serverDir = ServerDir;
            if (!File.Exists(Path.Combine(serverDir, "JunoFramework.Server.sln")))
            {
                Debug.LogError($"{Tag} 启动中止：找不到 server/ 目录 {serverDir}（要有 JunoFramework.Server.sln）。server/ 默认和 client/ 在同一仓库（相对 client/ 的 ../server），可以用环境变量 {DirEnvironmentVariable} 改（改了要重启 Unity）。");
                return false;
            }
            string dotnet = DotnetPath();

            int token;
            lock (StartLock)
            {
                if (_starting)
                {
                    if (!quiet) Debug.Log($"{Tag} 正在启动（后台检查共用代码、起进程），不用再点。");
                    return true;
                }
                _starting = true;
                token = ++_startToken;
            }

            // 平台在主线程取好传给后台（Application 的接口不保证后台线程能用）。
            var platform = Application.platform;
            EditorApplication.update -= PumpBackgroundStart;
            EditorApplication.update += PumpBackgroundStart;
            if (!quiet)
                Debug.Log($"{Tag} 正在启动：{serverDir}，http://127.0.0.1:{port}（后台检查共用代码、起进程，不阻塞编辑器；第一次要编译十几秒，起来了会再打一条日志）。日志 {LogPath}");
            Task.Run(() => BackgroundStart(token, port, serverDir, dotnet, platform));
            return true;
        }

        /// <summary>后台线程：检查/同步共用代码 → 起进程 → 写状态记录。结果放进 _background，主线程的 PumpBackgroundStart 接手。</summary>
        static void BackgroundStart(int token, int port, string serverDir, string dotnet, RuntimePlatform platform)
        {
            var result = new BackgroundStartResult { Token = token };
            try
            {
                int check = RunSyncCheck(dotnet, serverDir, out string checkOutput);
                if (check != 0)
                {
                    int sync = RunSync(dotnet, serverDir, out string syncOutput);
                    if (sync != 0)
                    {
                        result.Error = $"同步共用代码失败（检查退出码 {check}，日志：{checkOutput.Trim()}）：\n{syncOutput}";
                        Publish(result);
                        return;
                    }
                    Debug.Log($"{Tag} 共用代码和 server/shared/ 的不一样，先同步了（server/ 多了要提交的改动）：\n{syncOutput.Trim()}");
                }
                if (token != Volatile.Read(ref _startToken))
                {
                    // 检查期间点了停止：什么都不起。
                    return;
                }
                if (LocalMachine.IsPortInUse(port))
                {
                    if (IsHealthy(port)) result.Note = $"端口 {port} 上已经有一个游戏服务器在跑（启动检查之后出现的），直接用它。";
                    else result.Error = $"端口 {port} 被别的程序占着，先关掉它。";
                    Publish(result);
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(LogPath)));
                string log = Path.GetFullPath(LogPath);
                string run = $"\"{dotnet}\" run --project {ServerProject} -- --environment Development --urls http://127.0.0.1:{port}";
                var start = platform == RuntimePlatform.WindowsEditor
                    ? new ProcessStartInfo("cmd.exe", $"/c \"{run} > \"{log}\" 2>&1\"")
                    : new ProcessStartInfo("/bin/sh", $"-c '{run} > \"{log}\" 2>&1'");
                start.WorkingDirectory = serverDir;
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                start.EnvironmentVariables["DOTNET_NOLOGO"] = "1";
                Process process;
                try
                {
                    process = Process.Start(start);
                }
                catch (Exception e)
                {
                    result.Error = $"运行不了 dotnet（{e.Message}）。要装 .NET 10 SDK：winget install Microsoft.DotNet.SDK.10";
                    Publish(result);
                    return;
                }
                if (process == null)
                {
                    result.Error = "进程没有启动。";
                    Publish(result);
                    return;
                }

                // 进程一起来就把状态记录写下来（只动文件，后台线程安全）：就算接下来域重载，进程也有人管。
                bool started = false;
                string saveError = null;
                string processName;
                long processStartTicks;
                TryReadProcessIdentity(process, out processName, out processStartTicks);
                lock (StartLock)
                {
                    if (token == _startToken)
                    {
                        result.State = new State
                        {
                            pid = process.Id,
                            processName = processName,
                            processStartTicks = processStartTicks,
                            port = port,
                            serverDir = serverDir,
                            adbDevices = Array.Empty<string>(),
                            startedAt = DateTime.Now.ToString("MM-dd HH:mm"),
                        };
                        if (SaveState(result.State, out saveError)) started = true;
                        else result.Error = $"状态记录没写成：{saveError}";
                    }
                    if (started) _background = result;
                }
                if (!started)
                {
                    // 停止已经发生，或者状态记录写不下来：不能留一个没人管的进程。
                    try { process.Kill(); } catch (Exception) { }
                    if (result.Error == null) return; // 点到停止：正常作废，不报错
                    Publish(result);
                }
            }
            catch (Exception e)
            {
                result.Error = e.Message;
                Publish(result);
            }
        }

        static void Publish(BackgroundStartResult result)
        {
            lock (StartLock)
            {
                if (result.Token == _startToken) _background = result;
            }
        }

        /// <summary>主线程：接手后台启动的结果（补 adb reverse、打日志、开始等健康检查）。</summary>
        static void PumpBackgroundStart()
        {
            BackgroundStartResult result;
            lock (StartLock)
            {
                result = _background;
                if (result == null) return;
                _background = null;
            }
            EditorApplication.update -= PumpBackgroundStart;

            if (result.Note != null)
            {
                FinishStart(result.Token);
                Debug.Log($"{Tag} {result.Note}");
                return;
            }
            if (result.Error != null || result.State == null)
            {
                FinishStart(result.Token);
                Debug.LogError($"{Tag} 启动失败：{result.Error ?? "没有拿到进程"}");
                return;
            }

            bool cancelled;
            lock (StartLock) cancelled = result.Token != _startToken;
            if (cancelled)
            {
                KillTree(result.State, out _);
                return;
            }

            string[] devices = LocalMachine.AdbReverse(result.State.port);
            bool stoppedMeanwhile;
            string saveError = null;
            lock (StartLock)
            {
                stoppedMeanwhile = result.Token != _startToken;
                if (!stoppedMeanwhile)
                {
                    if (devices.Length > 0)
                    {
                        result.State.adbDevices = devices;
                        SaveState(result.State, out saveError);
                    }
                    FinishStartLocked(result.Token);
                }
            }
            if (stoppedMeanwhile)
            {
                LocalMachine.AdbRemoveReverse(devices, result.State.port);
                KillTree(result.State, out _);
                return;
            }
            if (saveError != null)
                Debug.LogWarning($"{Tag} adb reverse 没记进状态记录（服务器已经在运行，停止时请注意手机转发）：{saveError}");

            Debug.Log($"{Tag} 正在启动：{result.State.serverDir}，http://127.0.0.1:{result.State.port}（进程 {result.State.pid}，日志 {LogPath}）" +
                      (devices.Length > 0 ? $"；adb reverse tcp:{result.State.port}：{string.Join("、", devices)}" : "") +
                      "。第一次要编译十几秒，起来了会再打一条日志。");
            WaitForHealth(result.State.port);
        }

        static void FinishStart(int token)
        {
            lock (StartLock) FinishStartLocked(token);
        }

        static void FinishStartLocked(int token)
        {
            if (token == _startToken) _starting = false;
        }

        static int RunSyncCheck(string dotnet, string serverDir, out string output)
        {
            var hook = SyncCheckForTest;
            if (hook != null)
            {
                output = "（正反例注入的检查）";
                return hook(serverDir);
            }
            return LocalMachine.RunAndWait(dotnet, $"run {SyncScript} -- --check", serverDir, 120, out output);
        }

        static int RunSync(string dotnet, string serverDir, out string output)
        {
            var hook = SyncForTest;
            if (hook != null)
            {
                output = "（正反例注入的同步）";
                return hook(serverDir);
            }
            return LocalMachine.RunAndWait(dotnet, $"run {SyncScript}", serverDir, 120, out output);
        }

        static void WaitForHealth(int port)
        {
            _waitPort = port;
            _waitUntil = EditorApplication.timeSinceStartup + HealthWaitSeconds;
            EditorApplication.update -= PollHealth;
            EditorApplication.update += PollHealth;
        }

        static double _nextPoll;

        static void PollHealth()
        {
            if (EditorApplication.timeSinceStartup < _nextPoll) return;
            _nextPoll = EditorApplication.timeSinceStartup + 0.5 + Math.Max(0, HealthPollDelayMsForTest) / 1000.0;
            var state = LoadState();
            if (state == null || !IsAlive(state))
            {
                EditorApplication.update -= PollHealth;
                Debug.LogError($"{Tag} 游戏服务器启动失败（进程已经退出）。最后的日志：\n{Tail(LogPath, 30)}");
                return;
            }
            if (IsHealthy(_waitPort, 300))
            {
                EditorApplication.update -= PollHealth;
                Debug.Log($"{Tag} 游戏服务器起来了：ws://127.0.0.1:{_waitPort}/ws（日志 {LogPath}，服务器自己的日志在 server/{ServerProject}/Logs）。");
                return;
            }
            if (EditorApplication.timeSinceStartup > _waitUntil)
            {
                EditorApplication.update -= PollHealth;
                Debug.LogError($"{Tag} 等了 {HealthWaitSeconds} 秒游戏服务器还没起来。最后的日志：\n{Tail(LogPath, 30)}");
            }
        }

        // ---- 停止 ----

        public static bool Stop(bool quiet)
        {
            bool cancelling;
            lock (StartLock)
            {
                cancelling = _starting;
                _startToken++;   // 后台启动的结果作废：还没起的进程不会再起
                _starting = false;
                _background = null;
            }
            EditorApplication.update -= PollHealth;
            EditorApplication.update -= PumpBackgroundStart;
            if (cancelling) Debug.Log($"{Tag} 取消了正在进行的后台启动（还没起的进程不会再起）。");

            var state = LoadState();
            if (state == null)
            {
                if (!quiet) Debug.Log($"{Tag} 这个菜单没有启动过游戏服务器（或者已经停了）。" +
                                      (TryGetLocalPort(out int port, out _) && IsHealthy(port) ? $" 注意：端口 {port} 上有一个不是这个菜单启动的游戏服务器在跑。" : ""));
                return true;
            }
            bool wasAlive = IsAlive(state);
            if (!KillTree(state, out string killProblem))
            {
                // 没结束掉就保留状态记录：下次停止还能按里面的进程号重试。
                Debug.LogError($"{Tag} 停止失败：{killProblem}\n状态记录保留在 {StatePath}，修好后可以再点一次停止。");
                return false;
            }
            LocalMachine.AdbRemoveReverse(state.adbDevices, state.port);
            try
            {
                if (File.Exists(StatePath)) File.Delete(StatePath);
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 进程结束了，但状态记录 {StatePath} 删不掉：{e.Message}。再点一次停止会重试。");
                return false;
            }
            if (!quiet || wasAlive)
                Debug.Log($"{Tag} 已停止：{(wasAlive ? $"结束了进程 {state.pid}" : "进程已经不在了")}" +
                          (state.adbDevices != null && state.adbDevices.Length > 0 ? $"，去掉了 adb reverse tcp:{state.port}" : "") + "。");
            return true;
        }

        // ---- 状态 ----

        static string Describe()
        {
            var sb = new StringBuilder("状态：");
            var state = LoadState();
            bool haveUrl = TryGetLocalPort(out int port, out string problem);
            sb.Append($"\n- 服务器地址（SystemSettings）：{SystemSettingsAsset()?.ServerUrl ?? "（找不到 SystemSettings）"}{(haveUrl ? "" : $"（{problem}）")}");
            sb.Append($"\n- server/ 目录：{ServerDir}{(File.Exists(Path.Combine(ServerDir, "JunoFramework.Server.sln")) ? "" : "（不存在）")}");
            if (state == null) sb.Append("\n- 这个菜单没有启动过游戏服务器（或者已经停了）");
            else sb.Append($"\n- 启动于 {state.startedAt}：进程 {state.pid}（{(IsAlive(state) ? "在运行" : "已经不在了")}），端口 {state.port}，日志 {LogPath}" +
                           (state.adbDevices != null && state.adbDevices.Length > 0 ? $"，adb reverse：{string.Join("、", state.adbDevices)}" : ""));
            if (haveUrl) sb.Append($"\n- 健康检查 http://127.0.0.1:{port}/health：{(IsHealthy(port) ? "通过" : "不通")}");
            if (File.Exists(Path.Combine(ServerDir, SyncScript)))
                sb.Append($"\n- 共用代码：{(_syncChecking ? "正在后台检查（结果会打一条日志）" : _syncStatus)}");
            sb.Append($"\n- 进 Play 时自动启动：{(AutoStart ? "开" : "关")}");
            // 共用代码检查要跑 dotnet（最多 60 秒）：状态先按上次的结果显示，这次的在后台查，不卡状态菜单。
            RefreshSyncStatus();
            return sb.ToString();
        }

        /// <summary>后台检查共用代码和 server/shared/ 是否一致（Describe 不阻塞）。结果打一条日志，下次状态菜单显示。</summary>
        static void RefreshSyncStatus()
        {
            string serverDir = ServerDir;
            if (!File.Exists(Path.Combine(serverDir, SyncScript)))
            {
                _syncStatus = $"server/ 里没有 {SyncScript}";
                return;
            }
            if (_syncChecking) return;
            _syncChecking = true;
            string dotnet = DotnetPath();
            Task.Run(() =>
            {
                string status;
                try
                {
                    int check = RunSyncCheck(dotnet, serverDir, out string output);
                    status = check == 0
                        ? "和 server/shared/ 的一致"
                        : "和 server/shared/ 的不一样（启动时会同步）" + (string.IsNullOrWhiteSpace(output) ? "" : "\n" + output.Trim());
                }
                catch (Exception e)
                {
                    status = $"检查失败：{e.Message}";
                }
                _syncStatus = status;
                _syncChecking = false;
                Debug.Log($"{Tag} 共用代码：{status}");
            });
        }

        /// <summary>一句话的状态（工具面板顶部用，不发请求）。</summary>
        public static string ShortStatus()
        {
            var state = LoadState();
            if (state == null) return "没在运行（这个菜单没启动）";
            return IsAlive(state) ? $"开着：进程 {state.pid}，端口 {state.port}" : "状态记录说开着，但进程已经不在了（点停止清理）";
        }

        // ---- 进 Play 时自动启动 ----

        static void OnPlayModeChanged(PlayModeStateChange change)
        {
            // 进 Play 后才启动：进 Play 会域重载，启动放在重载之后，后台检查和起进程才不会被重载打断。
            if (change != PlayModeStateChange.EnteredPlayMode || Application.isBatchMode || !AutoStart) return;
            try
            {
                if (!TryGetLocalPort(out int port, out _)) return; // 地址不是本机：连的是别的服务器
                var state = LoadState();
                if (state != null)
                {
                    if (IsAlive(state)) return;
                    ClearStaleState(state);
                }
                if (IsHealthy(port, 200)) return;
                Debug.Log($"{Tag} 进 Play：本机的游戏服务器没开，自动启动（菜单 {JunoFrameworkTools.MenuGameServerAutoStart} 可以关掉；后台检查共用代码、起进程，不等它起来）。");
                Start(quiet: true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} 进 Play 后没能自动启动游戏服务器：{e.Message}");
            }
        }

        // ---- 工具 ----

        static SystemSettings SystemSettingsAsset() => AssetDatabase.LoadAssetAtPath<SystemSettings>(ScreenFitSetup.SystemSettingsPath);

        /// <summary>SystemSettings 里的服务器地址是本机（127.0.0.1、localhost）时给出端口。</summary>
        public static bool TryGetLocalPort(out int port, out string problem)
        {
            port = 0;
            var settings = SystemSettingsAsset();
            if (settings == null)
            {
                problem = $"找不到 {ScreenFitSetup.SystemSettingsPath}";
                return false;
            }
            if (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
            {
                problem = $"SystemSettings 里的服务器地址不对：{settings.ServerUrl}";
                return false;
            }
            if (!uri.IsLoopback)
            {
                problem = $"SystemSettings 里的服务器地址不是本机（{settings.ServerUrl}），不用本机的游戏服务器";
                return false;
            }
            port = uri.Port;
            problem = null;
            return true;
        }

        public static bool IsHealthy(int port, int timeoutMs = 1000)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create($"http://127.0.0.1:{port}/health");
                request.Timeout = timeoutMs;
                request.Proxy = null; // 本机地址不走系统代理
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                    return reader.ReadToEnd().Trim() == "ok";
            }
            catch (Exception)
            {
                return false;
            }
        }

        static bool TryReadProcessIdentity(Process process, out string name, out long ticks)
        {
            name = null;
            ticks = 0;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if (process.HasExited) return false;
                    name = process.ProcessName;
                    ticks = process.StartTime.ToUniversalTime().Ticks;
                    return !string.IsNullOrEmpty(name) && ticks != 0;
                }
                catch (Exception)
                {
                    name = null;
                    ticks = 0;
                    Thread.Sleep(50);
                }
            }
            return false;
        }

        /// <summary>进程身份匹配：PID 存在、没退出，且进程名和启动时间与状态记录一致。旧格式状态（没记身份）一律不算匹配。</summary>
        static bool TryGetMatchingProcess(State state, out Process process)
        {
            process = null;
            if (state == null || state.pid <= 0 || string.IsNullOrEmpty(state.processName) || state.processStartTicks == 0)
                return false;
            Process candidate = null;
            try
            {
                candidate = Process.GetProcessById(state.pid);
                if (candidate.HasExited)
                {
                    candidate.Dispose();
                    return false;
                }
                string name;
                long ticks;
                try
                {
                    name = candidate.ProcessName;
                    ticks = candidate.StartTime.ToUniversalTime().Ticks;
                }
                catch (Exception)
                {
                    candidate.Dispose();
                    return false;
                }
                if (!string.Equals(name, state.processName, StringComparison.OrdinalIgnoreCase) || ticks != state.processStartTicks)
                {
                    candidate.Dispose();
                    return false;
                }
                process = candidate;
                return true;
            }
            catch (Exception)
            {
                candidate?.Dispose();
                return false;
            }
        }

        static bool IsAlive(State state)
        {
            if (!TryGetMatchingProcess(state, out Process process)) return false;
            process.Dispose();
            return true;
        }

        static void ClearStaleState(State state)
        {
            if (state == null) return;
            Debug.LogWarning($"{Tag} 状态记录 {StatePath} 里的进程 {state.pid} 不是这个菜单启动的服务器（进程名或启动时间对不上），按陈旧记录清掉。");
            try
            {
                if (File.Exists(StatePath)) File.Delete(StatePath);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} 清不掉陈旧状态记录 {StatePath}：{e.Message}");
            }
        }

        /// <summary>
        /// 结束进程树（cmd → dotnet run → JunoFramework.Server）。看 taskkill/pkill 的退出码，结束以后再确认进程真的没了。
        /// 进程本来就不在算成功；返回 false 时 problem 写原因。
        /// </summary>
        static bool KillTree(State state, out string problem)
        {
            problem = null;
            if (!IsAlive(state)) return true;
            int pid = state.pid;

            int exitCode = -1;
            string error = null;
            try
            {
                if (Application.platform == RuntimePlatform.WindowsEditor)
                {
                    using (var kill = Process.Start(new ProcessStartInfo("taskkill", $"/PID {pid} /T /F") { UseShellExecute = false, CreateNoWindow = true }))
                    {
                        if (kill == null) error = "taskkill 没能启动";
                        else if (!kill.WaitForExit(5000)) error = "taskkill 5 秒没结束";
                        else exitCode = kill.ExitCode;
                    }
                }
                else
                {
                    using (var kill = Process.Start(new ProcessStartInfo("pkill", $"-TERM -P {pid}") { UseShellExecute = false, CreateNoWindow = true }))
                    {
                        if (kill == null) error = "pkill 没能启动";
                        else if (!kill.WaitForExit(5000)) error = "pkill 5 秒没结束";
                        else exitCode = kill.ExitCode;
                    }
                    if (TryGetMatchingProcess(state, out Process direct))
                    {
                        try { direct.Kill(); }
                        finally { direct.Dispose(); }
                    }
                }
            }
            catch (Exception e)
            {
                error = e.Message;
            }

            // 结束进程树要一点时间，别 taskkill 一返回就说成功。
            for (int i = 0; i < 30 && IsAlive(state); i++) Thread.Sleep(100);
            if (IsAlive(state))
            {
                if (TryGetMatchingProcess(state, out Process direct))
                {
                    try
                    {
                        direct.Kill();
                    }
                    catch (Exception e)
                    {
                        error = (error == null ? "" : error + "；") + $"直接结束进程失败：{e.Message}";
                    }
                    finally
                    {
                        direct.Dispose();
                    }
                }
                for (int i = 0; i < 30 && IsAlive(state); i++) Thread.Sleep(100);
            }
            if (!IsAlive(state)) return true;

            problem = $"结束不了进程树（进程 {pid}）：{error ?? "进程还活着"}（taskkill 退出码 {exitCode}）";
            return false;
        }

        static string DotnetPath()
        {
            string[] candidates = Application.platform == RuntimePlatform.WindowsEditor
                ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe") }
                : new[] { "/usr/local/share/dotnet/dotnet", "/usr/share/dotnet/dotnet", "/opt/homebrew/bin/dotnet", "/usr/local/bin/dotnet" };
            foreach (string path in candidates)
                if (File.Exists(path)) return path;
            return "dotnet";
        }

        static string Tail(string path, int lines)
        {
            try
            {
                if (!File.Exists(path)) return "（没有日志）";
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                {
                    var all = reader.ReadToEnd().Split('\n');
                    return string.Join("\n", all.Skip(Math.Max(0, all.Length - lines)));
                }
            }
            catch (Exception e)
            {
                return $"（读不了日志：{e.Message}）";
            }
        }

        static State LoadState()
        {
            try
            {
                return File.Exists(StatePath) ? JsonUtility.FromJson<State>(File.ReadAllText(StatePath)) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 原子地写状态记录（先写 .tmp 再换上去）。自己拼 JSON：后台线程起完进程就要写，不依赖只能在主线程用的 Unity 接口。
        /// 返回 false 时 problem 写原因。
        /// </summary>
        static bool SaveState(State state, out string problem)
        {
            problem = null;
            string temp = StatePath + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatePath));
                File.WriteAllText(temp, StateJson(state));
                if (File.Exists(StatePath)) File.Replace(temp, StatePath, null);
                else File.Move(temp, StatePath);
                return true;
            }
            catch (Exception e)
            {
                problem = $"状态记录 {StatePath} 没写成：{e.Message}";
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception)
                {
                    // 临时文件删不掉不影响结果
                }
                return false;
            }
        }

        static string StateJson(State state)
        {
            string devices = state.adbDevices == null
                ? "[]"
                : "[" + string.Join(",", state.adbDevices.Select(EscapeJson)) + "]";
            return "{\n  \"pid\": " + state.pid +
                   ",\n  \"processName\": " + EscapeJson(state.processName) +
                   ",\n  \"processStartTicks\": " + state.processStartTicks +
                   ",\n  \"port\": " + state.port +
                   ",\n  \"serverDir\": " + EscapeJson(state.serverDir) +
                   ",\n  \"adbDevices\": " + devices +
                   ",\n  \"startedAt\": " + EscapeJson(state.startedAt) + "\n}";
        }

        static string EscapeJson(string text) =>
            "\"" + (text ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
