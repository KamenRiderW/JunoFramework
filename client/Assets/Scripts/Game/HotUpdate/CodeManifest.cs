using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using JunoFramework.Core.Assets.Signing;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 代码清单的格式：列出要加载的热更程序集和补充元数据，出包、构建时由工具生成。
    /// 清单是 Code 分组里的 FrameworkKeys.Code_Manifest（JSON），出包、完整构建、热更构建时由工具生成，项目里没有。
    /// 列出热更程序集（按依赖顺序，被引用的在前）和补充元数据用的随包程序集；CodeLoader 照它加载。
    /// builtin = true：热更程序集编进了包里（Windows 用 Mono，代码不热更），不从 Code 分组加载 DLL。
    /// 代码热更时清单还带 entries[]（每个 DLL/元数据文件的 key/kind/bytes/sha256）。
    /// 签名索引覆盖 Code bundle，entries 逐文件核对 bundle 里的实际字节；kind 必须由 assemblies/metadata 列表决定，不能按 key 前缀猜。
    /// </summary>
    [Serializable]
    public sealed class CodeManifest
    {
        /// <summary>entries[].kind：热更程序集。</summary>
        public const string KindAssembly = "assembly";

        /// <summary>entries[].kind：补充元数据用的随包程序集。</summary>
        public const string KindMetadata = "metadata";

        /// <summary>热更程序集编进了包里（Mono 平台）。</summary>
        public bool builtin;

        /// <summary>热更程序集的名字，按加载顺序。</summary>
        public string[] assemblies = new string[0];

        /// <summary>补充元数据用的随包程序集的名字（IL2CPP 平台；HybridCLR 生成的 AOT 泛型清单里的）。</summary>
        public string[] metadata = new string[0];

        /// <summary>生成时的说明（平台、开发包 / 正式包、时间），只给日志看。</summary>
        public string note = "";

        /// <summary>
        /// 代码热更时每个热更 DLL/元数据文件的条目：key、kind、字节数、SHA-256。
        /// builtin（代码随包）时为空：没有要从 Code 分组读取的 DLL，安装包/OS 签名覆盖。
        /// </summary>
        public Entry[] entries = new Entry[0];

        /// <summary>CodeManifest.entries[] 的一项。</summary>
        [Serializable]
        public sealed class Entry
        {
            /// <summary>Code 分组里的 key（AssemblyKey/MetadataKey）。</summary>
            public string key;

            /// <summary>assembly（热更程序集）或 metadata（补充元数据）。</summary>
            public string kind;

            /// <summary>文件字节数。</summary>
            public long bytes;

            /// <summary>64 位小写十六进制 SHA-256。</summary>
            public string sha256;
        }

        /// <summary>热更程序集的 DLL 在 Code 分组里的 key：Code/ + 去掉点的名字（JunoFramework.Game.Hot → Code/JunoFrameworkGameHot）。</summary>
        public static string AssemblyKey(string assembly) => FrameworkKeys.CodePrefix + KeyPart(assembly);

        /// <summary>补充元数据用的 DLL 的 key：Code/Aot + 去掉点、首字母大写的名字（mscorlib → Code/AotMscorlib）。</summary>
        public static string MetadataKey(string assembly) => FrameworkKeys.CodePrefix + "Aot" + KeyPart(assembly);

        /// <summary>文件内容的 SHA-256（64 位小写十六进制，和索引同一口径）。</summary>
        public static string Sha256Hex(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(bytes);
            var text = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) text.Append(b.ToString("x2"));
            return text.ToString();
        }

        /// <summary>
        /// 按清单的 assemblies/metadata 列表生成预期的 key→kind（kind 由列表决定，不按 Code/Aot 前缀猜）。
        /// 列表里有空名字、重复名字或两个名字规范化成同一个 key 时返回 false；builtin 清单返回空集合。
        /// </summary>
        public static bool TryBuildExpectedEntries(CodeManifest manifest, out Dictionary<string, string> expected, out string problem)
        {
            expected = new Dictionary<string, string>(StringComparer.Ordinal);
            problem = null;
            if (manifest == null)
            {
                problem = "The code manifest is null.";
                return false;
            }
            if (manifest.builtin) return true;
            if (!AddExpected(manifest.metadata, KindMetadata, MetadataKey, expected, out problem)) return false;
            if (!AddExpected(manifest.assemblies, KindAssembly, AssemblyKey, expected, out problem)) return false;
            return true;
        }

        static bool AddExpected(string[] names, string kind, Func<string, string> keyFor,
            Dictionary<string, string> expected, out string problem)
        {
            problem = null;
            if (names == null) return true;
            foreach (string name in names)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    problem = $"The code manifest lists an empty {kind} name.";
                    return false;
                }
                string key = keyFor(name);
                if (expected.ContainsKey(key))
                {
                    problem = $"The code manifest repeats the entry key '{key}' ({kind} '{name}').";
                    return false;
                }
                expected.Add(key, kind);
            }
            return true;
        }

        /// <summary>
        /// entries 完整性检查：非 builtin 清单必须为每个 assemblies/metadata 文件恰好写一条 entry。
        /// 空 entries、旧清单（assemblies 有文件但没有 entries）、重复 key、缺失 key、多余 entry、kind 不符、
        /// bytes 不是正数、sha256 不是 64 位小写十六进制都失败。成功时返回 key→entry。
        /// </summary>
        public static bool TryMapEntries(CodeManifest manifest, out Dictionary<string, Entry> entries, out string problem)
        {
            entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            problem = null;
            if (!TryBuildExpectedEntries(manifest, out Dictionary<string, string> expected, out problem)) return false;
            if (manifest.builtin) return true; // 代码随包：没有要从 Code 分组读的文件，entries 不使用。
            if (expected.Count == 0)
            {
                problem = "A code-hot manifest must list at least one assembly or metadata file, but both lists are empty.";
                return false;
            }
            if (manifest.entries == null || manifest.entries.Length == 0)
            {
                problem = "The code manifest has no per-file entries (an old or incomplete manifest); refusing to load code.";
                return false;
            }
            var extra = new List<string>();
            foreach (Entry entry in manifest.entries)
            {
                if (entry == null)
                {
                    problem = "The code manifest contains a null entry.";
                    return false;
                }
                if (string.IsNullOrEmpty(entry.key))
                {
                    problem = "The code manifest contains an entry with an empty key.";
                    return false;
                }
                if (entries.ContainsKey(entry.key))
                {
                    problem = $"The code manifest repeats the entry key '{entry.key}'.";
                    return false;
                }
                if (!expected.TryGetValue(entry.key, out string kind))
                {
                    extra.Add(entry.key);
                    continue;
                }
                if (!string.Equals(entry.kind, kind, StringComparison.Ordinal))
                {
                    problem = $"The code manifest entry '{entry.key}' has kind '{entry.kind}', but the manifest lists it as '{kind}'.";
                    return false;
                }
                if (entry.bytes <= 0)
                {
                    problem = $"The code manifest entry '{entry.key}' has a non-positive byte count ({entry.bytes}).";
                    return false;
                }
                if (!ContentSigningContract.IsSha256Hex(entry.sha256))
                {
                    problem = $"The code manifest entry '{entry.key}' has an invalid sha256 (expected 64 lowercase hex characters).";
                    return false;
                }
                entries.Add(entry.key, entry);
            }
            if (extra.Count > 0)
            {
                extra.Sort(StringComparer.Ordinal);
                problem = "The code manifest has entries that are not listed in assemblies/metadata: " + string.Join(", ", extra) + ".";
                return false;
            }
            var missing = new List<string>();
            foreach (string key in expected.Keys)
                if (!entries.ContainsKey(key)) missing.Add(key);
            if (missing.Count > 0)
            {
                missing.Sort(StringComparer.Ordinal);
                problem = "The code manifest is missing entries for: " + string.Join(", ", missing) + ".";
                return false;
            }
            return true;
        }

        /// <summary>
        /// 逐文件核对实际读取到的字节：长度和 SHA-256 必须与 entries 一致（在 LoadMetadata/Assembly.Load 之前调用）。
        /// </summary>
        public static bool TryVerifyBytes(IReadOnlyDictionary<string, Entry> entries, IReadOnlyList<string> keys,
            IReadOnlyList<byte[]> contents, out string problem)
        {
            problem = null;
            if (entries == null)
            {
                problem = "The code manifest entries are null.";
                return false;
            }
            if (keys == null || contents == null || keys.Count != contents.Count)
            {
                problem = "The files read from the Code bundle do not match the manifest entries.";
                return false;
            }
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                if (!entries.TryGetValue(key, out Entry entry))
                {
                    problem = $"The code manifest has no entry for '{key}'.";
                    return false;
                }
                byte[] bytes = contents[i];
                if (bytes == null)
                {
                    problem = $"The Code bundle returned no bytes for '{key}'.";
                    return false;
                }
                if (bytes.LongLength != entry.bytes)
                {
                    problem = $"The code entry '{key}' failed verification: {bytes.LongLength} bytes, expected {entry.bytes}.";
                    return false;
                }
                string actual = Sha256Hex(bytes);
                if (!string.Equals(actual, entry.sha256, StringComparison.Ordinal))
                {
                    problem = $"The code entry '{key}' failed verification: sha256 {actual}, expected {entry.sha256}.";
                    return false;
                }
            }
            return true;
        }

        static string KeyPart(string assembly)
        {
            var sb = new StringBuilder(assembly.Length);
            bool upper = true;
            foreach (char c in assembly)
            {
                if (!char.IsLetterOrDigit(c))
                {
                    upper = true;
                    continue;
                }
                sb.Append(upper ? char.ToUpperInvariant(c) : c);
                upper = false;
            }
            return sb.ToString();
        }
    }
}
