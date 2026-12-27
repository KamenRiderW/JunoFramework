using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Quality;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板 Screen &amp; Graphics 组里画质的按钮：看画质，换档位、3D 画面的分辨率比例和 SSAO，打开 URP 的渲染调试界面。
    /// 都不保存（开发者设置不持久化，玩家的存档不动）：
    /// - "Quality"：显示 GameQuality.Describe()（当前档和它是怎么来的、实际渲染比例、界面相机的结构）。
    /// - "Quality: Next"（轮换行）：换到下一档（最高一档之后回到最低）。
    /// - "Quality: Render Scale"（轮换行）：依次临时指定 3D 主相机的渲染比例 1 / 0.85 / 0.7 / 0.5，再按一次回到按档位算。
    /// - "Quality: SSAO"（轮换行）：SSAO 依次"关 → 开 → 按渲染器资源里的设置"（在手机上量 SSAO 的耗时用；包里要看到效果，出包时得有一档开着 SSAO，见 GameQuality.DevSsaoInPackage）。
    /// 轮换行点了不关面板，现在的值写在那一行。
    /// - "Rendering Debugger"：打开 URP 的渲染调试界面（它自己的快捷方式默认关了，见 RenderingDebugger）。
    /// </summary>
    public static class QualityDevActions
    {
        public const string QualityAction = "Quality";
        public const string NextAction = "Quality: Next";
        public const string RenderScaleAction = "Quality: Render Scale";
        public const string SsaoAction = "Quality: SSAO";
        public const string RenderingDebuggerAction = "Rendering Debugger";

        static readonly float[] Scales = { 1f, 0.85f, 0.7f, 0.5f };

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            var group = DevGroups.ScreenAndGraphics;
            DevOverlay.RegisterAction(group, QualityAction, "Quality tier, render scale, UI camera setup.", Show);
            DevOverlay.RegisterSetting(group, NextAction, "Next quality tier (not saved).", () => GameQuality.TierName, NextTier);
            DevOverlay.RegisterSetting(group, RenderScaleAction, "3D render scale 1 / 0.85 / 0.7 / 0.5 / by tier.", RenderScaleState, NextRenderScale);
            DevOverlay.RegisterSetting(group, SsaoAction, "SSAO off / on / as in the renderers.", SsaoState, NextSsao);
            DevOverlay.RegisterAction(group, RenderingDebuggerAction, "Open URP's Rendering Debugger (its own shortcuts are off).", RenderingDebugger.DevOpen);
        }

        static void Show()
        {
            string text = GameQuality.Describe();
            Debug.Log("[Dev] " + text);
            DevOverlay.ShowPanelDialogAsync(QualityAction, text, DevHooks.CloseButtons).Forget();
        }

        static string RenderScaleState()
        {
            var scale = GameQuality.DevRenderScale;
            return scale.HasValue ? scale.Value.ToString("F2") : "by tier";
        }

        static string SsaoState()
        {
            var ssao = GameQuality.DevSsao;
            return ssao.HasValue ? (ssao.Value ? "on" : "off") : "as in the renderers";
        }

        static void NextTier()
        {
            int next = (GameQuality.Tier + 1) % GameQuality.TierCount;
            GameQuality.DevSetTier(next);
            Debug.Log($"[Dev] Quality: {GameQuality.TierName} (not saved).");
        }

        static void NextRenderScale()
        {
            var current = GameQuality.DevRenderScale;
            int index = current.HasValue ? System.Array.IndexOf(Scales, current.Value) + 1 : 0;
            float? next = index >= 0 && index < Scales.Length ? Scales[index] : (float?)null;
            GameQuality.DevSetRenderScale(next);
            Debug.Log($"[Dev] Quality: render scale {RenderScaleState()} (not saved).");
        }

        static void NextSsao()
        {
            var current = GameQuality.DevSsao;
            bool? next = current == null ? false : current == false ? true : (bool?)null;
            GameQuality.DevSetSsao(next);
            Debug.Log($"[Dev] Quality: SSAO {SsaoState()} (not saved).");
        }
    }
}
