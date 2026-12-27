using System;
using System.Collections.Generic;
using System.Globalization;

namespace JunoFramework.Core.Assets.Signing
{
    /// <summary>
    /// 轮换对象。
    /// 文件名 `key_rotation_&lt;epoch&gt;.json`：旧根签名，把新公钥（newKeyId/newModulus/newExponent）交给客户端。
    /// 字段固定为 schemaVersion、epoch、newKeyId、newModulus、newExponent、signedByKeyId；没有内联签名，
    /// detached `.sig` 是同目录的 `key_rotation_&lt;epoch&gt;.json.sig`（与索引的 .sig 同一套 RSA-2048/SHA-256/PKCS#1 v1.5）。
    /// 对象本身不证明任何东西：调用方必须先用 `signedByKeyId` 对应的可信公钥验 `.sig`，再解析/使用新公钥。
    /// </summary>
    public sealed class ContentRotation
    {
        public const string FileNamePrefix = "key_rotation_";
        public const string FileNameSuffix = ".json";
        public const string SignatureSuffix = ".sig";

        ContentRotation(long epoch, string newKeyId, string newModulus, string newExponent, string signedByKeyId,
            ContentPublicKey newKey)
        {
            Epoch = epoch;
            NewKeyId = newKeyId;
            NewModulus = newModulus;
            NewExponent = newExponent;
            SignedByKeyId = signedByKeyId;
            NewKey = newKey;
        }

        /// <summary>轮换代际（正整数；文件名里的数字必须与它相等）。</summary>
        public long Epoch { get; }

        /// <summary>新公钥的 key id。</summary>
        public string NewKeyId { get; }

        /// <summary>新公钥 modulus 的 base64（和公钥配置 schema 1 同一个编码）。</summary>
        public string NewModulus { get; }

        /// <summary>新公钥 exponent 的 base64。</summary>
        public string NewExponent { get; }

        /// <summary>签名这个轮换对象的旧 key id；必须是当时的 currentKeyId。</summary>
        public string SignedByKeyId { get; }

        /// <summary>新公钥（校验过 RSA-2048 形状）。</summary>
        public ContentPublicKey NewKey { get; }

        /// <summary>文件名：`key_rotation_&lt;epoch&gt;.json`，epoch 为正整数且没有前导 0。</summary>
        public static bool IsRotationFileName(string value) => TryParseEpochFromFileName(value, out _);

        /// <summary>从文件名取 epoch（不做文件系统访问）。</summary>
        public static bool TryParseEpochFromFileName(string value, out long epoch)
        {
            epoch = 0;
            if (value == null || !value.StartsWith(FileNamePrefix, StringComparison.Ordinal) ||
                !value.EndsWith(FileNameSuffix, StringComparison.Ordinal))
                return false;
            int length = value.Length - FileNamePrefix.Length - FileNameSuffix.Length;
            if (length <= 0) return false;
            int start = FileNamePrefix.Length;
            if (value[start] == '0') return false;
            long parsed = 0;
            for (int i = start; i < start + length; i++)
            {
                char c = value[i];
                if (c < '0' || c > '9') return false;
                if (parsed > (long.MaxValue - (c - '0')) / 10) return false;
                parsed = parsed * 10 + (c - '0');
            }
            if (parsed <= 0) return false;
            epoch = parsed;
            return true;
        }

        public static string FileNameFor(long epoch) =>
            FileNamePrefix + epoch.ToString(CultureInfo.InvariantCulture) + FileNameSuffix;

        public static string SignatureFileNameFor(long epoch) => FileNameFor(epoch) + SignatureSuffix;

