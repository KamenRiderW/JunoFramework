using System;

namespace JunoFramework.Core.Assets.Signing
{
    /// <summary>签名索引 files[] 的封闭 kind 枚举：catalog|bundle|code|metadata|manifest|version|other。</summary>
    public enum ContentFileKind
    {
        Catalog,
        Bundle,
        Code,
        Metadata,
        Manifest,
        Version,

        /// <summary>只有发布审计的 allowedKinds 明确允许时才接受；解析时由 <see cref="ContentIndexParseOptions.AllowOtherKind"/> 控制。</summary>
        Other,
    }

    /// <summary>kind 的契约文本和解析；只认小写、严格的七个值。</summary>
    public static class ContentFileKinds
    {
        public static string ToContractString(ContentFileKind kind)
        {
            switch (kind)
            {
                case ContentFileKind.Catalog: return "catalog";
                case ContentFileKind.Bundle: return "bundle";
                case ContentFileKind.Code: return "code";
                case ContentFileKind.Metadata: return "metadata";
                case ContentFileKind.Manifest: return "manifest";
                case ContentFileKind.Version: return "version";
                case ContentFileKind.Other: return "other";
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        public static bool TryParse(string value, out ContentFileKind kind)
        {
            switch (value)
            {
                case "catalog": kind = ContentFileKind.Catalog; return true;
                case "bundle": kind = ContentFileKind.Bundle; return true;
                case "code": kind = ContentFileKind.Code; return true;
                case "metadata": kind = ContentFileKind.Metadata; return true;
                case "manifest": kind = ContentFileKind.Manifest; return true;
                case "version": kind = ContentFileKind.Version; return true;
                case "other": kind = ContentFileKind.Other; return true;
                default: kind = default; return false;
            }
        }
    }

    /// <summary>
    /// 冻结的输入/输出契约常量和文件名规则。硬上限不能按调用方放宽；`other` kind 是唯一的策略例外，
    /// 由 <see cref="ContentIndexParseOptions.AllowOtherKind"/> 表示发布审计的 allowedKinds 决定。
    /// </summary>
    public static class ContentSigningContract
    {
        /// <summary>指针和索引共用的 schema 版本（冻结为 1）。</summary>
        public const int SchemaVersion = 1;

        /// <summary>签名的算法 id，必须逐字符相等（固定值）。</summary>
        public const string Algorithm = "RSA-2048-SHA-256-PKCS1v15";

        /// <summary>release.json 指针的上限（64 KiB）。</summary>
        public const int MaxPointerBytes = 64 * 1024;

        /// <summary>签名索引的上限（16 MiB）。</summary>
        public const int MaxIndexBytes = 16 * 1024 * 1024;

        /// <summary>detached .sig 的上限（16 KiB）；RSA-2048 实际签名固定 256 字节。</summary>
        public const int MaxSignatureBytes = 16 * 1024;

        /// <summary>轮换对象 `key_rotation_&lt;epoch&gt;.json` 的上限（16 KiB；只含公钥字段）。</summary>
        public const int MaxRotationBytes = 16 * 1024;

        /// <summary>files[] 的条数上限（20,000）。</summary>
        public const int MaxFiles = 20000;

        /// <summary>单个相对路径的字符上限（512）。</summary>
        public const int MaxPathLength = 512;

        /// <summary>RSA 密钥位数。</summary>
        public const int RsaKeyBits = 2048;

        /// <summary>RSA-2048 的 modulus 字节数。</summary>
        public const int RsaModulusBytes = 256;

        /// <summary>RSA-2048 的签名字节数；detached .sig 必须正好这么长。</summary>
        public const int RsaSignatureBytes = 256;

        /// <summary>严格 JSON 的最大嵌套深度。</summary>
        public const int MaxJsonDepth = 16;

        /// <summary>严格 JSON 的最大节点数（防止 16 MiB 内的超多小项把内存撑爆）。</summary>
        public const int MaxJsonNodes = 250000;

        /// <summary>
        /// 路径规则：非空、≤512 字符、相对路径、无 `..`、无绝对路径、无反斜杠。
        /// 额外拒绝空段、`.` 段和控制字符（同一类失败，避免把可疑路径带进缓存/文件系统）。
        /// </summary>
        public static bool IsValidRelativePath(string value, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(value))
            {
                error = "路径为空";
                return false;
            }
            if (value.Length > MaxPathLength)
            {
                error = $"路径超过 {MaxPathLength} 字符";
                return false;
            }
            if (value.IndexOf('\\') >= 0)
            {
                error = "路径不能包含反斜杠";
                return false;
            }
            if (value[0] == '/')
            {
                error = "路径必须是相对路径";
                return false;
            }
            if (value.Length >= 2 && value[1] == ':')
            {
                error = "路径不能是绝对路径";
                return false;
            }
            foreach (char c in value)
            {
                if (c < 0x20 || c == 0x7F)
                {
                    error = "路径不能包含控制字符";
                    return false;
                }
            }
            string[] segments = value.Split('/');
            foreach (string segment in segments)
            {
                if (segment.Length == 0)
                {
                    error = "路径不能有空段";
                    return false;
                }
                if (segment == "." || segment == "..")
                {
                    error = "路径不能包含 . 或 .. 段";
                    return false;
                }
            }
            return true;
        }

        /// <summary>sha256 字段：正好 64 位小写十六进制（与发布端 hashlib/openssl 的输出一致）。</summary>
        public static bool IsSha256Hex(string value) => IsLowerHex(value, 64);

        /// <summary>catalogHash：Addressables Hash128 token 文本，正好 32 位小写十六进制。</summary>
        public static bool IsCatalogHash(string value) => IsLowerHex(value, 32);

        static bool IsLowerHex(string value, int length)
        {
            if (value == null || value.Length != length) return false;
            foreach (char c in value)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            return true;
        }
    }

