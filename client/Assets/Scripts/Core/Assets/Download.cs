using System;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 下载失败的分类：按类决定要不要自动重试、给玩家看什么提示；这个文件里还有下载失败的异常和下载进度。
    /// 按类处理的是游戏层的 RemoteContent。
    /// </summary>
    public enum DownloadErrorKind
    {
        /// <summary>连不上、超时、HTTP 5xx / 408 / 429：可以自动重试，玩家检查网络后也能自己解决。</summary>
        Network,

        /// <summary>HTTP 404 / 403 等、校验失败（CRC）、地址或证书有问题：服务器上的内容或配置不对，重试一般没用。</summary>
        Content,

        /// <summary>写入失败（存储空间不足）。</summary>
        Storage,
    }

    /// <summary>
    /// 下载失败。Kind 用来决定处理方式；Url / ResponseCode / RequestResult / RequestError 是出错那个请求的原始信息，给开发者看。
    /// 没有网络请求信息时（例如不是网络请求本身出错）这几项为空，Kind 为 Content。
    /// </summary>
    public sealed class AssetDownloadException : Exception
    {
        public DownloadErrorKind Kind { get; }
        public string Url { get; }
        public long ResponseCode { get; }

        /// <summary>UnityWebRequest.Result 的名字，例如 ConnectionError、ProtocolError、DataProcessingError。</summary>
        public string RequestResult { get; }

        /// <summary>UnityWebRequest 的错误原文。</summary>
        public string RequestError { get; }

        public AssetDownloadException(string message, DownloadErrorKind kind, string url, long responseCode, string requestResult, string requestError,
            Exception innerException = null)
            : base(message, innerException)
        {
            Kind = kind;
            Url = url;
            ResponseCode = responseCode;
            RequestResult = requestResult;
            RequestError = requestError;
        }

        /// <summary>多行的请求信息，给开发者模式的对话框用。</summary>
        public string DescribeRequest() =>
            $"Kind: {Kind}\n" +
            $"URL: {Url ?? "(none)"}\n" +
            $"HTTP status: {(ResponseCode > 0 ? ResponseCode.ToString() : "(none)")}\n" +
            $"Result: {RequestResult ?? "(none)"}\n" +
            $"Error: {RequestError ?? "(none)"}";
    }

    /// <summary>
    /// 按网络请求的结果给下载失败分类。输入是纯数据，方便不联网测试。
    /// retryable 是 Addressables 的 UnityWebRequestResult.ShouldRetryDownloadError()：它按错误原文判断
    /// （"Cannot connect to destination host" 可重试；"Malformed URL"、SSL 证书错误、"Insecure connection not allowed" 不可重试）。
    /// </summary>
    public static class DownloadErrorClassifier
    {
        static readonly string[] StorageErrors =
        {
            "Unable to write data", // UnityWebRequest 写入下载内容失败（缓存写不进去）
            "No space left",
            "not enough space",
            "insufficient storage",
            "disk full",
        };

        public static DownloadErrorKind Classify(string requestResult, long responseCode, string error, bool retryable)
        {
            if (IsStorageError(error)) return DownloadErrorKind.Storage;
            if (responseCode == 408 || responseCode == 429 || responseCode >= 500) return DownloadErrorKind.Network;
            if (responseCode >= 400) return DownloadErrorKind.Content;
            if (requestResult == "DataProcessingError") return DownloadErrorKind.Content; // CRC 不符、数据损坏
            if (!retryable) return DownloadErrorKind.Content;
            return DownloadErrorKind.Network;
        }

        static bool IsStorageError(string error)
        {
            if (string.IsNullOrEmpty(error)) return false;
            foreach (var s in StorageErrors)
                if (error.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }

    /// <summary>下载进度（按字节）。TotalBytes 是这次操作要下载的量，已缓存的不算在内。</summary>
    public readonly struct DownloadProgress
    {
        public readonly long DownloadedBytes;
        public readonly long TotalBytes;

        public DownloadProgress(long downloadedBytes, long totalBytes)
        {
            DownloadedBytes = downloadedBytes;
            TotalBytes = totalBytes;
        }

        public float Percent => TotalBytes > 0 ? (float)((double)DownloadedBytes / TotalBytes) : 1f;
    }
}
