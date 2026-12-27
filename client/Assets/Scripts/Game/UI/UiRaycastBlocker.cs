using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 看不见、只挡点击的图形：过渡挡板用它挡住下面的点击，自己什么都不画。
    /// 只收射线、不出顶点、不占填充率；raycastTarget 打开时挡住它下面的点击。
    /// **要一直开着，挡不挡只切 raycastTarget**：GraphicRaycaster 跳过这一帧还没画过的图形（depth == -1），刚激活的挡不住；
    /// 切 raycastTarget 是立即登记的，同一帧后面处理的指针做射线检测时就碰到它。
    /// </summary>
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class UiRaycastBlocker : Graphic
    {
        protected override void OnPopulateMesh(VertexHelper vh) => vh.Clear();
    }
}
