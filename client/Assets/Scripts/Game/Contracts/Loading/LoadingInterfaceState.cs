namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 加载界面的完整状态快照：可见性、进度、阶段、消息、提示区和淡入淡出/收尾状态。
    /// 由宿主作为唯一权威生成；窗口实现收到后只对变化字段写界面。
    /// </summary>
    public readonly struct LoadingInterfaceState
    {
        public LoadingInterfaceState(
            bool isVisible,
            float progressValue,
            float displayedProgress,
            string stage,
            string message,
            bool barVisible,
            bool promptVisible,
            string promptMessage,
            string promptFirstButton,
            string promptSecondButton,
            bool promptAwaiting,
            float fadeAlpha,
            bool ending)
        {
            IsVisible = isVisible;
            ProgressValue = progressValue;
            DisplayedProgress = displayedProgress;
            Stage = stage ?? string.Empty;
            Message = message;
            BarVisible = barVisible;
            PromptVisible = promptVisible;
            PromptMessage = promptMessage;
            PromptFirstButton = promptFirstButton;
            PromptSecondButton = promptSecondButton;
            PromptAwaiting = promptAwaiting;
            FadeAlpha = fadeAlpha;
            Ending = ending;
        }

        /// <summary>加载是否正在显示。</summary>
        public bool IsVisible { get; }

        /// <summary>真实进度值（<see cref="LoadingProgress.Value"/>）。</summary>
        public float ProgressValue { get; }

        /// <summary>平滑后的显示进度。</summary>
        public float DisplayedProgress { get; }

        /// <summary>当前阶段文字。</summary>
        public string Stage { get; }

        /// <summary>当前显示的消息文字；没有时为 null。</summary>
        public string Message { get; }

        /// <summary>进度条是否显示。</summary>
        public bool BarVisible { get; }

        /// <summary>提示区是否显示。</summary>
        public bool PromptVisible { get; }

        /// <summary>提示区的提示文字；没有提示时为 null。</summary>
        public string PromptMessage { get; }

        /// <summary>提示区第一个按钮的文字。</summary>
        public string PromptFirstButton { get; }

        /// <summary>提示区第二个按钮的文字；null 表示只有一个按钮。</summary>
        public string PromptSecondButton { get; }

        /// <summary>是否正在等待玩家点击提示按钮。</summary>
        public bool PromptAwaiting { get; }

        /// <summary>表现层淡入淡出遮罩的不透明度（0–1）。</summary>
        public float FadeAlpha { get; }

        /// <summary>是否正在收尾（EndAsync 开始至 Hide 完成）。</summary>
        public bool Ending { get; }
    }
}
