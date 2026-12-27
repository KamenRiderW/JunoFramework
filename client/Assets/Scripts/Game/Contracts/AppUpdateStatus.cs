namespace JunoFramework.Game.Contracts
{
    /// <summary>强更检查的结果：本包相对服务器版本要求的位置。</summary>
    public enum AppUpdateStatus
    {
        NotChecked,

        /// <summary>没有远程 catalog（Editor 的 Use Asset Database、不热更的单机式）：不检查。</summary>
        NoRemote,

        /// <summary>版本要求文件取不到（网络、超时、服务器上没有）或者内容不对：照常往下走。</summary>
        Unavailable,

        UpToDate,

        /// <summary>低于最新版本（不强制）：提示"去更新 / 以后再说"。</summary>
        UpdateAvailable,

        /// <summary>低于最低版本：要更新才能进游戏。</summary>
        UpdateRequired,
    }
}
