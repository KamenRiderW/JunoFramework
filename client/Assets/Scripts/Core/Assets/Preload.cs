using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 预加载某一项失败后怎么办：重试、跳过这一项、之后都跳过；这个文件里还有失败的记录和预加载的结果。
    /// </summary>
    public enum PreloadDecision
    {
        /// <summary>重新加载这一项。</summary>
        Retry,

        /// <summary>跳过这一项，继续加载其他项。</summary>
        Skip,

        /// <summary>跳过这一项，并且本次预加载之后的失败都直接跳过、不再询问；其余资源继续加载。</summary>
        SkipAll,
    }

    /// <summary>
    /// 预加载失败时的回调，决定 Retry / Skip / SkipAll。核心层不关心怎么决定（游戏层在开发者模式下弹对话框，普通模式直接 Skip）。
    /// 多个资源同时失败时回调会同时被调用多次；ct 被取消（某次回答了 SkipAll，或预加载被取消）时应尽快结束，抛取消异常即可。
    /// </summary>
    public delegate UniTask<PreloadDecision> PreloadFailureHandler(PreloadFailure failure, CancellationToken ct);

    /// <summary>预加载中一次失败的加载。</summary>
    public sealed class PreloadFailure
    {
        public PreloadFailure(string label, AssetLocation location, Exception exception, int attempt)
        {
            Label = label;
            Location = location;
            Exception = exception;
            Attempt = attempt;
        }

        /// <summary>这个资源所属的 label（在多个 label 里时取第一个）。</summary>
        public string Label { get; }
        public AssetLocation Location { get; }
        public Exception Exception { get; }

        /// <summary>第几次尝试失败（从 1 开始，Retry 后递增）。</summary>
        public int Attempt { get; }

        public override string ToString() =>
            $"Label: {Label}\nKey: {Location.Key}\nType: {Location.Type?.FullName}\nAttempt: {Attempt}\n\n{Exception}";
    }

    /// <summary>预加载结果。失败不抛异常，都记录在这里（同时已打错误日志）。</summary>
    public sealed class PreloadResult
    {
        public PreloadResult(IReadOnlyList<string> labels, int total, int loaded, IReadOnlyList<PreloadFailure> failures)
        {
            Labels = labels;
            Total = total;
            Loaded = loaded;
            Failures = failures;
        }

        public IReadOnlyList<string> Labels { get; }

        /// <summary>要加载的 (key, 类型) 个数，已去重。</summary>
        public int Total { get; }

        public int Loaded { get; }

        /// <summary>最终被跳过的失败（每项只记最后一次失败）。</summary>
        public IReadOnlyList<PreloadFailure> Failures { get; }

        public override string ToString() => $"{Loaded}/{Total} loaded, {Failures.Count} skipped ({string.Join(", ", Labels)})";
    }
}
