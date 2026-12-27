namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 强更提示里的一个按钮：文字，以及提示期间要不要收起进度条。
    /// 第一个按钮的 <see cref="HideProgress"/> 决定整个提示的进度条（要更新才能进游戏时收起）。
    /// </summary>
    public readonly struct PromptChoice
    {
        public PromptChoice(string text, bool hideProgress = false)
        {
            Text = text;
            HideProgress = hideProgress;
        }

        /// <summary>按钮上的文字。</summary>
        public string Text { get; }

        /// <summary>提示期间收起进度条（进度不会再走了）。</summary>
        public bool HideProgress { get; }
    }
}
