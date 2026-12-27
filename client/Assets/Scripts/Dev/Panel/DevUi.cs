using System;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 用代码搭建开发者界面的小工具。开发者界面不需要美术，代码搭建比预制体好审查，也不会丢引用。
    /// 测试程序集里的开发界面（声音的试听面板）也用它，所以是 public（这个程序集只在 Editor 和开发包里有）。
    /// </summary>
    public static class DevUi
    {
        public static readonly Color DimColor = new Color(0f, 0f, 0f, 0.6f);
        public static readonly Color PanelColor = new Color(0.12f, 0.12f, 0.14f, 0.97f);
        public static readonly Color AreaColor = new Color(0.06f, 0.06f, 0.07f, 1f);
        public static readonly Color ButtonColor = new Color(0.26f, 0.28f, 0.33f, 1f);
        public static readonly Color TextColor = new Color(0.92f, 0.92f, 0.92f, 1f);
        public static readonly Color MutedTextColor = new Color(0.65f, 0.65f, 0.68f, 1f);
        public static readonly Color AccentColor = new Color(0.95f, 0.55f, 0.15f, 1f);

        static Font _font;

        /// <summary>Unity 内置字体（2022.2 起叫 LegacyRuntime.ttf）。WebGL 上没有中文字形，所以开发者界面文字用英文。</summary>
        public static Font Font => _font != null ? _font : (_font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"));

        public static RectTransform CreateRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = JunoFramework.Game.UI.UiManager.UiRenderLayer };
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            return rt;
        }

        public static RectTransform Place(RectTransform rt, Vector2 anchorMin, Vector2 anchorMax, Vector2 offsetMin, Vector2 offsetMax)
        {
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.offsetMin = offsetMin;
            rt.offsetMax = offsetMax;
            return rt;
        }

        public static RectTransform Stretch(RectTransform rt) => Place(rt, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);

        public static Image CreateImage(string name, Transform parent, Color color)
        {
            var image = CreateRect(name, parent).gameObject.AddComponent<Image>();
            image.color = color;
            return image;
        }

        public static Text CreateText(string name, Transform parent, string text, int fontSize, TextAnchor alignment)
        {
            var t = CreateRect(name, parent).gameObject.AddComponent<Text>();
            t.font = Font;
            t.fontSize = fontSize;
            t.alignment = alignment;
            t.color = TextColor;
            t.text = text;
            t.supportRichText = false; // 调用栈里常有 <...>，不能当富文本解析
            t.raycastTarget = false;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow = VerticalWrapMode.Truncate;
            return t;
        }

        public static Button CreateButton(string name, Transform parent, string label, int fontSize, Action onClick)
        {
            var image = CreateImage(name, parent, ButtonColor);
            var button = image.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            Stretch(CreateText("Label", image.transform, label, fontSize, TextAnchor.MiddleCenter).rectTransform);
            if (onClick != null) button.onClick.AddListener(() => onClick());
            return button;
        }

        public static Text GetLabel(Button button) => button.GetComponentInChildren<Text>(true);

        /// <summary>左边一个方框、右边文字的开关，整行都可点。</summary>
        public static Toggle CreateToggle(string name, Transform parent, string label, int fontSize)
        {
            var row = CreateRect(name, parent);
            var toggle = row.gameObject.AddComponent<Toggle>();

            var box = CreateImage("Box", row, ButtonColor);
            Place(box.rectTransform, new Vector2(0, 0.5f), new Vector2(0, 0.5f), new Vector2(0, -20), new Vector2(40, 20));
            var check = CreateImage("Check", box.transform, AccentColor);
            Place(check.rectTransform, Vector2.zero, Vector2.one, new Vector2(8, 8), new Vector2(-8, -8));

            var text = CreateText("Label", row, label, fontSize, TextAnchor.MiddleLeft);
            Place(text.rectTransform, Vector2.zero, Vector2.one, new Vector2(56, 0), Vector2.zero);
            text.raycastTarget = true; // 点文字也能切换

            toggle.targetGraphic = box;
            toggle.graphic = check;
            return toggle;
        }
    }
}
