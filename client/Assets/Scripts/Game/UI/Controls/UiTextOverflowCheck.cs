#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Localization;
using TMPro;
using UnityEngine;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 文字放不下的运行时警告：Editor 和开发包里，多语言文字超出自己的框或被截断时打一条警告。
    /// 挂了 UiLocalizedText 的文字重新生成以后（TMP 的文字变化事件），
    /// 下一帧（布局排完）按出包前排版检查同样的标准判定——字超出自己的框（宽度，或者高出框 HeightSlack 倍），或者被截断了（Truncate / Ellipsis，
    /// 自动缩小到下限还放不下）——打一条 [UI] Text overflow 警告，同一个物体的同一段文字只打一次。
    /// 出包前的检查只能用样例值排代码设置的文字，玩家名字、很大的数这类真实内容只有这里管得到；冒烟测试里出现这条警告就算不通过。
    /// </summary>
    public static class UiTextOverflowCheck
    {
        /// <summary>容差（文字自己的坐标单位）。</summary>
        const float Tolerance = 2f;

        /// <summary>高度允许超出框的比例（单行字的行高常比框高一点，看不出来），和 UiLayoutRules.TextHeightSlack 一样。</summary>
        const float HeightSlack = 1.25f;

        static readonly HashSet<string> Reported = new HashSet<string>();
        static readonly HashSet<TMP_Text> Pending = new HashSet<TMP_Text>();
        static bool _installed, _scheduled;

        /// <summary>这次启动里报过的（物体路径 + 文字；测试用）。</summary>
        public static IReadOnlyCollection<string> ReportedTexts => Reported;

        /// <summary>这段文字现在放不放得下：放得下返回 null，放不下返回原因（测试也用）。</summary>
        public static string Problem(TMP_Text text)
        {
            if (text == null || !text.isActiveAndEnabled || string.IsNullOrWhiteSpace(text.text)) return null;
            if (text.isTextTruncated) return "truncated (some characters are not shown; auto size is at its minimum)";
            var bounds = text.textBounds.size;
            var box = text.rectTransform.rect.size;
            if (bounds.x > box.x + Tolerance * 2 || bounds.y > box.y * HeightSlack + Tolerance * 2)
                return $"needs {bounds.x:F0}x{bounds.y:F0}, box {box.x:F0}x{box.y:F0}";
            return null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (_installed) return;
            _installed = true;
            TMPro_EventManager.TEXT_CHANGED_EVENT.Add(OnTextChanged);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            if (_installed) TMPro_EventManager.TEXT_CHANGED_EVENT.Remove(OnTextChanged);
            _installed = false;
            _scheduled = false;
            Reported.Clear();
            Pending.Clear();
        }

        static void OnTextChanged(Object obj)
        {
            if (!Application.isPlaying || !(obj is TMP_Text text) || !text.TryGetComponent<UiLocalizedText>(out _)) return;
            Pending.Add(text);
            if (_scheduled) return;
            _scheduled = true;
            CheckNextFrameAsync().Forget();
        }

        static async UniTaskVoid CheckNextFrameAsync()
        {
            await UniTask.NextFrame();
            _scheduled = false;
            var texts = Pending.ToList();
            Pending.Clear();
            foreach (var text in texts)
            {
                string problem = Problem(text);
                if (problem == null) continue;
                string path = PathOf(text.transform);
                if (!Reported.Add(path + "\n" + text.text)) continue;
                GameLog.Warn($"[UI] Text overflow in '{path}' (language {GameText.Language}): {problem}: '{text.text.Replace("\n", "\\n")}'", text);
            }
        }

        static string PathOf(Transform t)
        {
            string path = t.name;
            for (var p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
            return path;
        }
    }
}
#endif
