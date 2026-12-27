using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>某一时刻的内存和对象个数（性能巡检往返几轮看涨不涨）。读不到的是 0。</summary>
    public readonly struct PerfMemory
    {
        public readonly long System, Total, Gfx, GcUsed, GcReserved;
        public readonly long Objects, GameObjects, Assets, Textures, Materials, Meshes;

        public PerfMemory(long system, long total, long gfx, long gcUsed, long gcReserved,
            long objects, long gameObjects, long assets, long textures, long materials, long meshes)
        {
            System = system;
            Total = total;
            Gfx = gfx;
            GcUsed = gcUsed;
            GcReserved = gcReserved;
            Objects = objects;
            GameObjects = gameObjects;
            Assets = assets;
            Textures = textures;
            Materials = materials;
            Meshes = meshes;
        }
    }

    /// <summary>一段的统计。时间是毫秒；没有 CPU 数据（FrameTimingManager 没开）时 CpuSamples 是 0、CPU 那几项是 0。</summary>
    public sealed class PerfSegmentResult
    {
        public int Frames;
        public double Seconds;
        public double Fps;

        /// <summary>按目标帧率算的一帧该多长；卡顿帧 = 帧间隔超过它的 1.5 倍。</summary>
        public double ExpectedFrameMs;

        public int JankyFrames;
        public double FrameAvg, FrameP95, FrameMax;

        /// <summary>按 1 秒切块，块平均之间的 2 倍标准误（块少于 2 个时是 0）：以后比较这一段时，差得比它小的不算数。</summary>
        public double FrameBlock2Se, MainBlock2Se;

        public int CpuSamples;
        public double MainAvg, MainP95, MainMax, RenderAvg, RenderP95, WaitAvg;

        /// <summary>主线程分项（每帧平均）：URP 渲染、界面（画布更新 + Emit）、脚本（Update + LateUpdate）、UniTask 续体；其他 = 主线程 − 这四项（可能是负的：标记的口径和 FrameTimingManager 不完全一样）。</summary>
        public double UrpMs, UiMs, ScriptMs, UniTaskMs, OtherMs;

        public double DrawCalls, SetPassCalls, Batches, Triangles;

        public int AllocFrames;
        public long AllocTotal, AllocMax;
        public double AllocPerSecond;

        /// <summary>九成以上的帧都有分配：是"每帧都有的"，不是周期性的。</summary>
        public bool EveryFrameAlloc;

        public int GcCount;

        /// <summary>帧间隔明显比目标长、而两个线程的 CPU 时间都明显比帧间隔短：可能卡在 GPU（或者别的等待）。</summary>
        public bool MaybeGpuBound;

        public PerfMemory Memory;
    }

    /// <summary>
    /// settle 采样（稳定期）的结果：逐帧记最大帧长、卡顿帧和分配，不进入段的数组和统计。
    /// 用来回答“这一段开始前的 1 秒里有没有长帧/分配”，预算判定仍只看正式段。
    /// </summary>
    public readonly struct PerfSettleResult
    {
        public readonly int Frames, JankyFrames, AllocFrames;
        public readonly double Seconds, FrameAvg, FrameMax, ExpectedFrameMs, AllocPerSecond;
        public readonly long AllocTotal, AllocMax;

        public PerfSettleResult(int frames, double seconds, double frameAvg, double frameMax, double expectedFrameMs,
            int jankyFrames, int allocFrames, long allocTotal, long allocMax, double allocPerSecond)
        {
            Frames = frames;
            Seconds = seconds;
            FrameAvg = frameAvg;
            FrameMax = frameMax;
            ExpectedFrameMs = expectedFrameMs;
            JankyFrames = jankyFrames;
            AllocFrames = allocFrames;
            AllocTotal = allocTotal;
            AllocMax = allocMax;
            AllocPerSecond = allocPerSecond;
        }
    }

    /// <summary>
    /// 性能巡检里一段的统计：这一段每帧记下帧时间、CPU 和内存分配，结束时算平均帧时间、卡顿这些。
    /// 性能巡检用；随包，每帧跑的代码不被解释执行。Begin() 开始一段，每帧 Sample()，End(目标帧长) 结算。
    /// 每帧的帧间隔、主线程 / 渲染线程 / 等上屏（FrameTimingManager，按 frameStartTimestamp 去重）、分配存进预先建好的数组（有上限，满了不再存，
    /// 结果里的帧数照算），段末才排序算 95 分位、卡顿帧、1 秒块之间的差；主线程分项读 ProfilerRecorder 的标记（URP、界面、脚本、UniTask 续体）。
    /// 计数在第一次 Begin 时建、Dispose 时放，段与段之间不放（刚建的计数第一帧是 0）。Sample 不分配内存；End 只分配结果对象。
    /// 读不到的标记（这个平台不记）读出 0，分项写 0。
    /// 另有两个 dev-only 的只读测量：settle 采样（BeginSettle/SampleSettle/EndSettle，稳定期逐帧 max/jank/alloc，不进入段统计）
    /// 和逐帧 CSV 导出（WriteFrameCsv，frame/ms/main/render/wait/alloc/logs，只在段末写一次）。
    /// </summary>
    public sealed class PerfSegment : IDisposable
    {
        /// <summary>每帧数组的上限（Editor 里几百帧一秒，30 秒的段也装得下）。</summary>
        public const int DefaultCapacity = 32768;

        readonly int _capacity;
        readonly double[] _frameMs, _frameAt, _mainMs, _mainAt, _renderMs, _waitMs, _sorted;
        readonly long[] _allocBytes;
        readonly FrameTiming[] _timing = new FrameTiming[1];
        ulong _lastFrameStart;

        ProfilerRecorder _draws, _setPass, _batches, _triangles, _alloc;
        ProfilerRecorder _urp, _canvases, _emit, _update, _lateUpdate;
        ProfilerRecorder _system, _total, _gfx, _gcUsed, _gcReserved;
        ProfilerRecorder _objects, _gameObjects, _assets, _textures, _materials, _meshes;
        ProfilerRecorder[] _uniTask = Array.Empty<ProfilerRecorder>();
        bool _recording;

        double _begin, _last;
        int _frames, _cpu, _gcStart;
        double _urpSum, _uiSum, _scriptSum, _uniTaskSum, _drawSum, _setPassSum, _batchSum, _triangleSum;

        double _settleBegin, _settleLast, _settleExpected, _settleSum, _settleMax;
        int _settleFrames, _settleJanky, _settleAllocFrames;
        long _settleAllocTotal, _settleAllocMax;

        public bool IsRunning { get; private set; }

        /// <summary>正在做 settle 采样。</summary>
        public bool IsSettling { get; private set; }

        public PerfSegment(int capacity = DefaultCapacity)
        {
            _capacity = Mathf.Max(16, capacity);
            _frameMs = new double[_capacity];
            _frameAt = new double[_capacity];
            _mainMs = new double[_capacity];
            _mainAt = new double[_capacity];
            _renderMs = new double[_capacity];
            _waitMs = new double[_capacity];
            _sorted = new double[_capacity];
            _allocBytes = new long[_capacity];
        }

        /// <summary>开始一段（第一次时建计数）。</summary>
        public void Begin()
        {
            if (!_recording) StartRecorders();
            IsRunning = true;
            _begin = _last = Time.realtimeSinceStartupAsDouble;
            _frames = _cpu = 0;
            _urpSum = _uiSum = _scriptSum = _uniTaskSum = _drawSum = _setPassSum = _batchSum = _triangleSum = 0;
            _gcStart = GC.CollectionCount(0);
            if (FrameTimingManager.IsFeatureEnabled())
            {
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, _timing) > 0) _lastFrameStart = _timing[0].frameStartTimestamp; // 开始之前的那一帧不算
            }
        }

        /// <summary>每帧调一次（不分配内存）。</summary>
        public void Sample()
        {
            if (!IsRunning) return;
            double now = Time.realtimeSinceStartupAsDouble;
            double ms = (now - _last) * 1000.0;
            _last = now;
            long alloc = _alloc.Valid ? _alloc.LastValue : 0;
            AddFrame(ms, now - _begin, alloc);

            if (FrameTimingManager.IsFeatureEnabled())
            {
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, _timing) > 0 && _timing[0].cpuMainThreadFrameTime > 0 && _timing[0].frameStartTimestamp != _lastFrameStart)
                {
                    _lastFrameStart = _timing[0].frameStartTimestamp;
                    AddCpu(_timing[0].cpuMainThreadFrameTime, _timing[0].cpuRenderThreadFrameTime, _timing[0].cpuMainThreadPresentWaitTime, now - _begin);
                }
            }

            _urpSum += Ms(_urp);
            _uiSum += Ms(_canvases) + Ms(_emit);
            _scriptSum += Ms(_update) + Ms(_lateUpdate);
            for (int i = 0; i < _uniTask.Length; i++) _uniTaskSum += Ms(_uniTask[i]);
            _drawSum += Value(_draws);
            _setPassSum += Value(_setPass);
            _batchSum += Value(_batches);
            _triangleSum += Value(_triangles);
        }

        /// <summary>
        /// 开始 settle 采样：只累计稳定期的最大帧长、卡顿帧、分配，不写段的数组，也不影响之后 Begin 的段统计。
        /// expectedFrameMs 用来判定卡顿帧（帧间隔超过它的 1.5 倍）。
        /// </summary>
        public void BeginSettle(double expectedFrameMs)
        {
            if (!_recording) StartRecorders();
            IsSettling = true;
            _settleExpected = expectedFrameMs;
            _settleBegin = _settleLast = Time.realtimeSinceStartupAsDouble;
            _settleFrames = _settleJanky = _settleAllocFrames = 0;
            _settleSum = _settleMax = 0;
            _settleAllocTotal = _settleAllocMax = 0;
        }

        /// <summary>settle 期间每帧调一次（不分配内存）。</summary>
        public void SampleSettle()
        {
            if (!IsSettling) return;
            double now = Time.realtimeSinceStartupAsDouble;
            double ms = (now - _settleLast) * 1000.0;
            _settleLast = now;
            _settleFrames++;
            _settleSum += ms;
            if (ms > _settleMax) _settleMax = ms;
            if (ms > _settleExpected * 1.5) _settleJanky++;

            long alloc = _alloc.Valid ? _alloc.LastValue : 0;
            if (alloc <= 0) return;
            _settleAllocFrames++;
            _settleAllocTotal += alloc;
            if (alloc > _settleAllocMax) _settleAllocMax = alloc;
        }

        /// <summary>结束 settle 采样、算结果（不碰段的计数和数组）。</summary>
        public PerfSettleResult EndSettle()
        {
            IsSettling = false;
            double seconds = _settleLast - _settleBegin;
            return new PerfSettleResult(_settleFrames, seconds,
                _settleFrames > 0 ? _settleSum / _settleFrames : 0, _settleMax, _settleExpected,
                _settleJanky, _settleAllocFrames, _settleAllocTotal, _settleAllocMax,
                seconds > 0 ? _settleAllocTotal / seconds : 0);
        }

        /// <summary>
        /// 把这一段的逐帧数组写成 CSV：frame,at_s,ms,main_ms,render_ms,wait_ms,alloc_bytes,logs。
        /// logsPerFrame 可为 null；CPU 数据按采集时间对齐，没有的格子留空。返回写出的行数。
        /// 只在段末、需要逐帧 raw 时调用；写文件本身不在测量循环里。
        /// </summary>
        public int WriteFrameCsv(string path, int[] logsPerFrame)
        {
            int n = Mathf.Min(_frames, _capacity);
            int c = Mathf.Min(_cpu, _capacity);
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                writer.WriteLine("frame,at_s,ms,main_ms,render_ms,wait_ms,alloc_bytes,logs");
                int cpu = -1;
                for (int i = 0; i < n; i++)
                {
                    while (cpu + 1 < c && _mainAt[cpu + 1] <= _frameAt[i] + 0.0005) cpu++;
                    bool hasCpu = cpu >= 0 && _frameAt[i] - _mainAt[cpu] <= 0.05;
                    writer.Write(i.ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(_frameAt[i].ToString("F4", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(_frameMs[i].ToString("F3", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    if (hasCpu) writer.Write(_mainMs[cpu].ToString("F3", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    if (hasCpu) writer.Write(_renderMs[cpu].ToString("F3", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    if (hasCpu) writer.Write(_waitMs[cpu].ToString("F3", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(_allocBytes[i].ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    if (logsPerFrame != null && i < logsPerFrame.Length)
                        writer.Write(logsPerFrame[i].ToString(CultureInfo.InvariantCulture));
                    writer.WriteLine();
                }
            }
            return n;
        }

        /// <summary>测试用：直接加一帧（帧间隔、离开始多少秒、这一帧的分配），走和 Sample 一样的统计。</summary>
        public void DevAddFrame(double frameMs, double atSeconds, long allocBytes)
        {
            if (!IsRunning) return;
            AddFrame(frameMs, atSeconds, allocBytes);
        }

        /// <summary>测试用：直接加一帧的 CPU 数据（主线程、渲染线程、等上屏）。</summary>
        public void DevAddCpu(double mainMs, double renderMs, double waitMs, double atSeconds)
        {
            if (!IsRunning) return;
            AddCpu(mainMs, renderMs, waitMs, atSeconds);
        }

        void AddFrame(double frameMs, double atSeconds, long allocBytes)
        {
            if (_frames < _capacity)
            {
                _frameMs[_frames] = frameMs;
                _frameAt[_frames] = atSeconds;
                _allocBytes[_frames] = allocBytes;
            }
            _frames++;
        }

        void AddCpu(double mainMs, double renderMs, double waitMs, double atSeconds)
        {
            if (_cpu < _capacity)
            {
                _mainMs[_cpu] = mainMs;
                _mainAt[_cpu] = atSeconds;
                _renderMs[_cpu] = renderMs;
                _waitMs[_cpu] = waitMs;
            }
            _cpu++;
        }

        static double Ms(ProfilerRecorder recorder) => recorder.Valid ? recorder.LastValue * 1e-6 : 0.0;

        static long Value(ProfilerRecorder recorder) => recorder.Valid ? recorder.LastValue : 0;

        /// <summary>结束这一段、算结果。expectedFrameMs：按目标帧率一帧该多长（卡顿帧按它的 1.5 倍算）。</summary>
        public PerfSegmentResult End(double expectedFrameMs)
        {
            IsRunning = false;
            var r = new PerfSegmentResult();
            int n = Mathf.Min(_frames, _capacity);
            int c = Mathf.Min(_cpu, _capacity);
            r.Frames = _frames;
            r.Seconds = _last - _begin;
            r.Fps = r.Seconds > 0 ? _frames / r.Seconds : 0;
            r.ExpectedFrameMs = expectedFrameMs;

            r.FrameAvg = Average(_frameMs, n);
            r.FrameP95 = Percentile(_frameMs, n, 0.95);
            r.FrameMax = Max(_frameMs, n);
            double janky = expectedFrameMs * 1.5;
            for (int i = 0; i < n; i++)
                if (_frameMs[i] > janky) r.JankyFrames++;
            r.FrameBlock2Se = Block2Se(_frameMs, _frameAt, n);

            r.CpuSamples = _cpu;
            r.MainAvg = Average(_mainMs, c);
            r.MainP95 = Percentile(_mainMs, c, 0.95);
            r.MainMax = Max(_mainMs, c);
            r.RenderAvg = Average(_renderMs, c);
            r.RenderP95 = Percentile(_renderMs, c, 0.95);
            r.WaitAvg = Average(_waitMs, c);
            r.MainBlock2Se = Block2Se(_mainMs, _mainAt, c);

            int frames = Mathf.Max(1, _frames);
            r.UrpMs = _urpSum / frames;
            r.UiMs = _uiSum / frames;
            r.ScriptMs = _scriptSum / frames;
            r.UniTaskMs = _uniTaskSum / frames;
            r.OtherMs = c > 0 ? r.MainAvg - r.UrpMs - r.UiMs - r.ScriptMs - r.UniTaskMs : 0;
            r.DrawCalls = _drawSum / frames;
            r.SetPassCalls = _setPassSum / frames;
            r.Batches = _batchSum / frames;
            r.Triangles = _triangleSum / frames;

            for (int i = 0; i < n; i++)
            {
                long a = _allocBytes[i];
                if (a <= 0) continue;
                r.AllocFrames++;
                r.AllocTotal += a;
                if (a > r.AllocMax) r.AllocMax = a;
            }
            r.AllocPerSecond = r.Seconds > 0 ? r.AllocTotal / r.Seconds : 0;
            r.EveryFrameAlloc = n > 0 && r.AllocFrames >= n * 0.9;
            r.GcCount = GC.CollectionCount(0) - _gcStart;

            double cpu = Math.Max(r.MainAvg, r.RenderAvg);
            r.MaybeGpuBound = c > 0 && r.FrameAvg > expectedFrameMs * 1.2 && cpu < r.FrameAvg * 0.7;
            r.Memory = ReadMemory();
            return r;
        }

        /// <summary>现在的内存和对象个数（上一帧的值；计数还没建时先建，第一次读是 0）。</summary>
        public PerfMemory ReadMemory()
        {
            if (!_recording) StartRecorders();
            return new PerfMemory(Value(_system), Value(_total), Value(_gfx), Value(_gcUsed), Value(_gcReserved),
                Value(_objects), Value(_gameObjects), Value(_assets), Value(_textures), Value(_materials), Value(_meshes));
        }

        double Average(double[] values, int count)
        {
            if (count <= 0) return 0;
            double sum = 0;
            for (int i = 0; i < count; i++) sum += values[i];
            return sum / count;
        }

        static double Max(double[] values, int count)
        {
            double max = 0;
            for (int i = 0; i < count; i++)
                if (values[i] > max) max = values[i];
            return max;
        }

        /// <summary>第 p 分位（最近的秩：排好序后第 ceil(p × n) 个）。</summary>
        double Percentile(double[] values, int count, double p)
        {
            if (count <= 0) return 0;
            Array.Copy(values, _sorted, count);
            Array.Sort(_sorted, 0, count);
            int rank = (int)Math.Ceiling(p * count) - 1;
            return _sorted[Mathf.Clamp(rank, 0, count - 1)];
        }

        /// <summary>按 1 秒切块（at 是离开始多少秒），块平均之间的标准差 / √块数 × 2。最后一块不满半秒的不算。</summary>
        static double Block2Se(double[] values, double[] at, int count)
        {
            if (count <= 0) return 0;
            int blocks = 0;
            double sum = 0, sumSq = 0;
            int block = (int)at[0];
            double blockSum = 0;
            int blockCount = 0;
            double blockStart = at[0];
            for (int i = 0; i <= count; i++)
            {
                bool last = i == count;
                int b = last ? -1 : (int)at[i];
                if (last || b != block)
                {
                    double length = (last ? at[count - 1] : at[i]) - blockStart;
                    if (blockCount > 0 && (!last || length >= 0.5))
                    {
                        double mean = blockSum / blockCount;
                        sum += mean;
                        sumSq += mean * mean;
                        blocks++;
                    }
                    if (last) break;
                    block = b;
                    blockSum = 0;
                    blockCount = 0;
                    blockStart = at[i];
                }
                blockSum += values[i];
                blockCount++;
            }
            if (blocks < 2) return 0;
            double avg = sum / blocks;
            double variance = Math.Max(0, (sumSq - blocks * avg * avg) / (blocks - 1));
            return 2.0 * Math.Sqrt(variance) / Math.Sqrt(blocks);
        }

        void StartRecorders()
        {
            _recording = true;
            _draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            _setPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            _batches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
            _triangles = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
            _alloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            _system = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "System Used Memory");
            _total = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Total Used Memory");
            _gfx = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Gfx Used Memory");
            _gcUsed = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Used Memory");
            _gcReserved = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Reserved Memory");
            _objects = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Object Count");
            _gameObjects = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Game Object Count");
            _assets = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Asset Count");
            _textures = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Texture Count");
            _materials = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Material Count");
            _meshes = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Mesh Count");

            // 帧内的标记按名字找（各在自己的类别里：PlayerLoop、UI Render、Scripts……），只在建计数时分配。
            // UniTask 自己插进 PlayerLoop 各个阶段的 UniTaskLoopRunner*：续体跑在这里，不在脚本的 Update 里，按前缀找全。
            var handles = new List<ProfilerRecorderHandle>();
            ProfilerRecorderHandle.GetAvailable(handles);
            var byName = new Dictionary<string, ProfilerRecorderDescription>();
            var uniTask = new List<ProfilerRecorder>();
            foreach (var handle in handles)
            {
                var description = ProfilerRecorderHandle.GetDescription(handle);
                if (string.IsNullOrEmpty(description.Name)) continue;
                byName[description.Name] = description;
                if (description.Name.StartsWith("UniTaskLoopRunner", StringComparison.Ordinal))
                    uniTask.Add(ProfilerRecorder.StartNew(description.Category, description.Name));
            }
            _uniTask = uniTask.ToArray();
            _urp = Marker(byName, "Inl_UniversalRenderTotal");
            _canvases = Marker(byName, "PostLateUpdate.PlayerUpdateCanvases");
            _emit = Marker(byName, "UGUI.Rendering.EmitWorldScreenspaceCameraGeometry");
            _update = Marker(byName, "Update.ScriptRunBehaviourUpdate");
            _lateUpdate = Marker(byName, "PreLateUpdate.ScriptRunBehaviourLateUpdate");
        }

        /// <summary>按名字建一个标记的计数；这个平台没有这个标记时返回无效的（读出 0）。</summary>
        static ProfilerRecorder Marker(Dictionary<string, ProfilerRecorderDescription> byName, string name) =>
            byName.TryGetValue(name, out var description) ? ProfilerRecorder.StartNew(description.Category, description.Name) : default;

        /// <summary>放掉所有计数。</summary>
        public void Dispose()
        {
            IsRunning = false;
            if (!_recording) return;
            _recording = false;
            _draws.Dispose();
            _setPass.Dispose();
            _batches.Dispose();
            _triangles.Dispose();
            _alloc.Dispose();
            _urp.Dispose();
            _canvases.Dispose();
            _emit.Dispose();
            _update.Dispose();
            _lateUpdate.Dispose();
            _system.Dispose();
            _total.Dispose();
            _gfx.Dispose();
            _gcUsed.Dispose();
            _gcReserved.Dispose();
            _objects.Dispose();
            _gameObjects.Dispose();
            _assets.Dispose();
            _textures.Dispose();
            _materials.Dispose();
            _meshes.Dispose();
            for (int i = 0; i < _uniTask.Length; i++) _uniTask[i].Dispose();
            _uniTask = Array.Empty<ProfilerRecorder>();
        }
    }
}
