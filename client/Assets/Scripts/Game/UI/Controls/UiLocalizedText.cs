using System;
using System.Collections.Generic;
using JunoFramework.Game.Localization;
using TMPro;
using UnityEngine;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 多语言文字：挂在 TextMeshPro 文字旁边，按文本表的 key 显示当前语言的文字，换语言时马上刷新。
    /// key 在文本表 Text.TbText 里，换语言是 GameText.SetLanguage。见 docs/modules/tables-text-and-localization.md。
    /// - 固定文字（来源选"文本表的 key"）：填 key，启用时显示，不用写代码。
    /// - 代码设置的文字（来源选"由代码设置"）：代码调 Set(key, 参数) 显示，换语言时用同样的 key 和参数重新取；
    ///   玩家名字这类不翻译的用 SetRaw。"可能显示的 key"列出代码会用的 key，给出包前的排版检查（每种语言排一遍，参数用样例值）。
    /// 界面文字规矩：正式内容里含字母、汉字的 TextMeshPro 文字都要挂它（docs/modules/ui-system.md）。编辑器里文字按预览语言显示（Inspector 里选 key 时写进去）。
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(TMP_Text))]
    public sealed class UiLocalizedText : MonoBehaviour
    {
        public enum Source
        {
            [InspectorName("文本表的 key")] Key,
            [InspectorName("由代码设置")] Code,
        }

        [SerializeField] Source _source = Source.Key;
        [SerializeField] TextKey _key;

        [Tooltip("由代码设置时，代码可能显示的 key（给出包前的排版检查用：每个 key 都按每种上线语言排一遍，参数用样例值）。")]
        [SerializeField] TextKey[] _possibleKeys = Array.Empty<TextKey>();

        TMP_Text _text;
        string _shownKey;
        (string Name, object Value)[] _args;
        string _raw;
        bool _subscribed;

        public Source Mode => _source;

        /// <summary>固定文字的 key（来源是"文本表的 key"时）。</summary>
        public TextKey Key => _key;

        /// <summary>由代码设置时可能显示的 key（排版检查用）。</summary>
        public IReadOnlyList<TextKey> PossibleKeys => _possibleKeys;

        /// <summary>现在显示的 key（代码 Set 的，或固定文字的）；SetRaw 之后、还没设过时为 null。</summary>
        public string ShownKey => _source == Source.Key && _shownKey == null ? _key.Key : _shownKey;

        public TMP_Text Text => _text != null ? _text : _text = GetComponent<TMP_Text>();

        /// <summary>显示 key 对应的文字（参数按名字填），换语言时自动重新取。</summary>
        public void Set(TextKey key, params (string Name, object Value)[] args) => SetByKey(key.Key, args);

        /// <summary>从表格、服务器来的 key（字符串）。</summary>
        public void SetByKey(string key, params (string Name, object Value)[] args)
        {
            _shownKey = key ?? "";
            _args = args != null && args.Length > 0 ? args : null;
            _raw = null;
            Render();
        }

        /// <summary>显示不用翻译的文字（玩家名字、纯数字）；换语言时不变。</summary>
        public void SetRaw(string text)
        {
            _shownKey = null;
            _args = null;
            _raw = text ?? "";
            Text.text = _raw;
        }

        /// <summary>按当前语言重新取一遍（换语言时自动调）。</summary>
        public void Refresh() => Render();

        void OnEnable()
        {
            if (!_subscribed)
            {
                GameText.LanguageChanged += Render;
                _subscribed = true;
            }
            Render();
        }

        void OnDisable()
        {
            // 停用时也要跟着换：再启用时 OnEnable 会重新取，所以这里可以退订。
            if (_subscribed) GameText.LanguageChanged -= Render;
            _subscribed = false;
        }

        void Render()
        {
            if (this == null) return;
            string key = _shownKey ?? (_source == Source.Key && _raw == null ? _key.Key : null);
            if (string.IsNullOrEmpty(key)) return; // 代码还没设过（或设的是 SetRaw）：保持现在的文字
            Text.text = _args != null ? GameText.FormatByKey(key, _args) : GameText.GetByKey(key);
        }
    }
}
