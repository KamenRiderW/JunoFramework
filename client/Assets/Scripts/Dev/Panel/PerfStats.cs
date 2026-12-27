using System;
using JunoFramework.Game;
using Unity.Profiling;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>PerfSnapshot 里哪些项这个平台读得到。</summary>
    [Flags]
    public enum PerfItems
    {
        None = 0,
        Cpu = 1 << 0,
        DrawCalls = 1 << 1,
        SetPassCalls = 1 << 2,
        Batches = 1 << 3,
        Triangles = 1 << 4,
        Vertices = 1 << 5,
        SystemMemory = 1 << 6,
        TotalMemory = 1 << 7,
        GfxMemory = 1 << 8,
        GcMemory = 1 << 9,
        Allocations = 1 << 10,
    }

    /// <summary>性能显示的一段（PerfStats.Window 秒，小窗是 0.5 秒）的统计。时间是毫秒，内存是字节，渲染计数和分配是每帧平均。</summary>
    public readonly struct PerfSnapshot
    {
        public readonly int Frames;
        public readonly float Fps;
        public readonly float FrameMs;
        public readonly float FrameMaxMs;

        /// <summary>目标帧率（GameTime.EffectiveFrameRate）；不知道（不限帧、刷新率还没量出来）时是 0。</summary>
        public readonly int TargetFps;

        public readonly float MainThreadMs;
        public readonly float RenderThreadMs;
        public readonly float DrawCalls;
        public readonly float SetPassCalls;
        public readonly float Batches;
        public readonly double Triangles;
        public readonly double Vertices;
        public readonly long SystemMemory;
        public readonly long TotalMemory;
        public readonly long GfxMemory;
        public readonly long GcUsed;
        public readonly long GcReserved;
        public readonly long AllocAverage;
        public readonly long AllocMax;
        public readonly int AllocFrames;

        /// <summary>开始统计以来的 GC 次数（GC.CollectionCount(0) 的差）。</summary>
        public readonly int GcCount;

        public readonly PerfItems Available;

        public PerfSnapshot(int frames, float fps, float frameMs, float frameMaxMs, int targetFps, float mainThreadMs, float renderThreadMs,
            float drawCalls, float setPassCalls, float batches, double triangles, double vertices,
            long systemMemory, long totalMemory, long gfxMemory, long gcUsed, long gcReserved,
            long allocAverage, long allocMax, int allocFrames, int gcCount, PerfItems available)
        {
            Frames = frames;
            Fps = fps;
            FrameMs = frameMs;
            FrameMaxMs = frameMaxMs;
            TargetFps = targetFps;
            MainThreadMs = mainThreadMs;
            RenderThreadMs = renderThreadMs;
            DrawCalls = drawCalls;
            SetPassCalls = setPassCalls;
            Batches = batches;
            Triangles = triangles;
            Vertices = vertices;
            SystemMemory = systemMemory;
            TotalMemory = totalMemory;
            GfxMemory = gfxMemory;
            GcUsed = gcUsed;
            GcReserved = gcReserved;
            AllocAverage = allocAverage;
            AllocMax = allocMax;
            AllocFrames = allocFrames;
            GcCount = gcCount;
            Available = available;
        }

        public bool Has(PerfItems item) => (Available & item) == item;
    }

    /// <summary>
    /// 实时性能显示和定时记录共用的采样：每帧采一次，每隔一段时间汇总一次，给出帧率、CPU、内存这些数。
    /// 每帧 Sample() 一次，每 Window 秒结一段（小窗 0.5 秒，定时记录 -perfLog 是它给的秒数），结果在 Latest。能 new 的普通类：
    /// 小窗、定时记录各用一份，测试用自己的（不弄乱小窗正在攒的那一段）。Start() 建计数（ProfilerRecorder）、Stop() 放掉；不在跑时不碰引擎的计数。
    /// 数的来源：帧间隔按真实时间；CPU 主线程 / 渲染线程是 FrameTimingManager 的（要 Frame Timing Stats，开发包和 Editor 里开着；数据晚几帧，
    /// 按 frameStartTimestamp 去重：没有新的一帧时不重复算）；
    /// 渲染计数和每帧分配是上一帧的值（LastValue），内存在结一段时读。
    /// 读不到的项（Available 里没有）：FrameTimingManager 没开或一直没数据；渲染计数、内存"开始以来一直是 0"（平台不支持的计数也是 Valid，
    /// 只是一直是 0；读得到的平台上小窗自己就在画，渲染计数不会是 0，内存也不会是 0）。分配一直算读得到（0 是正常值）。
    /// 开始时、切后台回来（Restart）丢掉正在攒的这一段，再跳过前几帧（刚建的计数第一帧是 0，FrameTimingManager 的数据晚几帧才到）。
    /// Sample 不分配内存。
    /// </summary>
    public sealed class PerfStats : IDisposable
    {
        /// <summary>小窗用的窗口长度（秒）。</summary>
        public const float DefaultWindowSeconds = 0.5f;

        const int SkipFrames = 5;

        /// <summary>一段多长（秒）。</summary>
        public float Window { get; }

        public PerfStats(float windowSeconds = DefaultWindowSeconds)
        {
            Window = windowSeconds > 0f ? windowSeconds : DefaultWindowSeconds;
        }

        ProfilerRecorder _draws, _setPass, _batches, _triangles, _vertices, _alloc;
        ProfilerRecorder _systemMemory, _totalMemory, _gfxMemory, _gcUsed, _gcReserved;
        readonly FrameTiming[] _timing = new FrameTiming[1];
        ulong _lastFrameStart;
        PerfItems _seen;

        int _skip;
        double _lastTime;
        double _windowStart;
        int _gcStart;
        int _frames, _timedFrames, _allocFrames;
        double _frameSum, _frameMax, _mainSum, _renderSum;
        double _drawSum, _setPassSum, _batchSum, _triangleSum, _vertexSum;
        long _allocSum, _allocMax;

        public bool IsRunning { get; private set; }

        /// <summary>最近结完的一段；还没结过时 Frames 是 0。</summary>
        public PerfSnapshot Latest { get; private set; }

        /// <summary>开始以来结了几段（测试等新的一段用）。</summary>
        public int Windows { get; private set; }

        public void Start()
        {
            if (IsRunning) return;
            IsRunning = true;
            _draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            _setPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            _batches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
            _triangles = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
            _vertices = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Vertices Count");
            _alloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            _systemMemory = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "System Used Memory");
            _totalMemory = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Total Used Memory");
            _gfxMemory = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Gfx Used Memory");
            _gcUsed = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Used Memory");
            _gcReserved = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Reserved Memory");
            _seen = PerfItems.None;
            Latest = default;
            Windows = 0;
            _gcStart = GC.CollectionCount(0);
            Restart();
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            _draws.Dispose();
            _setPass.Dispose();
            _batches.Dispose();
            _triangles.Dispose();
            _vertices.Dispose();
            _alloc.Dispose();
            _systemMemory.Dispose();
            _totalMemory.Dispose();
            _gfxMemory.Dispose();
            _gcUsed.Dispose();
            _gcReserved.Dispose();
        }

        public void Dispose() => Stop();

        /// <summary>丢掉正在攒的这一段，跳过接下来的几帧（开始时、切后台回来时）。Latest 留着。</summary>
        public void Restart()
        {
            _skip = SkipFrames;
            _lastTime = Time.realtimeSinceStartupAsDouble;
            ResetWindow(_lastTime);
        }

        void ResetWindow(double now)
        {
            _windowStart = now;
            _frames = _timedFrames = _allocFrames = 0;
            _frameSum = _frameMax = _mainSum = _renderSum = 0;
            _drawSum = _setPassSum = _batchSum = _triangleSum = _vertexSum = 0;
            _allocSum = _allocMax = 0;
        }

        /// <summary>每帧调一次。结完一段（Latest 换了新的）时返回 true。不在跑时什么都不做。</summary>
        public bool Sample()
        {
            if (!IsRunning) return false;
            double now = Time.realtimeSinceStartupAsDouble;
            double interval = now - _lastTime;
            _lastTime = now;
            if (FrameTimingManager.IsFeatureEnabled()) FrameTimingManager.CaptureFrameTimings();
            if (_skip > 0)
            {
                _skip--;
                if (_skip == 0) ResetWindow(now);
                return false;
            }

            _frames++;
            double ms = interval * 1000.0;
            _frameSum += ms;
            if (ms > _frameMax) _frameMax = ms;

            if (FrameTimingManager.IsFeatureEnabled() && FrameTimingManager.GetLatestTimings(1, _timing) > 0 && _timing[0].cpuMainThreadFrameTime > 0
                && _timing[0].frameStartTimestamp != _lastFrameStart)
            {
                _lastFrameStart = _timing[0].frameStartTimestamp;
                _timedFrames++;
                _mainSum += _timing[0].cpuMainThreadFrameTime;
                _renderSum += _timing[0].cpuRenderThreadFrameTime;
            }

            _drawSum += Read(_draws, PerfItems.DrawCalls);
            _setPassSum += Read(_setPass, PerfItems.SetPassCalls);
            _batchSum += Read(_batches, PerfItems.Batches);
            _triangleSum += Read(_triangles, PerfItems.Triangles);
            _vertexSum += Read(_vertices, PerfItems.Vertices);
            long alloc = _alloc.Valid ? _alloc.LastValue : 0;
            _allocSum += alloc;
            if (alloc > _allocMax) _allocMax = alloc;
            if (alloc > 0) _allocFrames++;

            if (now - _windowStart < Window) return false;
            CloseWindow(now);
            return true;
        }

        long Read(ProfilerRecorder recorder, PerfItems item)
        {
            if (!recorder.Valid) return 0;
            long value = recorder.LastValue;
            if (value != 0) _seen |= item;
            return value;
        }

        void CloseWindow(double now)
        {
            long systemMemory = Read(_systemMemory, PerfItems.SystemMemory);
            long totalMemory = Read(_totalMemory, PerfItems.TotalMemory);
            long gfxMemory = Read(_gfxMemory, PerfItems.GfxMemory);
            long gcUsed = Read(_gcUsed, PerfItems.GcMemory);
            long gcReserved = _gcReserved.Valid ? _gcReserved.LastValue : 0;

            var available = _seen | (_alloc.Valid ? PerfItems.Allocations : PerfItems.None) | (_timedFrames > 0 ? PerfItems.Cpu : PerfItems.None);
            int n = Mathf.Max(1, _frames);
            double seconds = now - _windowStart;
            int target = GameTime.EffectiveFrameRate;
            Latest = new PerfSnapshot(
                _frames,
                seconds > 0 ? (float)(_frames / seconds) : 0f,
                (float)(_frameSum / n),
                (float)_frameMax,
                target > 0 && target != GameTime.Unlimited ? target : 0,
                _timedFrames > 0 ? (float)(_mainSum / _timedFrames) : 0f,
                _timedFrames > 0 ? (float)(_renderSum / _timedFrames) : 0f,
                (float)(_drawSum / n), (float)(_setPassSum / n), (float)(_batchSum / n),
                _triangleSum / n, _vertexSum / n,
                systemMemory, totalMemory, gfxMemory, gcUsed, gcReserved,
                _allocSum / n, _allocMax, _allocFrames,
                GC.CollectionCount(0) - _gcStart,
                available);
            Windows++;
            ResetWindow(now);
        }
    }
}
