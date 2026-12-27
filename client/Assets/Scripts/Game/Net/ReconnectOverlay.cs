using JunoFramework.Game.Localization;
using JunoFramework.Game.UI;
using TMPro;
using UnityEngine;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 断线重连时挡住操作的系统提示：只写着"正在重新连接…"，没有按钮。
    /// key 是 UI/ReconnectOverlay。
    /// 由 ConnectionWatcher 在断线超过一会儿时用 OpenSystemAsync 打开（系统栈：游戏界面的开关、切场景都不影响它）、连上或放弃时关掉。
    /// 返回键不关它（重连期间不让玩家操作；系统栈先收返回键，所以它把返回键吞掉）。
    /// 预制体是照确认弹窗做的（同样的遮罩、安全区、文字样式），和它在同一个分组（UI_Common）、打同样的 label，进登录场景、主场景前就加载好。
    /// </summary>
    public sealed class ReconnectOverlay : UiPanel
    {
        [SerializeField] TMP_Text _message;

        public string MessageText => _message.text;

        protected override void OnOpen(object args) => _message.text = GameText.Get(NetTexts.Reconnecting);

        protected override void OnBack()
        {
            // 重连期间返回键不关它
        }
    }
}