        /// <param name="bytes">轮换对象的精确原始字节（验签之后再解析）。</param>
        /// <param name="rotation">成功时的对象；失败为 null。</param>
        /// <param name="error">失败原因（带字段路径）。</param>
        public static bool TryParse(byte[] bytes, out ContentRotation rotation, out string error)
        {
            rotation = null;
            error = null;
            try
            {
                if (bytes == null) throw new ContentContractException("轮换对象字节为空");
                if (bytes.Length == 0) throw new ContentContractException("轮换对象是 0 字节");
                if (bytes.Length > ContentSigningContract.MaxRotationBytes)
                    throw new ContentContractException(
                        $"轮换对象 {bytes.Length} 字节，超过上限 {ContentSigningContract.MaxRotationBytes}");
                StrictJsonValue root = StrictJson.Parse(bytes, "轮换对象");
                rotation = Parse(root);
                return true;
            }
            catch (ContentContractException e)
            {
                error = e.Message;
                return false;
            }
            catch (Exception e)
            {
                error = "轮换对象解析失败：" + e.Message;
                return false;
            }
        }

        static ContentRotation Parse(StrictJsonValue root)
        {
            var obj = new ContractObject(root, "轮换对象");
            int schemaVersion = RequireInt(obj.RequireLong("schemaVersion"), "轮换对象.schemaVersion");
            if (schemaVersion != ContentSigningContract.SchemaVersion)
                throw new ContentContractException(
                    $"轮换对象.schemaVersion 必须是 {ContentSigningContract.SchemaVersion}，实际 {schemaVersion}");
            long epoch = obj.RequireLong("epoch");
            if (epoch <= 0) throw new ContentContractException($"轮换对象.epoch 必须是正整数，实际 {epoch}");
            string newKeyId = RequireNonEmpty(obj.RequireString("newKeyId"), "轮换对象.newKeyId");
            string newModulus = RequireNonEmpty(obj.RequireString("newModulus"), "轮换对象.newModulus");
            string newExponent = RequireNonEmpty(obj.RequireString("newExponent"), "轮换对象.newExponent");
            string signedByKeyId = RequireNonEmpty(obj.RequireString("signedByKeyId"), "轮换对象.signedByKeyId");
            obj.Finish();
            if (string.Equals(newKeyId, signedByKeyId, StringComparison.Ordinal))
                throw new ContentContractException("轮换对象.newKeyId 必须不同于 signedByKeyId（轮换要换一把 key）");
            ContentPublicKey newKey = ParsePublicKey(newKeyId, newModulus, newExponent);
            return new ContentRotation(epoch, newKeyId, newModulus, newExponent, signedByKeyId, newKey);
        }

        static ContentPublicKey ParsePublicKey(string keyId, string modulusBase64, string exponentBase64)
        {
            byte[] modulus;
            byte[] exponent;
            try
            {
                modulus = Convert.FromBase64String(modulusBase64);
                exponent = Convert.FromBase64String(exponentBase64);
            }
            catch (FormatException e)
            {
                throw new ContentContractException("轮换对象公钥不是合法 base64：" + e.Message);
            }
            if (modulus.Length != ContentSigningContract.RsaModulusBytes)
                throw new ContentContractException(
                    $"轮换对象.newModulus 必须是 {ContentSigningContract.RsaModulusBytes} 字节（RSA-2048），实际 {modulus.Length}");
            if ((modulus[0] & 0x80) == 0)
                throw new ContentContractException("轮换对象.newModulus 最高位不是 1（不是 2048 位 RSA 公钥）");
            if ((modulus[modulus.Length - 1] & 1) == 0)
                throw new ContentContractException("轮换对象.newModulus 是偶数（不是合法 RSA 公钥）");
            if (exponent.Length == 0 || exponent.Length > 8)
                throw new ContentContractException(
                    $"轮换对象.newExponent 必须是 1–8 字节，实际 {exponent.Length}");
            ulong value = 0;
            foreach (byte b in exponent) value = (value << 8) | b;
            if (value < 3 || (value & 1) == 0)
                throw new ContentContractException($"轮换对象.newExponent 必须是 >=3 的奇数，实际 {value}");
            return new ContentPublicKey(keyId, modulus, exponent);
        }

