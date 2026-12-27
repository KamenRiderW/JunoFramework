using System;
using JunoFramework.Game;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 实时性能显示的小窗：在画面一角每 0.5 秒刷新帧率、CPU、内存、每帧分配这些数，不挡点击。
    /// 开发者画布里一个不挡点击的小窗，每 0.5 秒刷新一次这一段的帧率和帧时间、CPU 主线程 / 渲染线程、
    /// Draw Calls / SetPass / Batches、三角形 / 顶点、内存、托管堆、每帧分配和 GC 次数（PerfStats 采样，DevMonoText 显示，都不分配内存）。
    /// 只在 Editor 和开发包里有（JunoFramework.Dev）。开关：开发者面板 Status 组的 "Perf HUD"（轮换行），或启动参数 -perfHud=1（WebGL ?perfHud=1）。
    /// 默认关；关着时不采、不画。位置："Perf HUD: Position" 轮换安全区的四个角（默认左上；左上角连点 5 下开面板不受影响：那个判定不经射线）。
    /// 开关、位置只在内存里（开发者设置不持久化）。和开发者模式无关（开发者模式关着也显示，像 DEV 下面的状态行）。
    /// 排在 DEV 标记、面板、对话框下面；自己一个嵌套画布，刷新时只重新合批它这一块。数里含它自己的一两个 Draw Call。
    /// </summary>
    public sealed class PerfHud : MonoBehaviour
    {
        public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

        /// <summary>开发者面板 Status 组的轮换行：开 / 关。</summary>
        public const string ToggleAction = "Perf HUD";

        /// <summary>开发者面板 Status 组的轮换行：换一个角。</summary>
        public const string PositionAction = "Perf HUD: Position";

        /// <summary>启动参数名（-perfHud=1，WebGL ?perfHud=1；0 是关）。</summary>
        public const string Argument = "perfHud";

        const int FontSize = 16;
        const float Padding = 6f;
        const float Margin = 8f;
        const float TopRightOffset = 116f; // 右上角时让开 DEV 标记和它下面的状态行（DevOverlay.BuildBadge）
        static readonly Color BackgroundColor = new Color(0f, 0f, 0f, 0.55f);
        static readonly Color32 NormalColor = DevUi.TextColor;
        static readonly Color32 WarnColor = new Color32(255, 214, 64, 255);
        static readonly Color32 BadColor = new Color32(255, 92, 80, 255);

        static bool _enabled;
        static Corner _corner;

        /// <summary>开着没有。</summary>
        public static bool Enabled => _enabled;

        /// <summary>现在在哪个角。</summary>
        public static Corner Position => _corner;

        /// <summary>启动参数 -perfHud 的值（没带是 null），和启动时开没开（测试核对用）。</summary>
        public static string StartupArgument { get; private set; }

        public static bool StartupEnabled { get; private set; }

        public static PerfHud Instance { get; private set; }

        /// <summary>测量工具报告头里写的一项：开着它时数里混着它自己的开销（多一两个 Draw Call、每 0.5 秒重建它的画布）。</summary>
        public static string ReportTag => _enabled ? "perf HUD ON" : "perf HUD off";

        readonly PerfStats _stats = new PerfStats();
        readonly char[] _buffer = new char[DevMonoText.Capacity];
        int _length;
        RectTransform _rect;
        RectTransform _textRect;
        DevMonoText _text;

        /// <summary>采样（测试读 Stats.Latest）。</summary>
        public PerfStats Stats => _stats;

        /// <summary>显示的文字（测试用）。</summary>
        public DevMonoText TextGraphic => _text;

        /// <summary>小窗在开发者画布上的范围（测试用）。</summary>
        public RectTransform Rect => _rect;

        public bool IsShowing => gameObject.activeSelf;

        // ---- 开关和位置 ----

        public static void SetEnabled(bool on)
        {
            if (_enabled == on) return;
            _enabled = on;
            Debug.Log($"[Dev] Perf HUD {(on ? "ON" : "OFF")}");
            if (Instance != null) Instance.Apply();
        }

        public static void SetPosition(Corner corner)
        {
            if (_corner == corner) return;
            _corner = corner;
            Debug.Log($"[Dev] Perf HUD position: {CornerName(corner)}");
            if (Instance != null) Instance.Place();
        }

        public static string CornerName(Corner corner) => corner switch
        {
            Corner.TopLeft => "top left",
            Corner.TopRight => "top right",
            Corner.BottomLeft => "bottom left",
            _ => "bottom right",
        };

        /// <summary>把启动参数的值换成开 / 关；认 "1"、"0"（不分大小写也认 on / off），别的值打一条 [Dev] 警告、按关。</summary>
        public static bool ParseArgument(string value)
        {
            if (value == null) return false;
            if (value == "1" || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)) return true;
            if (value == "0" || string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)) return false;
            Debug.LogWarning($"[Dev] -{Argument}={value}: unknown value (use 1 or 0); the perf HUD stays off.");
            return false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _enabled = false;
            _corner = Corner.TopLeft;
            Instance = null;
            StartupArgument = null;
            StartupEnabled = false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            DevOverlay.RegisterSetting(DevGroups.Status, ToggleAction, $"Live stats: frame time, CPU, draw calls, memory, allocations (-{Argument}=1).",
                () => _enabled ? "on" : "off", () => SetEnabled(!_enabled));
            DevOverlay.RegisterSetting(DevGroups.Status, PositionAction, "Which corner the live stats sit in.",
                () => CornerName(_corner), () => SetPosition((Corner)(((int)_corner + 1) % 4)));
            StartupArgument = DevArguments.Value(Argument);
            StartupEnabled = ParseArgument(StartupArgument);
            if (StartupEnabled) SetEnabled(true);
        }

        // ---- 小窗 ----

        /// <summary>DevOverlay 搭界面时调（parent 是跟着安全区的那一层）。已经有了就返回原来的。</summary>
        public static PerfHud Create(RectTransform parent)
        {
            if (Instance != null) return Instance;
            var rect = DevUi.CreateRect("PerfHud", parent);
            var hud = rect.gameObject.AddComponent<PerfHud>();
            hud.Build(rect);
            Instance = hud;
            hud.Apply();
            return hud;
        }

        void Build(RectTransform rect)
        {
            _rect = rect;
            // 自己一个嵌套画布：刷新时只重新合批它这一块。不覆盖排序（排在开发者画布里它后面建的东西下面），不加射线检测。
            var nested = gameObject.AddComponent<Canvas>();
            nested.overrideSorting = false;

            var background = DevUi.CreateImage("Background", rect, BackgroundColor);
            background.raycastTarget = false;
            DevUi.Stretch(background.rectTransform);

            _textRect = DevUi.CreateRect("Text", rect);
            DevUi.Place(_textRect, Vector2.zero, Vector2.one, new Vector2(Padding, Padding), new Vector2(-Padding, -Padding));
            _text = _textRect.gameObject.AddComponent<DevMonoText>();
            _text.FontSize = FontSize;
            _text.color = Color.white;
            for (int i = 0; i < DevMonoText.MaxLines; i++) _text.SetLineColor(i, NormalColor);
        }

        void Apply()
        {
            if (_enabled)
            {
                _stats.Start();
                gameObject.SetActive(true);
                Write("Perf HUD: measuring...");
                Show();
            }
            else
            {
                _stats.Stop();
                gameObject.SetActive(false);
            }
        }

        void Update()
        {
            if (!_stats.Sample()) return;
            try
            {
                ShowSnapshot(_stats.Latest);
            }
            catch (Exception e)
            {
                Debug.LogError($"[Dev] Perf HUD failed and was turned off: {e}");
                SetEnabled(false);
            }
        }

        // 切后台回来：后台那段不算进"最长的一帧"，FrameTimingManager 的数据也晚几帧。
        void OnApplicationPause(bool paused)
        {
            if (!paused) _stats.Restart();
        }

        void OnApplicationFocus(bool focus)
        {
            if (focus) _stats.Restart();
        }

        void OnDestroy()
        {
            _stats.Stop();
            if (Instance == this) Instance = null;
        }

        /// <summary>显示一段统计（结完一段时 Update 调的就是它；测试用它量格式化、重建网格不分配，也用它核对排出来的样子）。</summary>
        public void ShowSnapshot(in PerfSnapshot snapshot)
        {
            Format(snapshot);
            Show();
        }

        void Show()
        {
            _text.SetText(_buffer, _length);
            Place();
        }

        /// <summary>按内容的大小和角放好（安全区里，右上角让开 DEV 标记和状态行）。</summary>
        void Place()
        {
            var size = _text.ContentSize + new Vector2(Padding * 2f, Padding * 2f);
            bool right = _corner == Corner.TopRight || _corner == Corner.BottomRight;
            bool top = _corner == Corner.TopLeft || _corner == Corner.TopRight;
            var anchor = new Vector2(right ? 1f : 0f, top ? 1f : 0f);
            _rect.anchorMin = anchor;
            _rect.anchorMax = anchor;
            _rect.pivot = anchor;
            float y = top ? -(_corner == Corner.TopRight ? TopRightOffset : Margin) : Margin;
            _rect.anchoredPosition = new Vector2(right ? -Margin : Margin, y);
            if (_rect.sizeDelta != size) _rect.sizeDelta = size;
        }

        // ---- 格式化（往 _buffer 里写，不分配）----

        /// <summary>
        /// 一段统计排成 7 行：
        /// FPS 帧率 / 目标、平均帧时间、最长的一帧；CPU 主线程、渲染线程；Draw / SetPass / Batches；三角形、顶点；
        /// 内存：系统报的、Unity 统计的、显存估计；托管堆已用 / 预留、GC 次数；每帧分配（平均、最大、有分配的帧数 / 这一段的帧数）。读不到的写 n/a。
        /// </summary>
        void Format(in PerfSnapshot s)
        {
            _length = 0;
            Put("FPS ");
            PutFixed(s.Fps, 1, 5);
            Put(" / ");
            if (s.TargetFps > 0) PutInt(s.TargetFps, 3);
            else Put("  -");
            Put("  ");
            PutFixed(s.FrameMs, 1, 5);
            Put(" ms  max ");
            PutFixed(s.FrameMaxMs, 1, 5);
            Put(" ms");
            _text.SetLineColor(0, FpsColor(s));

            NewLine();
            Put("CPU main ");
            if (s.Has(PerfItems.Cpu)) PutFixed(s.MainThreadMs, 2, 6);
            else Na(6);
            Put(" ms  render ");
            if (s.Has(PerfItems.Cpu)) PutFixed(s.RenderThreadMs, 2, 6);
            else Na(6);
            Put(" ms");

            NewLine();
            Put("Draw ");
            Count(s, PerfItems.DrawCalls, s.DrawCalls, 6);
            Put("  SetPass ");
            Count(s, PerfItems.SetPassCalls, s.SetPassCalls, 5);
            Put("  Batches ");
            Count(s, PerfItems.Batches, s.Batches, 6);

            NewLine();
            Put("Tris ");
            Count(s, PerfItems.Triangles, s.Triangles, 6);
            Put("  Verts ");
            Count(s, PerfItems.Vertices, s.Vertices, 6);

            NewLine();
            Put("Mem sys ");
            Megabytes(s, PerfItems.SystemMemory, s.SystemMemory);
            Put("  unity ");
            Megabytes(s, PerfItems.TotalMemory, s.TotalMemory);
            Put("  gfx ");
            Megabytes(s, PerfItems.GfxMemory, s.GfxMemory);

            NewLine();
            Put("GC heap ");
            if (s.Has(PerfItems.GcMemory))
            {
                PutFixed(s.GcUsed / 1048576.0, 1, 6);
                Put(" / ");
                PutFixed(s.GcReserved / 1048576.0, 1, 6);
                Put(" MB");
            }
            else
            {
                Na(6);
            }
            Put("  collections ");
            PutInt(s.GcCount, 4);

            NewLine();
            Put("Alloc/frame avg ");
            if (s.Has(PerfItems.Allocations))
            {
                Bytes(s.AllocAverage);
                Put("  max ");
                Bytes(s.AllocMax);
                Put("  frames ");
                PutInt(s.AllocFrames, 3);
                Put("/");
                PutInt(s.Frames, 3);
            }
            else
            {
                Na(9);
            }
        }

        static Color32 FpsColor(in PerfSnapshot s)
        {
            if (s.TargetFps <= 0 || s.Frames == 0) return NormalColor;
            float ratio = s.Fps / s.TargetFps;
            return ratio < 0.75f ? BadColor : ratio < 0.95f ? WarnColor : NormalColor;
        }

        void Write(string text)
        {
            _length = 0;
            Put(text);
            _text.SetLineColor(0, NormalColor);
        }

        void Put(string text)
        {
            for (int i = 0; i < text.Length && _length < _buffer.Length; i++)
                _buffer[_length++] = text[i];
        }

        void PutChar(char c)
        {
            if (_length < _buffer.Length) _buffer[_length++] = c;
        }

        void NewLine() => PutChar('\n');

        void Pad(int count)
        {
            for (int i = 0; i < count; i++) PutChar(DevMonoText.DigitSpace);
        }

        static int Digits(long value)
        {
            int n = 1;
            while (value >= 10)
            {
                value /= 10;
                n++;
            }
            return n;
        }

        /// <summary>整数，右对齐到 width 个字（不够宽时照写不截）。</summary>
        void PutInt(long value, int width)
        {
            bool negative = value < 0;
            ulong magnitude = negative ? (ulong)(-(value + 1)) + 1 : (ulong)value;
            int digits = magnitude == 0 ? 1 : 0;
            for (ulong m = magnitude; m > 0; m /= 10) digits++;
            Pad(width - digits - (negative ? 1 : 0));
            if (negative) PutChar('-');
            if (_length + digits > _buffer.Length) return;
            int end = _length + digits;
            for (int i = end - 1; i >= _length; i--)
            {
                _buffer[i] = (char)('0' + (int)(magnitude % 10));
                magnitude /= 10;
            }
            _length = end;
        }

        /// <summary>定点小数（decimals 位），右对齐到 width 个字。</summary>
        void PutFixed(double value, int decimals, int width)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                Pad(width - 1);
                PutChar('?');
                return;
            }
            long scale = decimals == 2 ? 100 : decimals == 1 ? 10 : 1;
            bool negative = value < 0;
            long scaled = (long)Math.Round(Math.Abs(value) * scale);
            long whole = scaled / scale;
            long fraction = scaled % scale;
            int length = Digits(whole) + (decimals > 0 ? decimals + 1 : 0) + (negative ? 1 : 0);
            Pad(width - length);
            if (negative) PutChar('-');
            PutInt(whole, 0);
            if (decimals <= 0) return;
            PutChar('.');
            if (decimals == 2 && fraction < 10) PutChar('0');
            PutInt(fraction, 0);
        }

        /// <summary>每帧的计数：一万以下写整数，再大写 K / M（一位小数）。</summary>
        void Count(in PerfSnapshot s, PerfItems item, double value, int width)
        {
            if (!s.Has(item))
            {
                Na(width);
                return;
            }
            if (value < 10000) PutInt((long)Math.Round(value), width);
            else if (value < 10000000)
            {
                PutFixed(value / 1000.0, 1, width - 1);
                PutChar('K');
            }
            else
            {
                PutFixed(value / 1000000.0, 1, width - 1);
                PutChar('M');
            }
        }

        void Megabytes(in PerfSnapshot s, PerfItems item, long bytes)
        {
            if (!s.Has(item))
            {
                Na(5);
                return;
            }
            PutInt((bytes + 524288) / 1048576, 5);
            Put(" MB");
        }

        /// <summary>字节数：B（整数）、KB、MB（一位小数），数字右对齐到 5 个字。</summary>
        void Bytes(long bytes)
        {
            if (bytes < 1024)
            {
                PutInt(bytes, 5);
                Put(" B");
            }
            else if (bytes < 1048576)
            {
                PutFixed(bytes / 1024.0, 1, 5);
                Put(" KB");
            }
            else
            {
                PutFixed(bytes / 1048576.0, 1, 5);
                Put(" MB");
            }
        }

        void Na(int width)
        {
            Pad(width - 3);
            Put("n/a");
        }
    }
}
