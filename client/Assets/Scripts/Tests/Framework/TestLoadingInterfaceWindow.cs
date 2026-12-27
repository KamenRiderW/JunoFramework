using System;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试用的加载界面窗口：记录收到的状态快照和生命周期回调，按变化写界面控件，可模拟点击和各类失败。
    /// 预制体 TestLoadingInterface.prefab 用它做第三套界面夹具；契约测试也会把它直接挂到临时物体上（没有控件引用也能用）。
    /// </summary>
    public sealed class TestLoadingInterfaceWindow : LoadingInterfaceWindow
    {
        [SerializeField] GameObject _barGroup;
        [SerializeField] Image _barFill;
        [SerializeField] Text _percentText;
        [SerializeField] Text _stageText;
        [SerializeField] GameObject _messageGroup;
        [SerializeField] Text _messageText;
        [SerializeField] GameObject _promptGroup;
        [SerializeField] Text _promptMessageText;
        [SerializeField] Button _firstButton;
        [SerializeField] Button _secondButton;
        [SerializeField] Text _firstButtonText;
        [SerializeField] Text _secondButtonText;
        [SerializeField] Image _fade;

        bool _wired;
        bool _hasApplied;
        bool _lastVisible;
        float _lastProgressValue;
        float _lastDisplayed;
        string _lastStage;
        string _lastMessage;
        bool _lastMessageActive;
        bool _lastBarVisible;
        bool _lastPromptVisible;
        string _lastPromptMessage;
        string _lastPromptFirst;
        string _lastPromptSecond;
        bool _lastPromptAwaiting;
        float _lastFadeAlpha;
        bool _lastEnding;
        int _lastPercent = int.MinValue;
        bool _messageGroupActive;
        bool _firstActive;
        bool _secondActive;
        bool _throwOnBind;

        /// <summary>最近一次收到的状态快照。</summary>
        public LoadingInterfaceState LastState { get; private set; }

        /// <summary>收到 ApplyState 的次数。</summary>
        public int ApplyCount { get; private set; }

        /// <summary>收到 Bind 的次数。</summary>
        public int BindCount { get; private set; }

        /// <summary>OnWindowShown 调用次数。</summary>
        public int ShownCount { get; private set; }

        /// <summary>OnWindowHidden 调用次数。</summary>
        public int HiddenCount { get; private set; }

        /// <summary>OnWindowShown 时最近一次收到的状态是否为可见（核对应用状态与显示回调顺序）。</summary>
        public bool ShownSawVisible { get; private set; }

        /// <summary>最近一次点击提示按钮的序号；没点过是 -1。</summary>
        public int LastPromptClicked { get; private set; } = -1;

        /// <summary>是否收到过非 0 的淡入淡出值。</summary>
        public bool SawNonZeroFadeAlpha { get; private set; }

        /// <summary>状态字段实际发生变化的次数（相同状态重复应用不增加）。</summary>
        public int WriteCount { get; private set; }

        /// <summary>实际写入界面控件的次数（相同状态重复应用不增加，只统计有控件引用的字段）。</summary>
        public int UiWriteCount { get; private set; }

        /// <summary>为 true 时 ApplyState 抛出模拟失败。</summary>
        public bool ThrowOnApply { get; set; }

        /// <summary>为 true 时 Bind 抛出模拟失败。</summary>
        public bool ThrowOnBind
        {
            get => _throwOnBind;
            set => _throwOnBind = value;
        }

        /// <summary>下一次创建实例并 Awake 时抛出一次模拟失败（测试失败注入）。</summary>
        public static bool DebugThrowInAwakeOnce;

        /// <summary>下一次创建实例时让它的 ApplyState 失败一次（测试失败注入）。</summary>
        public static bool DebugThrowOnApplyOnce;

        /// <summary>下一次创建实例时让它的 Bind 失败一次（测试失败注入）。</summary>
        public static bool DebugThrowOnBindOnce;

        /// <summary>下一次创建实例时让它的 OnWindowShown 失败一次（测试失败注入）。</summary>
        public static bool DebugThrowOnShowOnce;

        /// <summary>界面里的第一个提示按钮（真实点击测试用；没有控件引用时为 null）。</summary>
        public Button FirstButton => _firstButton;

        /// <summary>界面里的第二个提示按钮（真实点击测试用；没有控件引用时为 null）。</summary>
        public Button SecondButton => _secondButton;

        public string StageText => _stageText != null ? _stageText.text : null;
        public string PercentText => _percentText != null ? _percentText.text : null;
        public string MessageText => _messageText != null ? _messageText.text : null;
        public string PromptMessageText => _promptMessageText != null ? _promptMessageText.text : null;
        public string FirstButtonText => _firstButtonText != null ? _firstButtonText.text : null;
        public string SecondButtonText => _secondButtonText != null ? _secondButtonText.text : null;
        public float BarFillAmount => _barFill != null ? _barFill.fillAmount : 0f;

        void Awake()
        {
            if (DebugThrowInAwakeOnce)
            {
                DebugThrowInAwakeOnce = false;
                throw new InvalidOperationException("simulated TestLoadingInterfaceWindow.Awake failure");
            }
            WireButtons();
            if (DebugThrowOnApplyOnce)
            {
                DebugThrowOnApplyOnce = false;
                ThrowOnApply = true;
            }
            if (DebugThrowOnBindOnce)
            {
                DebugThrowOnBindOnce = false;
                _throwOnBind = true;
            }
        }

        void WireButtons()
        {
            if (_wired) return;
            _wired = true;
            if (_firstButton != null) _firstButton.onClick.AddListener(() => ClickPrompt(0));
            if (_secondButton != null) _secondButton.onClick.AddListener(() => ClickPrompt(1));
        }

        public override void Bind(ILoadingInterfaceCallbacks callbacks)
        {
            BindCount++;
            if (_throwOnBind)
            {
                _throwOnBind = false;
                throw new InvalidOperationException("simulated TestLoadingInterfaceWindow.Bind failure");
            }
            base.Bind(callbacks);
        }

        public override void ApplyState(in LoadingInterfaceState state)
        {
            if (ThrowOnApply)
                throw new InvalidOperationException("simulated TestLoadingInterfaceWindow.ApplyState failure");

            bool force = !_hasApplied;
            _hasApplied = true;

            if (force || _lastVisible != state.IsVisible)
            {
                _lastVisible = state.IsVisible;
                WriteCount++;
            }
            if (force || _lastProgressValue != state.ProgressValue)
            {
                _lastProgressValue = state.ProgressValue;
                WriteCount++;
            }
            if (force || _lastDisplayed != state.DisplayedProgress)
            {
                _lastDisplayed = state.DisplayedProgress;
                WriteCount++;
                if (_barFill != null)
                {
                    _barFill.fillAmount = state.DisplayedProgress;
                    UiWriteCount++;
                }
                int percent = Mathf.FloorToInt(state.DisplayedProgress * 100f);
                if (force || percent != _lastPercent)
                {
                    _lastPercent = percent;
                    if (_percentText != null)
                    {
                        _percentText.text = percent + "%";
                        UiWriteCount++;
                    }
                }
            }
            string stage = state.Stage ?? string.Empty;
            if (force || !string.Equals(_lastStage, stage, StringComparison.Ordinal))
            {
                _lastStage = stage;
                WriteCount++;
                if (_stageText != null)
                {
                    _stageText.text = stage;
                    UiWriteCount++;
                }
            }
            string message = state.Message;
            bool messageActive = message != null;
            if (force || _lastMessageActive != messageActive || (messageActive && !string.Equals(_lastMessage, message, StringComparison.Ordinal)))
            {
                _lastMessageActive = messageActive;
                _lastMessage = message;
                WriteCount++;
                if (_messageText != null)
                {
                    if (messageActive) _messageText.text = message;
                    UiWriteCount++;
                }
                if (_messageGroup != null)
                {
                    _messageGroupActive = messageActive;
                    if (_messageGroup.activeSelf != messageActive) _messageGroup.SetActive(messageActive);
                }
            }
            if (force || _lastBarVisible != state.BarVisible)
            {
                _lastBarVisible = state.BarVisible;
                WriteCount++;
                if (_barGroup != null)
                {
                    if (_barGroup.activeSelf != state.BarVisible) _barGroup.SetActive(state.BarVisible);
                    UiWriteCount++;
                }
            }
            if (force || _lastPromptVisible != state.PromptVisible)
            {
                _lastPromptVisible = state.PromptVisible;
                WriteCount++;
                if (_promptGroup != null)
                {
                    if (_promptGroup.activeSelf != state.PromptVisible) _promptGroup.SetActive(state.PromptVisible);
                    UiWriteCount++;
                }
            }
            if (force || !string.Equals(_lastPromptMessage, state.PromptMessage, StringComparison.Ordinal))
            {
                _lastPromptMessage = state.PromptMessage;
                WriteCount++;
                if (_promptMessageText != null)
                {
                    _promptMessageText.text = state.PromptMessage ?? string.Empty;
                    UiWriteCount++;
                }
            }
            if (force || !string.Equals(_lastPromptFirst, state.PromptFirstButton, StringComparison.Ordinal))
            {
                _lastPromptFirst = state.PromptFirstButton;
                WriteCount++;
                if (_firstButtonText != null)
                {
                    _firstButtonText.text = state.PromptFirstButton ?? string.Empty;
                    UiWriteCount++;
                }
            }
            if (force || !string.Equals(_lastPromptSecond, state.PromptSecondButton, StringComparison.Ordinal))
            {
                _lastPromptSecond = state.PromptSecondButton;
                WriteCount++;
                if (_secondButtonText != null)
                {
                    _secondButtonText.text = state.PromptSecondButton ?? string.Empty;
                    UiWriteCount++;
                }
            }
            if (force || _lastPromptAwaiting != state.PromptAwaiting)
            {
                _lastPromptAwaiting = state.PromptAwaiting;
                WriteCount++;
                if (_firstButton != null)
                {
                    _firstButton.interactable = state.PromptAwaiting;
                    UiWriteCount++;
                }
                if (_secondButton != null)
                {
                    _secondButton.interactable = state.PromptAwaiting;
                    UiWriteCount++;
                }
            }
            if (force || _lastFadeAlpha != state.FadeAlpha)
            {
                _lastFadeAlpha = state.FadeAlpha;
                WriteCount++;
                if (_fade != null)
                {
                    Color color = _fade.color;
                    if (color.a != state.FadeAlpha)
                    {
                        color.a = state.FadeAlpha;
                        _fade.color = color;
                        UiWriteCount++;
                    }
                }
            }
            if (force || _lastEnding != state.Ending)
            {
                _lastEnding = state.Ending;
                WriteCount++;
            }

            bool firstActive = state.PromptVisible;
            if (force || _firstActive != firstActive)
            {
                _firstActive = firstActive;
                if (_firstButton != null)
                {
                    if (_firstButton.gameObject.activeSelf != firstActive) _firstButton.gameObject.SetActive(firstActive);
                    UiWriteCount++;
                }
            }
            bool secondActive = state.PromptVisible && state.PromptSecondButton != null;
            if (force || _secondActive != secondActive)
            {
                _secondActive = secondActive;
                if (_secondButton != null)
                {
                    if (_secondButton.gameObject.activeSelf != secondActive) _secondButton.gameObject.SetActive(secondActive);
                    UiWriteCount++;
                }
            }

            LastState = state;
            if (state.FadeAlpha != 0f) SawNonZeroFadeAlpha = true;
            ApplyCount++;
        }

        public override void OnWindowShown()
        {
            ShownCount++;
            ShownSawVisible = LastState.IsVisible;
            if (DebugThrowOnShowOnce)
            {
                DebugThrowOnShowOnce = false;
                throw new InvalidOperationException("simulated TestLoadingInterfaceWindow.OnWindowShown failure");
            }
        }

        public override void OnWindowHidden() => HiddenCount++;

        /// <summary>模拟玩家点了提示区按钮。</summary>
        public void ClickPrompt(int index)
        {
            LastPromptClicked = index;
            NotifyPromptClicked(index);
        }
    }
}
