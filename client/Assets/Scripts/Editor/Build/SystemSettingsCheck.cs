using System.Linq;
using JunoFramework.Game;
using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 系统设置规矩：出包前查 SystemSettings 资产里的数值和数值数组都有限、不低于下限，坏值报字段、值和资产路径。
    /// 配置的坏值会把启动、下载、界面卡死；运行时只对致命值打错误日志并回退（DefaultFrameRate、FullDownloadBatchBundles），
    /// 不做全量净化副本、不写回资产，所以其余坏值要在出包前拦下。登记在 BuildCheckDefinitions 的 Release 入口。
    /// </summary>
    public static class SystemSettingsCheck
    {
        /// <summary>查整个项目：找不到 SystemSettings 资产也算失败。</summary>
        public static bool Check(out string problem, out string report)
        {
            var settings = QualityRules.ProjectSettingsAsset();
            if (settings == null)
            {
                problem = "找不到 SystemSettings 资源（Assets/Data/System/SystemSettings.asset）";
                report = null;
                return false;
            }
            return Check(settings, AssetDatabase.GetAssetPath(settings), out problem, out report);
        }

        /// <summary>规矩本身（正反例也用它）：assetPath 只用来在问题里指出是哪个资产。</summary>
        public static bool Check(SystemSettings settings, string assetPath, out string problem, out string report)
        {
            var problems = settings.ValueProblems();
            if (problems.Count > 0)
            {
                problem = $"系统设置的值不符合（{assetPath}；运行时只对致命值回退，不写回资产）：\n- " +
                          string.Join("\n- ", problems.Select(p => $"{assetPath}：{p}"));
                report = null;
                return false;
            }
            problem = null;
            report = $"{assetPath} 的数值、数组都有限、不低于下限";
            return true;
        }
    }
}
