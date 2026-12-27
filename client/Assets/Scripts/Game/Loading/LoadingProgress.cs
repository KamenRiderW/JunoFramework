using System;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// Loading 画面的总进度：分几个阶段、每段占一截，合起来从 0 走到 1，只增不减。
    /// 总进度是 0–1。各阶段按顺序进行，每个阶段用 Range 占总进度的一段区间；
    /// 阶段内部按"完成数 / 总数"报告 0–1。总进度只增不减（重试时回退的报告会被忽略）。仅限主线程。
    /// </summary>
    public sealed class LoadingProgress
    {
        public float Value { get; private set; }

        /// <summary>当前阶段名（给界面显示），最近一次报告进度的阶段。</summary>
        public string Stage { get; private set; } = "";

        public void Reset()
        {
            Value = 0f;
            Stage = "";
        }

        public void Complete() => Value = 1f;

        /// <summary>直接设置阶段名（例如下载时显示已下载多少 MB）。配合 stage 为 null 的 Range 用，免得每次报告进度时被覆盖。</summary>
        public void SetStage(string stage)
        {
            if (stage != null) Stage = stage;
        }

        /// <summary>把阶段内部的 0–1 映射到总进度的 [from, to]；报告时把当前阶段名设为 stage（null 表示不改）。</summary>
        public IProgress<float> Range(float from, float to, string stage = null) => new RangeReporter(this, from, to, stage);

        void Set(float value, string stage)
        {
            if (stage != null) Stage = stage;
            value = Mathf.Clamp01(value);
            if (value > Value) Value = value;
        }

        sealed class RangeReporter : IProgress<float>
        {
            readonly LoadingProgress _owner;
            readonly float _from;
            readonly float _to;
            readonly string _stage;

            public RangeReporter(LoadingProgress owner, float from, float to, string stage)
            {
                _owner = owner;
                _from = from;
                _to = to;
                _stage = stage;
            }

            public void Report(float value) => _owner.Set(Mathf.Lerp(_from, _to, Mathf.Clamp01(value)), _stage);
        }
    }

    public static class ProgressExtensions
    {
        /// <summary>
        /// 把子任务的 0–1 映射到 parent 的 [from, to]，用于在一个阶段内部再分段（例如几个对象池的预热各占一部分）。
        /// 子任务要按顺序执行；同时进行的子任务请自己按完成数汇总后再报告。parent 为 null 时返回 null。
        /// </summary>
        public static IProgress<float> Slice(this IProgress<float> parent, float from, float to)
            => parent == null ? null : new SliceReporter(parent, from, to);

        sealed class SliceReporter : IProgress<float>
        {
            readonly IProgress<float> _parent;
            readonly float _from;
            readonly float _to;

            public SliceReporter(IProgress<float> parent, float from, float to)
            {
                _parent = parent;
                _from = from;
                _to = to;
            }

            public void Report(float value) => _parent.Report(Mathf.Lerp(_from, _to, Mathf.Clamp01(value)));
        }
    }
}
