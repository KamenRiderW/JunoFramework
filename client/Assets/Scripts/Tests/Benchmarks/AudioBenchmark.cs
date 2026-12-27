using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.HotUpdate;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量各种候选压缩设置下声音的资源包大小、加载用时、内存、开始播放的延迟和同时放时的 CPU。
    /// "音频压缩规范"。按测量资源的清单（AudioBenchManifest）逐个候选量——
    /// 包大小（catalog 里记的）、加载用时（加载到 loadState 是 Loaded；先下载好，不算网络）、加载后音频内存涨了多少（Profiler 的
    /// "Audio Used Memory"、"AudioClip Memory"，和 Profiler.GetRuntimeMemorySizeLong）、开始播放的延迟（Play 到 timeSamples 动起来）、
    /// 同时放几个（清单里的 voices：音效 16、语音 4、环境声和音乐 2）时整个进程多用的 CPU（进程的 CPU 时间：放之前空闲 IdleSeconds、放的时候 PlaySeconds，
    /// 相减，按一个核的百分比算；Unity 的 "Audio.Thread" 这类计时不含 FMOD 混音线程里的解码，量不到）；有 /proc 的平台（安卓）另外直接读
    /// FMOD 的线程（"Audio Mixer Thread" 混音和解码、"Audio Stream Thread" 流式读取）的 CPU 时间，比整个进程准得多（精度 10 ms 一跳）。
    /// 加载用时按帧算（一帧的精度）。
    /// 放的音量很小（Volume）。WebGL 不走 FMOD，音频计数读不到、进程 CPU 也拿不到（写 n/a），长声音加载后、放的时候各多停几秒，
    /// 打带时间的 mark 日志，让外面量浏览器渲染进程的内存时对得上。
    /// 触发：开发者面板 "Audio Benchmark"、命令行参数 -runAudioBenchmark（安卓：am start ... -e unity "-runAudioBenchmark"）、WebGL 网址参数 ?runAudioBenchmark。
    /// 结果打 [AudioBenchmark] 日志（每个候选一条 "[AudioBenchmark] | ..."），测完弹对话框。只在 Editor 和开发包里有。
    /// </summary>
    public sealed class AudioBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Audio Benchmark";
        public const string RunArgument = "-runAudioBenchmark";
        const string Tag = "[AudioBenchmark]";
        const float Volume = 0.05f;
        const float IdleSeconds = 1.5f;
        const float PlaySeconds = 3f;
#if UNITY_WEBGL && !UNITY_EDITOR
        const float HoldSeconds = 3f; // WebGL：长声音加载后、放的时候各停这么久，外面量浏览器进程的内存
#else
        const float HoldSeconds = 0f;
