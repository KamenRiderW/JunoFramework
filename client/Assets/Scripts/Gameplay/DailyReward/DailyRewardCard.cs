using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.DailyReward
{
    /// <summary>
    /// 签到窗口里的一张卡片：底图、第几天、宝箱、金币和领过的对勾。
    /// 只管显示，样子由窗口的逻辑类定、窗口给图。
    /// 换底图时按图的原大小（今天那张发光的大一圈，四周多出来的是光，中心不动）；领过的宝箱和金币半透明、显示对勾。
    /// </summary>
    public sealed class DailyRewardCard : MonoBehaviour
    {
        [SerializeField] Image _background;
        [SerializeField] TMP_Text _day;
        [SerializeField] Image _chest;
        [SerializeField] Image _coin;
        [SerializeField] Image _check;
        [Tooltip("领过的那几天宝箱和金币的不透明度（设计文档：领过的宝箱变淡）。")]
        [SerializeField, Range(0f, 1f)] float _claimedAlpha = 0.5f;

        public string DayText => _day.text;
        public Sprite Background => _background.sprite;
        public Sprite Coin => _coin.sprite;
        public bool CheckShown => _check.gameObject.activeSelf;
        public float ChestAlpha => _chest.color.a;

        public void Show(string dayText, Sprite background, Sprite coin, bool claimed)
        {
            gameObject.SetActive(true);
            _day.text = dayText;
            if (_background.sprite != background)
            {
                _background.sprite = background;
                _background.SetNativeSize();
            }
            if (_coin.sprite != coin)
            {
                _coin.sprite = coin;
                _coin.SetNativeSize();
            }
            float alpha = claimed ? _claimedAlpha : 1f;
            SetAlpha(_chest, alpha);
            SetAlpha(_coin, alpha);
            _check.gameObject.SetActive(claimed);
        }

        public void Hide() => gameObject.SetActive(false);

        static void SetAlpha(Graphic graphic, float alpha)
        {
            var color = graphic.color;
            if (Mathf.Approximately(color.a, alpha)) return;
            color.a = alpha;
            graphic.color = color;
        }
    }
}
