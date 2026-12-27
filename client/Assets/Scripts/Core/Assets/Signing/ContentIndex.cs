using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace JunoFramework.Core.Assets.Signing
{
    /// <summary>签名索引里的一个文件引用（files[] 的一条，或 catalog/appVersion/patchManifest 顶层引用）。</summary>
    public sealed class ContentFileRef
    {
        public ContentFileRef(string file, ContentFileKind kind, long bytes, string sha256)
        {
            File = file;
            Kind = kind;
            Bytes = bytes;
            Sha256 = sha256;
        }

        /// <summary>相对指针目录的文件名/路径；规则见 <see cref="ContentSigningContract.IsValidRelativePath"/>。</summary>
        public string File { get; }

        public ContentFileKind Kind { get; }

        /// <summary>文件长度（字节），不能为负。</summary>
        public long Bytes { get; }

        /// <summary>64 位小写十六进制 SHA-256。</summary>
        public string Sha256 { get; }
    }

    /// <summary>索引解析策略。硬上限是冻结值，不能通过这里放宽；`other` kind 是唯一由发布审计策略决定的例外。</summary>
    public sealed class ContentIndexParseOptions
    {
        /// <summary>发布审计的 allowedKinds 是否明确允许 `other`；默认 false，出现 `other` 即失败。</summary>
        public bool AllowOtherKind { get; set; }
    }

    /// <summary>
    /// 冻结的签名索引。解析顺序固定为：调用方先验签原始字节（<see cref="IndexVerifier"/>），再调用
    /// <see cref="TryParse"/>；这里不做“先解析再验签”。字段规则、files[] 完整清单/排序/重复/路径/大小都在这里检查。
    /// </summary>
    public sealed class ContentIndex
    {
        readonly Dictionary<string, ContentFileRef> _filesByName;

        ContentIndex(int schemaVersion, string algorithm, string product, string channel, string platform, string distribution,
            string installBaseline, long contentGeneration, long sequence, string keyId, string minimumLoaderVersion,
            Version minimumLoaderVersionValue, ContentFileRef catalog, string catalogHash, ContentFileRef appVersion,
            ContentFileRef patchManifest, List<ContentFileRef> files)
        {
            SchemaVersion = schemaVersion;
            Algorithm = algorithm;
            Product = product;
            Channel = channel;
            Platform = platform;
            Distribution = distribution;
            InstallBaseline = installBaseline;
            ContentGeneration = contentGeneration;
            Sequence = sequence;
            KeyId = keyId;
            MinimumLoaderVersion = minimumLoaderVersion;
            MinimumLoaderVersionValue = minimumLoaderVersionValue;
            Catalog = catalog;
            CatalogHash = catalogHash;
            AppVersion = appVersion;
            PatchManifest = patchManifest;
            Files = new ReadOnlyCollection<ContentFileRef>(files);
            _filesByName = new Dictionary<string, ContentFileRef>(files.Count, StringComparer.Ordinal);
            foreach (ContentFileRef file in files) _filesByName.Add(file.File, file);
        }

        public int SchemaVersion { get; }

        /// <summary>固定为 <see cref="ContentSigningContract.Algorithm"/>。</summary>
        public string Algorithm { get; }

        public string Product { get; }

        /// <summary>本期契约要求等于 <see cref="Product"/>（G0-4：渠道值=product id）。</summary>
        public string Channel { get; }

        public string Platform { get; }

        public string Distribution { get; }

        public string InstallBaseline { get; }

        /// <summary>内容/加载器格式代际。</summary>
        public long ContentGeneration { get; }

        /// <summary>发布序号（long），高水位比较由运行时守卫负责。</summary>
        public long Sequence { get; }

        /// <summary>签名身份 key id；与当前可信 key 的比较由运行时负责。</summary>
        public string KeyId { get; }

        /// <summary>原始文本；比较时必须按数值 <see cref="MinimumLoaderVersionValue"/>。</summary>
        public string MinimumLoaderVersion { get; }

        /// <summary>minimumLoaderVersion 的 System.Version 解析结果（不可解析即失败）。</summary>
        public Version MinimumLoaderVersionValue { get; }

        public ContentFileRef Catalog { get; }

        /// <summary>Addressables .hash token 文本；只用于缓存/更新检测，不作完整性证明。</summary>
        public string CatalogHash { get; }

        public ContentFileRef AppVersion { get; }

        public ContentFileRef PatchManifest { get; }

        /// <summary>按文件名 ordinal 升序排列的完整远程文件清单（含 catalog/appVersion/patchManifest 各一次）。</summary>
        public IReadOnlyList<ContentFileRef> Files { get; }

        public bool TryGetFile(string file, out ContentFileRef entry)
        {
            if (file == null)
            {
                entry = null;
                return false;
            }
            return _filesByName.TryGetValue(file, out entry);
        }

        /// <param name="bytes">已验签的索引原始字节。</param>
        /// <param name="index">成功时的索引；失败为 null。</param>
        /// <param name="error">失败原因（中文，带字段路径）。</param>
        public static bool TryParse(byte[] bytes, out ContentIndex index, out string error) =>
            TryParse(bytes, null, out index, out error);

        /// <param name="bytes">已验签的索引原始字节。</param>
        /// <param name="options">`other` kind 策略；null 用默认（不允许 other）。</param>
        /// <param name="index">成功时的索引；失败为 null。</param>
        /// <param name="error">失败原因（中文，带字段路径）。</param>
        public static bool TryParse(byte[] bytes, ContentIndexParseOptions options, out ContentIndex index, out string error)
        {
            index = null;
            error = null;
            try
            {
                if (bytes == null) throw new ContentContractException("签名索引字节为空");
                if (bytes.Length == 0) throw new ContentContractException("签名索引是 0 字节");
                if (bytes.Length > ContentSigningContract.MaxIndexBytes)
                    throw new ContentContractException(
                        $"签名索引 {bytes.Length} 字节，超过上限 {ContentSigningContract.MaxIndexBytes}");
                StrictJsonValue root = StrictJson.Parse(bytes, "签名索引");
                index = Parse(root, options ?? new ContentIndexParseOptions());
                return true;
            }
            catch (ContentContractException e)
            {
                error = e.Message;
                return false;
            }
            catch (Exception e)
            {
                error = "签名索引解析失败：" + e.Message;
                return false;
            }
        }

        static ContentIndex Parse(StrictJsonValue root, ContentIndexParseOptions options)
        {
            var obj = new ContractObject(root, "签名索引");

            int schemaVersion = RequireInt(obj.RequireLong("schemaVersion"), "签名索引.schemaVersion");
            if (schemaVersion != ContentSigningContract.SchemaVersion)
                throw new ContentContractException(
                    $"签名索引.schemaVersion 必须是 {ContentSigningContract.SchemaVersion}，实际 {schemaVersion}");

            string algorithm = RequireNonEmpty(obj.RequireString("algorithm"), "签名索引.algorithm");
            if (!string.Equals(algorithm, ContentSigningContract.Algorithm, StringComparison.Ordinal))
                throw new ContentContractException(
                    $"签名索引.algorithm 必须是 '{ContentSigningContract.Algorithm}'，实际 '{algorithm}'");

            string product = RequireNonEmpty(obj.RequireString("product"), "签名索引.product");
            string channel = RequireNonEmpty(obj.RequireString("channel"), "签名索引.channel");
            if (!string.Equals(channel, product, StringComparison.Ordinal))
                throw new ContentContractException(
                    $"签名索引.channel 必须等于 product（'{product}'），实际 '{channel}'");
            string platform = RequireNonEmpty(obj.RequireString("platform"), "签名索引.platform");
            string distribution = RequireNonEmpty(obj.RequireString("distribution"), "签名索引.distribution");
            string installBaseline = RequireNonEmpty(obj.RequireString("installBaseline"), "签名索引.installBaseline");

            long contentGeneration = obj.RequireLong("contentGeneration");
            if (contentGeneration < 0)
                throw new ContentContractException("签名索引.contentGeneration 不能为负");
            long sequence = obj.RequireLong("sequence");
            if (sequence < 0)
                throw new ContentContractException("签名索引.sequence 不能为负");
            string keyId = RequireNonEmpty(obj.RequireString("keyId"), "签名索引.keyId");

            string minimumLoaderVersion = RequireNonEmpty(obj.RequireString("minimumLoaderVersion"), "签名索引.minimumLoaderVersion");
            if (!Version.TryParse(minimumLoaderVersion, out Version minimumLoaderVersionValue))
                throw new ContentContractException(
                    $"签名索引.minimumLoaderVersion 不是 System.Version：'{minimumLoaderVersion}'");

            ContentFileRef catalog = ParseTopLevelFile(obj.RequireObject("catalog"), "签名索引.catalog", ContentFileKind.Catalog);
            string catalogHash = obj.RequireString("catalogHash");
            if (!ContentSigningContract.IsCatalogHash(catalogHash))
                throw new ContentContractException("签名索引.catalogHash 必须是 32 位小写十六进制");
            ContentFileRef appVersion = ParseTopLevelFile(obj.RequireObject("appVersion"), "签名索引.appVersion",
                ContentFileKind.Version);
            ContentFileRef patchManifest = ParseTopLevelFile(obj.RequireObject("patchManifest"), "签名索引.patchManifest",
                ContentFileKind.Manifest);

            StrictJsonValue filesValue = obj.RequireArray("files");
            obj.Finish();

            if (catalog.File == appVersion.File || catalog.File == patchManifest.File || appVersion.File == patchManifest.File)
                throw new ContentContractException(
                    "签名索引顶层文件引用重复：catalog/appVersion/patchManifest 必须是不同的文件");

            if (filesValue.Items.Count > ContentSigningContract.MaxFiles)
                throw new ContentContractException(
                    $"签名索引.files 有 {filesValue.Items.Count} 条，超过上限 {ContentSigningContract.MaxFiles}");

            var files = new List<ContentFileRef>(filesValue.Items.Count);
            for (int i = 0; i < filesValue.Items.Count; i++)
            {
                ContentFileRef entry = ParseListedFile(filesValue.Items[i], $"签名索引.files[{i}]", options);
                if (files.Count > 0)
                {
                    ContentFileRef previous = files[files.Count - 1];
                    int order = string.CompareOrdinal(previous.File, entry.File);
                    if (order == 0)
                        throw new ContentContractException($"签名索引.files 有重复文件 '{entry.File}'");
                    if (order > 0)
                        throw new ContentContractException(
                            $"签名索引.files 没有按文件名 ordinal 排序：'{previous.File}' 在 '{entry.File}' 之前");
                }
                if (entry.Kind == ContentFileKind.Catalog && entry.File != catalog.File)
                    throw new ContentContractException($"签名索引.files 有多个 catalog 文件：'{entry.File}'");
                if (entry.Kind == ContentFileKind.Version && entry.File != appVersion.File)
                    throw new ContentContractException($"签名索引.files 有多个 version 文件：'{entry.File}'");
                if (entry.Kind == ContentFileKind.Manifest && entry.File != patchManifest.File)
                    throw new ContentContractException($"签名索引.files 有多个 manifest 文件：'{entry.File}'");
                files.Add(entry);
            }

            var byName = new Dictionary<string, ContentFileRef>(files.Count, StringComparer.Ordinal);
            foreach (ContentFileRef file in files) byName.Add(file.File, file);
            CheckListed(byName, catalog, "签名索引.catalog");
            CheckListed(byName, appVersion, "签名索引.appVersion");
            CheckListed(byName, patchManifest, "签名索引.patchManifest");

            return new ContentIndex(schemaVersion, algorithm, product, channel, platform, distribution, installBaseline,
                contentGeneration, sequence, keyId, minimumLoaderVersion, minimumLoaderVersionValue, catalog, catalogHash,
                appVersion, patchManifest, files);
        }

        static ContentFileRef ParseTopLevelFile(StrictJsonValue value, string what, ContentFileKind kind)
        {
            var obj = new ContractObject(value, what);
            string file = obj.RequireString("file");
            long bytes = obj.RequireLong("bytes");
            string sha256 = obj.RequireString("sha256");
            obj.Finish();
            ValidateFile(file, bytes, sha256, what);
            return new ContentFileRef(file, kind, bytes, sha256);
        }

        static ContentFileRef ParseListedFile(StrictJsonValue value, string what, ContentIndexParseOptions options)
        {
            var obj = new ContractObject(value, what);
            string file = obj.RequireString("file");
            string kindText = obj.RequireString("kind");
            long bytes = obj.RequireLong("bytes");
            string sha256 = obj.RequireString("sha256");
            obj.Finish();
            ValidateFile(file, bytes, sha256, what);

            if (!ContentFileKinds.TryParse(kindText, out ContentFileKind kind))
                throw new ContentContractException(
                    $"{what}.kind 不是契约值（catalog|bundle|code|metadata|manifest|version|other）：'{kindText}'");
            if (kind == ContentFileKind.Other && !options.AllowOtherKind)
                throw new ContentContractException(
                    $"{what}.kind 是 'other'，但发布审计的 allowedKinds 没有允许");
            return new ContentFileRef(file, kind, bytes, sha256);
        }

        static void ValidateFile(string file, long bytes, string sha256, string what)
        {
            if (!ContentSigningContract.IsValidRelativePath(file, out string pathError))
                throw new ContentContractException($"{what}.file 非法：{pathError}（'{file}'）");
            if (bytes < 0)
                throw new ContentContractException($"{what}.bytes 不能为负：{bytes}");
            if (!ContentSigningContract.IsSha256Hex(sha256))
                throw new ContentContractException($"{what}.sha256 必须是 64 位小写十六进制");
        }

        static void CheckListed(Dictionary<string, ContentFileRef> byName, ContentFileRef topLevel, string what)
        {
            if (!byName.TryGetValue(topLevel.File, out ContentFileRef listed))
                throw new ContentContractException($"{what} 文件 '{topLevel.File}' 没有出现在 files[] 里");
            if (listed.Kind != topLevel.Kind)
                throw new ContentContractException(
                    $"{what} 的 kind 是 '{ContentFileKinds.ToContractString(topLevel.Kind)}'，" +
                    $"但 files[] 里是 '{ContentFileKinds.ToContractString(listed.Kind)}'");
            if (listed.Bytes != topLevel.Bytes)
                throw new ContentContractException(
                    $"{what} 与 files[] 的 bytes 不一致：{topLevel.Bytes} / {listed.Bytes}");
            if (!string.Equals(listed.Sha256, topLevel.Sha256, StringComparison.Ordinal))
                throw new ContentContractException($"{what} 与 files[] 的 sha256 不一致");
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