#endif
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Audio candidates: size, load, memory, CPU (generate content first).", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("AudioBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<AudioBenchmark>();
        }

        ProfilerRecorder _used, _clips;

        async void Start()
        {
            var lines = new List<string>();
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                await UniTask.WaitUntil(() => Services.IsReady && Services.Scenes.CurrentEntry != null && !Services.Scenes.IsLoading, cancellationToken: destroyCancellationToken);
                if (!await AudioBenchManifest.ExistsAsync())
                {
                    Debug.LogWarning($"{Tag} {AudioBenchManifest.MissingMessage}");
                    await DevOverlay.ShowPanelDialogAsync(ActionLabel, AudioBenchManifest.MissingMessage, OkButton);
                    return;
                }
                AudioBenchManifest manifest;
                using (var scope = Services.Assets.CreateScope("AudioBenchManifest"))
                    manifest = await AudioBenchManifest.LoadAsync(scope, destroyCancellationToken);

                _used = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Audio Used Memory");
                _clips = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "AudioClip Memory");
                await Frames(3);
                string header = $"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {SystemInfo.processorCount} cores, output {AudioSettings.outputSampleRate} Hz, " +
                                $"{AudioSettings.speakerMode}; memory counters {(Readable ? "readable" : "n/a")}, process CPU {(CpuTime() != null ? "readable" : "n/a")}, audio threads {(AudioThreadSeconds() != null ? "readable" : "n/a")}; " +
                                $"{manifest.entries.Count} candidates, volume {Volume}; cpu = CPU while playing minus idle, % of one core (audio = FMOD mixer + stream threads, proc = whole process)";
                Log(lines, header);

                int index = 0;
                foreach (var entry in manifest.entries)
                {
                    index++;
                    DevOverlay.SetStatus($"Audio benchmark {index}/{manifest.entries.Count}: {entry.sample}/{entry.candidate}");
                    Log(lines, await MeasureAsync(entry));
                }

                Debug.Log($"{Tag} SUMMARY\n" + string.Join("\n", lines));
                await DevOverlay.ShowDialogAsync(ActionLabel, $"{manifest.entries.Count} candidates measured; see the [AudioBenchmark] | lines in the log.\n\n{header}", OkButton, 0);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} failed: {e}");
            }
            finally
            {
                GameAudio.DevStopClips();
                _used.Dispose();
                _clips.Dispose();
                DevOverlay.SetStatus(null);
                _running = false;
                if (this != null) Destroy(gameObject);
            }
        }

        bool Readable => _used.Valid && _used.LastValue > 0;

        async UniTask<string> MeasureAsync(AudioBenchManifest.Entry entry)
        {
            var ct = destroyCancellationToken;
            bool isLong = entry.category == "Music" || entry.category == "Ambience" || entry.category == "Seam";
            float hold = isLong ? HoldSeconds : 0f;
            await Services.Assets.DownloadAsync(new[] { entry.key }, null, ct); // 先下载好（进包的什么也不做），加载用时不算网络
            long bundle = await AudioBenchManifest.BundleBytesAsync(entry.key);
            await Frames(3);
            long usedBefore = _used.LastValue, clipsBefore = _clips.LastValue;

            using (var scope = Services.Assets.CreateScope("AudioBench " + entry.key))
            {
                var watch = Stopwatch.StartNew();
                var clip = await scope.LoadAsync<AudioClip>(entry.key, ct);
                float deadline = Time.realtimeSinceStartup + 30f;
                while (clip.loadState == AudioDataLoadState.Loading && Time.realtimeSinceStartup < deadline) await UniTask.Yield(ct);
                double loadMs = watch.Elapsed.TotalMilliseconds;
                var state = clip.loadState;
                await Frames(3);
                long usedLoaded = _used.LastValue, clipsLoaded = _clips.LastValue;
                long runtime = Profiler.GetRuntimeMemorySizeLong(clip);
                Mark(entry, "loaded");
                if (hold > 0f) await Seconds(hold);
                var idle = await CpuPercentAsync(IdleSeconds);

                float t0 = Time.realtimeSinceStartup;
                var sources = new List<AudioSource>();
                for (int i = 0; i < Math.Max(1, entry.voices); i++) sources.Add(GameAudio.DevPlayClip(clip, true, Volume));
                double startMs = -1;
                deadline = Time.realtimeSinceStartup + 3f;
                while (Time.realtimeSinceStartup < deadline)
                {
                    if (sources[0].timeSamples > 0)
                    {
                        startMs = (Time.realtimeSinceStartup - t0) * 1000.0;
                        break;
                    }
                    await UniTask.Yield(ct);
                }
                Mark(entry, "playing");
                var playing = await CpuPercentAsync(PlaySeconds);
                if (hold > 0f) await Seconds(hold);
                long usedPlaying = _used.LastValue;
                GameAudio.DevStopClips();
                Mark(entry, "stopped");

                return $"{entry.sample}/{entry.candidate} | {entry.settings} | {entry.seconds:F2} s | bundle {Kb(bundle)} KB | " +
                       $"load {loadMs:F1} ms{(state == AudioDataLoadState.Loaded ? "" : $" ({state})")} | " +
                       $"mem +{Delta(usedBefore, usedLoaded)} KB (clips +{Delta(clipsBefore, clipsLoaded)}, runtime {Kb(runtime)}, playing +{Delta(usedLoaded, usedPlaying)}) | " +
                       $"start {(startMs < 0 ? "n/a" : startMs.ToString("F0"))} ms | " +
                       $"cpu x{Voices(sources, entry.voices)} audio {Percent(playing.Audio, idle.Audio)} proc {Percent(playing.Process, idle.Process)}";
            }
        }

        /// <summary>进程的 CPU 时间（拿不到时为 null，比如 WebGL）。</summary>
        static TimeSpan? CpuTime()
        {
            try
            {
                using (var process = Process.GetCurrentProcess()) return process.TotalProcessorTime;
            }
            catch (Exception)
            {
                return null;
            }
        }

        struct Cpu
        {
            public double? Process, Audio;
        }

        /// <summary>接下来 seconds 秒里整个进程、FMOD 线程各用了多少 CPU（一个核的百分比）；拿不到的是 null。</summary>
        async UniTask<Cpu> CpuPercentAsync(float seconds)
        {
            var process = CpuTime();
            var audio = AudioThreadSeconds();
            var watch = Stopwatch.StartNew();
            await Seconds(seconds);
            var processEnd = CpuTime();
            var audioEnd = AudioThreadSeconds();
            double wall = watch.Elapsed.TotalSeconds;
            return new Cpu
            {
                Process = process != null && processEnd != null ? (processEnd.Value - process.Value).TotalSeconds / wall * 100.0 : (double?)null,
                Audio = audio != null && audioEnd != null ? (audioEnd.Value - audio.Value) / wall * 100.0 : (double?)null,
            };
        }

        /// <summary>实际放了几个声源。DevPlayClip 挑没在放的声源，Play 之后 isPlaying 还没变 true 时会挑回同一个：少了就写明要的是几个。</summary>
        static string Voices(List<AudioSource> sources, int wanted)
        {
            int distinct = sources.Distinct().Count();
            return distinct == sources.Count ? distinct.ToString() : $"{distinct} (wanted {Math.Max(1, wanted)})";
        }

        static string Percent(double? playing, double? idle) => playing != null && idle != null ? $"{playing - idle:+0.0;-0.0}% (idle {idle:F1}%)" : "n/a";

        static readonly string[] AudioThreadPrefixes = { "Audio Mixer", "Audio Stream" };

        /// <summary>
        /// FMOD 线程（混音、流式读取）一共用了多少 CPU 秒：读 /proc/self/task/*/stat 的 utime + stime（按 100 Hz 的时钟跳）。
        /// 没有 /proc（Windows、WebGL）或读不了返回 null。
        /// </summary>
        static double? AudioThreadSeconds()
        {
            try
            {
                const string tasks = "/proc/self/task";
                if (!System.IO.Directory.Exists(tasks)) return null;
                long ticks = 0;
                foreach (string task in System.IO.Directory.GetDirectories(tasks))
                {
                    string comm;
                    try
                    {
                        comm = System.IO.File.ReadAllText(task + "/comm").Trim();
                    }
                    catch (Exception)
                    {
                        continue; // 线程刚结束
                    }
                    if (!AudioThreadPrefixes.Any(prefix => comm.StartsWith(prefix, StringComparison.Ordinal))) continue;
                    string stat = System.IO.File.ReadAllText(task + "/stat");
                    var fields = stat.Substring(stat.LastIndexOf(')') + 2).Split(' ');
                    ticks += long.Parse(fields[11]) + long.Parse(fields[12]); // utime、stime（stat 的第 14、15 项）
                }
                return ticks / 100.0;
            }
            catch (Exception)
            {
                return null;
            }
        }

        string Delta(long before, long after) => Readable ? Kb(after - before) : "n/a";

        static string Kb(long bytes) => bytes < 0 ? "?" : (bytes / 1024.0).ToString("F1");

        /// <summary>带时间的标记（WebGL 上和外面量的浏览器进程内存对时间用）。</summary>
        static void Mark(AudioBenchManifest.Entry entry, string what)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            Debug.Log($"{Tag} mark {DateTime.UtcNow:HH:mm:ss.fff} {entry.sample}/{entry.candidate} {what}");
#endif
        }

        async UniTask Frames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
        }

        UniTask Seconds(float seconds) => UniTask.Delay(TimeSpan.FromSeconds(seconds), DelayType.Realtime, PlayerLoopTiming.Update, destroyCancellationToken);

        static void Log(List<string> lines, string line)
        {
            lines.Add(line);
            Debug.Log($"{Tag} | {line}");
        }
    }
}
