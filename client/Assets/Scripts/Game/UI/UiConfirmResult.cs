namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 确认框的三种结果：确定、玩家取消、被关掉，分得清是玩家自己选的还是被连带关掉的。
    /// UiManager.ConfirmResultAsync 返回它。
    /// 关下面的界面会连带关掉上面的确认框、切场景也会关掉它，这时不是玩家的选择（例：全部下载的询问只有玩家取消才记"以后再说"）。
    /// </summary>
    public enum UiConfirmResult
    {
        /// <summary>玩家点了确定。</summary>
        Confirmed,

        /// <summary>玩家取消（取消按钮、返回键）。</summary>
        Declined,

        /// <summary>被关掉了：下面的界面关了连带关掉、切场景、调用方的 ct 取消、打不开。</summary>
        Dismissed,
    }
}
