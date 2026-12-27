using System.Globalization;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.Growth.Service;
using UnityEngine;

namespace JunoFramework.Gameplay.Growth
{
    /// <summary>把等级、经验、金币写成给玩家看的文字，并按进度画经验条，主界面状态条和成长窗口共用。
    /// 成长数值给玩家看的文字在文本表的 Growth sheet。</summary>
    public static class GrowthFormat
    {
        static readonly TextKey NotLoggedInKey = new TextKey("Growth.NotLoggedIn");
        static readonly TextKey PlayerLineKey = new TextKey("Growth.PlayerLine");
        static readonly TextKey LevelKey = new TextKey("Growth.Level");
        static readonly TextKey ExpKey = new TextKey("Growth.Exp");
        static readonly TextKey ExpMaxKey = new TextKey("Growth.ExpMax");
        static readonly TextKey GoldKey = new TextKey("Growth.Gold");

        public static string NotLoggedIn => GameText.Get(NotLoggedInKey);

        /// <summary>"名字    Lv.N"；没登录时 "Not logged in"。</summary>
        public static string PlayerLine(PlayerInfo player, GrowthState growth)
        {
            if (player == null) return NotLoggedIn;
            return growth != null ? GameText.Format(PlayerLineKey, ("name", player.Name), ("level", growth.Level)) : player.Name;
        }

        public static string Level(GrowthState growth) => growth != null ? GameText.Format(LevelKey, ("level", growth.Level)) : "";

        /// <summary>"EXP 30 / 200"；满级 "EXP MAX"。</summary>
        public static string Exp(GrowthState growth)
        {
            if (growth == null) return "";
            return growth.IsMaxLevel ? GameText.Get(ExpMaxKey) : GameText.Format(ExpKey, ("exp", growth.Exp), ("next", growth.ExpToNext));
        }

        /// <summary>"Gold 1,200"。</summary>
        public static string Gold(GrowthState growth) => growth != null ? GameText.Format(GoldKey, ("gold", Number(growth.Gold))) : "";

        public static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>
        /// 经验条：填充块铺在条的左边，按进度改 anchorMax.x（Unity 2022.3 的 Image 没有 sprite 时 Filled 不起作用，见 docs/modules/ui-system.md）。
        /// </summary>
        public static void SetFill(RectTransform fill, float progress)
        {
            if (fill == null) return;
            var max = fill.anchorMax;
            max.x = Mathf.Clamp01(progress);
            fill.anchorMax = max;
        }
    }
}
