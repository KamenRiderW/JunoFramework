using System;
using System.Text;
using JunoFramework.Core.Assets.Signing;
using UnityEngine;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("JunoFramework.Tests.Gameplay")]
#endif

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 构建时注入的签名身份和公钥。
    /// `Assets/Resources/JunoFrameworkBuildIdentity.json` + `JunoFrameworkContentKey.json` 由 `PlayerBuild` 在 BuildPlayer 前写入、
    /// 构建后删除；只有 update=Resources/CodeAndResources 的产品有。
    /// Editor、update=None 的包、以及测试桩没有这两个资源：签名源视为未配置（开发/Editor 不强制签名）。
    /// 运行时不读 `Application.productName` 做绑定。
    /// </summary>
    public sealed class ContentSigningIdentity
    {
        public const string IdentityResource = "JunoFrameworkBuildIdentity";
        public const string PublicKeyResource = "JunoFrameworkContentKey";

        public string Product { get; private set; }
        public string Channel { get; private set; }
        public string Platform { get; private set; }
        public string Distribution { get; private set; }
        public long ContentGeneration { get; private set; }
        public string MinimumLoaderVersion { get; private set; }
        public string KeyId { get; private set; }
        public ContentPublicKey PublicKey { get; private set; }

        /// <summary>加载并校验两个资源；缺任何一个、字段为空/版本不可解析/公钥非法都返回 false（原因在 error）。</summary>
        public static bool TryLoad(out ContentSigningIdentity identity, out string error)
        {
            identity = null;
            error = null;
            TextAsset identityAsset = Resources.Load<TextAsset>(IdentityResource);
            TextAsset keyAsset = Resources.Load<TextAsset>(PublicKeyResource);
            if (identityAsset == null || keyAsset == null)
            {
                error = $"resources '{IdentityResource}'/'{PublicKeyResource}' are missing (development/Editor builds are not signed)";
                return false;
            }

            BuildIdentityAsset build;
            PublicKeyAsset key;
            try
            {
                build = JsonUtility.FromJson<BuildIdentityAsset>(identityAsset.text);
                key = JsonUtility.FromJson<PublicKeyAsset>(keyAsset.text);
            }
            catch (Exception e)
            {
                error = "build identity/public key are not valid JSON: " + e.Message;
                return false;
            }
            if (build == null || key == null)
            {
                error = "build identity/public key parsed to null";
                return false;
            }
            if (string.IsNullOrWhiteSpace(build.product) || string.IsNullOrWhiteSpace(build.channel) ||
                string.IsNullOrWhiteSpace(build.platform) || string.IsNullOrWhiteSpace(build.distribution) ||
                string.IsNullOrWhiteSpace(build.keyId) || build.contentGeneration < 0)
            {
                error = "build identity misses product/channel/platform/distribution/keyId or has a negative contentGeneration";
                return false;
            }
            if (!Version.TryParse(build.minimumLoaderVersion, out _))
            {
                error = $"build identity minimumLoaderVersion '{build.minimumLoaderVersion}' is not a System.Version";
                return false;
            }
            if (!string.Equals(build.keyId, key.keyId, StringComparison.Ordinal))
            {
                error = $"build identity keyId '{build.keyId}' is not the injected public key '{key.keyId}'";
                return false;
            }
            if (!ContentPublicKey.TryFromBase64(key.keyId, key.modulus, key.exponent, out ContentPublicKey publicKey, out string keyError))
            {
                error = "public key is invalid: " + keyError;
                return false;
            }

            identity = new ContentSigningIdentity
            {
                Product = build.product,
                Channel = build.channel,
                Platform = build.platform,
                Distribution = build.distribution,
                ContentGeneration = build.contentGeneration,
                MinimumLoaderVersion = build.minimumLoaderVersion,
                KeyId = build.keyId,
                PublicKey = publicKey,
            };
            return true;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>
        /// 直接构造一份构建身份（不读 Resources；只在 Editor/开发包编译，给 ContentRuntimeIntegrityTest 用）。
        /// 生产构建身份仍只由 PlayerBuild 注入的 Resources 资产决定。
        /// </summary>
        internal static ContentSigningIdentity ForTests(string product, string channel, string platform, string distribution,
            long contentGeneration, string minimumLoaderVersion, string keyId, ContentPublicKey publicKey) =>
            new ContentSigningIdentity
            {
                Product = product,
                Channel = channel,
                Platform = platform,
                Distribution = distribution,
                ContentGeneration = contentGeneration,
                MinimumLoaderVersion = minimumLoaderVersion,
                KeyId = keyId,
                PublicKey = publicKey,
            };
#endif

        [Serializable]
        sealed class BuildIdentityAsset
        {
            public int schemaVersion;
            public string product = "";
            public string channel = "";
            public string platform = "";
            public long contentGeneration;
            public string minimumLoaderVersion = "";
            public string distribution = "";
            public string keyId = "";
        }

        [Serializable]
        sealed class PublicKeyAsset
        {
            public int schemaVersion;
            public string keyId = "";
            public string modulus = "";
            public string exponent = "";
            public bool testOnly;
        }
    }
}
