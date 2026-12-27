using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 两个本机服务器共用的小工具：查端口有没有被占、跑命令等它结束、给手机转发端口。
    /// 本机上的小事，资源服务器（LocalServer）和游戏服务器（GameServer）两个菜单共用：端口有没有被占、跑一个命令等它结束、
    /// adb reverse（安卓测试机访问自己的 127.0.0.1 时转到电脑上）。
    /// </summary>
    static class LocalMachine
    {
        public static string ProjectRoot => Path.GetDirectoryName(Application.dataPath);

        /// <summary>端口被别的程序占着（自己试着监听一下）。</summary>
        public static bool IsPortInUse(int port)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return false;
            }
            catch (SocketException)
            {
                return true;
            }
        }

        /// <summary>
        /// 跑一个命令等它结束，返回退出码（启动不了、超时返回 -1，原因在 output）。output 是标准输出加标准错误（UTF-8）。
        /// dotnet 的使用统计和横幅关掉（用户定的，docs/decisions/protocol-tables-and-server.md）。
        /// </summary>
        public static int RunAndWait(string exe, string arguments, string workingDirectory, int timeoutSeconds, out string output)
        {
            output = "";
            try
            {
                var start = new ProcessStartInfo(exe, arguments)
                {
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                start.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                start.EnvironmentVariables["DOTNET_NOLOGO"] = "1";
                using (var process = Process.Start(start))
                {
                    if (process == null) return -1;
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(timeoutSeconds * 1000))
                    {
                        try { process.Kill(); } catch (Exception) { }
                        output = $"{exe} {arguments} 超过 {timeoutSeconds} 秒没结束";
                        return -1;
                    }
                    process.WaitForExit();
                    output = (stdout.Result + stderr.Result).Trim();
                    return process.ExitCode;
                }
            }
            catch (Exception e)
            {
                output = e.Message;
                return -1;
            }
        }

        /// <summary>adb 的位置：Unity 里设的 Android SDK 的，没有就用 Unity 自带的；都没有返回 null。</summary>
        public static string AdbPath()
        {
            string sdk = EditorPrefs.GetString("AndroidSdkRoot");
            string custom = string.IsNullOrEmpty(sdk) ? null : Path.Combine(sdk, "platform-tools", "adb.exe");
            if (custom != null && File.Exists(custom)) return custom;
            string embedded = Path.Combine(EditorApplication.applicationContentsPath, "PlaybackEngines", "AndroidPlayer", "SDK", "platform-tools", "adb.exe");
            return File.Exists(embedded) ? embedded : null;
        }

        /// <summary>跑一条 adb 命令（最多等 10 秒），退出码 0 算成功；没有 adb 算失败。</summary>
        public static bool RunAdb(string arguments, out string output)
        {
            output = "";
            string adb = AdbPath();
            return adb != null && RunAndWait(adb, arguments, ProjectRoot, 10, out output) == 0;
        }

        /// <summary>给每台连着的设备做 adb reverse tcp:port tcp:port，返回做成的设备；没有 adb、没连手机返回空数组。</summary>
        public static string[] AdbReverse(int port)
        {
            if (!RunAdb("devices", out string output)) return Array.Empty<string>();
            var devices = output.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith("\tdevice"))
                .Select(l => l.Substring(0, l.IndexOf('\t'))).ToArray();
            return devices.Where(d => RunAdb($"-s {d} reverse tcp:{port} tcp:{port}", out _)).ToArray();
        }

        /// <summary>去掉 AdbReverse 做的转发（devices 是它返回的；null 什么都不做）。</summary>
        public static void AdbRemoveReverse(string[] devices, int port)
        {
            if (devices == null) return;
            foreach (string device in devices) RunAdb($"-s {device} reverse --remove tcp:{port}", out _);
        }
    }
}
