using HybridCLR.Editor.Settings;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 出包时的保险：Windows 这类 Mono 平台出包前自动关掉 HybridCLR，免得它把平台强行改成 IL2CPP。
    /// Mono 平台（Windows）出包时 HybridCLR 必须是关的——开着的话它在自己的出包检查（callbackOrder 0）里
    /// 会把当前平台强行切成 IL2CPP（这台机器的 Windows 只有 Mono）。正常走 JunoFramework 的出包菜单时 CodeBuild 已经按平台设好，这里只防漏网的情况。
    /// </summary>
    sealed class CodeBuildHooks : IPreprocessBuildWithReport
    {
        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report)
        {
            var settings = HybridCLRSettings.Instance;
            if (CodeBuild.IsIl2Cpp(report.summary.platform) || !settings.enable) return;
            settings.enable = false;
            HybridCLRSettings.Save();
            Debug.LogWarning($"[Code] {report.summary.platform} 用 Mono：出包前把 HybridCLR 关掉了（开着时它会把平台强行切成 IL2CPP）。出包请用 JunoFramework 的出包菜单。");
        }
    }
}
