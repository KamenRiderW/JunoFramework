using System.Globalization;
using System.Text;
using JunoFramework.Game;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 手动试玩时的定时记录：每隔几秒把这段时间的帧率、内存这些数打成一行日志，事后能转成表格看。
    /// 每 N 秒把这 N 秒整段的数（和实时性能显示同一套，PerfStats 的窗口就是 N 秒）打成一行
    /// "[Perf] | …" 日志，和小窗开没开无关。启动参数 -perfLog=N（WebGL ?perfLog=N；N 是秒数，0 或不带是不记）；代码里 Start(N) / Stop()。
    /// 用 Tools/perf_log.py 把日志里的这些行转成 CSV（列名见 Header）。手机上跑 10 分钟看发热掉帧（耐热）也用它。
    /// 打日志本身要新建字符串：每 N 秒一次（那一帧的"每帧分配"里有它）。切后台回来丢掉那一段（同小窗）。只在 Editor 和开发包里有。
    /// </summary>
    public sealed class PerfLog : MonoBehaviour
    {
        /// <summary>启动参数名（-perfLog=秒数）。</summary>
        public const string Argument = "perfLog";

        /// <summary>每行开头（Tools/perf_log.py 按它找）。</summary>
        public const string Prefix = "[Perf] |";

        /// <summary>每行各列的名字（用 " | " 分开，和每行的顺序一致）。</summary>
        public const string Header = "time_s | scene | fps | target | frame_ms | frame_max_ms | main_ms | render_ms | draws | setpass | batches | tris | verts | sys_mb | unity_mb | gfx_mb | heap_mb | heap_reserved_mb | alloc_avg_b | alloc_max_b | alloc_frames | frames | gc";

        static PerfLog _instance;

        PerfStats _stats;
        readonly StringBuilder _line = new StringBuilder(512);

        /// <summary>正在记没有、每几秒一行。</summary>
        public static bool IsRunning => _instance != null;

        public static float Seconds => _instance != null ? _instance._stats.Window : 0f;

        /// <summary>打出来的行数（测试用）。</summary>
        public static int Lines { get; private set; }

        /// <summary>开始记：每 seconds 秒一行（已经在记就换成新的间隔）。</summary>
        public static void Start(float seconds)
        {
            if (seconds <= 0f) return;
            Stop();
            var go = new GameObject("PerfLog");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<PerfLog>();
            _instance._stats = new PerfStats(seconds);
            _instance._stats.Start();
            Debug.Log($"[Dev] Perf log every {seconds:0.#} s. Columns: {Header}");
        }

        public static void Stop()
        {
            if (_instance == null) return;
            Destroy(_instance.gameObject);
            _instance._stats.Stop();
            _instance = null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _instance = null;
            Lines = 0;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            string value = DevArguments.Value(Argument);
            if (value == null) return;
            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float seconds) && seconds >= 0f)
            {
                if (seconds > 0f) Start(seconds);
                return;
            }
            Debug.LogWarning($"[Dev] -{Argument}={value}: not a number of seconds; the perf log stays off.");
        }

        void Update()
        {
            if (_stats == null || !_stats.Sample()) return;
            Write(_stats.Latest);
        }

        void OnApplicationPause(bool paused)
        {
            if (!paused) _stats?.Restart();
        }

        void OnApplicationFocus(bool focus)
        {
            if (focus) _stats?.Restart();
        }

        void OnDestroy()
        {
            _stats?.Stop();
            if (_instance == this) _instance = null;
        }

        void Write(in PerfSnapshot s)
        {
            const double mb = 1048576.0;
            var inv = CultureInfo.InvariantCulture;
            _line.Clear();
            _line.Append(Prefix).Append(' ')
                .Append(Time.realtimeSinceStartup.ToString("F1", inv)).Append(" | ")
                .Append(SceneManager.GetActiveScene().name).Append(" | ")
                .Append(s.Fps.ToString("F1", inv)).Append(" | ")
                .Append(s.TargetFps).Append(" | ")
                .Append(s.FrameMs.ToString("F2", inv)).Append(" | ")
                .Append(s.FrameMaxMs.ToString("F1", inv)).Append(" | ");
            Optional(s, PerfItems.Cpu, s.MainThreadMs, "F2");
            Optional(s, PerfItems.Cpu, s.RenderThreadMs, "F2");
            Optional(s, PerfItems.DrawCalls, s.DrawCalls, "F0");
            Optional(s, PerfItems.SetPassCalls, s.SetPassCalls, "F0");
            Optional(s, PerfItems.Batches, s.Batches, "F0");
            Optional(s, PerfItems.Triangles, s.Triangles, "F0");
            Optional(s, PerfItems.Vertices, s.Vertices, "F0");
            Optional(s, PerfItems.SystemMemory, s.SystemMemory / mb, "F0");
            Optional(s, PerfItems.TotalMemory, s.TotalMemory / mb, "F0");
            Optional(s, PerfItems.GfxMemory, s.GfxMemory / mb, "F0");
            Optional(s, PerfItems.GcMemory, s.GcUsed / mb, "F1");
            Optional(s, PerfItems.GcMemory, s.GcReserved / mb, "F1");
            _line.Append(s.AllocAverage).Append(" | ")
                .Append(s.AllocMax).Append(" | ")
                .Append(s.AllocFrames).Append(" | ")
                .Append(s.Frames).Append(" | ")
                .Append(s.GcCount);
            Lines++;
            Debug.Log(_line.ToString());
        }

        /// <summary>读不到的写 n/a（和小窗一样）。</summary>
        void Optional(in PerfSnapshot s, PerfItems item, double value, string format)
        {
            _line.Append(s.Has(item) ? value.ToString(format, CultureInfo.InvariantCulture) : "n/a").Append(" | ");
        }
    }
}
