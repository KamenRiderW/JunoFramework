using JunoFramework.Game.Localization;

namespace JunoFramework.Game
{
    /// <summary>网络相关的文本 key：正在重连的提示，连接中断、被踢这些确认框上的文字。
    /// 在文本表 Text.xlsx 的 Net sheet。
    /// "需要更新"的文字在 AppUpdate（随包）。
    /// 放核心 JunoFramework.Game（Game/NetTexts.cs）：Game.Hot 的 Net 代码和 Gameplay 都要用，不跟 Net 实现走（13 拆 Net 时它还在这里）。</summary>
    public static class NetTexts
    {
        public static readonly TextKey Reconnecting = new TextKey("Net.Reconnecting");
        public static readonly TextKey LostTitle = new TextKey("Net.LostTitle");
        public static readonly TextKey LostMessage = new TextKey("Net.LostMessage");
        public static readonly TextKey Retry = new TextKey("Net.Retry");
        public static readonly TextKey BackToLogin = new TextKey("Net.BackToLogin");
        public static readonly TextKey EndedTitle = new TextKey("Net.EndedTitle");
        public static readonly TextKey LoggedInElsewhere = new TextKey("Net.LoggedInElsewhere");
        public static readonly TextKey Maintenance = new TextKey("Net.Maintenance");
        public static readonly TextKey Kicked = new TextKey("Net.Kicked");
        public static readonly TextKey SessionExpired = new TextKey("Net.SessionExpired");
    }
}
