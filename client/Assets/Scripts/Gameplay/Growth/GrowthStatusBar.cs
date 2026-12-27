using JunoFramework.Core.Events;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.Growth.Service;
using TMPro;
using UnityEngine;

namespace JunoFramework.Gameplay.Growth
{
    /// <summary>
    /// 主界面标题下的玩家状态条：名字和等级一行，下面是经验条和金币。
    /// 没登录时只显示 "Not logged in"。
    /// 起是"简单界面"的样板：一个类，显示的状态绑可观察的数据（当前玩家、他的成长数值），绑定跟着这个物体的生命周期，
    /// 不再自己订阅成长事件、自己存一份。
    /// </summary>
    public sealed class GrowthStatusBar : MonoBehaviour
    {
        [SerializeField] TMP_Text _player;
        [SerializeField] GameObject _details;
        [SerializeField] RectTransform _expFill;
        [SerializeField] TMP_Text _exp;
        [SerializeField] TMP_Text _gold;

        IReadOnlyObservableValue<PlayerInfo> _shownPlayer;
        IReadOnlyObservableValue<GrowthState> _shownGrowth;
        bool _bound;

        public string PlayerText => _player != null ? _player.text : null;
        public string ExpText => _exp != null ? _exp.text : null;
        public string GoldText => _gold != null ? _gold.text : null;
        public float ExpFill => _expFill != null ? _expFill.anchorMax.x : 0f;
        public bool DetailsVisible => _details != null && _details.activeSelf;

        /// <summary>
        /// 绑上当前玩家（PlayerSession.Current）和他的成长数值（GameplayServices.Growth.Growth；null = 只显示玩家），之后自动刷新（主场景入口调一次）。
        /// </summary>
        public void Bind(IReadOnlyObservableValue<PlayerInfo> player, IReadOnlyObservableValue<GrowthState> growth)
        {
            if (_bound) return;
            _bound = true;
            _shownPlayer = player;
            _shownGrowth = growth;
            player?.Bind(_ => Refresh(), destroyCancellationToken);
            growth?.Bind(_ => Refresh(), destroyCancellationToken);
            EventBus.Global.Subscribe<LanguageChangedEvent>(_ => Refresh(), destroyCancellationToken);
            Refresh();
        }

        void Refresh()
        {
            var player = _shownPlayer?.Value;
            var growth = _shownGrowth?.Value;
            if (_player != null) _player.text = GrowthFormat.PlayerLine(player, growth);
            bool details = player != null && growth != null;
            if (_details != null) _details.SetActive(details);
            if (!details) return;
            if (_exp != null) _exp.text = GrowthFormat.Exp(growth);
            if (_gold != null) _gold.text = GrowthFormat.Gold(growth);
            GrowthFormat.SetFill(_expFill, growth.ExpProgress);
        }
    }
}
