using System;
using System.Linq;
using JunoFramework.Game.Native;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 出安卓包前按编译开关决定框架的返回键 Java 库进不进安装包，并打一行日志说明。
    /// 安卓返回键的编译开关（docs/modules/input-camera-rendering-quality.md 的「输入」）：编译符号 JUNOFRAMEWORK_ANDROID_BACK_KEY（Player Settings 安卓页的
    /// Scripting Define Symbols）开着时，框架的返回键转发层编进安卓包；**默认关**，返回键留给 Unity 自己处理。
    /// C# 那段由 NativeBackKey 里的 #if 管；Java 库（JunoFrameworkPlatform.androidlib）由这里在出安卓包前用 PluginImporter.SetIncludeInBuildDelegate
    /// 按同一个符号决定进不进 Gradle 工程（只在内存里，不改 .meta）。Unity 2022.3 的导入设置 Define Constraints 对 .androidlib 不起作用
    /// （2026-10-23 出包看过：加了照样进 Gradle 工程），升级 Unity 时重新确认这两样。出安卓包时打一行日志说明这次编没编进去。
    /// 同一个所有者还管账号/广告 SDK 的 Java 库（JunoFrameworkSdk.androidlib）：它属于 game-native 模块，产品没启用 game-native 时不编进包
    /// （G4/A5：l2-ads-* 只测 Ads 托管程序集，不带 game-native 的原生条目）；BuildPlanScope 对 game-native 的第二所有者跳过，见 plan §4.4。
    /// </summary>
    sealed class AndroidBackKeyBuild : IPreprocessBuildWithReport
    {
        public const string LibraryPath = "Assets/Plugins/Android/JunoFrameworkPlatform.androidlib";
        public const string SdkLibraryPath = "Assets/Plugins/Android/JunoFrameworkSdk.androidlib";

        public int callbackOrder => -90;

        /// <summary>安卓的编译符号里开着返回键的开关。</summary>
        public static bool Enabled =>
            PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android)
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(symbol => symbol.Trim() == NativeBackKey.CompileSymbol);

        /// <summary>这次构建要不要带上 game-native 的 SDK Java 库：没有产品计划（旧入口）时保持原来的“带上”。</summary>
        internal static bool IncludeSdkLibraryForPlan(BuildPlan plan) =>
            plan?.Modules?.Enabled == null || plan.Modules.Enabled.Contains("game-native");

        public void OnPreprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.Android) return;
            ApplyBackKeyLibrary();
            ApplySdkLibrary();
        }

        void ApplyBackKeyLibrary()
        {
            if (!(AssetImporter.GetAtPath(LibraryPath) is PluginImporter importer))
            {
                Debug.LogError($"[Build] 找不到安卓返回键的 Java 库 {LibraryPath}（或它不是插件）：开关 {NativeBackKey.CompileSymbol} 管不到它。");
                return;
            }
            // 静态表里按路径记的，域重新加载后就没了：每次出包前重新设
            importer.SetIncludeInBuildDelegate(_ => Enabled);
            Debug.Log(Enabled
                ? $"[Build] 安卓返回键：编进包（{NativeBackKey.CompileSymbol} 开着），游戏收得到返回键。"
                : $"[Build] 安卓返回键：不编进包（{NativeBackKey.CompileSymbol} 没开，默认），返回键留给 Unity 自己处理。");
        }

        void ApplySdkLibrary()
        {
            bool include = IncludeSdkLibraryForPlan(BuildPlanScope.Current?.Plan);
            if (!(AssetImporter.GetAtPath(SdkLibraryPath) is PluginImporter importer))
            {
                Debug.LogError($"[Build] 找不到安卓 SDK 的 Java 库 {SdkLibraryPath}（或它不是插件）：game-native 的编译开关管不到它。");
                return;
            }
            importer.SetIncludeInBuildDelegate(_ => include);
            Debug.Log(include
                ? $"[Build] 安卓 SDK Java 库：编进包（game-native 启用了 {SdkLibraryPath}）。"
                : $"[Build] 安卓 SDK Java 库：不编进包（game-native 未启用，跳过 {SdkLibraryPath}）。");
        }
    }
}
