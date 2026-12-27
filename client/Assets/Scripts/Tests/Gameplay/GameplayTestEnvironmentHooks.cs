using JunoFramework.Gameplay.DailyReward;
using JunoFramework.Gameplay.PlayScene;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试环境里只有 Gameplay 程序集知道的两项：登录后自动弹的签到窗口、玩法场景失焦自动暂停。
    /// 由 <see cref="GameplayTestSuites"/> 在注册测试清单时登记；框架-only 副本没有这个类。
    /// </summary>
    public sealed class GameplayTestEnvironmentHooks : ITestEnvironmentHooks
    {
        bool? _dailyRewardPopup;
        bool? _autoPause;

        public void Configure(string tag, bool stopGameplayAutoPause)
        {
            _dailyRewardPopup = DailyRewardPopup.AutoOpenEnabled;
            DailyRewardPopup.AutoOpenEnabled = false;
            if (!stopGameplayAutoPause) return;
            _autoPause = GameplayEntry.AutoPauseEnabled;
            GameplayEntry.AutoPauseEnabled = false;
        }

        public void Restore()
        {
            if (_dailyRewardPopup.HasValue) DailyRewardPopup.AutoOpenEnabled = _dailyRewardPopup.Value;
            _dailyRewardPopup = null;
            if (_autoPause.HasValue) GameplayEntry.AutoPauseEnabled = _autoPause.Value;
            _autoPause = null;
        }
    }
}
