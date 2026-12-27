using System;

namespace JunoFramework.Core.Assets.Signing
{
    /// <summary>
    /// 冻结的发布指针 release.json。字段：schemaVersion、product、platform、index、signature、rotation?；
    /// index/signature/rotation 是相对指针目录的文件名。指针本身不签名，只能引用已签名对象（序号高水位由运行时守卫负责）。
    /// </summary>
    public sealed class ContentPointer
    {
        ContentPointer(int schemaVersion, string product, string platform, string indexFile, string signatureFile,
            string rotationFile)
        {
            SchemaVersion = schemaVersion;
            Product = product;
            Platform = platform;
            IndexFile = indexFile;
            SignatureFile = signatureFile;
            RotationFile = rotationFile;
        }

        public int SchemaVersion { get; }

        public string Product { get; }

        public string Platform { get; }

        /// <summary>签名索引文件名（相对指针目录）。</summary>
        public string IndexFile { get; }

        /// <summary>detached 签名文件名（相对指针目录）。</summary>
        public string SignatureFile { get; }

        /// <summary>`key_rotation_<epoch>.json` 文件名；没有轮换时为 null。</summary>
        public string RotationFile { get; }

        /// <param name="bytes">指针原始字节。</param>
        /// <param name="pointer">成功时的指针；失败为 null。</param>
        /// <param name="error">失败原因（中文，带字段路径）。</param>
        public static bool TryParse(byte[] bytes, out ContentPointer pointer, out string error)
        {
            pointer = null;
            error = null;
            try
            {
                if (bytes == null) throw new ContentContractException("release.json 指针字节为空");
                if (bytes.Length == 0) throw new ContentContractException("release.json 指针是 0 字节");
                if (bytes.Length > ContentSigningContract.MaxPointerBytes)
                    throw new ContentContractException(
                        $"release.json 指针 {bytes.Length} 字节，超过上限 {ContentSigningContract.MaxPointerBytes}");
                StrictJsonValue root = StrictJson.Parse(bytes, "release.json");
                pointer = Parse(root);
                return true;
            }
            catch (ContentContractException e)
            {
                error = e.Message;
                return false;
            }
            catch (Exception e)
            {
                error = "release.json 指针解析失败：" + e.Message;
                return false;
            }
        }

        static ContentPointer Parse(StrictJsonValue root)
        {
            var obj = new ContractObject(root, "release.json");
            int schemaVersion = RequireInt(obj.RequireLong("schemaVersion"), "release.json.schemaVersion");
            if (schemaVersion != ContentSigningContract.SchemaVersion)
                throw new ContentContractException(
                    $"release.json.schemaVersion 必须是 {ContentSigningContract.SchemaVersion}，实际 {schemaVersion}");

            string product = RequireNonEmpty(obj.RequireString("product"), "release.json.product");
            string platform = RequireNonEmpty(obj.RequireString("platform"), "release.json.platform");
            string indexFile = RequireFileName(obj.RequireString("index"), "release.json.index");
            string signatureFile = RequireFileName(obj.RequireString("signature"), "release.json.signature");
            string rotationFile = obj.OptionalString("rotation");
            if (rotationFile != null)
            {
                rotationFile = RequireFileName(rotationFile, "release.json.rotation");
                if (!IsRotationFileName(rotationFile))
                    throw new ContentContractException(
                        $"release.json.rotation 必须是 key_rotation_<epoch>.json（epoch 为正整数）：'{rotationFile}'");
            }
            obj.Finish();
            return new ContentPointer(schemaVersion, product, platform, indexFile, signatureFile, rotationFile);
        }

        static string RequireFileName(string value, string what)
        {
            if (string.IsNullOrEmpty(value)) throw new ContentContractException($"{what} 不能为空");
            if (!ContentSigningContract.IsValidRelativePath(value, out string pathError))
                throw new ContentContractException($"{what} 非法：{pathError}（'{value}'）");
            // index/signature/rotation 是相对指针目录的文件名，不是相对路径；files[] 才允许子目录。
            if (value.IndexOf('/') >= 0)
                throw new ContentContractException($"{what} 必须是文件名（不能包含 '/'）（'{value}'）");
            return value;
        }

        /// <summary>轮换对象文件名：key_rotation_&lt;epoch&gt;.json，epoch 为正整数且没有前导 0。</summary>
        public static bool IsRotationFileName(string value)
        {
            const string prefix = "key_rotation_";
            const string suffix = ".json";
            if (value == null || !value.StartsWith(prefix, StringComparison.Ordinal) ||
                !value.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            int length = value.Length - prefix.Length - suffix.Length;
            if (length <= 0) return false;
            if (value[prefix.Length] == '0') return false;
            long epoch = 0;
            for (int i = prefix.Length; i < prefix.Length + length; i++)
            {
                char c = value[i];
                if (c < '0' || c > '9') return false;
                if (epoch > (long.MaxValue - (c - '0')) / 10) return false;
                epoch = epoch * 10 + (c - '0');
            }
            return epoch > 0;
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
}
