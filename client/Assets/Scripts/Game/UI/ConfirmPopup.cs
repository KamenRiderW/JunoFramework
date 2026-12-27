using Cysharp.Threading.Tasks;
using JunoFramework.Game.Localization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 确认弹窗：显示标题和一段说明，等玩家点确定或取消，可以几个叠着开。
    /// 预制体 key UI/ConfirmPopup。用 UiManager.ConfirmAsync / ConfirmResultAsync 打开并等结果
    /// （框架的系统提示用 SystemConfirmAsync，放进系统栈）。
    /// **可以叠**（AllowMultiple）：每次确认一个新的，盖在最上面，不再顶掉前一个；每个框自己的结果：确定、玩家取消（取消按钮、返回键）、
    /// 被关掉（下面的界面关了连带关掉、切场景、ct 取消）。按钮文字传 null 用默认的"确定""取消"（文本表 Common），取消按钮文字是空字符串时只有确定按钮。
    /// 标题、说明由调用的人按当前语言取好（打开以后换语言不跟着换）。
    /// </summary>
    public sealed class ConfirmPopup : UiPanel
    {
        public sealed class Options
        {
            public Options(string title, string message, string ok = null, string cancel = null)
            {
                Title = title ?? "";
                Message = message ?? "";
                Ok = string.IsNullOrEmpty(ok) ? GameText.Get(CommonTexts.Ok) : ok;
                Cancel = cancel ?? GameText.Get(CommonTexts.Cancel);
            }

            public string Title { get; }
            public string Message { get; }
            public string Ok { get; }

            /// <summary>空字符串时不显示取消按钮。</summary>
            public string Cancel { get; }

            /// <summary>结果的来源（UiManager 建好交进来，等的就是它；没有时弹窗自己建）。</summary>
            internal UniTaskCompletionSource<UiConfirmResult> Completion { get; set; }
        }

        [SerializeField] TMP_Text _title;
        [SerializeField] TMP_Text _message;
        [SerializeField] Button _okButton;
        [SerializeField] Button _cancelButton;

        UniTaskCompletionSource<UiConfirmResult> _result;

        public override bool AllowMultiple => true;

        /// <summary>这一次的结果（打开后才有；关了以后是"被关掉"）。</summary>
        public UniTask<UiConfirmResult> Result => _result != null ? _result.Task : UniTask.FromResult(UiConfirmResult.Dismissed);

        public Button OkButton => _okButton;
        public Button CancelButton => _cancelButton;
        public string TitleText => _title.text;
        public string MessageText => _message.text;

        void Awake()
        {
            _okButton.onClick.AddListener(() => Answer(UiConfirmResult.Confirmed));
            _cancelButton.onClick.AddListener(() => Answer(UiConfirmResult.Declined));
        }

        protected internal override void OnOpen(object args)
        {
            var options = args as Options ?? new Options("", args as string ?? "");
            _result = options.Completion ?? new UniTaskCompletionSource<UiConfirmResult>();
            _title.text = options.Title;
            _message.text = options.Message;
            _okButton.GetComponentInChildren<TMP_Text>(true).text = options.Ok;
            bool hasCancel = !string.IsNullOrEmpty(options.Cancel);
            _cancelButton.gameObject.SetActive(hasCancel);
            if (hasCancel) _cancelButton.GetComponentInChildren<TMP_Text>(true).text = options.Cancel;
        }

        protected internal override void OnBack() => Answer(UiConfirmResult.Declined);

        protected internal override void OnClose()
        {
            // 不是玩家点的（连带关掉、切场景、ct 取消）：被关掉。玩家点的在 Answer 里先取走了结果。
            var result = _result;
            _result = null;
            result?.TrySetResult(UiConfirmResult.Dismissed);
        }

        void Answer(UiConfirmResult answer)
        {
            // 先关掉、再给结果：等结果的代码恢复执行时，弹窗已经关了（可以马上再开一个）。
            var result = _result;
            _result = null;
            Close();
            result?.TrySetResult(answer);
        }
    }
}
