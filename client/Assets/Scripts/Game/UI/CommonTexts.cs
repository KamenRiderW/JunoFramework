using JunoFramework.Game.Localization;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 通用界面文字的 key：确认框默认的确定和取消、关闭、返回、退出游戏这几条。
    /// 文字在文本表 Text.xlsx 的 Common sheet。
    /// </summary>
    public static class CommonTexts
    {
        public static readonly TextKey Ok = new TextKey("Common.Ok");
        public static readonly TextKey Cancel = new TextKey("Common.Cancel");
        public static readonly TextKey Close = new TextKey("Common.Close");
        public static readonly TextKey Back = new TextKey("Common.Back");
        public static readonly TextKey QuitTitle = new TextKey("Common.QuitTitle");
        public static readonly TextKey QuitMessage = new TextKey("Common.QuitMessage");
        public static readonly TextKey Quit = new TextKey("Common.Quit");
    }
}
