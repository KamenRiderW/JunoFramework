using System;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 显示几行英文和数字的小控件：刷新时不分配内存，数字跳动时不左右晃，给实时性能显示用。
    /// 不分配内存地显示几行 ASCII 文字：从 char 数组画字形，不经过 string。
    /// 用开发者界面的内置字体（DevUi.Font，动态字体，贴图是 Alpha8，和旧版 Text 一样配默认的界面材质）。字母按字宽排；
    /// DigitSpace 占一个数字的宽度、不画东西，用来让数字字段右对齐（内置字体的数字本来就一样宽），数字跳动时不左右晃。
    /// 每行可以有自己的颜色（顶点色，再乘 Graphic.color）。'\n' 换行，别的不认识的字按空格算。
    /// 动态字体照旧版 Text 的做法处理：画之前用常量的 ASCII 全集请求字形（按内容请求要新建字符串）；字体贴图重建（Font.textureRebuilt）时，
    /// 在 UGUI 重建图形的循环里就直接重建网格，不在循环里就标"要重建"（循环里再标会报错）；自己生成网格期间不理这个回调（自己请求字也会触发）。
    /// 字号按画布缩放取像素大小，顶点落在整像素上，清晰度和旧版 Text 一样。内容、缩放没变时不重建网格。
    /// </summary>
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class DevMonoText : MaskableGraphic
    {
        /// <summary>占一个数字的宽度、不画东西的空格（补位用，让数字右对齐）。</summary>
        public const char DigitSpace = ' ';

        public const int Capacity = 1024;
        public const int MaxLines = 16;

        // 可能用到的字：空格到 ~ 的全部 ASCII。常量，请求字形时不分配。
        const string Ascii = " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";

        readonly char[] _chars = new char[Capacity];
        readonly Color32[] _lineColors = new Color32[MaxLines];
        int _length;
        int _fontSize = 16;
        float _measuredScale = -1f;
        bool _populating;
        bool _errorLogged;

        /// <summary>字号（画布单位）。</summary>
        public int FontSize
        {
            get => _fontSize;
            set
            {
                value = Mathf.Max(1, value);
                if (_fontSize == value) return;
                _fontSize = value;
                Measure();
                SetVerticesDirty();
            }
        }

        /// <summary>内容的大小（画布单位，按最长的一行和行数算）。SetText、换字号时算。</summary>
        public Vector2 ContentSize { get; private set; }

        /// <summary>现在的内容（测试、调试用；会新建字符串）。</summary>
        public string Text => new string(_chars, 0, _length);

        /// <summary>网格重建了几次（测试用）。</summary>
        public int MeshBuilds { get; private set; }

        /// <summary>收到了几次自己的字体贴图重建（测试用）。</summary>
        public int TextureRebuilds { get; private set; }

        static Font CurrentFont => DevUi.Font;

        public override Texture mainTexture
        {
            get
            {
                var font = CurrentFont;
                return font != null && font.material != null ? font.material.mainTexture : null;
            }
        }

        protected override void Awake()
        {
            base.Awake();
            raycastTarget = false;
            for (int i = 0; i < MaxLines; i++) _lineColors[i] = new Color32(255, 255, 255, 255);
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            Font.textureRebuilt += OnFontTextureRebuilt;
        }

        protected override void OnDisable()
        {
            Font.textureRebuilt -= OnFontTextureRebuilt;
            base.OnDisable();
        }

        /// <summary>换内容（复制进自己的缓冲区，超过 Capacity 的截掉）。内容和画布缩放都没变时什么都不做，返回 false。</summary>
        public bool SetText(char[] chars, int length)
        {
            length = Mathf.Clamp(length, 0, Mathf.Min(Capacity, chars.Length));
            float scale = ScaleFactor();
            bool same = length == _length && Mathf.Approximately(scale, _measuredScale);
            for (int i = 0; same && i < length; i++)
                same = chars[i] == _chars[i];
            if (same) return false;
            Array.Copy(chars, _chars, length);
            _length = length;
            Measure();
            SetVerticesDirty();
            return true;
        }

        /// <summary>第 line 行（从 0 数）的颜色，乘 Graphic.color。</summary>
        public void SetLineColor(int line, Color32 lineColor)
        {
            if (line < 0 || line >= MaxLines) return;
            var old = _lineColors[line];
            if (old.r == lineColor.r && old.g == lineColor.g && old.b == lineColor.b && old.a == lineColor.a) return;
            _lineColors[line] = lineColor;
            SetVerticesDirty();
        }

        /// <summary>第 line 行的颜色（测试用）。</summary>
        public Color32 LineColor(int line) => _lineColors[Mathf.Clamp(line, 0, MaxLines - 1)];

        float ScaleFactor()
        {
            var c = canvas;
            float s = c != null ? c.scaleFactor : 1f;
            return s > 0f ? s : 1f;
        }

        int PixelSize(float scale) => Mathf.Max(1, Mathf.RoundToInt(_fontSize * scale));

        /// <summary>按现在的内容和缩放算 ContentSize（不在 UGUI 的重建循环里调：请求字形可能触发字体贴图重建）。</summary>
        void Measure()
        {
            var font = CurrentFont;
            float scale = ScaleFactor();
            _measuredScale = scale;
            if (font == null || _length == 0)
            {
                ContentSize = Vector2.zero;
                return;
            }
            int px = PixelSize(scale);
            font.RequestCharactersInTexture(Ascii, px, FontStyle.Normal);
            int digit = DigitAdvance(font, px);
            int pen = 0, widest = 0, lines = 1;
            for (int i = 0; i < _length; i++)
            {
                char c = _chars[i];
                if (c == '\n')
                {
                    widest = Mathf.Max(widest, pen);
                    pen = 0;
                    lines++;
                    continue;
                }
                pen += Advance(font, c, px, digit);
            }
            widest = Mathf.Max(widest, pen);
            float unit = (float)_fontSize / px;
            ContentSize = new Vector2(widest * unit, lines * LineHeight(font, px) * unit);
        }

        static int DigitAdvance(Font font, int px) => font.GetCharacterInfo('0', out var info, px, FontStyle.Normal) ? info.advance : px / 2;

        static int Advance(Font font, char c, int px, int digit)
        {
            if (c == DigitSpace) return digit;
            if (c < ' ' || c > '~') c = ' ';
            return font.GetCharacterInfo(c, out var info, px, FontStyle.Normal) ? info.advance : digit;
        }

        // 内置字体的 ascent / lineHeight 是按它的导入字号给的像素数，按比例换到 px；行距放宽一成，几行数字不挤在一起。
        static float LineHeight(Font font, int px) => Mathf.Ceil((font.fontSize > 0 ? font.lineHeight * (float)px / font.fontSize : px * 1.1f) * 1.1f);

        static float Ascent(Font font, int px) => font.fontSize > 0 ? Mathf.Ceil(font.ascent * (float)px / font.fontSize) : px;

        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            var font = CurrentFont;
            if (font == null || _length == 0) return;
            _populating = true;
            try
            {
                float scale = ScaleFactor();
                int px = PixelSize(scale);
                font.RequestCharactersInTexture(Ascii, px, FontStyle.Normal);
                int digit = DigitAdvance(font, px);
                float lineHeight = LineHeight(font, px);
                float ascent = Ascent(font, px);

                // 按像素排：起点取整，字形的偏移、步进都是整数像素，顶点落在整像素上。
                var rect = rectTransform.rect;
                float left = Mathf.Round(rect.xMin * scale);
                float top = Mathf.Round(rect.yMax * scale);
                float baseline = top - ascent;
                int pen = 0, line = 0;
                Color32 tint = color;
                Color32 lineColor = Multiply(_lineColors[0], tint);
                for (int i = 0; i < _length; i++)
                {
                    char c = _chars[i];
                    if (c == '\n')
                    {
                        pen = 0;
                        line++;
                        baseline -= lineHeight;
                        lineColor = Multiply(_lineColors[Mathf.Min(line, MaxLines - 1)], tint);
                        continue;
                    }
                    if (c == DigitSpace)
                    {
                        pen += digit;
                        continue;
                    }
                    if (c < ' ' || c > '~') c = ' ';
                    if (!font.GetCharacterInfo(c, out var info, px, FontStyle.Normal))
                    {
                        pen += digit;
                        continue;
                    }
                    if (info.maxX > info.minX && info.maxY > info.minY)
                    {
                        float x0 = (left + pen + info.minX) / scale, x1 = (left + pen + info.maxX) / scale;
                        float y0 = (baseline + info.minY) / scale, y1 = (baseline + info.maxY) / scale;
                        int start = vh.currentVertCount;
                        vh.AddVert(new Vector3(x0, y0), lineColor, info.uvBottomLeft);
                        vh.AddVert(new Vector3(x0, y1), lineColor, info.uvTopLeft);
                        vh.AddVert(new Vector3(x1, y1), lineColor, info.uvTopRight);
                        vh.AddVert(new Vector3(x1, y0), lineColor, info.uvBottomRight);
                        vh.AddTriangle(start, start + 1, start + 2);
                        vh.AddTriangle(start + 2, start + 3, start);
                    }
                    pen += info.advance;
                }
                MeshBuilds++;
            }
            catch (Exception e)
            {
                // UGUI 接住的话每次重建都打一遍：自己接住，只打一次，画空的。
                vh.Clear();
                if (!_errorLogged)
                {
                    _errorLogged = true;
                    Debug.LogError($"[Dev] DevMonoText failed to build its mesh: {e}");
                }
            }
            finally
            {
                _populating = false;
            }
        }

        static Color32 Multiply(Color32 a, Color32 b) =>
            new Color32((byte)(a.r * b.r / 255), (byte)(a.g * b.g / 255), (byte)(a.b * b.b / 255), (byte)(a.a * b.a / 255));

        /// <summary>同旧版 Text.FontTextureChanged：贴图重建以后字形的 UV 变了，要重建网格。</summary>
        void OnFontTextureRebuilt(Font font)
        {
            if (_populating || font != CurrentFont) return;
            TextureRebuilds++;
            if (!IsActive()) return;
            if (CanvasUpdateRegistry.IsRebuildingGraphics() || CanvasUpdateRegistry.IsRebuildingLayout())
                UpdateGeometry();
            else
                SetAllDirty();
        }
    }
}
