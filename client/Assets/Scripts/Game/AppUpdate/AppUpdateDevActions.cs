#if UNITY_EDITOR || DEVELOPMENT_BUILD
// 只在 Editor 和开发包里编译：这是 AppUpdate 模块自己的开发面板动作，正式包里没有。
// 动作登记在 Contracts 的 DevActionRegistry 上（不引用 JunoFramework.Dev 程序集），对话框由 Dev 安装的 IDevActionDialog 提供。
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Dev;
using JunoFramework.Game.Contracts;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 开发者面板上强更检查的按钮：看这个安装包的版本和检查结果，还能模拟"要更新"，看提示和更新框。
    /// 两部分：
    /// - 开发者面板 "App Update"（Status 组）：显示 AppUpdate.Describe()（这个包的版本、检查结果、版本要求文件的地址和内容）；
    ///   "Need Update" 按钮走一遍服务器说"需要更新"之后的流程（重新检查、弹框；点框里的按钮会真的去更新）。
    /// - 启动参数 -simulateAppUpdate=required | available（WebGL 网址参数 ?simulateAppUpdate=…）：不去取版本要求文件，
    ///   模拟"最低版本 / 最新版本比这个包高一点"，看启动时 Loading 上的提示。模拟的更新地址是 SimulatedUpdateUrl。
    /// </summary>
    public static class AppUpdateDevActions
    {
        public const string AppUpdateAction = "App Update";
        public const string SimulateArgument = "simulateAppUpdate";

        /// <summary>模拟时"去更新"打开的地址（不存在的页面，只用来看点了以后确实去打开了）。</summary>
        public const string SimulatedUpdateUrl = "https://example.com/junoframework-update-test";

        static readonly string[] Buttons = { "Need Update", "Close" };

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            DevActionRegistry.RegisterAction(DevGroups.Status, AppUpdateAction,
                "Version requirement state; simulate \"Need Update\".",
                onClick: null, details: AppUpdate.Describe, dialog: ShowAsync);
            string mode = DevArguments.Value(SimulateArgument);
            if (string.IsNullOrEmpty(mode)) return;
            var policy = SimulatedPolicy(mode, Application.version);
            if (policy == null)
            {
                GameLog.Warn($"[Dev] -{SimulateArgument}={mode}: expected 'required' or 'available' (and a valid Application.version '{Application.version}').");
                return;
            }
            AppUpdate.DevSimulatePolicy(policy);
            GameLog.Info($"[Dev] -{SimulateArgument}={mode}: simulating the version requirement {policy}.");
        }

        /// <summary>模拟的版本要求：required 时最低版本比 current 高一点，available 时只有最新版本高一点。mode 不认识或 current 不是版本号时返回 null。</summary>
        public static AppVersionPolicy SimulatedPolicy(string mode, string current)
        {
            string next = NextVersion(current);
            if (next == null) return null;
            switch (mode)
            {
                case "required": return new AppVersionPolicy { minVersion = next, latestVersion = next, updateUrl = SimulatedUpdateUrl };
                case "available": return new AppVersionPolicy { minVersion = "", latestVersion = next, updateUrl = SimulatedUpdateUrl };
                default: return null;
            }
        }

        /// <summary>比 version 高一点的版本号：最后一段加一（"0.1.0" → "0.1.1"）。不是版本号时返回 null。</summary>
        public static string NextVersion(string version)
        {
            if (!AppVersion.TryParse(version, out var parsed)) return null;
            string text = parsed.ToString();
            int dot = text.LastIndexOf('.');
            int last = int.Parse(text.Substring(dot + 1));
            return text.Substring(0, dot + 1) + (last + 1);
        }

        static async UniTask ShowAsync(IDevActionDialog dialog)
        {
            int choice = await dialog.ShowPanelDialogAsync(AppUpdateAction, AppUpdate.Describe(), Buttons);
            if (choice != 0) return;
            if (!Services.IsReady)
            {
                GameLog.Warn("[Dev] App Update: services are not ready yet.");
                return;
            }
            bool update = await AppUpdateProvider.Current.ShowNeedUpdateAsync();
            GameLog.Info($"[Dev] App Update: the need-update dialog was {(update ? "confirmed (opened the update)" : "dismissed")}.");
        }
    }
}
#endif
