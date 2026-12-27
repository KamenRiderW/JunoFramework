using System;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 热更新的本地状态：已验证内容、坏目录标记（pending）和回退备份。
    /// 热更新流程见 `docs/modules/assets-and-hot-update.md`。
    /// 只在真要暂存新内容时记 pending、加载代码之前写、进第一个场景成功后清；应用版本变化时整份重置。
    /// 纯数据加判定，文件读写由 IHotUpdateGuardStore 负责；测试用内存替身，不碰磁盘。
    /// </summary>
    [Serializable]
    public sealed class HotUpdateGuard
    {
        /// <summary>schema 2 增加签名高水位（sequence/payloadHash/currentKeyId）；旧 schema 按损坏重置、不迁移。</summary>
        public const int CurrentSchema = 2;

        /// <summary>同一个内容目录连续失败几次就不再试它（见 `docs/modules/assets-and-hot-update.md`）。</summary>
        public const int QuarantineAttempts = 2;

        public int schema = CurrentSchema;
        public string appVersion;

        /// <summary>已验证内容的最高签名序号（只增不减，作用域=产品+平台+安装基线）。</summary>
        public long sequence;

        /// <summary>已验证签名索引精确字节的 SHA-256（同序号只接受相同 payload）。</summary>
        public string payloadHash;

        /// <summary>当前可信签名身份 key id（初始为构建身份里的 keyId；轮换由约定更新）。</summary>
        public string currentKeyId;

        /// <summary>已接受的轮换代际：0 = 只用安装包内置 key；接受 epoch E 后内容必须由 currentKeyId 签。</summary>
        public long rotationEpoch;

        /// <summary>
        /// 当前可信 key id 集合。接受 epoch E 后旧钥从集合移除（rotation-retired），
        /// 只剩新的 currentKeyId；旧钥只对“尚未接受轮换的旧客户端”有意义。
        /// </summary>
        public string[] trustedKeyIds = Array.Empty<string>();

        public VerifiedContent verified;
        public PendingPatch pending;
        public BackupInfo backup;

        /// <summary>最近一次成功进到第一个场景的内容（补丁清单 hash + 内容目录 hash + 签名高水位）。</summary>
        [Serializable]
        public sealed class VerifiedContent
        {
            public string manifestHash;
            public string catalogHash;

            /// <summary>已验证 catalog JSON 精确字节的 SHA-256；用它在重启时复用活动目录。</summary>
            public string catalogSha256;

            /// <summary>写 Verified 时的签名序号/payload/key id（与顶层高水位同一份值，便于诊断）。</summary>
            public long sequence;
            public string payloadHash;
            public string keyId;
            public string timeUtc;
        }

        /// <summary>正在尝试、还没成功的内容目录；attempts 是连续失败的启动次数。</summary>
        [Serializable]
        public sealed class PendingPatch
        {
            public string manifestHash;
            public string catalogHash;

            /// <summary>激活前先写进 pending 的签名高水位（第一个 Assembly.Load 之前）。</summary>
            public long sequence;
            public string payloadHash;
            public string keyId;

            /// <summary>这次要激活的已验证 catalog 字节 SHA-256。</summary>
            public string catalogSha256;

            public string runtimeCatalogHash;
            public int attempts;
            public string lastResult;
            public string timeUtc;
        }

        /// <summary>上一个可用版本的备份：运行时目录的一份拷贝，或者"安装包基线"标记（恢复时删运行时目录缓存）。</summary>
        [Serializable]
        public sealed class BackupInfo
        {
            public const string RuntimeKind = "runtime";
            public const string BaselineKind = "baseline";

            public string kind;
            public string catalogHash;
            public string timeUtc;

            public bool IsBaseline => Same(kind, BaselineKind);
        }

        /// <summary>这份内容和目录都成功过。</summary>
        public bool IsVerified(string manifestHash, string catalogHash) =>
            verified != null && Same(verified.manifestHash, manifestHash) && Same(verified.catalogHash, catalogHash);

        /// <summary>pending 记的就是这份内容和目录。</summary>
        public bool MatchesPending(string manifestHash, string catalogHash) =>
            pending != null && Same(pending.manifestHash, manifestHash) && Same(pending.catalogHash, catalogHash);

        /// <summary>同一份内容和目录已经连续失败到阈值，不再试它。</summary>
        public bool IsQuarantined(string manifestHash, string catalogHash) =>
            MatchesPending(manifestHash, catalogHash) && pending.attempts >= QuarantineAttempts;

        /// <summary>
        /// 这份清单要不要暂存（下载、加载代码、验证后再激活）。空清单不用：没有要验证的补丁，也不计入 guard。
        /// 清单或目录和已验证内容不同就要，哪怕待下字节为 0（bundle 都在缓存里也要验证代码）。
        /// </summary>
        public bool NeedsStaging(PatchManifest manifest) =>
            manifest != null && manifest.bundles != null && manifest.bundles.Length > 0 &&
            !IsVerified(manifest.contentHash, manifest.catalogHash);

        /// <summary>
        /// 开始看一份清单：清单/目录换了就清掉上一个补丁的 pending 和次数，保留已验证内容；清单和已验证一致时也清 pending。
        /// 返回有没有改动（调用方决定要不要写文件）。
        /// </summary>
        public bool ObserveManifest(string manifestHash, string catalogHash)
        {
            if (pending == null) return false;
            if (IsVerified(manifestHash, catalogHash) || !MatchesPending(manifestHash, catalogHash))
            {
                pending = null;
                return true;
            }
            return false;
        }

        /// <summary>真要暂存新内容时、加载代码之前调：同一份内容接着累加次数，换了一份从头算。</summary>
        public bool BeginAttempt(string manifestHash, string catalogHash, string runtimeCatalogHash) =>
            BeginAttempt(manifestHash, catalogHash, runtimeCatalogHash, 0, null, null, null);

        /// <summary>带签名高水位的 pending：sequence/payloadHash/keyId/catalogSha256 一起写进 pending。</summary>
        public bool BeginAttempt(string manifestHash, string catalogHash, string runtimeCatalogHash,
            long signedSequence, string signedPayloadHash, string signedKeyId, string catalogSha256)
        {
            if (pending == null || !MatchesPending(manifestHash, catalogHash))
                pending = new PendingPatch
                {
                    manifestHash = manifestHash,
                    catalogHash = catalogHash,
                    attempts = 0,
                };
            pending.runtimeCatalogHash = runtimeCatalogHash;
            pending.sequence = signedSequence;
            pending.payloadHash = signedPayloadHash;
            pending.keyId = signedKeyId;
            pending.catalogSha256 = catalogSha256;
            pending.attempts++;
            pending.lastResult = "started";
            pending.timeUtc = Now();
            return true;
        }

        /// <summary>记这一次尝试的结果（失败原因、隔离、恢复等）；没有 pending 时什么都不做。</summary>
        public bool FinishAttempt(string result)
        {
            if (pending == null) return false;
            pending.lastResult = result;
            pending.timeUtc = Now();
            return true;
        }

        /// <summary>第一个场景成功后：写已验证内容、清 pending。返回有没有改动。</summary>
        public bool MarkVerified(string manifestHash, string catalogHash)
        {
            bool changed = verified == null || !IsVerified(manifestHash, catalogHash) || pending != null;
            verified = new VerifiedContent { manifestHash = manifestHash, catalogHash = catalogHash, timeUtc = Now() };
            pending = null;
            return changed;
        }

        /// <summary>
        /// 第一个场景成功后写签名高水位（Verified 写 sequence/payloadHash/currentKeyId）和已验证 catalog。
        /// 同一份内容重复调用只更新时间戳。
        /// </summary>
        public bool MarkVerified(string manifestHash, string catalogHash, long signedSequence, string signedPayloadHash,
            string signedKeyId, string catalogSha256)
        {
            bool changed = verified == null || !IsVerified(manifestHash, catalogHash) || pending != null
                           || sequence != signedSequence || !Same(payloadHash, signedPayloadHash)
                           || !Same(currentKeyId, signedKeyId) || !Same(verified.catalogSha256, catalogSha256);
            sequence = signedSequence;
            payloadHash = signedPayloadHash;
            if (!string.IsNullOrEmpty(signedKeyId)) currentKeyId = signedKeyId;
            verified = new VerifiedContent
            {
                manifestHash = manifestHash,
                catalogHash = catalogHash,
                catalogSha256 = catalogSha256,
                sequence = signedSequence,
                payloadHash = signedPayloadHash,
                keyId = currentKeyId,
                timeUtc = Now(),
            };
            pending = null;
            return changed;
        }

        /// <summary>
        /// 高水位判定：seq &lt; hw 拒绝；seq == hw 只接受相同 payloadHash；seq &gt; hw 接受。
        /// 高水位为空（首次启动、没有 signed 内容）时任何已验签的序号都接受。
        /// </summary>
        public bool AcceptsSequence(long signedSequence, string signedPayloadHash, out string reason)
        {
            reason = null;
            if (signedSequence < 0)
            {
                reason = "negative sequence";
                return false;
            }
            bool hasHighWater = sequence > 0 || !string.IsNullOrEmpty(payloadHash);
            if (!hasHighWater) return true;
            if (signedSequence < sequence)
            {
                reason = $"sequence {signedSequence} < high water {sequence}";
                return false;
            }
            if (signedSequence == sequence && !Same(payloadHash, signedPayloadHash))
            {
                reason = $"sequence {signedSequence} equals the high water but the payload hash differs";
                return false;
            }
            return true;
        }

        public bool ClearPending()
        {
            if (pending == null) return false;
            pending = null;
            return true;
        }

        /// <summary>
        /// 签名身份初始化：currentKeyId 为空时写构建身份 keyId；trustedKeyIds 为空时补成
        /// 只有 currentKeyId 的集合（旧 schema 2 guard 没有轮换字段，读回来是空数组）。已有轮换状态时不覆盖。
        /// </summary>
        public bool InitializeSigningKey(string keyId)
        {
            if (string.IsNullOrEmpty(keyId)) return false;
            if (string.IsNullOrEmpty(currentKeyId))
            {
                // 没有当前 key（首次启动/应用版本重置）：currentKeyId 和可信集合都从新安装包的 key 重新开始。
                currentKeyId = keyId;
                trustedKeyIds = new[] { keyId };
                return true;
            }
            if (trustedKeyIds == null || trustedKeyIds.Length == 0)
            {
                // 旧 schema 2 guard 没有 trustedKeyIds：补成只有 currentKeyId 的集合。
                trustedKeyIds = new[] { currentKeyId };
                return true;
            }
            return false;
        }

        /// <summary>
        /// 接受一个轮换对象（调用方已用旧钥验过 signature、并确认 signedByKeyId 是当前可信 key）。
        /// 只接受 epoch 严格递增、signedByKeyId == currentKeyId、新 key id 不同于当前 key；接受后旧钥退役
        /// （trustedKeyIds 只剩新 key）。返回有没有改动，reason 是拒绝原因。
        /// </summary>
        public bool TryApplyRotation(long epoch, string newKeyId, string signedByKeyId, out string reason)
        {
            reason = null;
            if (epoch <= 0)
            {
                reason = $"rotation epoch {epoch} is not positive";
                return false;
            }
            if (string.IsNullOrEmpty(newKeyId) || string.IsNullOrEmpty(signedByKeyId))
            {
                reason = "rotation object misses newKeyId/signedByKeyId";
                return false;
            }
            if (epoch <= rotationEpoch)
            {
                reason = $"rotation epoch {epoch} is not newer than the stored epoch {rotationEpoch}";
                return false;
            }
            if (string.IsNullOrEmpty(currentKeyId))
            {
                reason = "there is no current key id to authorize the rotation";
                return false;
            }
            if (!SameKeyId(signedByKeyId, currentKeyId))
            {
                reason = $"rotation is signed by {signedByKeyId}, not the current key {currentKeyId}";
                return false;
            }
            if (SameKeyId(newKeyId, currentKeyId))
            {
                reason = $"rotation epoch {epoch} does not change the key id {currentKeyId}";
                return false;
            }
            rotationEpoch = epoch;
            currentKeyId = newKeyId;
            // 接受 E 后旧钥从可信集合移除/标 rotation-retired；本客户端只用新 key 验后续内容。
            trustedKeyIds = new[] { newKeyId };
            return true;
        }

        /// <summary>key id 是否仍在当前可信集合里（日志/证据用；验签只用 currentKeyId）。</summary>
        public bool IsTrustedKeyId(string keyId)
        {
            if (string.IsNullOrEmpty(keyId) || trustedKeyIds == null) return false;
            foreach (string trusted in trustedKeyIds)
                if (SameKeyId(trusted, keyId)) return true;
            return false;
        }

        /// <summary>
        /// 应用版本变了：清掉已验证、pending、备份和签名高水位，换成新版本号。返回有没有变。
        /// currentKeyId、rotationEpoch、trustedKeyIds 也清掉，调用方随后用新安装包内置的构建身份 key 重新初始化
        /// （版本更新后从 rotationEpoch=0 重新开始；旧轮换对象只对旧客户端有效）。
        /// </summary>
        public bool ResetForAppVersion(string version)
        {
            if (string.IsNullOrEmpty(appVersion)) appVersion = version;
            if (Same(appVersion, version)) return false;
            appVersion = version;
            verified = null;
            pending = null;
            backup = null;
            sequence = 0;
            payloadHash = null;
            currentKeyId = null;
            rotationEpoch = 0;
            trustedKeyIds = Array.Empty<string>();
            return true;
        }

        public bool SetBackup(string kind, string catalogHash)
        {
            if (backup != null && Same(backup.kind, kind) && Same(backup.catalogHash, catalogHash)) return false;
            backup = new BackupInfo { kind = kind, catalogHash = catalogHash, timeUtc = Now() };
            return true;
        }

        /// <summary>两个 hash 一样（不区分大小写；null 和空串都算空）。</summary>
        public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>key id 按约定精确匹配（大小写敏感）。</summary>
        public static bool SameKeyId(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);


        static string Now() => DateTime.UtcNow.ToString("o");
    }

    /// <summary>热更新状态的读写（真实实现是 HotUpdateGuardFile；测试用内存替身）。</summary>
    public interface IHotUpdateGuardStore
    {
        /// <summary>读；没有、格式坏、读失败时返回 null（按"没有 guard"处理，不能永久隔离）。</summary>
        HotUpdateGuard Load();

        /// <summary>原子写；失败只打日志，不抛异常。</summary>
        bool Save(HotUpdateGuard guard);

        /// <summary>最近一次 Load 是不是因为文件损坏/读失败而返回 null（文件不存在时为 false）。</summary>
        bool LastLoadWasCorrupt { get; }

        /// <summary>删掉状态文件（应用版本变化、测试收尾）。</summary>
        void Delete();
    }
}
