namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 加载界面切换边界判定：纯函数决定当前是否允许替换成非公共加载界面。
    /// 只有正在显示、不在收尾，而且平滑后的显示进度还没到阈值时才允许切换；阈值默认 0.90。
    /// </summary>
    public static class LoadingInterfaceSwapPolicy
    {
        /// <summary>默认的切换进度上限：显示进度达到或超过它就不再替换。</summary>
        public const float DefaultThreshold = 0.90f;

        /// <summary>
        /// 是否允许把当前加载界面换成非公共目标界面。
        /// visible 为 false（正在隐藏/已隐藏）或 ending 为 true（EndAsync 开始至 Hide 完成）时不换；
        /// displayedProgress 大于或等于 threshold 时不换。
        /// </summary>
        public static bool ShouldSwap(bool visible, bool ending, float displayedProgress, float threshold)
            => visible && !ending && displayedProgress < threshold;
    }
}
