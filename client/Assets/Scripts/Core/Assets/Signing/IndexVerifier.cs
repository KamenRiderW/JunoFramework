using System;
using System.Security.Cryptography;

namespace JunoFramework.Core.Assets.Signing
{
    /// <summary>验签失败分类；调用方按类决定拒绝、换钥或报告。</summary>
    public enum SignatureVerificationFailure
    {
        None,
        MissingInput,
        IndexTooLarge,
        SignatureTooLarge,
        SignatureLength,
        PublicKeyInvalid,
        InvalidSignature,
        CryptoUnavailable,
    }

    /// <summary>detached 签名验证结果；Ok=false 时 Failure/Detail 说明原因。</summary>
    public readonly struct SignatureVerificationResult
    {
        SignatureVerificationResult(bool ok, SignatureVerificationFailure failure, string detail)
        {
            Ok = ok;
            Failure = failure;
            Detail = detail;
        }

        public bool Ok { get; }

        public SignatureVerificationFailure Failure { get; }

        public string Detail { get; }

        public static SignatureVerificationResult Success { get; } =
            new SignatureVerificationResult(true, SignatureVerificationFailure.None, null);

        public static SignatureVerificationResult Fail(SignatureVerificationFailure failure, string detail) =>
            new SignatureVerificationResult(false, failure, detail);
    }

    /// <summary>
    /// detached `.sig` 的 RSA-2048 / SHA-256 / PKCS#1 v1.5 验签。只验原始字节，不解析索引；
    /// 调用方必须先用这里验签，再交给 <see cref="ContentIndex.TryParse"/>。
    /// 实现在 P0-1 已跨 Editor Mono / Windows / Android IL2CPP / WebGL IL2CPP 验证
    /// （`RSACryptoServiceProvider` + modulus/exponent）。
    /// </summary>
    public static class IndexVerifier
    {
        /// <param name="indexBytes">签名索引的精确字节。</param>
        /// <param name="signatureBytes">detached .sig 的原始字节；RSA-2048 必须正好 256 字节。</param>
        /// <param name="publicKey">modulus/exponent 公钥。</param>
        public static SignatureVerificationResult Verify(byte[] indexBytes, byte[] signatureBytes, ContentPublicKey publicKey)
        {
            if (indexBytes == null || signatureBytes == null || publicKey == null)
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.MissingInput,
                    "indexBytes/signatureBytes/publicKey 不能为空");
            if (indexBytes.Length == 0)
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.MissingInput, "签名索引是 0 字节");
            if (indexBytes.Length > ContentSigningContract.MaxIndexBytes)
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.IndexTooLarge,
                    $"签名索引 {indexBytes.Length} 字节，超过上限 {ContentSigningContract.MaxIndexBytes}");
            if (signatureBytes.Length > ContentSigningContract.MaxSignatureBytes)
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.SignatureTooLarge,
                    $".sig {signatureBytes.Length} 字节，超过上限 {ContentSigningContract.MaxSignatureBytes}");
            if (signatureBytes.Length != ContentSigningContract.RsaSignatureBytes)
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.SignatureLength,
                    $".sig 必须正好 {ContentSigningContract.RsaSignatureBytes} 字节，实际 {signatureBytes.Length}");

            string keyError = ValidateKey(publicKey);
            if (keyError != null)
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.PublicKeyInvalid, keyError);

            try
            {
                using (var rsa = new RSACryptoServiceProvider(ContentSigningContract.RsaKeyBits))
                {
                    rsa.ImportParameters(new RSAParameters
                    {
                        Modulus = publicKey.ModulusBytes,
                        Exponent = publicKey.ExponentBytes,
                    });
                    bool valid = rsa.VerifyData(indexBytes, signatureBytes, HashAlgorithmName.SHA256,
                        RSASignaturePadding.Pkcs1);
                    if (valid) return SignatureVerificationResult.Success;
                    return SignatureVerificationResult.Fail(SignatureVerificationFailure.InvalidSignature,
                        "RSA-2048/SHA-256/PKCS#1 v1.5 验签不通过");
                }
            }
            catch (PlatformNotSupportedException e)
            {
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.CryptoUnavailable,
                    "当前平台不支持 RSA 验签：" + e.Message);
            }
            catch (NotSupportedException e)
            {
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.CryptoUnavailable,
                    "当前平台不支持 RSA 验签：" + e.Message);
            }
            catch (CryptographicException e)
            {
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.CryptoUnavailable,
                    "RSA 验签出错：" + e.Message);
            }
            catch (Exception e)
            {
                return SignatureVerificationResult.Fail(SignatureVerificationFailure.CryptoUnavailable,
                    "RSA 验签不可用：" + e.Message);
            }
        }

        static string ValidateKey(ContentPublicKey key)
        {
            byte[] modulus = key.ModulusBytes;
            byte[] exponentBytes = key.ExponentBytes;
            if (modulus == null || modulus.Length != ContentSigningContract.RsaModulusBytes)
                return $"modulus 必须是 {ContentSigningContract.RsaModulusBytes} 字节（RSA-2048），实际 " +
                       $"{modulus?.Length ?? 0}";
            if ((modulus[0] & 0x80) == 0)
                return "modulus 的最高位必须是 1（RSA-2048 的 256 字节大端表示）";
            if (exponentBytes == null || exponentBytes.Length == 0 || exponentBytes.Length > 8)
                return "exponent 必须是 1–8 字节的大端表示";
            ulong exponent = 0;
            foreach (byte b in exponentBytes) exponent = (exponent << 8) | b;
            if (exponent < 3 || (exponent & 1) == 0)
                return $"exponent 必须是大于等于 3 的奇数，实际 {exponent}";
            return null;
        }
    }
}
