using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Localization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.Main
{
    /// <summary>
    /// 主界面状态条下面"全部下载"那一行按钮：显示还要下多少、下到多少，点了开始或接着下载。
    /// 主界面状态条下面"全部下载"的常驻入口（配合 FullDownload）：没下时 "Download all (X MB)"，点了开始；
    /// 下载中 "Downloading N%"（点了没反应）；暂停时 "Download paused (tap to resume)"，点了继续；没东西可下、下完、不支持时隐藏。
    /// 主界面建好后由 MainHud.BindFullDownload 调 Bind；跟着 FullDownload 的 Changed 刷新（换语言时由 MainHud 调 Refresh：这个物体常常一直隐藏着，
    /// 从没启用过的物体销毁时不会触发它自己的生命周期，订阅事件要挂在主界面上；Changed 的订阅也由主界面销毁时 Unbind 解开），显示 / 隐藏变了时通知主界面让出 / 收回一行。
    /// </summary>
    public sealed class FullDownloadEntry : MonoBehaviour
    {
        [SerializeField] Button _button;
        [SerializeField] TMP_Text _label;

        FullDownload _download;
        System.Action<bool> _visibilityChanged;
        bool? _visible;

        static readonly TextKey DownloadAllKey = new TextKey("Main.DownloadAll");
        static readonly TextKey DownloadingKey = new TextKey("Main.DownloadingPercent");
        static readonly TextKey PausedKey = new TextKey("Main.DownloadPaused");

        /// <summary>现在显示的文字（隐藏时是 null；测试用）。</summary>
        public string Text => gameObject.activeSelf ? _label.text : null;

        /// <summary>visibilityChanged：显示 / 隐藏变了时调用（参数是现在显示不显示），Bind 时先调一次。</summary>
        public void Bind(FullDownload download, System.Action<bool> visibilityChanged = null)
        {
            if (_download != null) _download.Changed -= Refresh;
            _download = download;
            _visibilityChanged = visibilityChanged;
            _visible = null;
            _button.onClick.RemoveListener(OnClick);
            _button.onClick.AddListener(OnClick);
            if (_download != null) _download.Changed += Refresh;
            Refresh();
        }

        /// <summary>
        /// 解开和 FullDownload 的订阅。主界面销毁时调：这个物体常常从没启用过，自己的 OnDestroy 不会触发，
        /// 订阅会留在常驻的 FullDownload 上（每进一次主场景多留一个）。只碰托管字段，物体已经销毁了也能调。
        /// </summary>
        public void Unbind()
        {
            if (_download != null) _download.Changed -= Refresh;
            _download = null;
            _visibilityChanged = null;
        }

        void OnDestroy() => Unbind();

        void OnClick()
        {
            if (_download == null) return;
            if (_download.State == FullDownloadState.Available || _download.State == FullDownloadState.Paused)
                _download.StartAsync(destroyCancellationToken).Forget();
        }

        /// <summary>按现在的状态和语言重新显示（换语言时 MainHud 调）。</summary>
        public void Refresh()
        {
            if (this == null) return;
            string text = _download != null ? TextFor(_download.State, _download.RemainingBytes, _download.Progress) : null;
            bool visible = text != null;
            gameObject.SetActive(visible);
            if (visible) _label.text = text;
            if (_visible != visible)
            {
                _visible = visible;
                _visibilityChanged?.Invoke(visible);
            }
        }

        /// <summary>各状态显示的文字（文本表的 Main sheet）；null = 隐藏。</summary>
        public static string TextFor(FullDownloadState state, long remainingBytes, float progress)
        {
            switch (state)
            {
                case FullDownloadState.Available: return GameText.Format(DownloadAllKey, ("size", RemoteContent.FormatSize(remainingBytes)));
                case FullDownloadState.Downloading: return GameText.Format(DownloadingKey, ("percent", Mathf.FloorToInt(progress * 100f)));
                case FullDownloadState.Paused: return GameText.Get(PausedKey);
                default: return null;
            }
        }
    }
}
