namespace JunoFramework.Game
{
    /// <summary>
    /// 请求显示一条飘字的事件：任何代码、任何线程都能发，由全局提示处理 NoticeCenter 显示在屏幕正中。
    /// 任何代码都可以发（EventBus.Global.Post，别的线程也行），由全局提示处理
    /// （JunoFramework.Game.Hot.NoticeCenter）在屏幕正中显示，不需要依赖 UI 系统或业务层。以后网络层收到服务器公告，解码成它发出来。
    /// </summary>
    public sealed class NoticeEvent
    {
        /// <param name="seconds">显示时长（秒，含淡入淡出）；0 或负数用默认值。</param>
        public NoticeEvent(string text, float seconds = 0f)
        {
            Text = text ?? "";
            Seconds = seconds;
        }

        public string Text { get; }

        /// <summary>显示时长（秒）；0 表示用默认值。</summary>
        public float Seconds { get; }

        public override string ToString() => $"Notice('{Text}'{(Seconds > 0f ? $", {Seconds:0.##} s" : "")})";
    }
}
