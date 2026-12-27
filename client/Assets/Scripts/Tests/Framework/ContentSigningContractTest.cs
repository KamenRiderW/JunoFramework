using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using JunoFramework.Core.Assets.Signing;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 签名索引/指针契约与 detached 验签的测试：已知好签名索引、1 字节篡改、错 key、截断/超长、重复/非法路径。
    /// 这不是冒烟套件的一组（不注册到 TestSuiteRegistry），所以现有 smoke 计数不变；
    /// 在 Editor 里直接调 <see cref="Run"/>（证据 raw 写到 TestOutput/content-protection/01）。
    /// 测试数据全部在内存里构造，只有证据文件落到 TestOutput（不进 git）。
    /// </summary>
    public static class ContentSigningContractTest
    {
        const string Tag = "[ContentSigningTest]";
        const string EvidenceFolder = "TestOutput/content-protection/01";

        // 已知好向量由 TestOutput/content-protection/01/make_vectors.py 用测试密钥签名；
        // 测试按同样的字段顺序重建索引字节，SHA 对不上就说明向量/构造器漂移了。
        const string KnownIndexSha256 = "dbc88b1b96dd181964677de63e686173c4ad99caec85ca309a64e661b54d1a9d";
        const string KnownSignatureBase64 =
            "E+FBbN00PDbQnOrHVB/G5tZ/KHToD+TQol4ZK/coElF2JlqVYizqhB4SYot8ybWTzBHpXABwpFcABZVw2/d71YGotBeFAKEkOgrMtrKGt3x8p+Gmoo0kJGD8tcETjw3v/PDO63qoDEvBUwZ+onlAYJ2GCEMhg9PnzSldHvA4FbY/O3smZ8w+u8nahHNOYO9hxzuEsdeqIaIt/keyIjzkSHUQ633mMeh+aDGL+8PhgM6CSCnZcNZGE+Nttw7OJDNkrJCbBQHG6c7Wxgy+s9fiV52zTVlKMNdyVqVYSEqC/ceXH1vfcMygAHX7eva/nMjSZgMoAdA43kFLn37Plhmhfg==";
        const string Key1ModulusBase64 =
            "lbwQukYtAnZ8zk+nzhoXWI82NPlcgfeaCJBnlJ2uL8qBC0rX2AjeKrApGJzCs+aNG2EVY51iuz6oyqc31ppu948SIXnaHndV" +
            "M49ddCz0tNEO9mSlK8n1NBa77CnE/ambhyGsE0dcBI6xN+DgV0a/DzH48dv74WrOsK2SvQy1eJlDmJQpEuQrBxNFW+psn6gU" +
            "H/8UxcmXrVWenjeBE3COwqY8T2KGkTgf6SXedUjVW10EYYT5L5EA4Tl4FsCdUW0WztXiUfVvRlNXag70Tz+CaEkvOza7rztT" +
            "G1csx57r3Il95i7azSE5LSxxMCgrjr8MmWKz8VkDMOSaA9pbENs8gQ==";
        const string Key2ModulusBase64 =
            "1eF59ks212xnPYMZurZebwp58PjJNW+Y8uxXRj1BZceW1Mn6UAce8bigZr3xS1GQJTWztCNsDPDx7XswFmfq45NM1rDoG64C" +
            "nuLogp0RScnXymmdPi1909tht3IK2MpOPwQcwGcnBbGyzel3PY1aD9FzrTJPngmTrGOLEua7XCGP6iqZAISumE8dyzgVU6o6" +
            "BDq1Zusa6RZLNANAAdlq1TwBDn8vt6svxyVxONBA6cymYGTBzhBXr5pnWNB5zac+wdigzsE34r2UDP0KTWadVCPXznGqCxtt" +
            "7UcMprV9P6XrVNkt38qzg3PkZw5Meh4+E/E8lEWjNirs+pH659OTew==";
        const string ExponentBase64 = "AQAB";

        static readonly List<string> Lines = new List<string>();
        static int _pass;
        static int _fail;

        static readonly string[] KnownFileNames =
        {
            "app_version.json",
            "bundle_a.bundle",
            "catalog_0.1.0.json",
            "code_patch.bundle",
            "patch_manifest.json",
            "shared_assets.bundle",
        };

        static readonly string[] KnownFileKinds =
        {
            "version",
            "bundle",
            "catalog",
            "code",
            "manifest",
            "bundle",
        };

        /// <summary>跑全部契约/验签检查；返回汇总行，raw 在 TestOutput/content-protection/01/editor-test.log。</summary>
        public static string Run()
        {
            Lines.Clear();
            _pass = 0;
            _fail = 0;
            try
            {
                RunAll();
                WriteEvidenceFiles();
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            Lines.Add(summary);
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);

            try
            {
                string root = EvidenceRoot();
                Directory.CreateDirectory(root);
                File.WriteAllText(Path.Combine(root, "editor-test.log"), string.Join("\n", Lines) + "\n",
                    new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: 写 {EvidenceFolder}/editor-test.log 失败：{e.Message}");
            }
            return summary;
        }

        static void RunAll()
        {
            ContractConstants();
            ContractPrimitives();

            string indexText = BuildKnownGoodIndex();
            byte[] indexBytes = Utf8(indexText);
            byte[] signature = Convert.FromBase64String(KnownSignatureBase64);
            ContentPublicKey key1 = CreateKey("contract-test-1", Key1ModulusBase64);
            ContentPublicKey key2 = CreateKey("contract-test-2", Key2ModulusBase64);

            ValidVector(indexText, indexBytes, signature, key1);
            SignatureNegatives(indexText, indexBytes, signature, key1, key2);
            IndexParseNegatives(indexText, indexBytes);
            PointerTests();
        }

        // ---------------------------------------------------------------- contract constants/primitives

        static void ContractConstants()
        {
            Check(ContentSigningContract.SchemaVersion == 1, "常量：schemaVersion=1");
            Check(ContentSigningContract.Algorithm == "RSA-2048-SHA-256-PKCS1v15", "常量：algorithm 固定 id");
            Check(ContentSigningContract.MaxPointerBytes == 64 * 1024, "常量：release.json ≤ 64 KiB");
            Check(ContentSigningContract.MaxIndexBytes == 16 * 1024 * 1024, "常量：索引 ≤ 16 MiB");
            Check(ContentSigningContract.MaxSignatureBytes == 16 * 1024, "常量：.sig ≤ 16 KiB");
            Check(ContentSigningContract.MaxFiles == 20000, "常量：files[] ≤ 20,000");
            Check(ContentSigningContract.MaxPathLength == 512, "常量：单个路径 ≤ 512 字符");
            Check(ContentSigningContract.RsaModulusBytes == 256 && ContentSigningContract.RsaSignatureBytes == 256,
                "常量：RSA-2048 modulus/签名 256 字节");
        }

        static void ContractPrimitives()
        {
            bool kindsOk = true;
            foreach (ContentFileKind kind in Enum.GetValues(typeof(ContentFileKind)))
            {
                string text = ContentFileKinds.ToContractString(kind);
                if (!ContentFileKinds.TryParse(text, out ContentFileKind parsed) || parsed != kind) kindsOk = false;
            }
            Check(kindsOk, "kind 七个契约值往返一致");
            Check(!ContentFileKinds.TryParse("Bundle", out _), "kind 区分大小写（Bundle 拒绝）");
            Check(!ContentFileKinds.TryParse("exe", out _), "kind 封闭枚举（exe 拒绝）");

            Check(IsValidPath("bundle.bundle") && IsValidPath("dir/bundle.bundle") && IsValidPath("a/b/c.bundle"),
                "路径：普通相对路径接受");
            Check(!IsValidPath("") && !IsValidPath("../bundle.bundle") && !IsValidPath("dir/../bundle.bundle"),
                "路径：空/.. 拒绝");
            Check(!IsValidPath("/abs.bundle") && !IsValidPath("C:/abs.bundle") && !IsValidPath("dir\\bundle.bundle"),
                "路径：绝对路径/反斜杠拒绝");
            Check(!IsValidPath("dir//bundle.bundle") && !IsValidPath("./bundle.bundle") && !IsValidPath(new string('a', 513)),
                "路径：空段/./超长拒绝");
            bool path512 = ContentSigningContract.IsValidRelativePath(
                new string('a', ContentSigningContract.MaxPathLength), out string path512Error);
            bool path513 = ContentSigningContract.IsValidRelativePath(
                new string('a', ContentSigningContract.MaxPathLength + 1), out string path513Error);
            Check(path512 && string.IsNullOrEmpty(path512Error) && !path513 && path513Error != null &&
                  path513Error.IndexOf("超过 512 字符", StringComparison.Ordinal) >= 0,
                "路径边界：512 字符接受、513 拒绝（超过 512 字符）");

            Check(ContentSigningContract.IsSha256Hex(new string('a', 64)), "sha256：64 位小写 hex 接受");
            Check(!ContentSigningContract.IsSha256Hex(new string('A', 64)) &&
                  !ContentSigningContract.IsSha256Hex(new string('a', 63)), "sha256：大写/短 hex 拒绝");
            Check(ContentSigningContract.IsCatalogHash("0123456789abcdef0123456789abcdef"), "catalogHash：32 位小写 hex 接受");
            Check(!ContentSigningContract.IsCatalogHash("0123456789abcdef0123456789abcde") &&
                  !ContentSigningContract.IsCatalogHash("0123456789ABCDEF0123456789ABCDEF"), "catalogHash：短/大写拒绝");

            Check(ContentPointer.IsRotationFileName("key_rotation_1.json") &&
                  ContentPointer.IsRotationFileName("key_rotation_10.json"), "rotation 文件名：正数 epoch 接受");
            Check(!ContentPointer.IsRotationFileName("key_rotation_0.json") &&
                  !ContentPointer.IsRotationFileName("key_rotation_02.json") &&
                  !ContentPointer.IsRotationFileName("key_rotation_.json") &&
                  !ContentPointer.IsRotationFileName("rotation.json"), "rotation 文件名：0/前导 0/空/无前缀拒绝");
        }

        // ---------------------------------------------------------------- known-good vector

        static void ValidVector(string indexText, byte[] indexBytes, byte[] signature, ContentPublicKey key1)
        {
            string actualSha = Sha256Hex(indexBytes);
            Check(actualSha == KnownIndexSha256,
                $"构造的索引 SHA-256 等于已知向量（{actualSha}）");
            Check(indexBytes.Length == 1531, $"已知向量索引长度 1531 字节（实际 {indexBytes.Length}）");
            Check(indexText.EndsWith("\n", StringComparison.Ordinal), "已知向量保留末尾换行（签名的精确字节）");

            SignatureVerificationResult verify = IndexVerifier.Verify(indexBytes, signature, key1);
            Check(verify.Ok, "已知好索引：test-key-1 验签通过" + (verify.Ok ? "" : $"（{verify.Failure}: {verify.Detail}）"));

            bool parsed = ContentIndex.TryParse(indexBytes, out ContentIndex index, out string parseError);
            Check(parsed && index != null, "已知好索引：验签后解析成功" + (parsed ? "" : "（" + parseError + "）"));
            if (!parsed) return;

            Check(index.SchemaVersion == 1 && index.Algorithm == ContentSigningContract.Algorithm, "字段：schemaVersion/algorithm");
            Check(index.Product == "online-windows" && index.Channel == index.Product &&
                  index.Platform == "StandaloneWindows64" && index.Distribution == "Web" &&
                  index.InstallBaseline == "0.1.0", "字段：product/channel/platform/distribution/installBaseline");
            Check(index.ContentGeneration == 1 && index.Sequence == 7, "字段：contentGeneration/sequence");
            Check(index.KeyId == "contract-test-1" && index.MinimumLoaderVersion == "0.1.0" &&
                  index.MinimumLoaderVersionValue.Equals(new Version(0, 1, 0)), "字段：keyId/minimumLoaderVersion");
            Check(index.Catalog.File == "catalog_0.1.0.json" && index.Catalog.Kind == ContentFileKind.Catalog,
                "顶层 catalog 引用");
            Check(index.AppVersion.File == "app_version.json" && index.AppVersion.Kind == ContentFileKind.Version,
                "顶层 appVersion 引用");
            Check(index.PatchManifest.File == "patch_manifest.json" && index.PatchManifest.Kind == ContentFileKind.Manifest,
                "顶层 patchManifest 引用");
            Check(index.CatalogHash == "0123456789abcdef0123456789abcdef", "字段：catalogHash");
            Check(index.Files.Count == 6 && FilesAreSorted(index.Files), "files[]：6 条且按文件名 ordinal 排序");
            Check(index.TryGetFile("bundle_a.bundle", out ContentFileRef bundle) &&
                  bundle.Kind == ContentFileKind.Bundle && bundle.Bytes == 17 &&
                  !index.TryGetFile("missing.bundle", out _), "TryGetFile 正反例");
            Check(IndexReferencesRealBytes(index), "files[] 的 bytes/sha256 与真实内容字节一致");
        }

        static bool IndexReferencesRealBytes(ContentIndex index)
        {
            bool all = true;
            foreach (ContentFileRef entry in index.Files)
            {
                byte[] content = ContentFor(entry.File);
                if (content == null || content.Length != entry.Bytes || Sha256Hex(content) != entry.Sha256)
                {
                    Debug.LogError($"{Tag} FAIL: files[] 内容不一致 {entry.File}");
                    all = false;
                }
            }
            return all;
        }

        // ---------------------------------------------------------------- signature negatives

        static void SignatureNegatives(string indexText, byte[] indexBytes, byte[] signature, ContentPublicKey key1,
            ContentPublicKey key2)
        {
            byte[] tamperedIndex = Utf8(ReplaceOne(indexText, "\"sequence\":7", "\"sequence\":8"));
            SignatureVerificationResult tamperedIndexResult = IndexVerifier.Verify(tamperedIndex, signature, key1);
            Check(!tamperedIndexResult.Ok && tamperedIndexResult.Failure == SignatureVerificationFailure.InvalidSignature &&
                  CountDifferences(tamperedIndex, indexBytes) == 1,
                "索引改 1 字节（sequence 7→8，差异 1 字节）：验签拒绝");
            Check(ContentIndex.TryParse(tamperedIndex, out ContentIndex tamperedParsed, out _) &&
                  tamperedParsed.Sequence == 8, "改过的索引本身仍是合法 JSON（证明只有验签能拦 payload 改动）");

            byte[] tamperedSignature = (byte[])signature.Clone();
            tamperedSignature[0] ^= 0x01;
            SignatureVerificationResult tamperedSignatureResult = IndexVerifier.Verify(indexBytes, tamperedSignature, key1);
            Check(!tamperedSignatureResult.Ok && tamperedSignatureResult.Failure == SignatureVerificationFailure.InvalidSignature &&
                  CountDifferences(tamperedSignature, signature) == 1,
                "签名改 1 字节（差异 1 字节）：验签拒绝");

            SignatureVerificationResult wrongKey = IndexVerifier.Verify(indexBytes, signature, key2);
            Check(!wrongKey.Ok && wrongKey.Failure == SignatureVerificationFailure.InvalidSignature,
                "错 key（test-key-2）验签拒绝");

            byte[] tamperedModulus = (byte[])key1.Modulus.Clone();
            tamperedModulus[tamperedModulus.Length - 1] ^= 0x01;
            SignatureVerificationResult tamperedKey =
                IndexVerifier.Verify(indexBytes, signature, new ContentPublicKey("contract-test-1", tamperedModulus, key1.Exponent));
            Check(!tamperedKey.Ok && tamperedKey.Failure == SignatureVerificationFailure.InvalidSignature,
                "公钥 modulus 改 1 字节：验签拒绝（InvalidSignature）");

            byte[] evenModulus = (byte[])key1.Modulus.Clone();
            evenModulus[evenModulus.Length - 1] &= 0xFE;
            SignatureVerificationResult evenModulusResult =
                IndexVerifier.Verify(indexBytes, signature, new ContentPublicKey("contract-test-1", evenModulus, key1.Exponent));
            // 没有要求 modulus 奇偶校验；模数为偶数时实现按验签不通过处理（不是 PublicKeyInvalid）。
            // 公钥合法性/构建期配置检查归构建期 SIGN-CONFIG；这里只锁定当前失败分类。
            Check(!evenModulusResult.Ok && evenModulusResult.Failure == SignatureVerificationFailure.InvalidSignature,
                "公钥 modulus 为偶数：验签拒绝（InvalidSignature；公钥合法性归构建期 SIGN-CONFIG 检查）");

            SignatureVerificationResult truncated =
                IndexVerifier.Verify(indexBytes, new byte[ContentSigningContract.RsaSignatureBytes - 1], key1);
            Check(!truncated.Ok && truncated.Failure == SignatureVerificationFailure.SignatureLength,
                "截断签名（255 字节）：拒绝");
            SignatureVerificationResult emptySig = IndexVerifier.Verify(indexBytes, new byte[0], key1);
            Check(!emptySig.Ok && emptySig.Failure == SignatureVerificationFailure.SignatureLength, "空签名：拒绝");
            byte[] trailingZeroSignature = new byte[ContentSigningContract.RsaSignatureBytes + 1];
            Buffer.BlockCopy(signature, 0, trailingZeroSignature, 0, signature.Length);
            SignatureVerificationResult trailingZero =
                IndexVerifier.Verify(indexBytes, trailingZeroSignature, key1);
            Check(!trailingZero.Ok && trailingZero.Failure == SignatureVerificationFailure.SignatureLength,
                "257 字节签名（有效 256 + 尾随 0）：SignatureLength 拒绝");
            Check(signature.Length == ContentSigningContract.RsaSignatureBytes &&
                  IndexVerifier.Verify(indexBytes, signature, key1).Ok,
                "256 字节签名边界：有效签名通过");
            SignatureVerificationResult oversizedSig =
                IndexVerifier.Verify(indexBytes, new byte[ContentSigningContract.MaxSignatureBytes + 1], key1);
            Check(!oversizedSig.Ok && oversizedSig.Failure == SignatureVerificationFailure.SignatureTooLarge,
                "超长签名（> 16 KiB）：拒绝");
            SignatureVerificationResult oversizedIndex =
                IndexVerifier.Verify(new byte[ContentSigningContract.MaxIndexBytes + 1], signature, key1);
            Check(!oversizedIndex.Ok && oversizedIndex.Failure == SignatureVerificationFailure.IndexTooLarge,
                "超长索引（> 16 MiB）：拒绝");
            SignatureVerificationResult nullInput = IndexVerifier.Verify(null, null, null);
            Check(!nullInput.Ok && nullInput.Failure == SignatureVerificationFailure.MissingInput, "空输入：拒绝");
            SignatureVerificationResult emptyIndex = IndexVerifier.Verify(new byte[0], signature, key1);
            Check(!emptyIndex.Ok && emptyIndex.Failure == SignatureVerificationFailure.MissingInput, "空索引：拒绝");

            SignatureVerificationResult shortModulus = IndexVerifier.Verify(indexBytes, signature,
                new ContentPublicKey("k", new byte[128], new byte[] { 1, 0, 1 }));
            Check(!shortModulus.Ok && shortModulus.Failure == SignatureVerificationFailure.PublicKeyInvalid,
                "modulus 不是 256 字节：PublicKeyInvalid");
            SignatureVerificationResult evenExponent = IndexVerifier.Verify(indexBytes, signature,
                new ContentPublicKey("k", key1.Modulus, new byte[] { 2 }));
            Check(!evenExponent.Ok && evenExponent.Failure == SignatureVerificationFailure.PublicKeyInvalid,
                "exponent 不是奇数：PublicKeyInvalid");
            Check(!ContentPublicKey.TryFromBase64("k", "***", ExponentBase64, out _, out _), "公钥非法 base64：拒绝");
            Check(ContentPublicKey.TryFromBase64("contract-test-1", Key1ModulusBase64, ExponentBase64,
                      out ContentPublicKey roundTrip, out _) &&
                  roundTrip.Modulus.Length == ContentSigningContract.RsaModulusBytes &&
                  roundTrip.Exponent.Length == 3, "公钥 base64 往返：256 字节 modulus + 3 字节 exponent");
        }

        // ---------------------------------------------------------------- index parse negatives

        static void IndexParseNegatives(string indexText, byte[] indexBytes)
        {
            byte[] catalogContent = ContentFor("catalog_0.1.0.json");
            byte[] appVersionContent = ContentFor("app_version.json");
            string catalogSha = Sha256Hex(catalogContent);
            string catalogEntry = ListedFileJson("catalog_0.1.0.json", "catalog", catalogContent);
            string firstEntry = ListedFileJson("app_version.json", "version", appVersionContent);
            string secondEntry = ListedFileJson("bundle_a.bundle", "bundle", ContentFor("bundle_a.bundle"));

            byte[] bom = new byte[indexBytes.Length + 3];
            bom[0] = 0xEF;
            bom[1] = 0xBB;
            bom[2] = 0xBF;
            Buffer.BlockCopy(indexBytes, 0, bom, 3, indexBytes.Length);
            CheckIndexBytesRejected("索引带 UTF-8 BOM：拒绝", bom, "BOM");
            CheckIndexBytesRejected("索引被截断（一半）：拒绝", Slice(indexBytes, 0, indexBytes.Length / 2), "JSON 非法");
            CheckIndexBytesRejected("索引是 0 字节：拒绝", new byte[0], "0 字节");
            CheckIndexBytesRejected("超长头/索引（> 16 MiB）：拒绝",
                new byte[ContentSigningContract.MaxIndexBytes + 1], "超过上限");
            CheckIndexBytesRejected("索引后面有尾随内容：拒绝", Utf8(indexText + "x"), "多余内容");

            byte[] invalidUtf8 = (byte[])indexBytes.Clone();
            int productAt = IndexOfBytes(invalidUtf8, Encoding.ASCII.GetBytes("online-windows"));
            if (productAt < 0) throw new InvalidOperationException("测试夹具里找不到 product 文本");
            invalidUtf8[productAt] = 0xFF;
            CheckIndexBytesRejected("索引字符串里有非法 UTF-8：拒绝", invalidUtf8, "UTF-8");

            ExpectIndexRejected("重复 JSON 键：拒绝",
                ReplaceOne(indexText, "\"sequence\":7", "\"sequence\":7,\"sequence\":8"), "重复的键");
            ExpectIndexRejected("未知顶层字段 header：拒绝",
                ReplaceOne(indexText, ",\"files\":[", ",\"header\":{},\"files\":["), "未知字段 'header'");
            ExpectIndexRejected("schemaVersion 不是 1：拒绝",
                ReplaceOne(indexText, "\"schemaVersion\":1", "\"schemaVersion\":2"), "schemaVersion");
            ExpectIndexRejected("algorithm 不对：拒绝",
                ReplaceOne(indexText, "\"algorithm\":\"RSA-2048-SHA-256-PKCS1v15\"", "\"algorithm\":\"RSA-2048-SHA-1\""),
                "algorithm");
            ExpectIndexRejected("channel 不等于 product：拒绝",
                ReplaceOne(indexText, "\"channel\":\"online-windows\"", "\"channel\":\"other\""), "channel");
            ExpectIndexRejected("product 为空：拒绝",
                ReplaceOne(indexText, "\"product\":\"online-windows\"", "\"product\":\"\""), "product 不能为空");
            ExpectIndexRejected("distribution 为空：拒绝",
                ReplaceOne(indexText, "\"distribution\":\"Web\"", "\"distribution\":\"\""), "distribution 不能为空");
            ExpectIndexRejected("minimumLoaderVersion 不能解析：拒绝",
                ReplaceOne(indexText, "\"minimumLoaderVersion\":\"0.1.0\"", "\"minimumLoaderVersion\":\"abc\""),
                "minimumLoaderVersion");
            ExpectIndexRejected("contentGeneration 为负：拒绝",
                ReplaceOne(indexText, "\"contentGeneration\":1", "\"contentGeneration\":-1"), "contentGeneration 不能为负");
            ExpectIndexRejected("sequence 为负：拒绝",
                ReplaceOne(indexText, "\"sequence\":7", "\"sequence\":-1"), "sequence 不能为负");
            bool longSequence = ContentIndex.TryParse(
                Utf8(ReplaceOne(indexText, "\"sequence\":7", "\"sequence\":9223372036854775807")),
                out ContentIndex longSequenceIndex, out string longSequenceError);
            Check(longSequence && longSequenceIndex != null && longSequenceIndex.Sequence == long.MaxValue,
                "sequence 是 long（9223372036854775807 接受）" + (longSequence ? "" : "（" + longSequenceError + "）"));
            ExpectIndexRejected("sequence 超出 long：拒绝",
                ReplaceOne(indexText, "\"sequence\":7", "\"sequence\":9223372036854775808"), "超出范围");
            ExpectIndexRejected("catalog.bytes 为负：拒绝",
                ReplaceOne(indexText, "\"catalog\":{\"file\":\"catalog_0.1.0.json\",\"bytes\":39",
                    "\"catalog\":{\"file\":\"catalog_0.1.0.json\",\"bytes\":-1"), "不能为负");
            ExpectIndexRejected("catalog.bytes 是小数：拒绝",
                ReplaceOne(indexText, "\"catalog\":{\"file\":\"catalog_0.1.0.json\",\"bytes\":39",
                    "\"catalog\":{\"file\":\"catalog_0.1.0.json\",\"bytes\":1.5"), "只接受十进制整数");
            ExpectIndexRejected("catalog.sha256 长度不对：拒绝",
                ReplaceOccurrence(indexText, catalogSha, catalogSha.Substring(0, 63), 0), "sha256");
            ExpectIndexRejected("catalog.sha256 大写：拒绝",
                ReplaceOccurrence(indexText, catalogSha, catalogSha.ToUpperInvariant(), 0), "sha256");
            ExpectIndexRejected("catalogHash 长度不对：拒绝",
                ReplaceOne(indexText, "\"catalogHash\":\"0123456789abcdef0123456789abcdef\"",
                    "\"catalogHash\":\"0123456789abcdef0123456789abcde\""), "catalogHash");

            ExpectIndexRejected("files[] 有重复文件：拒绝",
                ReplaceOne(indexText, "\"files\":[" + firstEntry, "\"files\":[" + firstEntry + "," + firstEntry),
                "重复文件");
            ExpectIndexRejected("files[] 缺 catalog：拒绝",
                ReplaceOne(indexText, "," + catalogEntry, ""), "没有出现在 files[]");
            string appVersionEntry = ListedFileJson("app_version.json", "version", appVersionContent);
            ExpectIndexRejected("files[] 缺 appVersion：拒绝",
                ReplaceOne(indexText, appVersionEntry + ",", ""), "没有出现在 files[]");
            string patchManifestEntry = ListedFileJson("patch_manifest.json", "manifest", ContentFor("patch_manifest.json"));
            ExpectIndexRejected("files[] 缺 patchManifest：拒绝",
                ReplaceOne(indexText, "," + patchManifestEntry, ""), "没有出现在 files[]");
            ExpectIndexRejected("files[] 没有按 ordinal 排序：拒绝",
                ReplaceOne(indexText, "\"files\":[" + firstEntry + "," + secondEntry,
                    "\"files\":[" + secondEntry + "," + firstEntry), "ordinal 排序");
            ExpectIndexRejected("顶层 catalog 与 files[] bytes 不一致：拒绝",
                ReplaceOne(indexText, "\"kind\":\"catalog\",\"bytes\":39", "\"kind\":\"catalog\",\"bytes\":40"),
                "bytes 不一致");
            ExpectIndexRejected("顶层 catalog 与 files[] sha256 不一致：拒绝",
                ReplaceOne(indexText, "\"kind\":\"catalog\",\"bytes\":39,\"sha256\":\"" + catalogSha + "\"",
                    "\"kind\":\"catalog\",\"bytes\":39,\"sha256\":\"" + new string('0', 64) + "\""),
                "sha256 不一致");
            ExpectIndexRejected("顶层 catalog 与 files[] kind 不一致：拒绝",
                ReplaceOne(indexText, "\"kind\":\"catalog\"", "\"kind\":\"bundle\""), "kind");
            ExpectIndexRejected("顶层 catalog 有未知字段：拒绝",
                ReplaceOne(indexText, "\"catalog\":{\"file\":\"catalog_0.1.0.json\"",
                    "\"catalog\":{\"x\":1,\"file\":\"catalog_0.1.0.json\""), "未知字段");
            ExpectIndexRejected("files[] 条目的 bytes 为负：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\",\"bytes\":17",
                    "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\",\"bytes\":-1"), "不能为负");
            ExpectIndexRejected("files[] 多出第二个 catalog 文件：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\"",
                    "\"file\":\"bundle_a.bundle\",\"kind\":\"catalog\""), "多个 catalog");
            ExpectIndexRejected("catalog/appVersion 指向同一文件：拒绝",
                ReplaceOne(indexText, "\"appVersion\":{\"file\":\"app_version.json\"",
                    "\"appVersion\":{\"file\":\"catalog_0.1.0.json\""), "顶层文件引用重复");

            ExpectIndexRejected("路径有 ..：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\"", "\"file\":\"../bundle_a.bundle\""), "路径");
            ExpectIndexRejected("路径是绝对路径：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\"", "\"file\":\"/bundle_a.bundle\""), "路径");
            ExpectIndexRejected("路径有反斜杠：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\"", "\"file\":\"sub\\\\bundle_a.bundle\""), "路径");
            ExpectIndexRejected("路径超过 512 字符：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\"",
                    "\"file\":\"" + new string('a', 513) + "\""), "路径");
            ExpectIndexRejected("kind 不是契约值：拒绝",
                ReplaceOccurrence(indexText, "\"kind\":\"bundle\"", "\"kind\":\"exe\"", 0), "kind 不是契约值");

            string otherText = ReplaceOccurrence(indexText, "\"kind\":\"bundle\"", "\"kind\":\"other\"", 0);
            ExpectIndexRejected("other kind 默认拒绝：拒绝", otherText, "allowedKinds");
            bool otherAccepted = ContentIndex.TryParse(Utf8(otherText), new ContentIndexParseOptions { AllowOtherKind = true },
                out ContentIndex otherIndex, out string otherError);
            Check(otherAccepted && otherIndex != null &&
                  otherIndex.TryGetFile("bundle_a.bundle", out ContentFileRef otherFile) &&
                  otherFile.Kind == ContentFileKind.Other,
                "other kind 在 allowedKinds 策略下接受" + (otherAccepted ? "" : "（" + otherError + "）"));

            ExpectIndexRejected("files[] 条目有未知字段：拒绝",
                ReplaceOne(indexText, "\"files\":[" + firstEntry,
                    "\"files\":[" + firstEntry.Substring(0, firstEntry.Length - 1) + ",\"x\":1}"), "未知字段");
            ExpectIndexRejected("files[] 条目不是对象：拒绝",
                ReplaceOne(indexText, "\"files\":[" + firstEntry, "\"files\":[0"), "必须是 JSON 对象");
            ExpectIndexRejected("files[] 为空：拒绝", ReplaceFilesArray(indexText, ""), "没有出现在 files[]");
            ExpectIndexRejected("files[] 超过 20,000 条：拒绝",
                ReplaceFilesArray(indexText, JoinNumbers(ContentSigningContract.MaxFiles + 1)), "超过上限");
            ExpectIndexRejected("索引根不是对象：拒绝", "[]\n", "必须是 JSON 对象");

            string[] requiredTopLevel =
            {
                "schemaVersion", "algorithm", "product", "channel", "platform", "distribution", "installBaseline",
                "contentGeneration", "sequence", "keyId", "minimumLoaderVersion", "catalog", "catalogHash",
                "appVersion", "patchManifest", "files",
            };
            foreach (string field in requiredTopLevel)
                ExpectIndexRejected("索引缺必填字段 " + field + "：拒绝", BuildIndexWithoutPart(field), "缺少字段");
            ExpectIndexRejected("catalog 缺必填字段 file：拒绝",
                ReplaceOne(indexText, "\"catalog\":{\"file\":\"catalog_0.1.0.json\",", "\"catalog\":{"),
                "缺少字段");
            ExpectIndexRejected("catalog 缺必填字段 bytes：拒绝",
                ReplaceOne(indexText, "\"catalog\":{\"file\":\"catalog_0.1.0.json\",\"bytes\":39,",
                    "\"catalog\":{\"file\":\"catalog_0.1.0.json\","), "缺少字段");
            ExpectIndexRejected("catalog 缺必填字段 sha256：拒绝",
                ReplaceOccurrence(indexText, ",\"sha256\":\"" + catalogSha + "\"", "", 0), "缺少字段");
            string bundleSha = Sha256Hex(ContentFor("bundle_a.bundle"));
            ExpectIndexRejected("files[] 条目缺必填字段 kind：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\",",
                    "\"file\":\"bundle_a.bundle\","), "缺少字段");
            ExpectIndexRejected("files[] 条目缺必填字段 bytes：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\",\"bytes\":17,",
                    "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\","), "缺少字段");
            ExpectIndexRejected("files[] 条目缺必填字段 sha256：拒绝",
                ReplaceOne(indexText, ",\"sha256\":\"" + bundleSha + "\"", ""), "缺少字段");
            ExpectIndexRejected("files[] 多出第二个 version 文件：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\"",
                    "\"file\":\"bundle_a.bundle\",\"kind\":\"version\""), "多个 version 文件");
            ExpectIndexRejected("files[] 多出第二个 manifest 文件：拒绝",
                ReplaceOne(indexText, "\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\"",
                    "\"file\":\"bundle_a.bundle\",\"kind\":\"manifest\""), "多个 manifest 文件");
        }

        static void ExpectIndexRejected(string label, string json, string errorPart)
        {
            bool ok = ContentIndex.TryParse(Utf8(json), out ContentIndex index, out string error);
            Check(!ok && index == null && error != null && error.IndexOf(errorPart, StringComparison.Ordinal) >= 0,
                label + (ok ? "：被接受了" : $"（{error}）"));
        }

        static void CheckIndexBytesRejected(string label, byte[] bytes, string errorPart)
        {
            bool ok = ContentIndex.TryParse(bytes, out ContentIndex index, out string error);
            Check(!ok && index == null && error != null && error.IndexOf(errorPart, StringComparison.Ordinal) >= 0,
                label + (ok ? "：被接受了" : $"（{error}）"));
        }

        // ---------------------------------------------------------------- pointer tests

        static void PointerTests()
        {
            const string valid =
                "{\"schemaVersion\":1,\"product\":\"online-windows\",\"platform\":\"StandaloneWindows64\"," +
                "\"index\":\"known-good.index.json\",\"signature\":\"known-good.index.json.sig\"}\n";
            bool ok = ContentPointer.TryParse(Utf8(valid), out ContentPointer pointer, out string error);
            Check(ok && pointer != null && pointer.SchemaVersion == 1 && pointer.Product == "online-windows" &&
                  pointer.Platform == "StandaloneWindows64" && pointer.IndexFile == "known-good.index.json" &&
                  pointer.SignatureFile == "known-good.index.json.sig" && pointer.RotationFile == null,
                "有效 release.json 指针解析" + (ok ? "" : "（" + error + "）"));

            bool rotationOk = ContentPointer.TryParse(Utf8(InsertBeforeEnd(valid, ",\"rotation\":\"key_rotation_2.json\"")),
                out ContentPointer rotationPointer, out string rotationError);
            Check(rotationOk && rotationPointer != null && rotationPointer.RotationFile == "key_rotation_2.json",
                "有效 rotation 指针解析" + (rotationOk ? "" : "（" + rotationError + "）"));

            ExpectPointerRejected("指针重复键：拒绝",
                InsertBeforeEnd(valid, ",\"schemaVersion\":1"), "重复的键");
            ExpectPointerRejected("指针未知字段：拒绝", InsertBeforeEnd(valid, ",\"x\":1"), "未知字段");
            ExpectPointerRejected("指针 schemaVersion 不是 1：拒绝",
                ReplaceOne(valid, "\"schemaVersion\":1", "\"schemaVersion\":2"), "schemaVersion");
            ExpectPointerRejected("指针 product 为空：拒绝",
                ReplaceOne(valid, "\"product\":\"online-windows\"", "\"product\":\"\""), "不能为空");
            ExpectPointerRejected("指针 index 有 ..：拒绝",
                ReplaceOne(valid, "\"index\":\"known-good.index.json\"", "\"index\":\"../known-good.index.json\""), "路径");
            ExpectPointerRejected("指针 signature 是绝对路径：拒绝",
                ReplaceOne(valid, "\"signature\":\"known-good.index.json.sig\"",
                    "\"signature\":\"/known-good.index.json.sig\""), "路径");
            ExpectPointerRejected("指针 rotation 不是 key_rotation_<epoch>.json：拒绝",
                InsertBeforeEnd(valid, ",\"rotation\":\"rotation.json\""), "key_rotation");
            ExpectPointerRejected("指针 rotation epoch 为 0：拒绝",
                InsertBeforeEnd(valid, ",\"rotation\":\"key_rotation_0.json\""), "key_rotation");
            ExpectPointerRejected("指针 rotation epoch 有前导 0：拒绝",
                InsertBeforeEnd(valid, ",\"rotation\":\"key_rotation_02.json\""), "key_rotation");
            CheckPointerBytesRejected("指针被截断（一半）：拒绝", Slice(Utf8(valid), 0, Utf8(valid).Length / 2), "JSON 非法");
            CheckPointerBytesRejected("超长指针（> 64 KiB）：拒绝",
                new byte[ContentSigningContract.MaxPointerBytes + 1], "超过上限");
            ExpectPointerRejected("指针根不是对象：拒绝", "[]\n", "必须是 JSON 对象");

            ExpectPointerRejected("指针缺必填字段 schemaVersion：拒绝",
                ReplaceOne(valid, "\"schemaVersion\":1,", ""), "缺少字段");
            ExpectPointerRejected("指针缺必填字段 product：拒绝",
                ReplaceOne(valid, "\"product\":\"online-windows\",", ""), "缺少字段");
            ExpectPointerRejected("指针缺必填字段 platform：拒绝",
                ReplaceOne(valid, "\"platform\":\"StandaloneWindows64\",", ""), "缺少字段");
            ExpectPointerRejected("指针缺必填字段 index：拒绝",
                ReplaceOne(valid, "\"index\":\"known-good.index.json\",", ""), "缺少字段");
            ExpectPointerRejected("指针缺必填字段 signature：拒绝",
                ReplaceOne(valid, ",\"signature\":\"known-good.index.json.sig\"", ""), "缺少字段");

            // index/signature/rotation 是相对指针目录的文件名，不是相对路径（files[] 才允许子目录）。
            ExpectPointerRejected("指针 index 是子目录路径：拒绝（必须是文件名）",
                ReplaceOne(valid, "\"index\":\"known-good.index.json\"", "\"index\":\"sub/known-good.index.json\""),
                "必须是文件名");
            ExpectPointerRejected("指针 signature 是子目录路径：拒绝（必须是文件名）",
                ReplaceOne(valid, "\"signature\":\"known-good.index.json.sig\"",
                    "\"signature\":\"sub/known-good.index.json.sig\""), "必须是文件名");
            ExpectPointerRejected("指针 rotation 是子目录路径：拒绝（必须是文件名）",
                InsertBeforeEnd(valid, ",\"rotation\":\"sub/key_rotation_1.json\""), "必须是文件名");
        }

        static void ExpectPointerRejected(string label, string json, string errorPart)
        {
            bool ok = ContentPointer.TryParse(Utf8(json), out ContentPointer pointer, out string error);
            Check(!ok && pointer == null && error != null && error.IndexOf(errorPart, StringComparison.Ordinal) >= 0,
                label + (ok ? "：被接受了" : $"（{error}）"));
        }

        static void CheckPointerBytesRejected(string label, byte[] bytes, string errorPart)
        {
            bool ok = ContentPointer.TryParse(bytes, out ContentPointer pointer, out string error);
            Check(!ok && pointer == null && error != null && error.IndexOf(errorPart, StringComparison.Ordinal) >= 0,
                label + (ok ? "：被接受了" : $"（{error}）"));
        }

        // ---------------------------------------------------------------- vector construction/evidence

        static string BuildKnownGoodIndex()
        {
            var values = new List<string>();
            foreach (KeyValuePair<string, string> part in KnownIndexParts()) values.Add(part.Value);
            return "{" + string.Join(",", values) + "}\n";
        }

        static List<KeyValuePair<string, string>> KnownIndexParts()
        {
            byte[] catalog = ContentFor("catalog_0.1.0.json");
            byte[] appVersion = ContentFor("app_version.json");
            byte[] patchManifest = ContentFor("patch_manifest.json");
            return new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("schemaVersion", "\"schemaVersion\":1"),
                new KeyValuePair<string, string>("algorithm", "\"algorithm\":\"RSA-2048-SHA-256-PKCS1v15\""),
                new KeyValuePair<string, string>("product", "\"product\":\"online-windows\""),
                new KeyValuePair<string, string>("channel", "\"channel\":\"online-windows\""),
                new KeyValuePair<string, string>("platform", "\"platform\":\"StandaloneWindows64\""),
                new KeyValuePair<string, string>("distribution", "\"distribution\":\"Web\""),
                new KeyValuePair<string, string>("installBaseline", "\"installBaseline\":\"0.1.0\""),
                new KeyValuePair<string, string>("contentGeneration", "\"contentGeneration\":1"),
                new KeyValuePair<string, string>("sequence", "\"sequence\":7"),
                new KeyValuePair<string, string>("keyId", "\"keyId\":\"contract-test-1\""),
                new KeyValuePair<string, string>("minimumLoaderVersion", "\"minimumLoaderVersion\":\"0.1.0\""),
                new KeyValuePair<string, string>("catalog", "\"catalog\":" + FileRefJson("catalog_0.1.0.json", catalog)),
                new KeyValuePair<string, string>("catalogHash", "\"catalogHash\":\"0123456789abcdef0123456789abcdef\""),
                new KeyValuePair<string, string>("appVersion", "\"appVersion\":" + FileRefJson("app_version.json", appVersion)),
                new KeyValuePair<string, string>("patchManifest", "\"patchManifest\":" + FileRefJson("patch_manifest.json", patchManifest)),
                new KeyValuePair<string, string>("files", "\"files\":[" + BuildFilesJson() + "]"),
            };
        }

        static string BuildIndexWithoutPart(string omitField)
        {
            var values = new List<string>();
            bool found = false;
            foreach (KeyValuePair<string, string> part in KnownIndexParts())
            {
                if (string.Equals(part.Key, omitField, StringComparison.Ordinal))
                {
                    found = true;
                    continue;
                }
                values.Add(part.Value);
            }
            if (!found) throw new InvalidOperationException("测试夹具里没有顶层字段：" + omitField);
            return "{" + string.Join(",", values) + "}\n";
        }

        static string BuildFilesJson()
        {
            var entries = new List<string>(KnownFileNames.Length);
            for (int i = 0; i < KnownFileNames.Length; i++)
                entries.Add(ListedFileJson(KnownFileNames[i], KnownFileKinds[i], ContentFor(KnownFileNames[i])));
            return string.Join(",", entries);
        }

        static string FileRefJson(string file, byte[] content) =>
            "{\"file\":\"" + file + "\",\"bytes\":" + content.Length.ToString(CultureInfo.InvariantCulture) +
            ",\"sha256\":\"" + Sha256Hex(content) + "\"}";

        static string ListedFileJson(string file, string kind, byte[] content) =>
            "{\"file\":\"" + file + "\",\"kind\":\"" + kind + "\",\"bytes\":" +
            content.Length.ToString(CultureInfo.InvariantCulture) + ",\"sha256\":\"" + Sha256Hex(content) + "\"}";

        static void WriteEvidenceFiles()
        {
            string root = EvidenceRoot();
            string vectors = Path.Combine(root, "vectors");
            string contentDir = Path.Combine(vectors, "content");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(vectors);
            Directory.CreateDirectory(contentDir);

            foreach (string file in KnownFileNames)
                File.WriteAllBytes(Path.Combine(contentDir, file), ContentFor(file));

            string indexText = BuildKnownGoodIndex();
            byte[] indexBytes = Utf8(indexText);
            byte[] signature = Convert.FromBase64String(KnownSignatureBase64);
            File.WriteAllBytes(Path.Combine(vectors, "editor-built.index.json"), indexBytes);
            File.WriteAllBytes(Path.Combine(vectors, "editor-built.index.json.sig"), signature);
            File.WriteAllText(Path.Combine(vectors, "editor-built.index.sha256"),
                Sha256Hex(indexBytes) + "  editor-built.index.json\n", new UTF8Encoding(false));

            byte[] tamperedIndex = Utf8(ReplaceOne(indexText, "\"sequence\":7", "\"sequence\":8"));
            byte[] tamperedSignature = (byte[])signature.Clone();
            tamperedSignature[0] ^= 0x01;
            File.WriteAllBytes(Path.Combine(vectors, "editor-tampered.index.json"), tamperedIndex);
            File.WriteAllBytes(Path.Combine(vectors, "editor-tampered-signature.sig"), tamperedSignature);
            File.WriteAllText(Path.Combine(vectors, "editor-public-1.json"),
                PublicKeyJson("contract-test-1", Key1ModulusBase64), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(vectors, "editor-public-2.json"),
                PublicKeyJson("contract-test-2", Key2ModulusBase64), new UTF8Encoding(false));

            var report = new List<string>
            {
                "indexFile=editor-built.index.json",
                "indexBytes=" + indexBytes.Length.ToString(CultureInfo.InvariantCulture),
                "indexSha256=" + Sha256Hex(indexBytes),
                "signatureBytes=" + signature.Length.ToString(CultureInfo.InvariantCulture),
                "keyId=contract-test-1",
                "expectedValid=ok",
                "expectedTamperedIndex=fail",
                "expectedTamperedSignature=fail",
                "expectedWrongKey=fail",
                "expectedTruncatedSignature=fail",
                "expectedOversizedSignature=fail",
            };
            File.WriteAllText(Path.Combine(vectors, "editor-vectors.txt"), string.Join("\n", report) + "\n",
                new UTF8Encoding(false));

            Check(File.Exists(Path.Combine(vectors, "editor-built.index.json")) &&
                  new FileInfo(Path.Combine(vectors, "editor-built.index.json")).Length == indexBytes.Length,
                $"证据向量已写入 {EvidenceFolder}/vectors/（{indexBytes.Length} 字节索引 + 256 字节签名）");
        }

        static string PublicKeyJson(string keyId, string modulus) =>
            "{\n  \"keyId\": \"" + keyId + "\",\n  \"modulus\": \"" + modulus + "\",\n  \"exponent\": \"" +
            ExponentBase64 + "\"\n}\n";

        static string EvidenceRoot()
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            if (string.IsNullOrEmpty(projectRoot)) projectRoot = Directory.GetCurrentDirectory();
            return Path.Combine(projectRoot, "TestOutput", "content-protection", "g5", "01");
        }

        // ---------------------------------------------------------------- helpers

        static ContentPublicKey CreateKey(string keyId, string modulusBase64)
        {
            if (!ContentPublicKey.TryFromBase64(keyId, modulusBase64, ExponentBase64,
                    out ContentPublicKey key, out string error))
                throw new InvalidOperationException("测试公钥构造失败：" + error);
            return key;
        }

        static byte[] ContentFor(string file)
        {
            switch (file)
            {
                case "catalog_0.1.0.json": return Utf8("{\"m_LocatorId\":\"JunoCore.TestCatalog\"}\n");
                case "app_version.json": return Utf8("{\"version\":\"0.1.0\"}\n");
                case "patch_manifest.json": return Utf8("{\"patches\":[]}\n");
                case "bundle_a.bundle": return Utf8("bundle-a payload\n");
                case "code_patch.bundle": return Utf8("code-patch payload\n");
                case "shared_assets.bundle": return Utf8("shared-assets payload\n");
                default: return null;
            }
        }

        static bool FilesAreSorted(IReadOnlyList<ContentFileRef> files)
        {
            for (int i = 1; i < files.Count; i++)
                if (string.CompareOrdinal(files[i - 1].File, files[i].File) >= 0) return false;
            return true;
        }

        static bool IsValidPath(string value) => ContentSigningContract.IsValidRelativePath(value, out _);

        static string ReplaceOne(string text, string oldValue, string newValue)
        {
            int first = text.IndexOf(oldValue, StringComparison.Ordinal);
            if (first < 0) throw new InvalidOperationException("测试夹具里找不到：" + oldValue);
            if (text.IndexOf(oldValue, first + oldValue.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException("测试夹具里出现了多次：" + oldValue);
            return text.Substring(0, first) + newValue + text.Substring(first + oldValue.Length);
        }

        static string ReplaceOccurrence(string text, string oldValue, string newValue, int occurrence)
        {
            int index = -1;
            int from = 0;
            for (int i = 0; i <= occurrence; i++)
            {
                index = text.IndexOf(oldValue, from, StringComparison.Ordinal);
                if (index < 0) throw new InvalidOperationException("测试夹具里找不到第 " + occurrence + " 次：" + oldValue);
                from = index + oldValue.Length;
            }
            return text.Substring(0, index) + newValue + text.Substring(index + oldValue.Length);
        }

        static string InsertBeforeEnd(string json, string member)
        {
            int brace = json.LastIndexOf('}');
            if (brace < 0) throw new InvalidOperationException("测试夹具不是 JSON 对象：" + json);
            return json.Substring(0, brace) + member + json.Substring(brace);
        }

        static string ReplaceFilesArray(string indexText, string contents)
        {
            int start = indexText.IndexOf("\"files\":[", StringComparison.Ordinal);
            int end = indexText.LastIndexOf("]}", StringComparison.Ordinal);
            if (start < 0 || end < start) throw new InvalidOperationException("测试夹具里找不到 files[]");
            return indexText.Substring(0, start) + "\"files\":[" + contents + "]}" + indexText.Substring(end + 2);
        }

        static string JoinNumbers(int count)
        {
            var builder = new StringBuilder(count * 2);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) builder.Append(',');
                builder.Append('0');
            }
            return builder.ToString();
        }

        static byte[] Slice(byte[] bytes, int start, int length)
        {
            var result = new byte[length];
            Buffer.BlockCopy(bytes, start, result, 0, length);
            return result;
        }

        static int CountDifferences(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return -1;
            int differences = 0;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) differences++;
            return differences;
        }

        static int IndexOfBytes(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] == needle[j]) continue;
                    match = false;
                    break;
                }
                if (match) return i;
            }
            return -1;
        }

        static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }

        static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

        static void Check(bool ok, string message)
        {
            if (ok) _pass++;
            else _fail++;
            string line = $"{Tag} {(ok ? "PASS" : "FAIL")}: {message}";
            Lines.Add(line);
            if (ok) Debug.Log(line);
            else Debug.LogError(line);
        }
    }
}
