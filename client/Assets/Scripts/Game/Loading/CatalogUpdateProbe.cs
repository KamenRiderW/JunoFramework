using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game
{
    /// <summary>
    /// 启动时判断远程内容能否使用的探针。
    /// 真实实现是 <see cref="SignedContentSource"/>，一次 fetch/验签 pointer/index/sig，绑定/高水位通过后才用已验证字节
    /// 解析 catalog/清单/版本要求。
    /// 测试可以换成假探针（RemoteContentSmokeTest 的重试/时限/离线路径不依赖真实签名）。
    /// </summary>
    public interface ICatalogUpdateProbe
    {
        UniTask<CatalogUpdateProbeResult> ProbeAsync(System.Threading.CancellationToken ct);
    }

    /// <summary>一次启动探测的结果；Rejected=true 表示内容被拒绝（签名/绑定/序号/摘要），调用方不得重试同一份坏对象。</summary>
    public sealed class CatalogUpdateProbeResult
    {
        public CatalogStatus Status { get; }
        public IReadOnlyList<string> UpdatedCatalogIds { get; }
        public string Detail { get; }

        /// <summary>是否按“拒绝新内容、继续旧版本/安装包基线”处理（签名/绑定/序号/摘要失败）；这种失败不自动重试。</summary>
        public bool Rejected { get; }

        /// <summary>已验证的签名源结果（Status=Verified 时非 null；用于版本要求/补丁清单单源和 catalog 激活）。</summary>
        public SignedSourceResult Signed { get; }

        public CatalogUpdateProbeResult(CatalogStatus status, IReadOnlyList<string> updatedCatalogIds, string detail,
            bool rejected = false, SignedSourceResult signed = null)
        {
            Status = status;
            UpdatedCatalogIds = updatedCatalogIds ?? Array.Empty<string>();
            Detail = detail ?? "";
            Rejected = rejected;
            Signed = signed;
        }

        public static CatalogUpdateProbeResult UpToDate(string detail, SignedSourceResult signed) =>
            new CatalogUpdateProbeResult(CatalogStatus.UpToDate, Array.Empty<string>(), detail, false, signed);

        public static CatalogUpdateProbeResult Updated(string id, string detail, SignedSourceResult signed) =>
            new CatalogUpdateProbeResult(CatalogStatus.Updated, new[] { id }, detail, false, signed);

        public static CatalogUpdateProbeResult Offline(string detail, SignedSourceResult signed = null) =>
            new CatalogUpdateProbeResult(CatalogStatus.Offline, Array.Empty<string>(), detail, false, signed);

        public static CatalogUpdateProbeResult Reject(string detail, SignedSourceResult signed = null) =>
            new CatalogUpdateProbeResult(CatalogStatus.Offline, Array.Empty<string>(), detail, true, signed);
    }
}
