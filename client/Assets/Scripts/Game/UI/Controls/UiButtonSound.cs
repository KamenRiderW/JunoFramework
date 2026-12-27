using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Audio;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 按钮音效：挂在 Button 或 Toggle 旁边，玩家点成功时按名字放音效表里的界面音效。
    /// 放的时候调 GameAudio.Play。
    /// - Button：onClick 触发时（点击完成；按下后拖走、拖动列表时不触发）。
    /// - Toggle：玩家点击、按确认键时（代码改 isOn 不出声）。
    /// 默认 UiClick；Inspector 里从音效表的名字里选，选"(不出声)"（空）表示这个按钮有意不出声。
    /// 游戏界面里新加的 Button / Toggle 自动挂上（编辑器）；菜单 JunoFramework/资源/整理按钮音效 给现有界面补齐；出包前没挂的只提醒（声音规矩）。
    /// 名字在音效表里找不到时出包前拦下；运行时打 [Audio] 错误、不出声。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class UiButtonSound : MonoBehaviour, IPointerClickHandler, ISubmitHandler
    {
        /// <summary>新挂上时默认的音效。</summary>
        public const string DefaultSound = "UiClick";

        [Tooltip("点击时播放的界面音效（音效表里的名字）。\"(不出声)\" = 这个按钮有意不出声。")]
        [SoundName(SoundKind.Ui)] [SerializeField] string _sound = DefaultSound;

        Button _button;
        Toggle _toggle;

        /// <summary>音效名字；空 = 不出声。</summary>
        public string Sound
        {
            get => _sound;
            set => _sound = value ?? "";
        }

        public bool IsSilent => string.IsNullOrEmpty(_sound);

        void Awake()
        {
            _button = GetComponent<Button>();
            _toggle = GetComponent<Toggle>();
            if (_button != null) _button.onClick.AddListener(OnButtonClick);
            else if (_toggle == null) GameLog.Error($"[UI] UiButtonSound on '{name}' needs a Button or Toggle on the same object.", this);
        }

        void OnDestroy()
        {
            if (_button != null) _button.onClick.RemoveListener(OnButtonClick);
        }

        void OnButtonClick() => PlaySound();

        // Toggle 没有"被点了"的事件（onValueChanged 代码改值也会触发），所以听玩家的点击和确认键；Button 走 onClick，这两个不管它。
        void IPointerClickHandler.OnPointerClick(PointerEventData eventData)
        {
            if (_button == null && eventData.button == PointerEventData.InputButton.Left) OnToggleUsed();
        }

        void ISubmitHandler.OnSubmit(BaseEventData eventData)
        {
            if (_button == null) OnToggleUsed();
        }

        void OnToggleUsed()
        {
            if (_toggle != null && _toggle.IsActive() && _toggle.IsInteractable()) PlaySound();
        }

        void PlaySound()
        {
            if (!IsSilent) GameAudio.Play(_sound);
        }
    }
}
