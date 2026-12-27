using JunoFramework.Game.Localization;
using JunoFramework.Gameplay.Growth.Service;

namespace JunoFramework.Gameplay.Growth
{
    /// <summary>成长窗口和成长飘字上的提示文字：金币不够、满级、升级了这些。
    /// 成长系统给玩家看的提示文字在文本表的 Growth sheet。成长窗口和成长的全局提示（GrowthNotices）共用。</summary>
    public static class GrowthTexts
    {
        static readonly TextKey NotEnoughGoldKey = new TextKey("Growth.NotEnoughGold");
        static readonly TextKey MaxLevelKey = new TextKey("Growth.MaxLevel");
        static readonly TextKey NotLoggedInKey = new TextKey("Growth.NotLoggedInNotice");
        static readonly TextKey PurchaseFailedKey = new TextKey("Growth.PurchaseFailed");
        static readonly TextKey LevelUpKey = new TextKey("Growth.LevelUp");

        public static string NotEnoughGold => GameText.Get(NotEnoughGoldKey);
        public static string MaxLevel => GameText.Get(MaxLevelKey);
        public static string NotLoggedIn => GameText.Get(NotLoggedInKey);
        public static string PurchaseFailed => GameText.Get(PurchaseFailedKey);

        public static string LevelUp(int level) => GameText.Format(LevelUpKey, ("level", level));

        /// <summary>请求被服务器拒绝时的提示。</summary>
        public static string MessageFor(GrowthFailureReason reason)
        {
            switch (reason)
            {
                case GrowthFailureReason.NotEnoughGold: return NotEnoughGold;
                case GrowthFailureReason.MaxLevel: return MaxLevel;
                case GrowthFailureReason.NotLoggedIn: return NotLoggedIn;
                default: return PurchaseFailed;
            }
        }
    }
}
