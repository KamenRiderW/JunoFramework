using System;
using UnityEngine;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 横竖两套摆法：横屏、竖屏模式下各记一套位置和大小，启用时按当前的屏幕模式套用。
    /// 挂在要在横屏、竖屏模式下摆法不同的节点上（比如主界面的两块按钮区：横屏左右并排、竖屏上下排），
    /// 横屏、竖屏各记一套 RectTransform 的锚点、轴心、位置、大小，启用时按 GameScreen.Mode 套用。附加组件，能只靠锚点在两种模式下都摆好的节点不用挂它。
    /// 编辑：在 Inspector 里把节点摆成某个模式的样子，点"记下为横屏 / 竖屏"；"套用"可以切换着看。两套都要记（出包前检查，界面适配规矩）。
    /// 菜单 JunoFramework/资源/整理屏幕适配设置 会把预制体里的节点摆成项目当前模式的样子（编辑时看到的和运行时一样）。
    /// </summary>
    [RequireComponent(typeof(RectTransform))]
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-200)] // 在界面自己的脚本之前摆好（例如 MainHud 记下按钮区原来的上边）
    public sealed class UiModeLayout : MonoBehaviour
    {
        /// <summary>一套摆法。</summary>
        [Serializable]
        public struct Placement
        {
            public Vector2 AnchorMin;
            public Vector2 AnchorMax;
            public Vector2 Pivot;
            public Vector2 AnchoredPosition;
            public Vector2 SizeDelta;

            public static Placement Capture(RectTransform rt) => new Placement
            {
                AnchorMin = rt.anchorMin,
                AnchorMax = rt.anchorMax,
                Pivot = rt.pivot,
                AnchoredPosition = rt.anchoredPosition,
                SizeDelta = rt.sizeDelta,
            };

            public void ApplyTo(RectTransform rt)
            {
                rt.anchorMin = AnchorMin;
                rt.anchorMax = AnchorMax;
                rt.pivot = Pivot;
                rt.anchoredPosition = AnchoredPosition;
                rt.sizeDelta = SizeDelta;
            }

            public bool SameAs(RectTransform rt) =>
                rt.anchorMin == AnchorMin && rt.anchorMax == AnchorMax && rt.pivot == Pivot && rt.anchoredPosition == AnchoredPosition && rt.sizeDelta == SizeDelta;
        }

        [SerializeField] Placement _landscape;
        [SerializeField] bool _hasLandscape;
        [SerializeField] Placement _portrait;
        [SerializeField] bool _hasPortrait;

        /// <summary>这个模式记过摆法没有。</summary>
        public bool Has(ScreenMode mode) => mode == ScreenMode.Portrait ? _hasPortrait : _hasLandscape;

        /// <summary>这个模式的摆法（没记过时是默认值）。</summary>
        public Placement For(ScreenMode mode) => mode == ScreenMode.Portrait ? _portrait : _landscape;

        /// <summary>把节点现在的样子记成这个模式的摆法（编辑器用）。</summary>
        public void Record(ScreenMode mode)
        {
            var placement = Placement.Capture((RectTransform)transform);
            if (mode == ScreenMode.Portrait)
            {
                _portrait = placement;
                _hasPortrait = true;
            }
            else
            {
                _landscape = placement;
                _hasLandscape = true;
            }
        }

        /// <summary>摆成这个模式的样子；没记过这个模式时不动。返回有没有改动。</summary>
        public bool Apply(ScreenMode mode)
        {
            if (!Has(mode)) return false;
            var rt = (RectTransform)transform;
            var placement = For(mode);
            if (placement.SameAs(rt)) return false;
            placement.ApplyTo(rt);
            return true;
        }

        void Awake() => Apply(GameScreen.Mode);
    }
}
