using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.HostingServices;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 测包用的本机资源服务器：一键启动、停止，开发包和本地测试正式包从它下载远程内容。
    /// 用法见 docs/modules/testing-and-dev-tools.md；起菜单叫"资源服务器"，免得和游戏服务器 GameServer 分不清。开发包和本地测试正式包的远程内容都从
    /// http://127.0.0.1:[Hosting Service 端口] 下载，测包前要先把本机架成服务器。菜单 JunoFramework/测包/（路径在 JunoFrameworkTools）：
    /// - 启动资源服务器（开发包内容 / 本地测试正式包内容）：按当前平台启动。
    ///   Windows、安卓等用 Addressables 的 Hosting Service「Local Hosting」，目录设成这个平台的内容（ServerData/[平台] 或
    ///   ServerData/Production/[平台]）；WebGL 由 Unity 在后台启动 python Tools/serve_webgl.py（它同时提供页面和内容，
    ///   两者用同一个端口，所以先停 Hosting Service），日志在 Library/JunoFramework/serve_webgl.log。
    ///   安卓连着手机时顺带 adb reverse（手机访问自己的 127.0.0.1 时转到电脑上）。
    ///   启动后从服务器取一次 catalog 的 .hash，和本地文件比对，确认提供的是对的内容。
    /// - 停止资源服务器：停掉服务器、去掉 adb reverse，把 Hosting Service 的目录还原成启动前的值（它存在 AddressableAssetSettings.asset 里，
    ///   不还原会留下改动）。Unity 退出时也会自动停。
    /// - 资源服务器状态：当前状态，再比对一次 catalog。
    /// Hosting Service 的目录会被 Addressables 重新算：每次域重载（编译、切平台）、出包时切 profile 等设置变化时，它按当前平台和
    /// profile 重设目录（HostingServicesManager.OnEnable / OnSettingsModification），所以以前"有时跟着平台走、有时不跟"。
    /// 这里在这些时候检查：状态记录说服务器开着、目录里却没有要提供的内容（或者混进了别的 ServerData 目录，比如本地测试正式包被重算成
    /// 开发包的目录），就改回来并打一条日志。状态记录在 Library/JunoFramework/LocalServer.json。
    /// </summary>
    [InitializeOnLoad]
    public static class LocalServer
    {
        const string Tag = "[LocalServer]";
        const string StatePath = "Library/JunoFramework/LocalServer.json";
        const string PythonLogPath = "Library/JunoFramework/serve_webgl.log";
        const string ServeScript = "Tools/serve_webgl.py";
        const int DefaultPort = 59338;

        [Serializable]
        class State
        {
            public string server;          // "hosting" 或 "python"
            public string target;          // 启动时的平台
            public bool releaseLocal;      // 本地测试正式包的内容
            public string contentDir;
            public string buildDir;        // WebGL 的页面目录
            public int port;
            public string[] originalRoots; // 启动前 Hosting Service 的目录，Stop 时还原
            public int pythonPid;
            public string[] adbDevices;    // 做了 adb reverse 的设备
            public string startedAt;
        }

        static bool _ensureScheduled;

        static LocalServer()
        {
            AddressableAssetSettings.OnModificationGlobal += (s, e, o) => ScheduleEnsure();
            EditorApplication.quitting += () => Stop(quiet: true);
            ScheduleEnsure();
        }

        internal static void StartDevelopmentMenu() => Start(false);

        internal static void StartReleaseLocalMenu() => Start(true);

        internal static void StopMenu() => Stop(quiet: false);

        internal static void StatusMenu() => Debug.Log($"{Tag} {Describe()}");

        // ---- 启动 ----

        /// <summary>启动前的快照：停旧服务器之前记下现在的状态，新服务器起不来时按它还原。</summary>
        sealed class PreviousServer
        {
            public State State;
            public string[] Roots;
            public bool HostingRunning;
        }

        /// <summary>按当前平台启动。已经开着就先停再启动。成功返回 true，失败时 Console 里有原因。</summary>
        public static bool Start(bool releaseLocal)
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            string what = releaseLocal ? "本地测试正式包" : "开发包";
            string contentDir = releaseLocal ? $"ServerData/Production/{target}" : $"ServerData/{target}";
            string hashFile = CatalogHashFileName();
            string buildDir = releaseLocal ? "Builds/WebGL/ReleaseLocal" : "Builds/WebGL/Development";
            if (!File.Exists(Path.Combine(contentDir, hashFile)))
            {
                Debug.LogError($"{Tag} 启动中止：{contentDir}/{hashFile} 不存在。先出{what}" +
                               $"（菜单 {JunoFrameworkTools.BuildMenuFor(target, !releaseLocal, releaseLocal)}）。");
                return false;
            }

            var previous = LoadState();
            var hosting = FindHosting();
            int port = hosting?.HostingServicePort > 0 ? hosting.HostingServicePort : DefaultPort;

            // 前置检查：全做完才停旧服务器、改 Hosting Service 的目录。现在只读，失败时项目状态一点没动。
            string problem = Preflight(target, releaseLocal, buildDir, port, previous, hosting);
            if (problem != null)
            {
                Debug.LogError($"{Tag} 启动中止：{problem}");
                return false;
            }

            var before = new PreviousServer
            {
                State = previous,
                Roots = hosting?.HostingServiceContentRoots.ToArray(),
                HostingRunning = hosting != null && hosting.IsHostingServiceRunning,
            };

            // 停旧的状态记录里的服务器；停不干净就不启动新的（否则两个服务器抢同一个端口，状态也说不清）。
            if (previous != null && !Stop(quiet: true))
            {
                Debug.LogError($"{Tag} 启动中止：先停掉正在运行的旧资源服务器失败（状态记录保留在 {StatePath}），修好后重试。");
                return false;
            }
            // 旧的服务器刚停，端口可能要一会儿才释放。
            if (previous != null && previous.port == port && !WaitForPortFree(port, 5))
            {
                Debug.LogError($"{Tag} 启动中止：旧服务器停了，但端口 {port} 5 秒内没释放。");
                RestorePrevious(before, hosting);
                return false;
            }

            var state = new State
            {
                target = target.ToString(),
                releaseLocal = releaseLocal,
                contentDir = contentDir,
                buildDir = target == BuildTarget.WebGL ? buildDir : null,
                port = port,
                startedAt = DateTime.Now.ToString("MM-dd HH:mm"),
            };

            try
            {
                if (target == BuildTarget.WebGL)
                {
                    if (!StartPython(state, hosting)) return FailStart(state, hosting, before, "serve_webgl.py 没能启动");
                }
                else
                {
                    if (!StartHosting(state, hosting)) return FailStart(state, hosting, before, "Hosting Service 没能启动");
                    if (target == BuildTarget.Android) state.adbDevices = LocalMachine.AdbReverse(port);
                }

                if (!SaveState(state, out string saveError))
                {
                    // 状态存不下来就不留一个没人管的服务器进程：停掉、还原，报错让人重试。
                    Debug.LogError($"{Tag} 启动失败：{saveError}");
                    return FailStart(state, hosting, before, "状态记录没写成");
                }
            }
            catch (Exception e)
            {
                return FailStart(state, hosting, before, e.Message);
            }

            string check = VerifyCatalog(state, hashFile, waitSeconds: target == BuildTarget.WebGL ? 8 : 3);
            var sb = new StringBuilder();
            sb.Append($"已启动：{target}，{what}的内容，http://127.0.0.1:{port}/（{(state.server == "python" ? "serve_webgl.py" : "Hosting Service")}）");
            sb.Append($"\n- 内容目录：{contentDir}");
            if (state.buildDir != null) sb.Append($"\n- 页面目录：{state.buildDir}（浏览器打开 http://127.0.0.1:{port}/ ，跑冒烟测试加 ?runSmokeTests）");
            sb.Append($"\n- {check}");
            if (target == BuildTarget.Android)
                sb.Append(state.adbDevices != null && state.adbDevices.Length > 0
                    ? $"\n- adb reverse tcp:{port}：{string.Join("、", state.adbDevices)}"
                    : $"\n- 没找到连着的手机，没做 adb reverse：连上手机后再点一次启动，或者手动执行 adb reverse tcp:{port} tcp:{port}");
            sb.Append($"\n测完用 {JunoFrameworkTools.MenuServerStop} 停掉。");
            if (check.StartsWith("catalog 和本地一致")) Debug.Log($"{Tag} {sb}");
            else Debug.LogError($"{Tag} {sb}");
            return true;
        }

        /// <summary>启动失败的收尾：停掉这次起了的东西、按快照还原，返回 false（调用方直接 return）。</summary>
        static bool FailStart(State state, HttpHostingService hosting, PreviousServer before, string reason)
        {
            StopStarted(state, hosting);
            RestorePrevious(before, hosting);
            Debug.LogError($"{Tag} 启动失败：{reason}。已经停掉这次启动的东西" +
                           (before?.State != null ? "，并按启动前的状态记录还原" : "，Hosting Service 的目录也还原成启动前的值") + "。");
            return false;
        }

        /// <summary>只读检查：平台、内容、端口、Hosting Service 都在，才允许停/改。</summary>
        static string Preflight(BuildTarget target, bool releaseLocal, string buildDir, int port, State previous, HttpHostingService hosting)
        {
            if (target == BuildTarget.WebGL)
            {
                if (!File.Exists(Path.Combine(buildDir, "index.html")))
                    return $"{buildDir}/index.html 不存在，先出 WebGL 的{(releaseLocal ? "本地测试正式包" : "开发包")}。";
            }
            else
            {
                if (hosting == null)
                    return $"找不到 Hosting Service「{AssetConventions.HostingServiceName}」，先执行 {JunoFrameworkTools.MenuApplyRemoteSettings}。";
            }
            if (LocalMachine.IsPortInUse(port) && !OwnsPort(previous, port, hosting))
                return $"端口 {port} 被别的程序占着（可能是在命令行手动开的 serve_webgl.py），先关掉它。";
            return null;
        }

        /// <summary>端口被占着时，是不是这个菜单上次启动的服务器还开着（那就由这次启动先停它）。</summary>
        static bool OwnsPort(State previous, int port, HttpHostingService hosting)
        {
            if (previous == null || previous.port != port) return false;
            if (previous.server == "python") return IsPythonAlive(previous.pythonPid);
            return previous.server == "hosting" && hosting != null && hosting.IsHostingServiceRunning;
        }

        static bool StartHosting(State state, HttpHostingService hosting)
        {
            if (hosting == null)
            {
                Debug.LogError($"{Tag} 启动中止：找不到 Hosting Service「{AssetConventions.HostingServiceName}」，先执行 {JunoFrameworkTools.MenuApplyRemoteSettings}。");
                return false;
            }
            // 先记下原来的目录：启动失败时还原。
            state.server = "hosting";
            state.originalRoots = hosting.HostingServiceContentRoots.ToArray();
            SetRoots(hosting, state.contentDir);
            return true;
        }

        /// <summary>WebGL：先停 Hosting Service（页面和内容都要用这个端口），再在后台起 serve_webgl.py。前置检查已经在 Preflight 做过。</summary>
        static bool StartPython(State state, HttpHostingService hosting)
        {
            if (hosting != null && hosting.IsHostingServiceRunning) hosting.StopHostingService();
            if (!LaunchPython(state)) return false;
            state.server = "python";
            return true;
        }

        /// <summary>起 serve_webgl.py（试 python、py 两个命令名），设好 state.pythonPid。找不到 Python 返回 false。</summary>
        static bool LaunchPython(State state)
        {
            string args = $"{ServeScript} --port {state.port} --build {state.buildDir} --data {state.contentDir} --log {PythonLogPath}";
            var errors = new List<string>();
            foreach (var exe in new[] { "python", "py" })
            {
                try
                {
                    var process = Process.Start(new ProcessStartInfo(exe, args)
                    {
                        WorkingDirectory = LocalMachine.ProjectRoot,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    if (process == null)
                    {
                        errors.Add($"{exe}：Process.Start 返回了 null");
                        continue;
                    }
                    state.pythonPid = process.Id;
                    return true;
                }
                catch (System.ComponentModel.Win32Exception e)
                {
                    // 这个名字的程序不存在，试下一个
                    errors.Add($"{exe}：{e.Message}");
                }
            }
            Debug.LogError($"{Tag} 启动中止：找不到 Python（试了 python、py）：{string.Join("；", errors)}。" +
                           $"装好 Python 3 后再试，或者在项目根目录手动执行 python {args}");
            return false;
        }

        /// <summary>停掉这次启动到一半的东西（不碰状态文件）。</summary>
        static void StopStarted(State state, HttpHostingService hosting)
        {
            if (state != null && state.server == "python" && state.pythonPid > 0 && !KillPython(state.pythonPid, out string problem))
                Debug.LogWarning($"{Tag} 收尾：{problem}");
            if (hosting != null && hosting.IsHostingServiceRunning)
            {
                try
                {
                    hosting.StopHostingService();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"{Tag} 收尾：停 Hosting Service 失败：{e.Message}");
                }
            }
        }

        /// <summary>启动失败后按快照还原：Hosting Service 的目录/运行状态、状态记录里的服务器尽量重新启动。</summary>
        static void RestorePrevious(PreviousServer before, HttpHostingService hosting)
        {
            try
            {
                if (before == null)
                {
                    // 没有任何快照：把 Hosting Service 的目录改回启动前的值（若改过）。
                    return;
                }
                if (before.State == null)
                {
                    if (hosting != null && before.Roots != null) RestoreRoots(hosting, before.Roots);
                    if (hosting != null && before.HostingRunning && !hosting.IsHostingServiceRunning) hosting.StartHostingService();
                    return;
                }

                var state = before.State;
                if (state.server == "python")
                {
                    if (IsPythonAlive(state.pythonPid))
                    {
                        SaveState(state, out _); // 进程还在（比如启动失败在起 python 之前），状态记录写回去
                        Debug.Log($"{Tag} 已按启动前的状态记录还原：serve_webgl.py（进程 {state.pythonPid}）还在运行。");
                        return;
                    }
                    bool launched = LaunchPython(state);
                    string pythonError = launched ? null : "Python 没能启动";
                    if (launched) SaveState(state, out pythonError);
                    if (pythonError != null)
                    {
                        Debug.LogError($"{Tag} 原来的 serve_webgl.py 没能重新启动：{pythonError}。手动执行：python {ServeScript} --port {state.port} --build {state.buildDir} --data {state.contentDir}");
                        return;
                    }
                    Debug.Log($"{Tag} 已按启动前的状态记录还原：重新启动了 serve_webgl.py（进程 {state.pythonPid}）。");
                    return;
                }

                string[] roots = before.Roots ?? (state.originalRoots != null && state.originalRoots.Length > 0 ? state.originalRoots : new[] { state.contentDir });
                if (hosting == null) throw new InvalidOperationException("找不到 Hosting Service");
                RestoreRoots(hosting, roots);
                if (!hosting.IsHostingServiceRunning) hosting.StartHostingService();
                if (!SaveState(state, out string hostingError))
                    throw new InvalidOperationException(hostingError);
                Debug.Log($"{Tag} 已按启动前的状态记录还原：Hosting Service 的目录 {string.Join(";", roots)}，服务重新开着。");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 启动失败后按状态记录还原也失败了：{e.Message}。检查 Hosting Service 的目录（启动前是 " +
                               (before?.Roots == null ? "（没记下）" : string.Join(";", before.Roots)) + "），确认没在运行后手动点启动。");
            }
        }

        static void RestoreRoots(HttpHostingService hosting, string[] roots)
        {
            if (hosting.IsHostingServiceRunning) hosting.StopHostingService();
            hosting.HostingServiceContentRoots.Clear();
            hosting.HostingServiceContentRoots.AddRange(roots);
        }

        /// <summary>等端口释放（旧的服务器刚停时用），最多等 seconds 秒。</summary>
        static bool WaitForPortFree(int port, int seconds)
        {
            var deadline = DateTime.Now.AddSeconds(seconds);
            while (true)
            {
                if (!LocalMachine.IsPortInUse(port)) return true;
                if (DateTime.Now >= deadline) return false;
                System.Threading.Thread.Sleep(200);
            }
        }

        // ---- 停止 ----

        public static bool Stop(bool quiet)
        {
            var state = LoadState();
            var hosting = FindHosting();
            var done = new List<string>();
            var failures = new List<string>();

            if (state != null && state.server == "python")
            {
                if (KillPython(state.pythonPid, out string killProblem))
                    done.Add($"结束了 serve_webgl.py（进程 {state.pythonPid}）");
                else
                    failures.Add(killProblem);
            }
            bool hostingStopFailed = false;
            if (hosting != null && hosting.IsHostingServiceRunning)
            {
                try
                {
                    hosting.StopHostingService();
                    done.Add("停了 Hosting Service");
                }
                catch (Exception e)
                {
                    hostingStopFailed = true;
                    failures.Add($"停 Hosting Service 失败：{e.Message}");
                }
            }
            // JsonUtility 把没设过的数组读成空数组（不是 null）：WebGL 那种没动过 Hosting Service 目录的，不还原。
            if (state?.originalRoots != null && state.originalRoots.Length > 0 && hosting != null && !hostingStopFailed)
            {
                try
                {
                    hosting.HostingServiceContentRoots.Clear();
                    hosting.HostingServiceContentRoots.AddRange(state.originalRoots);
                    done.Add($"Hosting Service 的目录还原成 {string.Join(";", state.originalRoots)}");
                }
                catch (Exception e)
                {
                    failures.Add($"还原 Hosting Service 的目录失败：{e.Message}");
                }
            }
            if (state?.adbDevices != null)
            {
                try
                {
                    LocalMachine.AdbRemoveReverse(state.adbDevices, state.port);
                    if (state.adbDevices.Length > 0) done.Add($"去掉了 adb reverse tcp:{state.port}（{string.Join("、", state.adbDevices)}）");
                }
                catch (Exception e)
                {
                    failures.Add($"去掉 adb reverse 失败：{e.Message}");
                }
            }

            if (failures.Count > 0)
            {
                // 停不干净就不删状态记录：里面的进程号、目录还原值下次停止/启动还要用。
                Debug.LogError($"{Tag} 停止没完成：{string.Join("；", failures)}" +
                               (done.Count > 0 ? $"\n已经做了：{string.Join("；", done)}" : "") +
                               $"\n状态记录保留在 {StatePath}，修好后可以再点一次停止。");
                return false;
            }

            try
            {
                if (state != null && File.Exists(StatePath)) File.Delete(StatePath);
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 服务器已经停了，但状态记录 {StatePath} 删不掉：{e.Message}。再点一次停止会重试。");
                return false;
            }
            if (hosting != null)
            {
                // Hosting Service 的"是否在运行"只在域重载时更新（BaseHostingService.WasEnabled），停了以后内存里还是 true，一存盘就写进
                // 设置文件：下次打开 Unity 会自己启动，git 里也多一处改动。这里改成 false；文件里已经留下了运行标志或别的目录时才存一次
                // （每次存盘 Unity 都会重写 m_currentHash，没必要时不存）。
                WasEnabledProperty?.SetValue(hosting, false);
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                string ourRoots = state?.originalRoots != null && state.originalRoots.Length > 0 ? state.contentDir : null;
                if (settings != null && SettingsFileNeedsSave(settings, ourRoots))
                {
                    EditorUtility.SetDirty(settings);
                    AssetDatabase.SaveAssetIfDirty(settings);
                    done.Add("设置文件里 Hosting Service 的记录改回了没在运行");
                }
            }

            if (!quiet || done.Count > 0)
                Debug.Log($"{Tag} {(done.Count == 0 ? "没有在运行的资源服务器。" : "已停止：" + string.Join("；", done) + "。")}" +
                          (LocalMachine.IsPortInUse(state?.port ?? DefaultPort) ? $"\n注意：端口 {state?.port ?? DefaultPort} 还被别的程序占着（不是这个菜单启动的），要手动关掉。" : ""));
            return true;
        }

        static readonly System.Reflection.PropertyInfo WasEnabledProperty = typeof(BaseHostingService)
            .GetProperty("WasEnabled", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        /// <summary>
        /// 服务器开着时有人把设置存了盘，文件里留下了这个菜单造成的记录：Hosting Service"在运行"，或者目录正好是菜单设的 ourRoots
        /// （null 表示菜单没改过目录）。只认菜单自己造成的：文件里的目录本来就常常和内存里的不一样（Addressables 按当前平台重算，
        /// 文件里是上次存盘时的），比较"是否一样"会把别的平台的目录写进去。
        /// </summary>
        static bool SettingsFileNeedsSave(AddressableAssetSettings settings, string ourRoots)
        {
            string text = File.ReadAllText(AssetDatabase.GetAssetPath(settings));
            var enabled = System.Text.RegularExpressions.Regex.Match(text, @"m_Data: (\w+)\r?\n\s*m_Key: IsEnabled");
            var roots = System.Text.RegularExpressions.Regex.Match(text, @"m_Data: ([^\r\n]*)\r?\n\s*m_Key: ContentRoot");
            return (enabled.Success && enabled.Groups[1].Value == "True")
                   || (ourRoots != null && roots.Success && roots.Groups[1].Value == ourRoots);
        }

        /// <summary>
        /// 结束 serve_webgl.py。"python" 这个命令可能是个启动器（Windows 的 Python 安装管理器），真正的 Python 是它的子进程，
        /// 所以按进程树结束（taskkill /T）。检查 taskkill 的退出码，结束以后再确认进程真的没了。
        /// 返回 false 时 problem 写原因；进程已经不在了（或者进程号被别的程序用了）算成功——没有我们的进程要停。
        /// </summary>
        static bool KillPython(int pid, out string problem)
        {
            problem = null;
            Process process;
            try
            {
                process = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                return true; // 进程已经不在了
            }
            if (!process.ProcessName.StartsWith("py", StringComparison.OrdinalIgnoreCase))
            {
                // 进程号已经被别的程序用了：serve_webgl.py 已经不在，不能去杀别人的进程。
                Debug.LogWarning($"{Tag} 进程 {pid} 现在是 {process.ProcessName}，不是 serve_webgl.py（进程号被别的程序用了），不再按这个进程号结束。");
                process.Dispose();
                return true;
            }

            int exitCode = -1;
            string killError = null;
            try
            {
                using (var kill = Process.Start(new ProcessStartInfo("taskkill", $"/PID {pid} /T /F") { UseShellExecute = false, CreateNoWindow = true }))
                {
                    if (kill == null) killError = "taskkill 没能启动";
                    else if (!kill.WaitForExit(5000)) killError = "taskkill 5 秒没结束";
                    else exitCode = kill.ExitCode;
                }
            }
            catch (Exception e)
            {
                killError = $"taskkill 失败：{e.Message}";
            }

            bool exited;
            try
            {
                exited = process.HasExited;
            }
            catch (InvalidOperationException)
            {
                exited = false;
            }
            if (!exited)
            {
                try
                {
                    process.Kill();
                }
                catch (Exception e)
                {
                    killError = (killError == null ? "" : killError + "；") + $"直接结束进程失败：{e.Message}";
                }
                try
                {
                    exited = process.WaitForExit(3000);
                }
                catch (Exception e)
                {
                    killError = (killError == null ? "" : killError + "；") + $"等进程结束失败：{e.Message}";
                }
                if (!exited)
                {
                    try
                    {
                        exited = process.HasExited;
                    }
                    catch (InvalidOperationException)
                    {
                        exited = true; // 进程对象已经不在了
                    }
                }
            }
            process.Dispose();
            if (exited) return true;

            problem = $"结束不了 serve_webgl.py（进程 {pid}）：{killError ?? "进程还活着"}（taskkill 退出码 {exitCode}）";
            return false;
        }

        // ---- 状态 ----

        static string Describe()
        {
            var state = LoadState();
            var hosting = FindHosting();
            var sb = new StringBuilder("状态：");
            sb.Append($"\n- 当前平台：{EditorUserBuildSettings.activeBuildTarget}");
            sb.Append(hosting == null
                ? $"\n- Hosting Service「{AssetConventions.HostingServiceName}」不存在"
                : $"\n- Hosting Service：{(hosting.IsHostingServiceRunning ? "运行中" : "没在运行")}，端口 {hosting.HostingServicePort}，目录 {string.Join(";", hosting.HostingServiceContentRoots)}");
            if (state == null)
            {
                sb.Append("\n- 这个菜单没有启动过服务器（或者已经停了）");
                if (LocalMachine.IsPortInUse(hosting?.HostingServicePort ?? DefaultPort) && (hosting == null || !hosting.IsHostingServiceRunning))
                    sb.Append($"\n- 注意：端口 {hosting?.HostingServicePort ?? DefaultPort} 被别的程序占着");
                return sb.ToString();
            }
            sb.Append($"\n- 启动于 {state.startedAt}：{state.target}，{(state.releaseLocal ? "本地测试正式包" : "开发包")}的内容，{state.contentDir}");
            if (state.server == "python")
                sb.Append($"\n- serve_webgl.py：{(IsPythonAlive(state.pythonPid) ? $"运行中（进程 {state.pythonPid}）" : "已经不在运行")}，页面目录 {state.buildDir}，日志 {PythonLogPath}");
            if (state.adbDevices != null && state.adbDevices.Length > 0)
                sb.Append($"\n- adb reverse tcp:{state.port}：{string.Join("、", state.adbDevices)}");
            if (state.target != EditorUserBuildSettings.activeBuildTarget.ToString())
                sb.Append($"\n- 注意：平台已经切到 {EditorUserBuildSettings.activeBuildTarget}，服务器提供的还是 {state.target} 的内容，要测这个平台就重新 Start");
            sb.Append($"\n- {VerifyCatalog(state, CatalogHashFileName(), 0)}");
            return sb.ToString();
        }

        /// <summary>一句话的状态（工具面板顶部用，不发请求）。</summary>
        public static string ShortStatus()
        {
            var state = LoadState();
            var hosting = FindHosting();
            if (state != null && state.server == "python")
                return IsPythonAlive(state.pythonPid) ? $"开着：serve_webgl.py，{state.contentDir}" : "状态记录说开着，但 serve_webgl.py 已经不在运行（点停止清理）";
            if (hosting != null && hosting.IsHostingServiceRunning)
                return $"开着：Hosting Service，{string.Join(";", hosting.HostingServiceContentRoots)}" + (state == null ? "（不是这个菜单启动的）" : "");
            return state != null ? "状态记录说开着，但 Hosting Service 没在运行（点停止清理）" : "没在运行";
        }

        static bool IsPythonAlive(int pid)
        {
            try
            {
                var process = Process.GetProcessById(pid);
                return !process.HasExited && process.ProcessName.StartsWith("py", StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        /// <summary>从服务器取 catalog 的 .hash 和本地文件比对。waitSeconds：服务器刚启动时最多等这么久。</summary>
        static string VerifyCatalog(State state, string hashFile, int waitSeconds)
        {
            string local = Path.Combine(state.contentDir, hashFile);
            if (!File.Exists(local)) return $"本地没有 {local}，没法比对";
            string expected = File.ReadAllText(local).Trim();
            string url = $"http://127.0.0.1:{state.port}/{hashFile}";
            var deadline = DateTime.Now.AddSeconds(waitSeconds);
            string error;
            do
            {
                try
                {
                    var request = (HttpWebRequest)WebRequest.Create(url);
                    request.Timeout = 2000;
                    request.Proxy = null; // 本机地址不走系统代理
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream()))
                    {
                        string served = reader.ReadToEnd().Trim();
                        return served == expected
                            ? $"catalog 和本地一致（{url}）"
                            : $"服务器上的 catalog 和 {local} 不一致：提供的不是这个目录的内容（服务器 {served}，本地 {expected}）";
                    }
                }
                catch (WebException e)
                {
                    error = e.Message;
                }
                if (DateTime.Now < deadline) System.Threading.Thread.Sleep(500);
            } while (DateTime.Now < deadline);
            return $"取不到 {url}（{error}）" + (state.server == "python" ? $"，看 {PythonLogPath}" : "");
        }

        // ---- 目录被 Addressables 重设时改回来 ----

        static void ScheduleEnsure()
        {
            if (_ensureScheduled) return;
            _ensureScheduled = true;
            // 用 update 而不是 delayCall：编辑器失焦时 delayCall 可能迟迟不执行。
            EditorApplication.update += EnsureRoots;
        }

        static void EnsureRoots()
        {
            EditorApplication.update -= EnsureRoots;
            _ensureScheduled = false;
            var state = LoadState();
            if (state == null || state.server != "hosting") return;
            var hosting = FindHosting();
            if (hosting == null || !hosting.IsHostingServiceRunning) return;
            // 重算出来的目录里有要提供的内容目录、没有别的 ServerData 目录就不用管（开发包的情况：它会多一个 Library 下随包内容的目录，无害）；
            // 本地测试正式包会被重算成开发包的目录，要改回来。
            var roots = hosting.HostingServiceContentRoots;
            if (roots.Contains(state.contentDir) && roots.All(r => r == state.contentDir || !r.StartsWith("ServerData"))) return;
            string was = string.Join(";", roots);
            SetRoots(hosting, state.contentDir);
            Debug.Log($"{Tag} Addressables 把 Hosting Service 的目录重设成了 {was}（域重载或设置变化时它会按当前平台和 profile 重算），已改回 {state.contentDir}。");
        }

        static void SetRoots(HttpHostingService hosting, string contentDir)
        {
            if (hosting.IsHostingServiceRunning) hosting.StopHostingService();
            hosting.HostingServiceContentRoots.Clear();
            hosting.HostingServiceContentRoots.Add(contentDir);
            hosting.StartHostingService();
        }

        // ---- 工具 ----

        static HttpHostingService FindHosting()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            return settings?.HostingServicesManager.HostingServices
                .FirstOrDefault(s => s.DescriptiveName == AssetConventions.HostingServiceName) as HttpHostingService;
        }

        static string CatalogHashFileName()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            return $"catalog_{settings?.PlayerBuildVersion ?? PlayerSettings.bundleVersion}.hash";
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

        /// <summary>原子地写状态记录：先写 .tmp，再换上去，写一半不会留下坏的状态文件。</summary>
        static bool SaveState(State state, out string problem)
        {
            problem = null;
            string temp = StatePath + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatePath));
                File.WriteAllText(temp, JsonUtility.ToJson(state, true));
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
    }
}
