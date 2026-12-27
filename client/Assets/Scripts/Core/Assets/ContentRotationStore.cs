using System;
using System.Collections.Generic;
using System.IO;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Assets.Signing;
using UnityEngine;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 轮换对象的本地持久化。
    /// 路径是 `persistentDataPath/JunoFrameworkContent/rotation/key_rotation_&lt;epoch&gt;.json` + `.sig`。
    /// 只保存已经用旧 key 验过签的对象；读取时由 <see cref="ContentRotationChain"/> 从安装包内置公钥重新走链验签。
    /// 本地文件本身不是信任根：篡改/缺失只会让链解析失败（fail closed），不会接受新 key。
    /// WebGL 没有持久已验证 store，调用方不构造/不写这里；页面每次加载重新取 pointer/rotation。
    /// </summary>
    public sealed class ContentRotationStore
    {
        public const string FolderName = "rotation";

        readonly string _root;

        /// <param name="persistentDataPath">null = Application.persistentDataPath；测试可指定临时目录。</param>
        public ContentRotationStore(string persistentDataPath = null)
        {
            string root = string.IsNullOrEmpty(persistentDataPath) ? Application.persistentDataPath : persistentDataPath;
            _root = Path.Combine(root, VerifiedContentCache.RootFolderName, FolderName);
        }

        public string RootPath => _root;

        public string ObjectPath(long epoch) =>
            Path.Combine(_root, ContentRotation.FileNameFor(epoch));

        public string SignaturePath(long epoch) =>
            Path.Combine(_root, ContentRotation.SignatureFileNameFor(epoch));

        public bool Has(long epoch) => File.Exists(ObjectPath(epoch)) && File.Exists(SignaturePath(epoch));

        /// <summary>写一份轮换对象（先写签名，再换对象；失败返回 false，不影响这次启动的 guard 状态）。</summary>
        public bool Save(long epoch, byte[] bytes, byte[] signature)
        {
            if (epoch <= 0 || bytes == null || bytes.Length == 0 || signature == null || signature.Length == 0)
                return false;
            try
            {
                Directory.CreateDirectory(_root);
                WriteAtomic(SignaturePath(epoch), signature);
                WriteAtomic(ObjectPath(epoch), bytes);
                return true;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Content] Could not persist the key rotation object for epoch {epoch}: {e.Message}");
                return false;
            }
        }

        /// <summary>读指定 epoch；没有/坏/签名大小不对返回 false（error 说明原因）。</summary>
        public bool TryLoad(long epoch, out ContentRotationRecord record, out string error)
        {
            record = null;
            error = null;
            string objectPath = ObjectPath(epoch);
            string signaturePath = SignaturePath(epoch);
            if (!File.Exists(objectPath) || !File.Exists(signaturePath))
            {
                error = $"rotation epoch {epoch}: object or signature file is missing";
                return false;
            }
            try
            {
                byte[] bytes = File.ReadAllBytes(objectPath);
                byte[] signature = File.ReadAllBytes(signaturePath);
                if (!ContentRotation.TryParse(bytes, out ContentRotation rotation, out string parseError))
                {
                    error = $"rotation epoch {epoch}: {parseError}";
                    return false;
                }
                if (rotation.Epoch != epoch)
                {
                    error = $"rotation epoch {epoch}: the object says epoch {rotation.Epoch}";
                    return false;
                }
                if (signature.Length != ContentSigningContract.RsaSignatureBytes)
                {
                    error = $"rotation epoch {epoch}: signature is {signature.Length} bytes, not " +
                            $"{ContentSigningContract.RsaSignatureBytes}";
                    return false;
                }
                record = new ContentRotationRecord(epoch, bytes, signature, rotation);
                return true;
            }
            catch (Exception e)
            {
                error = $"rotation epoch {epoch}: {e.Message}";
                return false;
            }
        }

        /// <summary>
        /// 读出全部可解析的轮换对象（按 epoch 升序）。坏文件只警告并跳过：链解析需要哪一个 epoch 时，
        /// 缺它就会失败（fail closed），不需要的坏文件不会阻止旧版本继续。
        /// </summary>
        public IReadOnlyList<ContentRotationRecord> LoadAll()
        {
            var records = new List<ContentRotationRecord>();
            if (!Directory.Exists(_root)) return records;
            foreach (string path in Directory.GetFiles(_root))
            {
                string name = Path.GetFileName(path);
                if (!ContentRotation.TryParseEpochFromFileName(name, out long epoch)) continue;
                if (!TryLoad(epoch, out ContentRotationRecord record, out string error))
                {
                    GameLog.Warn($"[Content] Ignoring an unusable rotation object: {error}.");
                    continue;
                }
                records.Add(record);
            }
            records.Sort((a, b) => a.Epoch.CompareTo(b.Epoch));
            return records;
        }

        /// <summary>删除所有持久化轮换对象（应用版本重置/测试收尾；失败只警告）。</summary>
        public void DeleteAll()
        {
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, true);
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Content] Could not delete the persisted rotation objects: {e.Message}");
            }
        }

        static void WriteAtomic(string path, byte[] data)
        {
            string temp = path + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path))
                {
                    try { File.Replace(temp, path, null); }
                    catch (Exception)
                    {
                        // 部分平台（WebGL/部分移动端）不支持 File.Replace。
                        File.Delete(path);
                        File.Move(temp, path);
                    }
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
                throw;
            }
        }
    }
}
