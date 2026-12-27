using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Input;
using JunoFramework.Generated;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量三个热路径方法在真实帧里每次调用分配多少托管内存（给其它方法的逐方法基线用）。
    /// 三个方法：GameInput.EnsureFrame（private static，[AllocCritical]）、GameAudio.Tick（internal static，[AllocCritical]）、
    /// AssetHandle&lt;T&gt;.Dispose（public，[AllocCritical]）。
    /// 做法（逐方法协议见 plan）：
    /// - 建一个空场景设为活动场景，临时停掉其他场景的根物体（记录并还原），测量窗口里没有别的 Move/Look 消费者；
    /// - 禁用 GameInputRunner / GameAudioRunner（记录并还原），用缓存反射委托每帧调一次被测方法；
    /// - EnsureFrame：反射把私有 _frame 复位到非当前帧，复位后、调用前检查 _frame != Time.frameCount，若已相等说明还有其他消费者，报 NOT ISOLATED、不写 0 B；
    ///   预热 300 帧；基线帧只做同样的反射读、不调方法，空帧中位数扣除；测量的帧里先读、再调一次；
    /// - GameAudio.Tick：预热后每帧调一次；记录/还原音频状态（_gamePaused、pending music、音量、存档标记、音乐轨淡入淡出），
    ///   测量期间暂停 pending music 和音量存盘，测完还原；runner 没找到时退化为“同一帧额外一次 Tick 的边际成本”并标注；
    /// - AssetHandle.Dispose：句柄在测量帧外预构造（反射 internal ctor）；空释放委托 = 方法体范围；已知 100 KB 分配桩 = 释放回调被计入的正面对照；
    ///   真实 Addressables 句柄 = 释放路径（含引用计数释放的同步调用；Addressables 的异步卸载不在这一帧里；加载不到写 NOT AVAILABLE + 原因）；
    /// - 每个缝有 100 KB 注入正面对照；每次结果 < 64 B 写“低于检测下限（<64 B），未检出”，不写 0 B。
    /// 计数器：主线程用 ProfilerRecorder "GC Allocated In Frame"（EventBusBenchmark 同款）。Editor 数只验工具，不进基线。
    /// 触发：开发者面板 "MethodAlloc Benchmark"、命令行参数 -runMethodAllocBenchmark（安卓：am start ... -e unity "-runMethodAllocBenchmark"）、
    /// WebGL 网址参数 ?runMethodAllocBenchmark。-quitAfterMethodAllocBenchmark：命令行跑完退出（Windows 自动化用）。
    /// 结果打 [MethodAllocBenchmark] 日志（一条 SUMMARY，再每行一条 "[MethodAllocBenchmark] | ..."）。只在 Editor 和开发包里有。
    /// </summary>
    public sealed class MethodAllocBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "MethodAlloc Benchmark";
        public const string RunArgument = "-runMethodAllocBenchmark";
        public const string QuitArgument = "-quitAfterMethodAllocBenchmark";

        const int WarmupFrames = 300;
        const int BaselineFrames = 60;
        const int MeasureFrames = 60;
        const int DisposeFrames = 60;
        const int StubFrames = 10;
        const int ProbeArrays = 100;
        const int ProbeArrayBytes = 1000;
        const int StubBytes = 100 * 1024;
        const long DetectionFloorBytes = 64;
        // 真实 Addressables 句柄用 Common 分组的一个常驻资源；加载失败时只写 NOT AVAILABLE，不影响其他缝。
        const string RealHandleKey = AssetKeys.Audio_Sounds;
        static readonly string[] OkButton = { "OK" };
        static readonly Action NoRelease = () => { };
        static readonly Action StubRelease = () => GC.KeepAlive(new byte[StubBytes]);
        static bool _running;

        // 反射缝（测量工具例外，见 plan 的测量工具例外）：只建一次，测量循环里不创建委托。
        static readonly FieldInfo FrameField = typeof(GameInput).GetField("_frame", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly Action EnsureFrameCall = CreateStaticAction(typeof(GameInput), "EnsureFrame");
        static readonly Action TickCall = CreateStaticAction(typeof(GameAudio), "Tick");

        static readonly FieldInfo GamePausedField = Field(typeof(GameAudio), "_gamePaused");
        static readonly FieldInfo PendingMusicField = Field(typeof(GameAudio), "_pendingMusic");
        static readonly FieldInfo PendingFadeField = Field(typeof(GameAudio), "_pendingFade");
        static readonly FieldInfo MusicVolumeField = Field(typeof(GameAudio), "_musicVolume");
        static readonly FieldInfo SoundVolumeField = Field(typeof(GameAudio), "_soundVolume");
        static readonly FieldInfo SaveDirtyField = Field(typeof(GameAudio), "_saveDirty");
        static readonly FieldInfo SaveAtField = Field(typeof(GameAudio), "_saveAt");
        static readonly FieldInfo TrackAField = Field(typeof(GameAudio), "_trackA");
        static readonly FieldInfo TrackBField = Field(typeof(GameAudio), "_trackB");
        static readonly FieldInfo CurrentTrackField = Field(typeof(GameAudio), "_current");
        static readonly FieldInfo SfxVoicesField = Field(typeof(GameAudio), "SfxVoices");

        ProfilerRecorder _alloc;
        object[] _probeKeep;

        readonly List<(GameObject Object, bool Active)> _deactivated = new List<(GameObject Object, bool Active)>();
        Scene _previousActiveScene;
        Scene _emptyScene;
        bool _sceneIsolationEntered;

        MonoBehaviour _inputRunner;
        bool _inputRunnerWasEnabled;
        bool _inputRunnerFound;
        MonoBehaviour _audioRunner;
        bool _audioRunnerWasEnabled;
        bool _audioRunnerFound;
        bool _audioIsolated;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel,
                "Per-frame allocations of GameInput.EnsureFrame, GameAudio.Tick and AssetHandle.Dispose (empty scene, runners off).", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("MethodAllocBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<MethodAllocBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            _alloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame", 600);
            bool ok = false;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && !string.IsNullOrEmpty(Services.Scenes.CurrentSceneKey),
                    cancellationToken: destroyCancellationToken);

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {(IsIl2Cpp ? "IL2CPP" : "Mono")}; " +
                                   $"counter {(_alloc.Valid ? "GC Allocated In Frame" : "NOT AVAILABLE")}; detection floor {DetectionFloorBytes} B");
                summary.AppendLine($"Scope: one method call per frame in an empty active scene; runners disabled; per-frame bytes minus the empty-frame median. Editor numbers check the tool only.");
                bool panelRegistered = DevActionRegistry.Find(ActionLabel) != null;
                summary.AppendLine($"panel entry: DevActionRegistry.Find(\"{ActionLabel}\") {(panelRegistered ? "registered" : "NOT FOUND")}");
                if (!_alloc.Valid)
                {
                    summary.AppendLine("FAILED: the GC allocation counter is not available on this platform.");
                }
                else
                {
                    bool counterOk = await CounterCheckAsync(summary);
                    await EnterEmptySceneAsync(summary);
                    DisableRunners(summary);

                    FrameStats baseline = await SampleBaselineAsync(BaselineFrames);
                    summary.AppendLine($"empty frame baseline: min/median/max {baseline.Min}/{baseline.Median:F0}/{baseline.Max} B ({BaselineFrames} frames)");

                    MeasurementResult ensure = await MeasureEnsureFrameAsync();
                    summary.AppendLine(ensure.Line);
                    MeasurementResult tick = await MeasureTickAsync();
                    summary.AppendLine(tick.Line);
                    FrameStats disposeBaseline = await SampleBaselineAsync(BaselineFrames);
                    MeasurementResult disposeEmpty = await MeasureDisposeEmptyAsync(disposeBaseline);
                    summary.AppendLine(disposeEmpty.Line);
                    MeasurementResult disposeStub = await MeasureDisposeStubAsync(disposeBaseline);
                    summary.AppendLine(disposeStub.Line);
                    MeasurementResult disposeReal = await MeasureDisposeRealAsync();
                    summary.AppendLine(disposeReal.Line);

                    summary.AppendLine("Per-frame bytes only; the methods are not called every frame by gameplay in every scene. Convert to B/s with the actual call rate.");
                    summary.AppendLine("Detection: values below 64 B are reported as below the detection floor (not detected), never as a 0 B measurement.");
                    // 工具退出码：计数器、EnsureFrame 隔离、EnsureFrame/Tick/Dispose 桩的 100 KB 探针都要过；
                    // 真实 Addressables 句柄是可选项（加载不到写 NOT AVAILABLE，不算工具失败）。
                    ok = panelRegistered && counterOk &&
                         ensure.Available && ensure.ProbeOk && !ensure.NotIsolated &&
                         tick.Available && tick.ProbeOk &&
                         disposeEmpty.Available && disposeStub.Available && disposeStub.ProbeOk;
                    summary.AppendLine($"assertions: panel entry {panelRegistered}; counter check {counterOk}; " +
                                       $"EnsureFrame {(ensure.Available ? (ensure.NotIsolated ? "NOT ISOLATED" : "available") : "NOT AVAILABLE")}/probe {Pass(ensure.ProbeOk)}; " +
                                       $"Tick {(tick.Available ? "available" : "NOT AVAILABLE")}/probe {Pass(tick.ProbeOk)}; " +
                                       $"Dispose empty {(disposeEmpty.Available ? "available" : "NOT AVAILABLE")}; " +
                                       $"Dispose stub {(disposeStub.Available ? "available" : "NOT AVAILABLE")}/probe {Pass(disposeStub.ProbeOk)}; " +
                                       $"real handle {(disposeReal.Available ? "available" : "NOT AVAILABLE (optional)")}; tool ok {ok}");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[MethodAllocBenchmark] failed: {e}");
            }
            finally
            {
                _running = false;
                try
                {
                    RestoreRunners();
                    await RestoreScenesAsync();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[MethodAllocBenchmark] restore failed: {e}");
                }
                _probeKeep = null;
                if (_alloc.Valid) _alloc.Dispose();
            }

            string text = summary.ToString().TrimEnd();
            Debug.Log("[MethodAllocBenchmark] SUMMARY\n" + text);
            foreach (string line in text.Split('\n')) Debug.Log("[MethodAllocBenchmark] | " + line.TrimEnd());

            bool automated = SmokeTestRunner.HasArgument(RunArgument) || SmokeTestRunner.HasArgument(QuitArgument);
            if (!automated) await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            if (SmokeTestRunner.HasArgument(QuitArgument)) Application.Quit(ok ? 0 : 1);
            if (this != null) Destroy(gameObject);
        }

        // ---- 正面对照 / 基线 ----

        async UniTask<bool> CounterCheckAsync(StringBuilder summary)
        {
            FrameStats baseline = await SampleBaselineAsync(5); // 让计数器先跑几帧，同时取空帧中位数
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            _probeKeep = AllocateProbe();
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            double probe = LastFrame() - baseline.Median;
            _probeKeep = null;
            double expected = ProbeArrays * (double)ProbeArrayBytes;
            bool ok = probe >= expected * 0.8 && probe <= expected * 1.3;
            summary.AppendLine($"counter check: {expected / 1024:F0} KB payload on the main thread reads {probe / 1024:F1} KB " +
                               (ok ? "(counter works)" : "(COUNTER CHECK FAILED)"));
            return ok;
        }

        /// <summary>
        /// 空帧基线，和测量帧同样的形状：每次采样两个 Yield（中间没有工作），再读前一个帧的分配。
        /// Dispose / CounterCheck 的测量帧是 Yield → 工作 → Yield → 读；EnsureFrame / Tick 的基线在各自的方法里也是两个 Yield。
        /// </summary>
        async UniTask<FrameStats> SampleBaselineAsync(int frames)
        {
            var values = new List<long>(frames);
            for (int i = 0; i < frames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                values.Add(LastFrame());
            }
            return Stats(values);
        }

        readonly struct FrameStats
        {
            public FrameStats(long min, long max, long median) { Min = min; Max = max; Median = median; }
            public long Min { get; }
            public long Max { get; }
            public long Median { get; }
        }

        readonly struct MeasurementResult
        {
            public MeasurementResult(string line, bool available, bool probeOk = true, bool notIsolated = false)
            {
                Line = line;
                Available = available;
                ProbeOk = probeOk;
                NotIsolated = notIsolated;
            }

            public string Line { get; }
            public bool Available { get; }
            public bool ProbeOk { get; }
            public bool NotIsolated { get; }
        }

        static string Pass(bool ok) => ok ? "pass" : "FAIL";

        static FrameStats Stats(List<long> values)
        {
            var sorted = values.OrderBy(x => x).ToList();
            return new FrameStats(sorted[0], sorted[sorted.Count - 1], sorted[sorted.Count / 2]);
        }

        static object[] AllocateProbe()
        {
            var keep = new object[ProbeArrays];
            for (int i = 0; i < ProbeArrays; i++) keep[i] = new byte[ProbeArrayBytes];
            return keep;
        }

        long LastFrame() => _alloc.Valid ? _alloc.LastValue : 0;

        // ---- GameInput.EnsureFrame ----

        async UniTask<MeasurementResult> MeasureEnsureFrameAsync()
        {
            if (FrameField == null || EnsureFrameCall == null)
                return new MeasurementResult("GameInput.EnsureFrame: NOT AVAILABLE (private field _frame or method EnsureFrame not found by reflection).", false, false);

            // 复位到非当前帧（测量窗口外），然后靠“上一帧自己调过一次”保持 _frame 是上一帧。
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            FrameField.SetValue(null, int.MinValue);
            if (!FrameIsFree())
                return new MeasurementResult("GameInput.EnsureFrame: NOT ISOLATED (reset of _frame did not take effect).", true, false, true);

            for (int i = 0; i < WarmupFrames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                if (!FrameIsFree()) return new MeasurementResult(NotIsolated("warm-up"), true, false, true);
                EnsureFrameCall();
            }

            var baselineFrames = new List<long>(BaselineFrames);
            for (int i = 0; i < BaselineFrames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                ReadFrame(); // 基线帧不调方法，但做同样的反射读，和测量帧对齐
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                baselineFrames.Add(LastFrame());
            }
            FrameStats empty = Stats(baselineFrames);

            var frames = new List<long>(MeasureFrames);
            for (int i = 0; i < MeasureFrames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                if (!FrameIsFree()) return new MeasurementResult(NotIsolated("measurement"), true, false, true);
                EnsureFrameCall();
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame());
            }

            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            bool probeIsolated = FrameIsFree();
            if (probeIsolated) EnsureFrameCall();
            _probeKeep = AllocateProbe();
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            double probe = LastFrame() - empty.Median;
            _probeKeep = null;
            bool probeOk = probe >= 80 * 1024 && probe <= 130 * 1024;

            string line = Line("GameInput.EnsureFrame", frames, empty, "per frame, one call");
            return new MeasurementResult(line + $"; 100 KB probe with EnsureFrame reads {probe / 1024:F1} KB " + (probeOk ? "(counter works)" : "(PROBE FAILED)") +
                                         (probeIsolated ? "" : "; probe frame was not isolated"), true, probeOk && probeIsolated);
        }

        bool FrameIsFree() => FrameField != null && (int)FrameField.GetValue(null) != Time.frameCount;

        int ReadFrame() => FrameField != null ? (int)FrameField.GetValue(null) : 0;

        string NotIsolated(string where)
        {
            return $"GameInput.EnsureFrame: NOT ISOLATED — _frame == Time.frameCount before the {where} call, so another Move/Look consumer ran earlier in this frame " +
                   "(GameInputRunner was disabled and _frame was reset; the empty active scene still has a consumer). No value measured; trigger: run with no gameplay/camera reading GameInput.Move/Look.";
        }

        // ---- GameAudio.Tick ----

        async UniTask<MeasurementResult> MeasureTickAsync()
        {
            if (TickCall == null) return new MeasurementResult("GameAudio.Tick: NOT AVAILABLE (method Tick not found by reflection).", false, false);

            // 会破坏音乐/音效状态的转换（切歌、淡出到停、暂停切换）不测：一次 Tick 都不调，状态原样保留。
            string blocker = AudioMeasurementBlocker();
            if (blocker != null)
                return new MeasurementResult($"GameAudio.Tick: NOT AVAILABLE — {blocker}; no Tick was called, so audio state is untouched.", false, false);

            var audio = AudioSnapshot.Capture();
            try
            {
                // 测量期间不启动 pending music、不存音量；结束原样还原。
                SetField(PendingMusicField, null);
                SetField(SaveDirtyField, false);

                for (int i = 0; i < WarmupFrames; i++)
                {
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    TickCall();
                }

                var baselineFrames = new List<long>(BaselineFrames);
                for (int i = 0; i < BaselineFrames; i++)
                {
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    baselineFrames.Add(LastFrame());
                }
                FrameStats empty = Stats(baselineFrames);

                var frames = new List<long>(MeasureFrames);
                for (int i = 0; i < MeasureFrames; i++)
                {
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    TickCall();
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    frames.Add(LastFrame());
                }

                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                TickCall();
                _probeKeep = AllocateProbe();
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                double probe = LastFrame() - empty.Median;
                _probeKeep = null;
                bool probeOk = probe >= 80 * 1024 && probe <= 130 * 1024;

                string scope = _audioIsolated ? "per frame, one real Tick (GameAudioRunner disabled)" : "marginal cost of an extra Tick in the same frame (GameAudioRunner still active)";
                bool diverged = AudioDiverged();
                return new MeasurementResult(Line("GameAudio.Tick", frames, empty, scope) + $"; 100 KB probe with Tick reads {probe / 1024:F1} KB " +
                                             (probeOk ? "(counter works)" : "(PROBE FAILED)") +
                                             (diverged ? "; audio state changed during measurement; full snapshot restored" : ""), true, probeOk);
            }
            finally
            {
                audio.Restore();
            }
        }

        /// <summary>
        /// 音频测量前的保护：会改变音乐/音效状态且不容易还原的转换不测。
        /// 切歌（pending music）、淡出到停（Stopping）、暂停状态不一致（Tick 会 Pause/UnPause SfxVoices）都返回原因。
        /// </summary>
        static string AudioMeasurementBlocker()
        {
            if (SfxVoicesField == null) return "SfxVoices field not found by reflection";
            if (PendingMusicField != null && GetField(PendingMusicField) != null) return "pending music is waiting (Tick could start it)";
            if (TrackStopping(TrackAField) || TrackStopping(TrackBField)) return "a music track is stopping (Tick could clear its Entry/Table/clip)";
            if (GamePausedField != null && (bool)GetField(GamePausedField) != (GameTime.Scale == 0f))
                return "GameTime pause state differs from GameAudio._gamePaused (Tick would pause/resume Sfx voices)";
            return null;
        }

        static bool TrackStopping(FieldInfo trackField)
        {
            var track = GetField(trackField);
            return track != null && (bool)GetInstanceField(track, "Stopping");
        }

        static bool AudioDiverged()
        {
            if (TrackStopping(TrackAField) || TrackStopping(TrackBField)) return true;
            return GamePausedField != null && (bool)GetField(GamePausedField) != (GameTime.Scale == 0f);
        }

        /// <summary>
        /// 完整音频状态快照：标量 + _current + 两条音乐轨（Table/Entry/Stopping/Fade/Source clip/isPlaying/time/volume/loop/pitch）
        /// + SfxVoices（PausedByGame/Source 状态）。Tick 后的 finally 还原所有捕获项；不能还原的转换在 AudioMeasurementBlocker 里先跳过。
        /// </summary>
        sealed class AudioSnapshot
        {
            object _gamePaused, _pendingMusic, _pendingFade, _musicVolume, _soundVolume, _saveDirty, _saveAt;
            object _current;
            TrackSnapshot _trackA, _trackB;
            List<VoiceSnapshot> _voices;

            public static AudioSnapshot Capture()
            {
                return new AudioSnapshot
                {
                    _gamePaused = GetField(GamePausedField),
                    _pendingMusic = GetField(PendingMusicField),
                    _pendingFade = GetField(PendingFadeField),
                    _musicVolume = GetField(MusicVolumeField),
                    _soundVolume = GetField(SoundVolumeField),
                    _saveDirty = GetField(SaveDirtyField),
                    _saveAt = GetField(SaveAtField),
                    _current = GetField(CurrentTrackField),
                    _trackA = TrackSnapshot.Capture(GetField(TrackAField)),
                    _trackB = TrackSnapshot.Capture(GetField(TrackBField)),
                    _voices = VoiceSnapshot.CaptureAll(),
                };
            }

            public void Restore()
            {
                SetField(GamePausedField, _gamePaused);
                SetField(PendingMusicField, _pendingMusic);
                SetField(PendingFadeField, _pendingFade);
                SetField(MusicVolumeField, _musicVolume);
                SetField(SoundVolumeField, _soundVolume);
                SetField(SaveDirtyField, _saveDirty);
                SetField(SaveAtField, _saveAt);
                _trackA?.Restore();
                _trackB?.Restore();
                SetField(CurrentTrackField, _current);
                foreach (var voice in _voices) voice.Restore();
            }
        }

        sealed class AudioSourceState
        {
            AudioSource _source;
            AudioClip _clip;
            bool _isPlaying, _loop;
            float _time, _volume, _pitch;

            public void Capture(AudioSource source)
            {
                _source = source;
                if (source == null) return;
                _clip = source.clip;
                _isPlaying = source.isPlaying;
                _loop = source.loop;
                _time = source.time;
                _volume = source.volume;
                _pitch = source.pitch;
            }

            /// <summary>恢复 clip/loop/volume/pitch/time，再按快照恢复播放/暂停/停止。失败只警告，不打断已测数据。</summary>
            public void Restore(bool paused, bool currentlyPaused)
            {
                if (_source == null) return;
                try
                {
                    if (_source.clip != _clip)
                    {
                        _source.Stop();
                        _source.clip = _clip;
                    }
                    _source.loop = _loop;
                    _source.volume = _volume;
                    _source.pitch = _pitch;
                    if (_clip != null) _source.time = Mathf.Clamp(_time, 0f, Mathf.Max(0f, _clip.length - 0.0001f));
                    if (paused) _source.Pause();
                    else if (_isPlaying)
                    {
                        if (currentlyPaused) _source.UnPause();
                        else if (!_source.isPlaying) _source.Play();
                    }
                    else if (_source.isPlaying) _source.Stop();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[MethodAllocBenchmark] restoring an AudioSource failed: {e.Message}");
                }
            }
        }

        sealed class TrackSnapshot
        {
            object _track;
            object _table, _entry;
            bool _stopping;
            float _fade, _fadeSpeed;
            readonly AudioSourceState _source = new AudioSourceState();

            public static TrackSnapshot Capture(object track)
            {
                if (track == null) return null;
                var snapshot = new TrackSnapshot
                {
                    _track = track,
                    _table = GetInstanceField(track, "Table"),
                    _entry = GetInstanceField(track, "Entry"),
                    _stopping = (bool)GetInstanceField(track, "Stopping"),
                    _fade = (float)GetInstanceField(track, "Fade"),
                    _fadeSpeed = (float)GetInstanceField(track, "FadeSpeed"),
                };
                snapshot._source.Capture(GetInstanceField(track, "Source") as AudioSource);
                return snapshot;
            }

            public void Restore()
            {
                if (_track == null) return;
                SetInstanceField(_track, "Table", _table);
                SetInstanceField(_track, "Entry", _entry);
                SetInstanceField(_track, "Stopping", _stopping);
                SetInstanceField(_track, "Fade", _fade);
                SetInstanceField(_track, "FadeSpeed", _fadeSpeed);
                _source.Restore(false, false);
            }
        }

        sealed class VoiceSnapshot
        {
            object _voice;
            bool _pausedByGame;
            readonly AudioSourceState _source = new AudioSourceState();

            public static List<VoiceSnapshot> CaptureAll()
            {
                var list = new List<VoiceSnapshot>();
                if (!(GetField(SfxVoicesField) is IEnumerable voices)) return list;
                foreach (var voice in voices)
                {
                    if (voice == null) continue;
                    var snapshot = new VoiceSnapshot
                    {
                        _voice = voice,
                        _pausedByGame = (bool)GetInstanceField(voice, "PausedByGame"),
                    };
                    snapshot._source.Capture(GetInstanceField(voice, "Source") as AudioSource);
                    list.Add(snapshot);
                }
                return list;
            }

            public void Restore()
            {
                if (_voice == null) return;
                bool currentlyPaused = (bool)GetInstanceField(_voice, "PausedByGame");
                SetInstanceField(_voice, "PausedByGame", _pausedByGame);
                _source.Restore(_pausedByGame, currentlyPaused);
            }
        }

        // ---- AssetHandle.Dispose ----

        async UniTask<MeasurementResult> MeasureDisposeEmptyAsync(FrameStats baseline)
        {
            var ctor = HandleConstructor();
            if (ctor == null) return new MeasurementResult("AssetHandle.Dispose (empty release): NOT AVAILABLE (internal AssetHandle<T> constructor not found by reflection).", false, false);
            var handles = CreateHandles(ctor, NoRelease, DisposeFrames);
            var frames = new List<long>(DisposeFrames);
            for (int i = 0; i < handles.Length; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                handles[i].Dispose();
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame());
            }
            return new MeasurementResult(Line("AssetHandle.Dispose (empty release delegate; method body scope)", frames, baseline, "per handle disposed, one per frame"), true);
        }

        async UniTask<MeasurementResult> MeasureDisposeStubAsync(FrameStats baseline)
        {
            var ctor = HandleConstructor();
            if (ctor == null) return new MeasurementResult("AssetHandle.Dispose (known allocation stub): NOT AVAILABLE (internal AssetHandle<T> constructor not found by reflection).", false, false);
            var handles = CreateHandles(ctor, StubRelease, StubFrames);
            var frames = new List<long>(StubFrames);
            for (int i = 0; i < handles.Length; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                handles[i].Dispose();
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame());
            }
            double median = Stats(frames).Median - baseline.Median;
            double expected = StubBytes;
            bool ok = median >= expected * 0.8 && median <= expected * 1.3;
            return new MeasurementResult($"AssetHandle.Dispose (known {expected / 1024:F0} KB allocation stub; release callback included): median {median / 1024:F1} KB per handle over {StubFrames} frames " +
                                         (ok ? "(counter works)" : "(STUB PROBE FAILED)"), true, ok);
        }

        async UniTask<MeasurementResult> MeasureDisposeRealAsync()
        {
            (AssetHandle<UnityEngine.Object>[] Loaded, AssetHandle<UnityEngine.Object> Hold) loaded;
            try
            {
                loaded = await LoadRealHandlesAsync(DisposeFrames);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                return new MeasurementResult($"AssetHandle.Dispose (real Addressables handle; release path included): NOT AVAILABLE — loading '{RealHandleKey}' failed on this platform: {e.Message}", false);
            }

            try
            {
                var emptyBaseline = await SampleBaselineAsync(BaselineFrames);
                var frames = new List<long>(DisposeFrames);
                foreach (var handle in loaded.Loaded)
                {
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    handle.Dispose();
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    frames.Add(LastFrame());
                }
                return new MeasurementResult(Line("AssetHandle.Dispose (real Addressables handle; release path included)", frames, emptyBaseline, "per handle disposed, one per frame"), true);
            }
            finally
            {
                // 留一个句柄保着包不中途卸载；它和剩下的句柄都在测量帧外释放。
                foreach (var handle in loaded.Loaded)
                    if (handle != null && !handle.IsReleased) handle.Dispose();
                if (loaded.Hold != null && !loaded.Hold.IsReleased) loaded.Hold.Dispose();
            }
        }

        async UniTask<(AssetHandle<UnityEngine.Object>[] Loaded, AssetHandle<UnityEngine.Object> Hold)> LoadRealHandlesAsync(int count)
        {
            var handles = new List<AssetHandle<UnityEngine.Object>>(count + 1);
            try
            {
                for (int i = 0; i <= count; i++)
                    handles.Add(await Services.Assets.LoadAsync(RealHandleKey, typeof(UnityEngine.Object), destroyCancellationToken));
            }
            catch
            {
                foreach (var handle in handles) if (handle != null && !handle.IsReleased) handle.Dispose();
                throw;
            }
            var hold = handles[handles.Count - 1];
            handles.RemoveAt(handles.Count - 1);
            return (handles.ToArray(), hold);
        }

        static ConstructorInfo HandleConstructor() =>
            typeof(AssetHandle<Texture2D>).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(Texture2D), typeof(Action) }, null);

        static AssetHandle<Texture2D>[] CreateHandles(ConstructorInfo ctor, Action release, int count)
        {
            var handles = new AssetHandle<Texture2D>[count];
            var args = new object[] { null, release };
            // 具体类型调用，量方法体本身；不把 IDisposable 接口分发的开销算进来（AssetScope 生产路径走接口，见证据注）。
            for (int i = 0; i < count; i++) handles[i] = (AssetHandle<Texture2D>)ctor.Invoke(args);
            return handles;
        }

        // ---- 隔离 / 还原 ----

        async UniTask EnterEmptySceneAsync(StringBuilder summary)
        {
            // 上次异常退出可能留下同名空场景；先清掉，CreateScene 不接受重名。
            for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
            {
                var old = SceneManager.GetSceneAt(i);
                if (old.name != "MethodAllocBenchmarkEmpty" || !old.isLoaded) continue;
                var unload = SceneManager.UnloadSceneAsync(old);
                if (unload != null) await UniTask.WaitUntil(() => unload.isDone, cancellationToken: CancellationToken.None);
            }

            _previousActiveScene = SceneManager.GetActiveScene();
            _emptyScene = SceneManager.CreateScene("MethodAllocBenchmarkEmpty");
            _sceneIsolationEntered = true;
            SceneManager.SetActiveScene(_emptyScene);
            int roots = 0;
            int scenes = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || scene == _emptyScene || scene.name == "DontDestroyOnLoad") continue;
                scenes++;
                foreach (var root in scene.GetRootGameObjects())
                {
                    if (!root.activeSelf) continue;
                    _deactivated.Add((root, true));
                    root.SetActive(false);
                    roots++;
                }
            }
            summary.AppendLine($"isolation: empty scene '{_emptyScene.name}' active; deactivated {roots} root object(s) in {scenes} other scene(s); runners handled next.");
        }

        void DisableRunners(StringBuilder summary)
        {
            _inputRunner = FindRunner("[GameInput]", "GameInputRunner");
            _inputRunnerFound = _inputRunner != null;
            if (_inputRunner != null)
            {
                _inputRunnerWasEnabled = _inputRunner.enabled;
                _inputRunner.enabled = false;
            }

            _audioRunner = FindRunner("[GameAudio]", "GameAudioRunner");
            _audioRunnerFound = _audioRunner != null;
            if (_audioRunner != null)
            {
                _audioRunnerWasEnabled = _audioRunner.enabled;
                _audioRunner.enabled = false;
            }
            _audioIsolated = _audioRunnerFound; // 找到就表示 Tick 没有被 runner 调用；没找到只能量同一帧额外一次
            string input = _inputRunnerFound ? (_inputRunnerWasEnabled ? "disabled" : "already disabled") : "NOT FOUND";
            string audio = _audioRunnerFound ? (_audioRunnerWasEnabled ? "disabled" : "already disabled") : "NOT FOUND";
            summary.AppendLine($"runners: GameInputRunner {input}; GameAudioRunner {audio}" +
                               (_audioIsolated ? " (Tick is the real per-frame call)" : " (Tick is an extra call in the same frame)"));
        }

        void RestoreRunners()
        {
            if (_inputRunner != null && _inputRunnerWasEnabled) _inputRunner.enabled = true;
            if (_audioRunner != null && _audioRunnerWasEnabled) _audioRunner.enabled = true;
        }

        static MonoBehaviour FindRunner(string objectName, string typeName)
        {
            var go = GameObject.Find(objectName);
            if (go == null) return null;
            foreach (var behaviour in go.GetComponents<MonoBehaviour>())
                if (behaviour != null && behaviour.GetType().Name == typeName) return behaviour;
            return null;
        }

        async UniTask RestoreScenesAsync()
        {
            if (!_sceneIsolationEntered) return;
            _sceneIsolationEntered = false;
            if (_previousActiveScene.IsValid() && _previousActiveScene.isLoaded) SceneManager.SetActiveScene(_previousActiveScene);
            foreach (var item in _deactivated)
                if (item.Object != null && item.Active) item.Object.SetActive(true);
            _deactivated.Clear();
            if (_emptyScene.IsValid() && _emptyScene.isLoaded)
            {
                var op = SceneManager.UnloadSceneAsync(_emptyScene);
                if (op != null)
                {
                    try { await UniTask.WaitUntil(() => op.isDone, cancellationToken: destroyCancellationToken); }
                    catch (OperationCanceledException) { }
                }
            }
        }

        // ---- 工具 ----

        static string Line(string name, List<long> frames, FrameStats baseline, string scope)
        {
            FrameStats stats = Stats(frames);
            double delta = stats.Median - baseline.Median;
            string noise = $"frames min/median/max {stats.Min}/{stats.Median:F0}/{stats.Max} B; empty frames min/median/max {baseline.Min}/{baseline.Median:F0}/{baseline.Max} B";
            if (delta < DetectionFloorBytes)
            {
                string why = delta <= 0 ? $"within noise (delta {delta:F0} B)" : $"delta {delta:F0} B";
                return $"{name}: below detection floor (<{DetectionFloorBytes} B) — {why}, not detected; not written as 0 B ({frames.Count} frames; {noise}; {scope})";
            }
            return $"{name}: {delta:F0} B ({scope}; {noise}; {frames.Count} frames)";
        }

        static Action CreateStaticAction(Type type, string name)
        {
            var method = type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            return method == null ? null : (Action)Delegate.CreateDelegate(typeof(Action), method);
        }

        static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic);

        static object GetField(FieldInfo field) => field?.GetValue(null);

        static void SetField(FieldInfo field, object value) => field?.SetValue(null, value);

        static object GetInstanceField(object target, string name) =>
            target == null ? null : target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(target);

        static void SetInstanceField(object target, string name, object value)
        {
            if (target == null) return;
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(target, value);
        }

        static bool IsIl2Cpp =>
#if ENABLE_IL2CPP
            true;
#else
            false;
#endif
    }
}