    /// <summary>
    /// 验签用的 RSA 公钥（公钥配置的 modulus/exponent 两个 base64 字段）。KeyId 只用于和索引/守卫比较，
    /// 不参与密码学运算；modulus/exponent 的合法性由 <see cref="IndexVerifier"/> 检查。
    /// </summary>
    public sealed class ContentPublicKey
    {
        readonly byte[] _modulus;
        readonly byte[] _exponent;

        public ContentPublicKey(string keyId, byte[] modulus, byte[] exponent)
        {
            KeyId = keyId ?? "";
            _modulus = modulus == null ? throw new ArgumentNullException(nameof(modulus)) : (byte[])modulus.Clone();
            _exponent = exponent == null ? throw new ArgumentNullException(nameof(exponent)) : (byte[])exponent.Clone();
        }

        public string KeyId { get; }

        /// <summary>大端 modulus 字节的副本（每次读取新数组，调用方改不到内部状态）。</summary>
        public byte[] Modulus => (byte[])_modulus.Clone();

        /// <summary>大端 public exponent 字节的副本（每次读取新数组）。</summary>
        public byte[] Exponent => (byte[])_exponent.Clone();

        internal byte[] ModulusBytes => _modulus;

        internal byte[] ExponentBytes => _exponent;

        /// <summary>从 base64 的 modulus/exponent 构造；空值、非法 base64 返回 false。</summary>
        public static bool TryFromBase64(string keyId, string modulusBase64, string exponentBase64,
            out ContentPublicKey key, out string error)
        {
            key = null;
            error = null;
            try
            {
                if (string.IsNullOrEmpty(modulusBase64) || string.IsNullOrEmpty(exponentBase64))
                    throw new FormatException("modulus/exponent 为空");
                key = new ContentPublicKey(keyId, Convert.FromBase64String(modulusBase64), Convert.FromBase64String(exponentBase64));
                return true;
            }
            catch (FormatException e)
            {
                error = "公钥 base64 非法：" + e.Message;
                return false;
            }
        }
    }
}
