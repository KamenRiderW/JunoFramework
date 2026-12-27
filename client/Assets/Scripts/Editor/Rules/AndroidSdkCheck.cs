using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// SDK 的 Java 代码检查：用 javac 单独编一遍项目自己的安卓库，几秒就能看到错误，不用等出包。
    /// 检查本项目自己的安卓 SDK 的 Java 代码，docs/platforms.md。用 Unity 自带的 javac 对着 android.jar 编一遍
    /// Assets/Plugins/Android/ 下各个 .androidlib 的 src/（Java 要放在 src/main/java/ 下：Unity 2022.3 给库生成的 Gradle 文件只认这个标准目录，
    /// 放别处的不会编进 APK、也不报错），几秒出错误，不用等几分钟的出包（出包时 Unity 的 Gradle 才真正编它）。
    /// SDK 的 Java 不依赖 Unity 的 classes.jar（调 UnityPlayer 走反射）、不用生成的 R 类（资源按名字取），所以能这样单独编。
    /// 菜单 JunoFramework/检查/SDK 的 Java 代码；出安卓包前也跑（PlayerBuild）。没装安卓模块时说明原因、算不通过。
    /// 编出来的 .class 放在 Library/JunoFramework/JavaCheck/（每次清空，不进 git）。
    /// </summary>
    public static class AndroidSdkCheck
    {
        public const string PluginsFolder = "Assets/Plugins/Android";
        const string OutputFolder = "Library/JunoFramework/JavaCheck";
        const int TimeoutSeconds = 120;

        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log($"[AndroidSdkCheck] SDK 的 Java 代码检查通过：{report}");
            else Debug.LogError($"[AndroidSdkCheck] {problem}");
        }

        /// <summary>编一遍。通过返回 true（report 写着编了哪些、用的哪个 JDK 和 android.jar、有没有提醒）；不通过时 problem 是原因和 javac 的输出。</summary>
        public static bool Check(out string problem, out string report)
        {
            problem = null;
            report = null;
            var sources = Directory.Exists(PluginsFolder)
                ? Directory.GetDirectories(PluginsFolder, "*.androidlib")
                    .SelectMany(lib => Directory.Exists(Path.Combine(lib, "src")) ? Directory.GetFiles(Path.Combine(lib, "src"), "*.java", SearchOption.AllDirectories) : new string[0])
                    .Select(f => f.Replace('\\', '/')).ToArray()
                : new string[0];
            if (sources.Length == 0)
            {
                report = $"{PluginsFolder} 下的 .androidlib 里没有 Java 代码，不用编。";
                return true;
            }
            var misplaced = sources.Where(f => !f.Contains(".androidlib/src/main/java/")).ToArray();
            if (misplaced.Length > 0)
            {
                problem = "这些 Java 文件不在 .androidlib 的 src/main/java/ 下，出包时不会编进 APK（也不报错；Unity 2022.3 给库生成的 Gradle 文件只认这个目录）：\n- " +
                          string.Join("\n- ", misplaced);
                return false;
            }
            string javac = JavacPath();
            if (javac == null)
            {
                problem = "找不到 javac：要装 Unity 的安卓模块（自带 OpenJDK），或者在 Preferences > External Tools 里设好 JDK。";
                return false;
            }
            string androidJar = AndroidJarPath(out string platform);
            if (androidJar == null)
            {
                problem = "找不到 android.jar：安卓模块自带的 SDK 里没有 platforms/android-*，或者 Preferences > External Tools 里的 Android SDK 不对。";
                return false;
            }

            string root = LocalMachine.ProjectRoot;
            string output = Path.Combine(root, OutputFolder);
            try
            {
                if (Directory.Exists(output)) Directory.Delete(output, true);
                Directory.CreateDirectory(output);
            }
            catch (Exception e)
            {
                problem = $"清不掉 {OutputFolder}：{e.Message}";
                return false;
            }
            // 英文的提示（中文系统上 javac 按系统编码输出中文，读回来是乱码）；源码按 UTF-8；Java 8 的语法和字节码（和 Gradle 那边一致）。
            var args = new StringBuilder("-J-Duser.language=en -encoding UTF-8 -source 8 -target 8 -Xlint:all,-options -implicit:none");
            args.Append(" -bootclasspath ").Append(Quote(androidJar)).Append(" -d ").Append(Quote(output));
            foreach (var file in sources) args.Append(' ').Append(Quote(Path.Combine(root, file)));
            int exit = LocalMachine.RunAndWait(javac, args.ToString(), root, TimeoutSeconds, out string text);
            string summary = $"{sources.Length} 个文件（{string.Join("、", sources.Select(Path.GetFileName))}），javac：{javac}，{platform}";
            if (exit != 0)
            {
                problem = $"SDK 的 Java 代码编不过（{summary}）：\n{text}";
                return false;
            }
            report = string.IsNullOrWhiteSpace(text) ? summary : $"{summary}。javac 的提醒：\n{text}";
            return true;
        }

        /// <summary>javac：Preferences 里设的 JDK（不用自带的时），没有就用安卓模块自带的 OpenJDK。</summary>
        static string JavacPath()
        {
            string exe = Application.platform == RuntimePlatform.WindowsEditor ? "javac.exe" : "javac";
            string custom = EditorPrefs.GetBool("JdkUseEmbedded", true) ? null : EditorPrefs.GetString("JdkPath");
            if (!string.IsNullOrEmpty(custom) && File.Exists(Path.Combine(custom, "bin", exe))) return Path.Combine(custom, "bin", exe);
            string embedded = Path.Combine(AndroidPlayerFolder(), "OpenJDK", "bin", exe);
            return File.Exists(embedded) ? embedded : null;
        }

        /// <summary>版本最高的 android.jar（Preferences 里设的 SDK，不用自带的时；没有就用自带的）。</summary>
        static string AndroidJarPath(out string platform)
        {
            platform = null;
            string custom = EditorPrefs.GetBool("SdkUseEmbedded", true) ? null : EditorPrefs.GetString("AndroidSdkRoot");
            string sdk = !string.IsNullOrEmpty(custom) && Directory.Exists(custom) ? custom : Path.Combine(AndroidPlayerFolder(), "SDK");
            string platforms = Path.Combine(sdk, "platforms");
            if (!Directory.Exists(platforms)) return null;
            var best = Directory.GetDirectories(platforms, "android-*")
                .Select(d => (dir: d, level: int.TryParse(Path.GetFileName(d).Substring("android-".Length), out int n) ? n : -1))
                .Where(p => p.level > 0 && File.Exists(Path.Combine(p.dir, "android.jar")))
                .OrderByDescending(p => p.level).FirstOrDefault();
            if (best.dir == null) return null;
            platform = Path.GetFileName(best.dir);
            return Path.Combine(best.dir, "android.jar");
        }

        static string AndroidPlayerFolder() => Path.Combine(EditorApplication.applicationContentsPath, "PlaybackEngines", "AndroidPlayer");

        static string Quote(string path) => "\"" + path.Replace('\\', '/') + "\"";
    }
}