        static int RequireInt(long value, string what)
        {
            if (value < int.MinValue || value > int.MaxValue)
                throw new ContentContractException($"{what} 超出 int 范围：{value}");
            return (int)value;
        }

        static string RequireNonEmpty(string value, string what)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ContentContractException($"{what} 不能为空");
            return value;
        }
    }

    /// <summary>一份已持久化/已取到的轮换对象：精确字节 + detached 签名 + 解析结果。</summary>
    public sealed class ContentRotationRecord
    {
        public ContentRotationRecord(long epoch, byte[] bytes, byte[] signature, ContentRotation rotation)
        {
            Epoch = epoch;
            Bytes = bytes;
            Signature = signature;
            Rotation = rotation;
        }

        public long Epoch { get; }
        public byte[] Bytes { get; }
        public byte[] Signature { get; }
        public ContentRotation Rotation { get; }
    }

    /// <summary>
    /// 从安装包内置公钥出发，沿 `signedByKeyId` 链验证持久化的轮换对象，得到 guard.rotationEpoch 对应的当前公钥。
    /// 链上的每个对象都必须由上一把可信 key 签名；任何缺口、重复/乱序、签名失败都 fail closed。
    /// </summary>
    public static class ContentRotationChain
    {
        /// <param name="rootKey">安装包内置公钥（信任根）。</param>
        /// <param name="targetEpoch">guard.rotationEpoch。</param>
        /// <param name="records">已持久化的轮换对象（顺序不限）。</param>
        /// <param name="key">成功时的当前公钥（keyId == 链尾 key）。</param>
        /// <param name="epoch">成功时的链尾 epoch。</param>
        /// <param name="error">失败原因。</param>
        public static bool TryResolve(ContentPublicKey rootKey, long targetEpoch, IReadOnlyList<ContentRotationRecord> records,
            out ContentPublicKey key, out long epoch, out string error)
        {
            key = null;
            epoch = 0;
            error = null;
            if (rootKey == null)
            {
                error = "no built-in public key (the rotation chain has no root)";
                return false;
            }
            if (targetEpoch == 0)
            {
                key = rootKey;
                return true;
            }
            if (targetEpoch < 0)
            {
                error = $"target rotation epoch {targetEpoch} is negative";
                return false;
            }
            if (records == null || records.Count == 0)
            {
                error = $"guard expects rotation epoch {targetEpoch} but no rotation object is persisted";
                return false;
            }

            key = rootKey;
            var used = new HashSet<long>();
            for (int step = 0; epoch < targetEpoch; step++)
            {
                if (step > records.Count)
                {
                    error = $"rotation chain for epoch {targetEpoch} does not resolve from the built-in key";
                    return false;
                }
                ContentRotationRecord next = null;
                foreach (ContentRotationRecord record in records)
                {
                    if (record?.Rotation == null || used.Contains(record.Epoch)) continue;
                    if (record.Epoch != record.Rotation.Epoch) continue;
                    if (record.Epoch <= epoch) continue;
                    if (!string.Equals(record.Rotation.SignedByKeyId, key.KeyId, StringComparison.Ordinal)) continue;
                    if (next == null || record.Epoch < next.Epoch) next = record;
                }
                if (next == null)
                {
                    error = $"rotation chain is broken after epoch {epoch} (key {key.KeyId})";
                    return false;
                }
                if (next.Epoch > targetEpoch)
                {
                    error = $"rotation object epoch {next.Epoch} skips past the stored epoch {targetEpoch}";
                    return false;
                }
                SignatureVerificationResult verified = IndexVerifier.Verify(next.Bytes, next.Signature, key);
                if (!verified.Ok)
                {
                    error = $"rotation epoch {next.Epoch} signature rejected ({verified.Failure}: {verified.Detail})";
                    return false;
                }
                used.Add(next.Epoch);
                key = next.Rotation.NewKey;
                epoch = next.Epoch;
            }
            return true;
        }
    }
}
