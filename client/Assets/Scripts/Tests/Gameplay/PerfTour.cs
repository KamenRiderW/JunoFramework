using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Quality;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 性能巡检：按这个游戏的清单走一遍场景和窗口，记下每段的帧时间、内存和分配，对照预算标出超的。
    /// 按这个游戏的清单（PerfTourPlan）走一遍场景和窗口，每段出帧率、卡顿帧、帧时间 / 主线程 / 渲染线程的平均、95 分位、最大，
    /// 主线程分项、渲染计数、内存、分配（每帧都有的 / 周期性的）、GC 次数、日志条数；过渡（登录、切场景、开窗口）的用时和之后 1 秒的卡顿，第 1 遍（冷）和后面（热）分开；
    /// 往返几轮看对象个数、资源包、资源快照、事件订阅、内存涨不涨。最后一份汇总，对照预算标出超的项——**只标出、不算失败**（数随机器、温度抖）。
    /// 触发：开发者面板 Benchmarks 组的 "Perf Tour"、启动参数 -runPerfTour（WebGL ?runPerfTour；Windows 包加 -quitAfterPerfTour 跑完退出）。
    /// 最后单独一段探余量：几处各自每帧加忙等、加到掉帧为止，按"满频主线程"对照预算（测试机在 60 Hz 封顶时降频，主线程的毫秒数被放大，
    /// 95 分位判不准）；主线程 95 分位只记录。
    /// -perfTourSelfCheck：自检——临时把满频主线程的预算调得很小、往返时故意留一个物体、主场景静置时故意每 2 秒分配一次，三项都要被标出来；
    /// 再加一个正面对照：空场景多固定忙等 4 ms，满频主线程要多出 4 ± 1.5 ms。四项都通过才打 `SELF-CHECK PASS`；任一项没通过，
    /// 这一遍就算没通过（加 -quitAfterPerfTour 时进程退出码 1）。自检只是验收工具，标记超预算本身仍不算失败。
    /// -perfTourSelfCheckNegative：自检的负例（只用于验证自检门禁）——跑同样的注入，但不把满频主线程的预算调小，
    /// 让预算那一项不被标出来；用来确认 `SELF-CHECK FAIL` 会折进退出码。正常玩家流程和冒烟测试不会用到这个参数。
    /// dev-only 测量（不改预算、段内容、判定线）：每段先打一行 `settle`（稳定期逐帧 max frame/jank/alloc，不进入段统计）；
    /// 巡检结束打一行 `draw control`（同次运行 Empty scene vs Level01Full idle 的 draws，都 >0 且完整关更多才是 OK，缺一段时只记原因、不用数字）；
    /// -perfTourDumpFrames 把每段的帧数组写成 CSV（frame/at/ms/main/render/wait/alloc/logs，在 Application.persistentDataPath 下）；
    /// -perfTourToolControl 在空场景之后就地带 sample / sample + live monitor / loop only 各 3 段 6 s 和 1 KB/100 KB 每帧分配注入，
    /// 控制失败会让这一遍 INCOMPLETE；-perfTourToolControlNegative 是它的负例（不写 dump、draw 判坏、注入关掉）。
    /// 要开着本机的游戏服务器（用测试账号登录，开始和结束时删掉，结束时留在主场景）；和冒烟测试、各测量工具一样每次启动只跑一个、跑的时候不要动机器。
    /// 每帧的统计在随包的 PerfSegment（不被解释执行）；这里只管流程和报告。结果打 [PerfTour] 日志（每段几行 "[PerfTour] | …"，最后 SUMMARY），开发者模式下弹对话框。
    /// 只在 Editor 和开发包里有。
    /// </summary>
    public sealed class PerfTour : MonoBehaviour
    {
        public const string Tag = "[PerfTour]";
        public const string ActionLabel = "Perf Tour";
        public const string RunArgument = "-runPerfTour";
        public const string QuitArgument = "-quitAfterPerfTour";
        public const string SelfCheckArgument = "-perfTourSelfCheck";
        public const string SelfCheckNegativeArgument = "-perfTourSelfCheckNegative";
        public const string DumpFramesArgument = "-perfTourDumpFrames";
        public const string ToolControlArgument = "-perfTourToolControl";
        public const string ToolControlNegativeArgument = "-perfTourToolControlNegative";

        /// <summary>工具开销控制：sample / sample + live monitor / loop only 各跑几遍、每遍几秒；分配正面对照注入的字节数。</summary>
        public const float ToolControlSeconds = 6f;
        public const int ToolControlRepeats = 3;

        static readonly string[] OkButton = { "OK" };
        static bool _running;

        /// <summary>正在跑（冒烟测试、测量工具开始前可以看它）。</summary>
        public static bool IsRunning => _running;

        /// <summary>最近一次的汇总（还没跑完时为 null）。</summary>
        public static string LastSummary { get; private set; }

        readonly PerfSegment _segment = new PerfSegment();
        readonly List<string> _flags = new List<string>();
        readonly List<string> _skipped = new List<string>();
        readonly List<(string Name, int Round, double Seconds)> _transitions = new List<(string, int, double)>();
        readonly List<Checkpoint> _checkpoints = new List<Checkpoint>();
        readonly List<GameObject> _selfCheckLeaks = new List<GameObject>();
        int _logLines;
        readonly List<Headroom> _headrooms = new List<Headroom>();
        bool? _headroomControl;
        long _peakSystemMemory;
        string _peakSegment;

        // dev-only 测量：逐帧 dump 的日志计数、draw 正面对照、工具开销控制。
        int[] _frameLogs;
        PerfSegmentResult _emptyScene;
        string _dumpDirectory;
        int _dumpSequence;
        bool _drawControlOk, _toolControlOk = true;
        int _controlPairs;
        double _controlSampleSum, _controlLiveSum, _controlLoopSum;
        bool _controlOneKbOk, _controlHundredKbOk;
        long _controlInjectedTotal;

        /// <summary>自检模式（-perfTourSelfCheck）。</summary>
        public bool SelfCheck { get; private set; }

        /// <summary>自检负例（-perfTourSelfCheckNegative）：保留正常预算，让预算那一项不被标出来，验证自检失败会让进程非 0。</summary>
        public bool SelfCheckNegative { get; private set; }

        /// <summary>逐帧 dump（-perfTourDumpFrames）：每段结束时把帧数组写成 CSV；不开时没有这项开销。</summary>
        public bool DumpFrames { get; private set; }

        /// <summary>工具开销控制（-perfTourToolControl）：空场景之后就地带 sample / sample + live monitor / loop only 和分配注入的对照段。</summary>
        public bool ToolControl { get; private set; }

        /// <summary>工具开销控制的负例（-perfTourToolControlNegative）：故意不写 dump、把 draw 对照判坏、不做分配注入，验证控制失败会折进 INCOMPLETE。</summary>
        public bool ToolControlNegative { get; private set; }

        /// <summary>这一段用的预算（自检时把主场景静置的主线程 95 分位调得很小）。</summary>
        public PerfTourBudget Budget { get; private set; }

        /// <summary>现在是第几轮（0 是第一遍、冷的）。</summary>
        public int Round { get; set; }

        sealed class Checkpoint
        {
            public int Round;
            public PerfMemory BeforeUnload, AfterUnload;
            public int Bundles, Assets, RefCount, Subscribers;
            public List<string> Snapshot;
            public PerfSegmentResult Idle;
        }

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            LastSummary = null;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Walk through scenes and windows: frames, CPU, memory, leaks (needs the dev server).", () => Run(false));
            bool selfCheck = SmokeTestRunner.HasArgument(SelfCheckArgument) || SmokeTestRunner.HasArgument(SelfCheckNegativeArgument);
            bool dumpFrames = SmokeTestRunner.HasArgument(DumpFramesArgument);
            bool toolControl = SmokeTestRunner.HasArgument(ToolControlArgument) || SmokeTestRunner.HasArgument(ToolControlNegativeArgument);
            if (SmokeTestRunner.HasArgument(RunArgument) || selfCheck) Run(selfCheck, dumpFrames, toolControl);
        }

        /// <summary>
        /// 跑一遍巡检。dumpFrames/toolControl 也可以从启动参数打开（-perfTourDumpFrames / -perfTourToolControl），
        /// 默认都关着，普通巡检（开发者面板、-runPerfTour、自检）行为不变。
        /// </summary>
        public static void Run(bool selfCheck, bool dumpFrames = false, bool toolControl = false)
        {
            if (_running) return;
            if (SmokeTestRunner.IsRunning)
            {
                Debug.LogWarning($"{Tag} The smoke tests are running; run the perf tour after them.");
                return;
            }
            _running = true;
            var go = new GameObject("PerfTour");
            DontDestroyOnLoad(go);
            var tour = go.AddComponent<PerfTour>();
            tour.SelfCheck = selfCheck;
            // 负例只在显式给了启动参数时生效；PerfTour.Run(true) 的正常自检不受影响。
            tour.SelfCheckNegative = selfCheck && SmokeTestRunner.HasArgument(SelfCheckNegativeArgument);
            tour.DumpFrames = dumpFrames;
            tour.ToolControl = toolControl;
            tour.ToolControlNegative = toolControl && SmokeTestRunner.HasArgument(ToolControlNegativeArgument);
            if (tour.DumpFrames) tour._frameLogs = new int[PerfSegment.DefaultCapacity];
        }

        async void Start()
        {
            var ct = destroyCancellationToken;
            TestEnvironment env = null;
            bool hudWasOn = PerfHud.Enabled;
            bool ok = false;
            try
            {
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, cancellationToken: ct);
                float deadline = Time.realtimeSinceStartup + 10f;
                await UniTask.WaitUntil(() => GameTime.DisplayRefreshRate > 0f || Time.realtimeSinceStartup > deadline, cancellationToken: ct);
                env = TestEnvironment.Prepare(Tag, SmokeTestRunner.TestLanguage, true, true);
                PerfHud.SetEnabled(false);
                // 先把计数建好：建计数时要按名字查几千个标记（分配约 1 MB），放在第一段里会算成那一段的分配（第一次在三个包上都量到过）。
                _segment.ReadMemory();
                await UniTask.NextFrame(ct);
                await UniTask.NextFrame(ct);
                // 自检把满频主线程的预算降到 0.001 ms，保证预算那一项会被标出来；负例保留正常预算，用来证明"没标出来"会让自检失败。
                Budget = SelfCheck && !SelfCheckNegative ? PerfTourPlan.Budget.WithFullSpeedMain(0.001) : PerfTourPlan.Budget;
                Header();
                await PerfTourPlan.RunAsync(this, ct);
                ReportDrawControl();
                ReportLeaks();
                JudgeMemory();
                // 先调用再赋值：ReportSelfCheck 自己抛异常时控制流进 catch，ok 保持 false，Finish 不会假绿退出 0。
                if (SelfCheck) ok = ReportSelfCheck();
                else ok = true;
                // 只有显式开了工具开销控制时，控制失败才让这一遍 INCOMPLETE（普通巡检行为不变）。
                if (ToolControl && (!_drawControlOk || !_toolControlOk)) ok = false;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} Failed: {e}");
            }
            finally
            {
                foreach (var leak in _selfCheckLeaks)
                    if (leak != null) Destroy(leak);
                _segment.Dispose();
                env?.Restore();
                PerfHud.SetEnabled(hudWasOn);
                Finish(ok);
                _running = false;
                if (this != null) Destroy(gameObject);
            }
        }

        // ---- 给清单用的 ----

        /// <summary>一帧该多长（按目标帧率；不知道时按 60）。</summary>
        public double ExpectedFrameMs
        {
            get
            {
                int fps = GameTime.EffectiveFrameRate;
                return 1000.0 / (fps > 0 && fps != GameTime.Unlimited ? fps : 60);
            }
        }

        /// <summary>
        /// 量一段：先稳住 PerfTourPlan.SettleSeconds 秒，再量 seconds 秒；during 在量的这段时间里一直跑（自动射击、跑动），量完取消。
        /// settle 期间逐帧采 max frame/jank/alloc 并打一行（不进入段统计）；judge=false 时只报告不标超预算（工具开销控制用）。
        /// </summary>
        public async UniTask<PerfSegmentResult> Measure(string name, float seconds, Func<CancellationToken, UniTask> during,
            CancellationToken ct, bool judge = true)
        {
            using var duringCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (during != null) during(duringCts.Token).Forget();

            _segment.BeginSettle(ExpectedFrameMs);
            float settleEnd = Time.realtimeSinceStartup + PerfTourPlan.SettleSeconds;
            while (Time.realtimeSinceStartup < settleEnd)
            {
                await UniTask.NextFrame(ct);
                _segment.SampleSettle();
            }
            ReportSettle(name, _segment.EndSettle());

            _logLines = 0;
            Application.logMessageReceived += CountLog;
            _segment.Begin();
            int frame = 0;
            try
            {
                float end = Time.realtimeSinceStartup + seconds;
                while (Time.realtimeSinceStartup < end)
                {
                    int logsBefore = _logLines;
                    await UniTask.NextFrame(ct);
                    _segment.Sample();
                    if (_frameLogs != null && frame < _frameLogs.Length) _frameLogs[frame] = _logLines - logsBefore;
                    frame++;
                }
            }
            finally
            {
                Application.logMessageReceived -= CountLog;
                duringCts.Cancel();
            }
            var r = _segment.End(ExpectedFrameMs);
            if (name == PerfTourPlan.EmptyScene) _emptyScene = r;
            if (_frameLogs != null) DumpFramesFor(name);
            Report(name, r, _logLines);
            if (judge) Judge(name, r);
            return r;
        }

        /// <summary>settle 采样一行：稳定期的帧数、最长一帧、卡顿帧、分配；不参与预算判定。</summary>
        void ReportSettle(string name, PerfSettleResult s)
        {
            Line($"settle | {name} | {s.Frames} frames in {s.Seconds:F2} s, avg {s.FrameAvg:F2} max {s.FrameMax:F1} ms, " +
                 $"janky {s.JankyFrames} ({Percent(s.JankyFrames, s.Frames)}), alloc {s.AllocFrames}/{s.Frames} frames " +
                 $"{Kb(s.AllocTotal)} total, max {Kb(s.AllocMax)} | target frame {s.ExpectedFrameMs:F1} ms");
        }

        /// <summary>段末写这一段的逐帧 CSV（只在 -perfTourDumpFrames 时）；负例不写，验证“dump 缺失”能被发现。</summary>
        void DumpFramesFor(string name)
        {
            string path = NextDumpPath(name);
            int rows = ToolControlNegative ? 0 : _segment.WriteFrameCsv(path, _frameLogs);
            if (ToolControlNegative)
            {
                _toolControlOk = false;
                if (File.Exists(path)) File.Delete(path);
            }
            Line($"frames dump | {name} | {path} | {rows} frames{(ToolControlNegative ? " (negative injection: not written)" : "")}");
        }

        string NextDumpPath(string name)
        {
            if (_dumpDirectory == null)
            {
                _dumpDirectory = Path.Combine(Application.persistentDataPath,
                    "perftour-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
                Directory.CreateDirectory(_dumpDirectory);
            }
            _dumpSequence++;
            string safe = SafeName(name);
            return Path.Combine(_dumpDirectory, $"{_dumpSequence:00}-{(safe.Length > 0 ? safe : "segment")}.csv");
        }

        static string SafeName(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (char ch in name)
                sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-');
            return sb.ToString().Trim('-');
        }

        /// <summary>draw 正面对照：同一次运行里 Empty scene 和完整关 idle 的 draws 都要 > 0 且完整关更多；本仓库已移除完整关，只记录原因，不用坏值。</summary>
        void ReportDrawControl()
        {
            _drawControlOk = false;
            string empty = _emptyScene != null ? "measured" : SkipReason("empty scene") ?? "not measured";
            Line($"draw control | N/A: Empty scene {empty}; full level removed | no comparison, no numbers used");
        }

        string SkipReason(string contains)
        {
            for (int i = 0; i < _skipped.Count; i++)
                if (_skipped[i].IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0) return _skipped[i];
            return null;
        }

        void CountLog(string message, string stackTrace, LogType type) => _logLines++;

        /// <summary>loop-only 对照段的结果（只记帧时间，不调用 PerfSegment.Sample）。</summary>
        readonly struct ControlLoop
        {
            public readonly int Frames, JankyFrames;
            public readonly double FrameAvg, FrameMax;

            public ControlLoop(int frames, double frameAvg, double frameMax, int jankyFrames)
            {
                Frames = frames;
                FrameAvg = frameAvg;
                FrameMax = frameMax;
                JankyFrames = jankyFrames;
            }
        }

        /// <summary>
        /// 工具开销控制：在同一个场景里交替量 sample（正常 Measure 的循环）、sample + live monitor（MonitorLive 形状的每帧轮询）、
        /// loop only（同样的循环但不调 Sample）；最后每帧注入 1 KB / 100 KB，验证分配计数器能读到注入量。
        /// 只由 -perfTourToolControl 打开；控制失败只在这一项打开时让整遍 INCOMPLETE。
        /// </summary>
        public async UniTask RunToolControlsAsync(CancellationToken ct)
        {
            _toolControlOk = true;
            _controlPairs = 0;
            _controlSampleSum = _controlLiveSum = _controlLoopSum = 0;
            Line($"tool control | scene '{Services.Scenes.CurrentSceneKey}' | {ToolControlRepeats} x {ToolControlSeconds:F0} s " +
                 "sample / sample + live monitor / loop only, then 1 KB and 100 KB per-frame allocations");
            for (int repeat = 1; repeat <= ToolControlRepeats; repeat++)
            {
                var sample = await Measure($"Tool control sample {repeat}", ToolControlSeconds, null, ct, judge: false);
                ReportControl("sample", repeat, sample);
                var live = await Measure($"Tool control sample {repeat} + live monitor", ToolControlSeconds, MonitorControl, ct, judge: false);
                ReportControl("sample + live monitor", repeat, live);
                var loop = await LoopOnlyAsync(ToolControlSeconds, ct);
                ReportControl("loop only (no Sample)", repeat, loop);
                _controlSampleSum += sample.FrameAvg;
                _controlLiveSum += live.FrameAvg;
                _controlLoopSum += loop.FrameAvg;
                _controlPairs++;
            }
            await InjectPerFrameAsync(1024, "1 KB", ct);
            await InjectPerFrameAsync(102400, "100 KB", ct);
            double sampleAvg = _controlPairs > 0 ? _controlSampleSum / _controlPairs : 0;
            double liveAvg = _controlPairs > 0 ? _controlLiveSum / _controlPairs : 0;
            double loopAvg = _controlPairs > 0 ? _controlLoopSum / _controlPairs : 0;
            Line($"tool control | summary | sample avg {sampleAvg:F2} ms, sample + live monitor {liveAvg:F2} ms " +
                 $"(+{liveAvg - sampleAvg:F2}), loop only {loopAvg:F2} ms ({sampleAvg - loopAvg:F2} ms of the sample loop is Sample/storage) | " +
                 $"alloc injection 1 KB {(_controlOneKbOk ? "OK" : "FAILED")}, 100 KB {(_controlHundredKbOk ? "OK" : "FAILED")}");
        }

        void ReportControl(string kind, int repeat, PerfSegmentResult r)
        {
            Line($"tool control | {kind} {repeat}/{ToolControlRepeats} | {r.Frames} frames, frame avg {r.FrameAvg:F2} max {r.FrameMax:F1} ms, " +
                 $"janky {r.JankyFrames} | alloc {r.AllocFrames}/{r.Frames} frames, {Kb(r.AllocTotal)} total, max {Kb(r.AllocMax)}");
        }

        void ReportControl(string kind, int repeat, ControlLoop r)
        {
            Line($"tool control | {kind} {repeat}/{ToolControlRepeats} | {r.Frames} frames, frame avg {r.FrameAvg:F2} max {r.FrameMax:F1} ms, " +
                 $"janky {r.JankyFrames} | no Sample(), allocation not sampled");
        }

        /// <summary>和 Measure 一样的 settle + 循环，但每帧不调用 PerfSegment.Sample（不存数组、不读计数），用来量 Sample 本身的开销。</summary>
        async UniTask<ControlLoop> LoopOnlyAsync(float seconds, CancellationToken ct)
        {
            await Wait(PerfTourPlan.SettleSeconds, ct);
            double expected = ExpectedFrameMs;
            int frames = 0, janky = 0;
            double sum = 0, max = 0;
            double last = Time.realtimeSinceStartupAsDouble;
            float end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end)
            {
                await UniTask.NextFrame(ct);
                double now = Time.realtimeSinceStartupAsDouble;
                double ms = (now - last) * 1000.0;
                last = now;
                frames++;
                sum += ms;
                if (ms > max) max = ms;
                if (ms > expected * 1.5) janky++;
            }
            return new ControlLoop(frames, frames > 0 ? sum / frames : 0, max, janky);
        }

        /// <summary>和 PerfTourPlan.MonitorLive 同形状的每帧轮询（读状态 + UniTask.NextFrame），用来量 live 监视循环本身的开销。</summary>
        async UniTask MonitorControl(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!Application.isPlaying || Time.timeScale <= 0f) return;
                    await UniTask.NextFrame(ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>每帧注入一份分配，验证 PerfSegment 的分配计数能读到注入量；负例注入 0，控制应 FAILED。</summary>
        async UniTask InjectPerFrameAsync(int bytes, string label, CancellationToken ct)
        {
            _controlInjectedTotal = 0;
            int inject = ToolControlNegative ? 0 : bytes;
            var r = await Measure($"Tool control alloc inject {label}", ToolControlSeconds,
                token => AllocatePerFrame(inject, token), ct, judge: false);
            long expected = (long)bytes * Math.Max(1, r.Frames - 2);
            double perFrame = r.Frames > 0 ? (double)r.AllocTotal / r.Frames : 0;
            bool ok = _controlInjectedTotal >= expected && r.AllocFrames > 0 && perFrame >= bytes * 0.9;
            if (label == "1 KB") _controlOneKbOk = ok;
            else _controlHundredKbOk = ok;
            if (!ok) _toolControlOk = false;
            Line($"tool control | alloc inject {label} | injected {_controlInjectedTotal} B over {r.Frames} frames, " +
                 $"measured {r.AllocTotal} B ({perFrame:F0} B/frame), alloc frames {r.AllocFrames}/{r.Frames} | {(ok ? "OK" : "FAILED")}");
        }

        async UniTask AllocatePerFrame(int bytes, CancellationToken ct)
        {
            byte[] keep = null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (bytes > 0)
                    {
                        keep = new byte[bytes];
                        _controlInjectedTotal += bytes;
                    }
                    await UniTask.NextFrame(ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            GC.KeepAlive(keep);
        }

        /// <summary>
        /// 量一次过渡：trigger 发起（点按钮、切场景），等 done 成立（最多 timeout 秒），记用时；再量之后 1 秒的最长一帧和卡顿帧（第一次画布重建、生成字形、着色器第一次用都在这里）。
        /// 超时记进"没跑成的"，返回 false。budgetSeconds 小于等于 0 时不对照预算。
        /// </summary>
        public async UniTask<bool> Transition(string name, Action trigger, Func<bool> done, float timeoutSeconds, double budgetSeconds, CancellationToken ct)
        {
            var watch = Stopwatch.StartNew();
            trigger();
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            while (!done())
            {
                if (Time.realtimeSinceStartup > deadline)
                {
                    Skip(name, $"not done within {timeoutSeconds:0} s");
                    return false;
                }
                await UniTask.NextFrame(ct);
            }
            double seconds = watch.Elapsed.TotalSeconds;
            _segment.Begin();
            float end = Time.realtimeSinceStartup + PerfTourPlan.AfterTransitionSeconds;
            while (Time.realtimeSinceStartup < end)
            {
                await UniTask.NextFrame(ct);
                _segment.Sample();
            }
            var after = _segment.End(ExpectedFrameMs);
            _transitions.Add((name, Round, seconds));
            string phase = Round == 0 ? "cold" : $"round {Round}";
            Line($"{name} ({phase}) | {seconds * 1000:F0} ms | next 1 s: max frame {after.FrameMax:F1} ms, janky {after.JankyFrames}, alloc {Kb(after.AllocTotal)}");
            if (budgetSeconds > 0 && seconds > budgetSeconds) Flag($"{name} ({phase}) took {seconds:F2} s > {budgetSeconds:F2} s");
            return true;
        }

        /// <summary>在当前场景（应该是主场景）里做一次往返的检查点：回收、卸掉没用的资源，记对象个数、资源包、资源快照、事件订阅、内存，再量一小段静置。</summary>
        public async UniTask CheckpointAsync(int round, CancellationToken ct)
        {
            var cp = new Checkpoint { Round = round };
            GC.Collect();
            await UniTask.NextFrame(ct);
            await UniTask.NextFrame(ct);
            cp.BeforeUnload = _segment.ReadMemory();
            await Resources.UnloadUnusedAssets().ToUniTask(cancellationToken: ct);
            GC.Collect();
            await UniTask.NextFrame(ct);
            await UniTask.NextFrame(ct);
            cp.AfterUnload = _segment.ReadMemory();
            cp.Bundles = AssetBundle.GetAllLoadedAssetBundles().Count();
            var snapshot = Services.Assets.Snapshot();
            cp.Assets = snapshot.Count;
            cp.Snapshot = new List<string>(snapshot.Count);
            foreach (var info in snapshot)
            {
                cp.RefCount += info.RefCount;
                cp.Snapshot.Add($"{info.Key} ({info.Type?.Name}) x{info.RefCount}");
            }
            cp.Snapshot.Sort(StringComparer.Ordinal);
            cp.Subscribers = EventBus.Global.TotalSubscriberCount;
            cp.Idle = await Measure($"Main idle after round {round}", PerfTourPlan.LeakIdleSeconds, null, ct);
            _checkpoints.Add(cp);
            var m = cp.AfterUnload;
            Line($"Checkpoint round {round} | objects {cp.BeforeUnload.Objects} -> {m.Objects} after unload, game objects {m.GameObjects}, assets {m.Assets}, textures {m.Textures}, materials {m.Materials}, meshes {m.Meshes}");
            Line($"Checkpoint round {round} | bundles {cp.Bundles}, loaded handles {cp.Assets} (refs {cp.RefCount}), event subscribers {cp.Subscribers} | heap {Mb(m.GcUsed)}, unity {Mb(m.Total)}, gfx {Mb(m.Gfx)}, sys {Mb(m.System)}");
        }

        /// <summary>自检：往返时留一个物体不销毁（应该在往返趋势里被标出来）。</summary>
        public void SelfCheckLeakOne()
        {
            var go = new GameObject("PerfTourSelfCheckLeak");
            DontDestroyOnLoad(go);
            _selfCheckLeaks.Add(go);
        }

        /// <summary>某一步没跑成（进不了场景、服务器没开……）：记下、汇总里写明，接着走。</summary>
        public void Skip(string step, string reason)
        {
            _skipped.Add($"{step}: {reason}");
            Debug.LogError($"{Tag} Skipped {step}: {reason}");
        }

        /// <summary>等 seconds 秒（真实时间）。</summary>
        public static async UniTask Wait(float seconds, CancellationToken ct)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end) await UniTask.NextFrame(ct);
        }

        /// <summary>当前是不是这个场景、而且已经进完了。</summary>
        public static bool InScene(string key) => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentSceneKey == key && Services.Scenes.CurrentEntry != null;

        // ---- 余量探测----

        /// <summary>探之前稳住几秒、按"不加负载"量几秒当基准；每一步多长、前多少秒稳住；最多几步；一步的平均帧间隔比基准长多少算没过。</summary>
        public const float ProbeSettleSeconds = 2f, ProbeBaselineSeconds = 3f, ProbeStepSeconds = 2f, ProbeStepSettleSeconds = 0.5f;
        public const int ProbeMaxSteps = 20;
        public const double ProbeFailMargin = 0.02;

        long _busyTicks;

        /// <summary>余量探测的结果。</summary>
        public sealed class Headroom
        {
            public string Name;

            /// <summary>过了几步（每步多忙等 1 ms）；0 = 第一步就没过。</summary>
            public int StepsPassed;

            /// <summary>满频主线程：最后过了的那一步的主线程 95 分位减去那一步忙等的毫秒数（压满时 CPU 在高频，这是这一处本来的活在高频下的用时）。</summary>
            public double FullSpeedMainMs;

            public double MainP95, MainAvg;

            /// <summary>最后过了的那一步、基准的平均帧间隔（毫秒）。</summary>
            public double FrameAvg, BaselineFrameAvg;

            public bool Incomplete;
        }

        // 忙等：探余量时每帧多做 B 毫秒的活（Stopwatch，不分配）。
        void Update()
        {
            if (_busyTicks <= 0) return;
            long end = Stopwatch.GetTimestamp() + _busyTicks;
            while (Stopwatch.GetTimestamp() < end)
            {
            }
        }

        static long MsToTicks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

        /// <summary>
        /// 探这一处的余量：先稳住、按不加负载量一段当基准，然后每帧在 Update 里忙等 B 毫秒，B 从 1 起每 ProbeStepSeconds 秒加 1；
        /// 一步的平均帧间隔比基准长 ProbeFailMargin 以上就算没过（按平均判：帧间隔一大一小的抖动会抵消，真的掉帧、整体变慢才拉长平均；
        /// 按单帧"迟了"判在 Windows 窗口模式下不行——那里不按刷新间隔取整，活多了只是每帧慢一点），同一步连着两次没过就停（最多 ProbeMaxSteps 步）。
        /// during 在探的时候一直跑（自动射击、跑动）；canContinue 返回 false 时停下、记"没探完"（打靶那一局快结束了）。
        /// fixedExtraMs：自检的正面对照，当成这一处本来的活一直多忙等这么多。对照预算：满频主线程（Editor 里只报、不判，自检时照样判）。
        /// </summary>
        public async UniTask<Headroom> ProbeHeadroom(string name, Func<CancellationToken, UniTask> during, Func<bool> canContinue, CancellationToken ct, double fixedExtraMs = 0)
        {
            using var duringCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (during != null) during(duringCts.Token).Forget();
            var result = new Headroom { Name = name };
            try
            {
                _busyTicks = MsToTicks(fixedExtraMs);
                await Wait(ProbeSettleSeconds, ct);
                var baseline = await ProbeStep(ProbeBaselineSeconds, ct);
                result.BaselineFrameAvg = result.FrameAvg = baseline.FrameAvg;
                result.FullSpeedMainMs = result.MainP95 = baseline.MainP95;
                result.MainAvg = baseline.MainAvg;
                int busy = 1, fails = 0;
                while (busy <= ProbeMaxSteps)
                {
                    if (canContinue != null && !canContinue())
                    {
                        result.Incomplete = true;
                        break;
                    }
                    _busyTicks = MsToTicks(fixedExtraMs + busy);
                    await Wait(ProbeStepSettleSeconds, ct);
                    var step = await ProbeStep(ProbeStepSeconds - ProbeStepSettleSeconds, ct);
                    if (step.FrameAvg > result.BaselineFrameAvg * (1 + ProbeFailMargin))
                    {
                        if (++fails >= 2) break;
                        continue; // 同一步再试一次
                    }
                    fails = 0;
                    result.StepsPassed = busy;
                    result.MainP95 = step.MainP95;
                    result.MainAvg = step.MainAvg;
                    result.FrameAvg = step.FrameAvg;
                    result.FullSpeedMainMs = step.MainP95 - busy;
                    busy++;
                }
            }
            finally
            {
                _busyTicks = 0;
                duringCts.Cancel();
            }

            string extra = fixedExtraMs > 0 ? $" + {fixedExtraMs:F0} ms fixed" : "";
            Line($"{name} headroom | full-speed main thread {result.FullSpeedMainMs:F2} ms (main p95 {result.MainP95:F2} / avg {result.MainAvg:F2} ms with {result.StepsPassed} ms busy-wait per frame{extra}; " +
                 $"frame avg {result.FrameAvg:F2} ms at that step, baseline {result.BaselineFrameAvg:F2} ms){(result.Incomplete ? " | INCOMPLETE" : "")}");
            bool judged = !Application.isEditor || SelfCheck;
            if (judged && result.StepsPassed == 0 && !result.Incomplete) Flag($"{name}: frames already slow down with 1 ms of extra work per frame (no headroom)");
            else if (judged && !result.Incomplete && result.FullSpeedMainMs > Budget.FullSpeedMainMs)
                Flag($"{name}: full-speed main thread {result.FullSpeedMainMs:F2} ms > {Budget.FullSpeedMainMs} ms");
            _headrooms.Add(result);
            return result;
        }

        /// <summary>探余量的一步：量 seconds 秒（帧间隔按真实时间算，和别的段一样），出这一段的统计（平均帧间隔、主线程的 95 分位）。</summary>
        async UniTask<PerfSegmentResult> ProbeStep(float seconds, CancellationToken ct)
        {
            _segment.Begin();
            float end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end)
            {
                await UniTask.NextFrame(ct);
                _segment.Sample();
            }
            return _segment.End(ExpectedFrameMs);
        }

        /// <summary>自检的正面对照：同一处多固定忙等 extraMs 以后，满频主线程要多出 extraMs ± 1.5 ms。</summary>
        public void CheckHeadroomControl(Headroom plain, Headroom withExtra, double extraMs)
        {
            double delta = withExtra.FullSpeedMainMs - plain.FullSpeedMainMs;
            _headroomControl = Math.Abs(delta - extraMs) <= 1.5 && !plain.Incomplete && !withExtra.Incomplete;
            Line($"Headroom control | {extraMs:F0} ms of fixed extra work raised the full-speed main thread by {delta:F2} ms ({(_headroomControl == true ? "as expected" : "NOT as expected")})");
        }

        // ---- 报告 ----

        void Header()
        {
            var main = Camera.main;
            string scale = main != null ? GameQuality.RenderScaleFor(main).ToString("F2", CultureInfo.InvariantCulture) : "-";
            Line($"Platform {Application.platform}, {SystemInfo.deviceModel}, {SystemInfo.graphicsDeviceType}, {(Debug.isDebugBuild ? "development" : "release")} build, {Screen.width}x{Screen.height}, render scale {scale}, quality {GameQuality.TierName}");
            Line($"Frame rate {GameTime.EffectiveFrameRate} (display {GameTime.DisplayRefreshRate:F0} Hz, target frame {ExpectedFrameMs:F1} ms, vsync count {GameTime.AppliedVSyncCount}); frame timing stats {FrameTimingManager.IsFeatureEnabled()}; {PerfHud.ReportTag}; " +
                 $"{(SelfCheck ? (SelfCheckNegative ? "SELF-CHECK NEGATIVE (budget not lowered); " : "SELF-CHECK; ") : "")}language {SmokeTestRunner.TestLanguage}{(Application.isEditor ? "; EDITOR: frames, allocations and memory include the editor itself" : "")}");
            Line($"Budget: {Budget}");
        }

        void Report(string name, PerfSegmentResult r, int logs)
        {
            Line($"{name} | {r.Frames} frames, {r.Fps:F1} fps, janky {r.JankyFrames} ({Percent(r.JankyFrames, r.Frames)}) | frame avg {r.FrameAvg:F2} p95 {r.FrameP95:F1} max {r.FrameMax:F1} ms (2SE {r.FrameBlock2Se:F2})");
            if (r.CpuSamples > 0)
            {
                Line($"{name} | main avg {r.MainAvg:F2} p95 {r.MainP95:F2} max {r.MainMax:F1} ms (2SE {r.MainBlock2Se:F2}) | render avg {r.RenderAvg:F2} p95 {r.RenderP95:F2} | waiting for present {r.WaitAvg:F2}{(r.MaybeGpuBound ? " | MAYBE GPU-BOUND" : "")}");
                Line($"{name} | main split ms: urp {r.UrpMs:F2}, ui {r.UiMs:F2}, scripts {r.ScriptMs:F2}, unitask {r.UniTaskMs:F2}, other {r.OtherMs:F2}");
            }
            else
            {
                Line($"{name} | main / render n/a (no frame timing data)");
            }
            var m = r.Memory;
            Line($"{name} | draws {r.DrawCalls:F0}, setpass {r.SetPassCalls:F0}, batches {r.Batches:F0}, tris {r.Triangles:F0} | sys {Mb(m.System)}, unity {Mb(m.Total)}, gfx {Mb(m.Gfx)}, heap {Mb(m.GcUsed)} / {Mb(m.GcReserved)}");
            string kind = r.AllocFrames == 0 ? "none" : r.EveryFrameAlloc ? "EVERY FRAME" : "periodic";
            Line($"{name} | alloc {kind}: {r.AllocFrames} of {r.Frames} frames, {Kb(r.AllocTotal)} total, {r.AllocPerSecond:F0} B/s, max {Kb(r.AllocMax)} | gc {r.GcCount} | logs {logs}");
        }

        void Judge(string name, PerfSegmentResult r)
        {
            var b = Budget;
            if (r.CpuSamples > 0 && r.RenderP95 > b.RenderP95Ms) Flag($"{name}: render thread p95 {r.RenderP95:F2} ms > {b.RenderP95Ms} ms");
            if (r.Frames > 0 && r.JankyFrames > r.Frames * b.JankyRatio) Flag($"{name}: janky frames {Percent(r.JankyFrames, r.Frames)} > {b.JankyRatio:P0}");
            if (r.EveryFrameAlloc) Flag($"{name}: allocates every frame ({r.AllocTotal / Math.Max(1, r.AllocFrames)} B a frame)");
            else if (r.AllocPerSecond > b.PeriodicAllocBytesPerSecond) Flag($"{name}: periodic allocations {r.AllocPerSecond:F0} B/s > {b.PeriodicAllocBytesPerSecond} B/s");
            if (r.Memory.System > _peakSystemMemory)
            {
                _peakSystemMemory = r.Memory.System;
                _peakSegment = name;
            }
        }

        /// <summary>系统内存只看整个巡检的峰值（预算是给正式包定的，开发包的数会多一些）；Editor 里是编辑器进程，不比。</summary>
        void JudgeMemory()
        {
            if (_peakSystemMemory <= 0) return;
            Line($"Peak system memory {Mb(_peakSystemMemory)} ({_peakSegment}){(Application.isEditor ? ", the editor process: not judged" : Debug.isDebugBuild ? ", development build" : "")}");
            if (!Application.isEditor && _peakSystemMemory > Budget.SystemMemoryMb * 1048576L)
                Flag($"Peak system memory {Mb(_peakSystemMemory)} ({_peakSegment}) > {Budget.SystemMemoryMb} MB{(Debug.isDebugBuild ? " (development build; the budget is for release builds)" : "")}");
        }

        /// <summary>往返的趋势：第 1 轮和最后一轮比，对象个数、资源包、资源快照、订阅数应该不涨；托管堆每轮涨多少对照预算。</summary>
        void ReportLeaks()
        {
            if (_checkpoints.Count < 2)
            {
                if (_checkpoints.Count > 0) Skip("Leak trend", $"only {_checkpoints.Count} checkpoint(s)");
                return;
            }
            var first = _checkpoints[0];
            var last = _checkpoints[_checkpoints.Count - 1];
            int rounds = last.Round - first.Round;
            void Grow(string what, long a, long z)
            {
                Line($"Leak trend | {what}: {a} -> {z} ({(z - a >= 0 ? "+" : "")}{z - a} over {rounds} rounds)");
                if (z > a) Flag($"Leak trend: {what} grew {a} -> {z} over {rounds} rounds");
            }
            Grow("game objects", first.AfterUnload.GameObjects, last.AfterUnload.GameObjects);
            Grow("objects", first.AfterUnload.Objects, last.AfterUnload.Objects);
            Grow("textures", first.AfterUnload.Textures, last.AfterUnload.Textures);
            Grow("materials", first.AfterUnload.Materials, last.AfterUnload.Materials);
            Grow("meshes", first.AfterUnload.Meshes, last.AfterUnload.Meshes);
            Grow("asset bundles", first.Bundles, last.Bundles);
            Grow("loaded asset handles", first.Assets, last.Assets);
            Grow("event subscribers", first.Subscribers, last.Subscribers);
            Grow("objects before UnloadUnusedAssets", first.BeforeUnload.Objects, last.BeforeUnload.Objects);
            double heapPerRound = (last.AfterUnload.GcUsed - first.AfterUnload.GcUsed) / 1048576.0 / Math.Max(1, rounds);
            double unityPerRound = (last.AfterUnload.Total - first.AfterUnload.Total) / 1048576.0 / Math.Max(1, rounds);
            Line($"Leak trend | heap {heapPerRound:+0.00;-0.00} MB per round, unity {unityPerRound:+0.00;-0.00} MB per round, idle main {first.Idle.MainAvg:F2} -> {last.Idle.MainAvg:F2} ms");
            if (heapPerRound > Budget.HeapGrowthMbPerRound) Flag($"Leak trend: managed heap grows {heapPerRound:F2} MB per round > {Budget.HeapGrowthMbPerRound} MB");
            var added = last.Snapshot.Except(first.Snapshot).Take(10).ToList();
            var removed = first.Snapshot.Except(last.Snapshot).Take(10).ToList();
            if (added.Count > 0 || removed.Count > 0)
                Line($"Leak trend | handles added: {string.Join("; ", added)} | removed: {string.Join("; ", removed)}");
        }

        /// <summary>自检的三项都要在标出的里面，正面对照也要成立；返回是否四项全过（失败会折进巡检的 ok 和退出码）。</summary>
        bool ReportSelfCheck()
        {
            bool budget = _flags.Exists(f => f.StartsWith(PerfTourPlan.MainIdle + ":", StringComparison.Ordinal) && f.Contains("full-speed main thread"));
            bool leak = _flags.Exists(f => f.StartsWith("Leak trend: game objects", StringComparison.Ordinal));
            bool alloc = _flags.Exists(f => f.Contains(PerfTourPlan.MainIdle) && (f.Contains("periodic allocations") || f.Contains("allocates every frame")));
            bool control = _headroomControl == true;
            bool pass = budget && leak && alloc && control;
            Line($"SELF-CHECK {(pass ? "PASS" : "FAIL")} | lowered budget flagged {budget}, leaked game object flagged {leak}, injected allocations flagged {alloc}, " +
                 $"headroom control {(_headroomControl.HasValue ? control.ToString() : "not run")}");
            return pass;
        }

        void Finish(bool ok)
        {
            var sb = new StringBuilder();
            sb.AppendLine(ok ? $"Perf tour done: {_flags.Count} over budget, {_skipped.Count} skipped" : "Perf tour did not finish (see the log)");
            if (_flags.Count > 0)
            {
                sb.AppendLine().AppendLine("Over budget (marked, not failures):");
                foreach (var f in _flags) sb.AppendLine("  " + f);
            }
            if (_skipped.Count > 0)
            {
                sb.AppendLine().AppendLine("Skipped:");
                foreach (var s in _skipped) sb.AppendLine("  " + s);
            }
            if (_transitions.Count > 0)
            {
                sb.AppendLine().AppendLine("Transitions (ms): cold / warm median:");
                foreach (var group in _transitions.GroupBy(t => t.Name))
                {
                    var cold = group.Where(t => t.Round == 0).Select(t => t.Seconds * 1000).ToList();
                    var warm = group.Where(t => t.Round > 0).Select(t => t.Seconds * 1000).OrderBy(v => v).ToList();
                    string coldText = cold.Count > 0 ? cold[0].ToString("F0") : "-";
                    string warmText = warm.Count > 0 ? warm[warm.Count / 2].ToString("F0") : "-";
                    sb.AppendLine($"  {group.Key}: {coldText} / {warmText}");
                }
            }
            if (_headrooms.Count > 0)
            {
                sb.AppendLine().AppendLine("Headroom (full-speed main thread, busy-wait steps passed):");
                foreach (var h in _headrooms)
                    sb.AppendLine($"  {h.Name}: {h.FullSpeedMainMs:F2} ms, {h.StepsPassed} steps{(h.Incomplete ? " (incomplete)" : "")}");
            }
            LastSummary = sb.ToString();
            // logcat 会截断太长的一行：汇总按行打
            Debug.Log($"{Tag} SUMMARY {(ok ? "DONE" : "INCOMPLETE")}: {_flags.Count} over budget, {_skipped.Count} skipped");
            foreach (var line in LastSummary.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"{Tag} SUMMARY | {line.TrimEnd()}");
            DevOverlay.ShowDialogAsync(ok ? "Perf tour: done" : "Perf tour: incomplete", LastSummary, OkButton, 0).Forget();
            if (SmokeTestRunner.HasArgument(QuitArgument)) Application.Quit(ok ? 0 : 1);
        }

        void Flag(string what)
        {
            _flags.Add(what);
            Debug.Log($"{Tag} OVER BUDGET | {what}");
        }

        static void Line(string text) => Debug.Log($"{Tag} | {text}");

        static string Mb(long bytes) => bytes > 0 ? $"{bytes / 1048576.0:F0} MB" : "n/a";

        static string Kb(long bytes) => bytes < 1024 ? $"{bytes} B" : $"{bytes / 1024.0:F1} KB";

        static string Percent(int part, int whole) => whole > 0 ? $"{100.0 * part / whole:F1}%" : "-";
    }

    /// <summary>性能巡检的预算（各项的口径见 docs/decisions/performance-and-memory.md）。由游戏的清单 PerfTourPlan 给出。</summary>
    public sealed class PerfTourBudget
    {
        /// <summary>FullSpeedMainMs：余量探测出的满频主线程（各段的主线程 95 分位只记录）。RenderP95Ms：渲染线程 95 分位（降频只会让它更严）。</summary>
        public double FullSpeedMainMs, RenderP95Ms, JankyRatio, PeriodicAllocBytesPerSecond, SceneSwitchSeconds, WindowOpenSeconds, LoginSeconds, HeapGrowthMbPerRound;
        public long SystemMemoryMb;

        public PerfTourBudget WithFullSpeedMain(double ms)
        {
            var copy = (PerfTourBudget)MemberwiseClone();
            copy.FullSpeedMainMs = ms;
            return copy;
        }

        public override string ToString() =>
            $"full-speed main thread <= {FullSpeedMainMs} ms, render p95 <= {RenderP95Ms} ms, janky <= {JankyRatio:P0}, no every-frame allocations, periodic <= {PeriodicAllocBytesPerSecond} B/s, " +
            $"system memory <= {SystemMemoryMb} MB, scene switch <= {SceneSwitchSeconds} s, window <= {WindowOpenSeconds} s, login <= {LoginSeconds} s, heap growth <= {HeapGrowthMbPerRound} MB per round";
    }
}
