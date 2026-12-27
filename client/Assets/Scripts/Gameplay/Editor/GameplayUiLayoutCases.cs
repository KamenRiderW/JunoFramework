using System.Collections.Generic;
using JunoFramework.EditorTools;
using JunoFramework.Generated.DailyReward;
using JunoFramework.Gameplay.DailyReward;
#if !JUNOFRAMEWORK_L3_STRIP
using JunoFramework.Gameplay.Main;
#endif
using UnityEditor;
using UnityEngine;

namespace JunoFramework.Gameplay.EditorTools
{
    /// <summary>
    /// 界面适配检查要查的这个游戏的界面状态：打开默认隐藏的部分、填上示例文字，摆出最挤的样子。
    /// 检查是 UiLayoutRules（docs/modules/ui-system.md "界面适配规矩"；S-A1：
    /// 从框架的 UiLayoutRules 挪过来，框架只列自己的界面）。没列出的界面按预制体的默认状态查。
    /// 加了新界面、新的状态，在这里加一条。
    /// </summary>
    public static class GameplayUiLayoutCases
    {
        const string TestBackpackPath = "Assets/Prefabs/Test/TestBackpack.prefab";

        [UiLayoutCases]
        public static IEnumerable<UiLayoutRules.Case> Cases() => new List<UiLayoutRules.Case>
        {
#if !JUNOFRAMEWORK_L3_STRIP
            // L3 副本（3a-4b）删掉了登录/主场景模块和这两个预制体，不再登记它们（A2）。
            new UiLayoutRules.Case("LoginHud", "Assets/Prefabs/Login/LoginHud.prefab", g => UiLayoutRules.SetText(g, "Status", "Account: letters, numbers and _ only.")),
            // SDK 模式（LoginHud.SetMode）：账号密码那几个隐藏，框变矮，只剩 SDK 的"登录""注册"一行
            new UiLayoutRules.Case("LoginHud-sdk", "Assets/Prefabs/Login/LoginHud.prefab", g =>
            {
                UiLayoutRules.SetActive(g, "Account", false);
                UiLayoutRules.SetActive(g, "Password", false);
                UiLayoutRules.SetActive(g, "LoginButton", false);
                UiLayoutRules.SetText(g, "Status", "Logging in automatically...");
            }),
            new UiLayoutRules.Case("MainHud", "Assets/Prefabs/Main/MainHud.prefab", g =>
            {
                UiLayoutRules.SetActive(g, "Details", true);
                UiLayoutRules.SetText(g, "Player", "demo_user_long_name  Lv.20");
                UiLayoutRules.SetText(g, "Gold", "Gold 1234567");
                var template = UiLayoutRules.Find(g, "ButtonTemplate").gameObject;
                foreach (var list in new[] { "Growth", "Play" })
                    for (int i = 0; i < 3; i++)
                    {
                        var b = Object.Instantiate(template, UiLayoutRules.Find(UiLayoutRules.Find(g, list), "List"), false);
                        b.SetActive(true);
                        b.GetComponentInChildren<TMPro.TMP_Text>(true).text = "Entry " + (i + 1);
                    }
                UiLayoutRules.SetActive(g, "FullDownload", true);
                g.GetComponent<MainHud>().ShowFullDownloadRow(true);
            }),
#endif
            new UiLayoutRules.Case("GrowthWindow", "Assets/Prefabs/UI/GrowthWindow.prefab", g =>
            {
                UiLayoutRules.SetText(g, "Gold", "Gold 1234567");
                UiLayoutRules.SetText(UiLayoutRules.Find(g, "LargePack").gameObject, "Label", "+100 EXP\n90 Gold");
            }),
            new UiLayoutRules.Case("PlaceholderPanel", "Assets/Prefabs/UI/PlaceholderPanel.prefab"),
            // 每日签到：今天领过时领取按钮上是倒计时（只有数字，代码设的、不是文本 key，按这串数字排）；
            // "领取""未登录"两个 key 默认状态里已经按 key 排了。卡片上的"第几天"也叫 Label，按名字找会先找到卡片上的：先找到 Claim、再在它下面找 Label。
            new UiLayoutRules.Case("DailyRewardWindow-countdown", "Assets/Prefabs/UI/DailyRewardWindow.prefab",
                g => UiLayoutRules.SetCodeText(UiLayoutRules.Find(g, "Claim").gameObject, "Label", "23:59:59")),
            // 今天能领的状态：第 1 天领过（暗色卡 PanelAdventureGreyDark、变淡、盖对勾）、第 2 天今天（亮色大卡 PanelRpgInsetBeigeLight 93×94）、第 3–5 天以后（灰蓝卡 PanelAdventureGrey 64×64）。
            // 亮色卡比普通卡根大，专门查它和邻卡、按钮、关闭有没有压住；卡上的金币图也按表格里的两种画（一枚 / 一摞）。
            new UiLayoutRules.Case("DailyRewardWindow-claimable", "Assets/Prefabs/UI/DailyRewardWindow.prefab", g =>
            {
                var window = g.GetComponent<DailyRewardWindow>();
                window.ShowCard(0, new DailyRewardDay(1, RewardIcon.Coin), DailyRewardCardLook.Claimed);
                window.ShowCard(1, new DailyRewardDay(2, RewardIcon.CoinStack), DailyRewardCardLook.Today);
                for (int i = 2; i < 5; i++)
                    window.ShowCard(i, new DailyRewardDay(i + 1, RewardIcon.Coin), DailyRewardCardLook.Future);
            }),
            // 基础玩法窗口（CC0 公共样式）：暂停按钮窗口默认态、暂停面板默认态、结算面板最长样例。
            new UiLayoutRules.Case("GameplayChrome", "Assets/Prefabs/Gameplay/GameplayChrome.prefab"),
            new UiLayoutRules.Case("GameplayPausePanel", "Assets/Prefabs/Gameplay/GameplayPausePanel.prefab"),
            new UiLayoutRules.Case("GameplayResultPanel", "Assets/Prefabs/Gameplay/GameplayResultPanel.prefab", g =>
            {
                UiLayoutRules.SetText(g, "Summary", "Score 1280  Best 888888\nHits 32 / 40");
                UiLayoutRules.SetText(g, "Reward", "+12 Gold");
            }),
            new UiLayoutRules.Case("PracticeHud", "Assets/Scenes/TargetPractice.unity", null, "PracticeHud"),
            // 演示背包（测试界面）：三页各查一次，滚动复用列表按视口填满格子。
            new UiLayoutRules.Case("TestBackpack-grid", TestBackpackPath),
            new UiLayoutRules.Case("TestBackpack-list", TestBackpackPath, g => UiLayoutRules.ShowOnly(g, "Pages", "ListPage")),
            new UiLayoutRules.Case("TestBackpack-rows", TestBackpackPath, g => UiLayoutRules.ShowOnly(g, "Pages", "RowPage")),
        };

    }
}
