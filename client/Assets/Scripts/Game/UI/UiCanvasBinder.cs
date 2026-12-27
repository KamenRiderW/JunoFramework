using UnityEngine;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 挂在场景自带界面的画布上：让它改用界面相机画，排在界面系统的窗口、弹窗下面。
    /// 场景自己的界面指主界面、登录界面、玩法的暂停和结算界面这些：Awake 时改成走 UI 相机、整棵层级设成 UI 层，
    /// 排序 0–999。不走 UI 相机的画布永远盖在走相机的画布上面，所以游戏界面都要挂它。
    /// 没从 Boot 启动（没有 UI 系统）时保持预制体里的设置（Overlay），照样能显示。
    /// </summary>
    [RequireComponent(typeof(Canvas))]
    public sealed class UiCanvasBinder : MonoBehaviour
    {
        void Awake()
        {
            if (UiManager.Instance != null) UiManager.Instance.BindSceneCanvas(GetComponent<Canvas>());
        }
    }
}
