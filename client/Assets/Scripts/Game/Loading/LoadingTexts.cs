using JunoFramework.Game.Localization;

namespace JunoFramework.Game
{
    /// <summary>
    /// 启动阶段和 Loading 上的文字 key：这些文字在表格下载之前就要显示，所以另存了一份随包。
    /// 文字在文本表 Text.xlsx 的 Boot sheet。key 以 Boot. 开头：表格下载之前也要能显示，
    /// 转换表格时另存一份随包（BootTexts.json）。Loading 用的是随包的小字体，用到的字出包前会查（docs/modules/tables-text-and-localization.md）。
    /// </summary>
    public static class LoadingTexts
    {
        public static readonly TextKey Initializing = new TextKey("Boot.Initializing");
        public static readonly TextKey Checking = new TextKey("Boot.Checking");
        public static readonly TextKey CheckingRetry = new TextKey("Boot.CheckingRetry");
        public static readonly TextKey LoadingAssets = new TextKey("Boot.LoadingAssets");
        public static readonly TextKey LoadingScene = new TextKey("Boot.LoadingScene");
        public static readonly TextKey Preparing = new TextKey("Boot.Preparing");
        public static readonly TextKey Downloading = new TextKey("Boot.Downloading");
        public static readonly TextKey NetworkRetrying = new TextKey("Boot.NetworkRetrying");
        public static readonly TextKey Retrying = new TextKey("Boot.Retrying");
        public static readonly TextKey NetworkError = new TextKey("Boot.NetworkError");
        public static readonly TextKey ContentError = new TextKey("Boot.ContentError");
        public static readonly TextKey StorageError = new TextKey("Boot.StorageError");
        public static readonly TextKey Retry = new TextKey("Boot.Retry");
        public static readonly TextKey Download = new TextKey("Boot.Download");
        public static readonly TextKey MobileDataPrompt = new TextKey("Boot.MobileDataPrompt");
        public static readonly TextKey InitFailedApp = new TextKey("Boot.InitFailedApp");
        public static readonly TextKey InitFailedWeb = new TextKey("Boot.InitFailedWeb");
        public static readonly TextKey RotateDevice = new TextKey("Boot.RotateDevice");

        // 强更检查（AppUpdate）：网页上"更新"就是刷新页面，另有一套说法。
        public static readonly TextKey UpdateRequired = new TextKey("Boot.UpdateRequired");
        public static readonly TextKey UpdateRequiredWeb = new TextKey("Boot.UpdateRequiredWeb");
        public static readonly TextKey UpdateAvailable = new TextKey("Boot.UpdateAvailable");
        public static readonly TextKey UpdateAvailableWeb = new TextKey("Boot.UpdateAvailableWeb");
        public static readonly TextKey Update = new TextKey("Boot.Update");
        public static readonly TextKey Reload = new TextKey("Boot.Reload");
        public static readonly TextKey Later = new TextKey("Boot.Later");

        // 热更新补丁（热更新流程调整）：通知窗、失败窗、磁盘空间、手机流量。都在随包的 Boot sheet 里。
        public static readonly TextKey Ok = new TextKey("Boot.Ok");
        public static readonly TextKey PatchNotice = new TextKey("Boot.PatchNotice");
        public static readonly TextKey PatchNoticeMobile = new TextKey("Boot.PatchNoticeMobile");
        public static readonly TextKey PatchWebEstimate = new TextKey("Boot.PatchWebEstimate");
        public static readonly TextKey PatchWebNetworkNote = new TextKey("Boot.PatchWebNetworkNote");
        public static readonly TextKey PatchFailed = new TextKey("Boot.PatchFailed");
        public static readonly TextKey PatchContinueOld = new TextKey("Boot.PatchContinueOld");
        public static readonly TextKey PatchStorageFull = new TextKey("Boot.PatchStorageFull");
        public static readonly TextKey PatchMobileAsk = new TextKey("Boot.PatchMobileAsk");
        public static readonly TextKey PatchMobileContinue = new TextKey("Boot.PatchMobileContinue");
        public static readonly TextKey PatchMobileStop = new TextKey("Boot.PatchMobileStop");
    }
}
