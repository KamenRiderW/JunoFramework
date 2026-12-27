using System;
using System.Collections.Generic;
using UnityEngine;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// WebGL的进程内已验证 bundle store：按完整 SHA-256 去重、引用计数，最后一个引用 Release 时卸载。
    /// **不写任何持久文件/ Cache API / IndexedDB**：浏览器 HTTP 缓存由浏览器自己管理，下一次页面加载重新下载/验签。
    /// 只在 `UNITY_WEBGL &amp;&amp; !UNITY_EDITOR` 的 provider 路径使用（native 用 <see cref="VerifiedContentCache"/> 文件缓存）；
    /// 单线程（WebGL）使用，和资源管理器一样只在主线程访问。
    /// </summary>
    public sealed class VerifiedMemoryBundleStore
    {
        sealed class Entry
        {
            public AssetBundle Bundle;
            public int References;
        }

        readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        int _unloads;

        /// <summary>当前保留的 bundle 数（诊断/证据；不含已经归零卸载的）。</summary>
        public int Count => _entries.Count;

        /// <summary>累计卸载次数（诊断/证据）。</summary>
        public int Unloads => _unloads;

        /// <summary>命中就加一次引用并返回 bundle；调用方之后必须 <see cref="Release"/> 一次。</summary>
        public bool TryClaim(string sha256, out AssetBundle bundle)
        {
            bundle = null;
            if (string.IsNullOrEmpty(sha256) || !_entries.TryGetValue(sha256, out Entry entry)) return false;
            if (entry.Bundle == null)
            {
                _entries.Remove(sha256);
                return false;
            }
            entry.References++;
            bundle = entry.Bundle;
            return true;
        }

        /// <summary>
        /// 放入刚 `LoadFromMemory` 的 bundle 并持有一次引用。相同 SHA 已经存在时不替换：卸载新 bundle、改用已有的并加一次引用
        /// （并发 Provide 同一文件的去重；返回 false 表示命中了已有项）。
        /// </summary>
        public bool PutOrClaim(string sha256, AssetBundle bundle, out AssetBundle owned)
        {
            if (string.IsNullOrEmpty(sha256)) throw new ArgumentException("sha256 is null or empty.", nameof(sha256));
            if (bundle == null) throw new ArgumentNullException(nameof(bundle));
            if (_entries.TryGetValue(sha256, out Entry entry) && entry.Bundle != null)
            {
                entry.References++;
                owned = entry.Bundle;
                if (!ReferenceEquals(entry.Bundle, bundle))
                {
                    try { bundle.Unload(true); } catch (Exception) { }
                }
                return false;
            }
            _entries[sha256] = new Entry { Bundle = bundle, References = 1 };
            owned = bundle;
            return true;
        }

        /// <summary>归还一次引用；归零时同步卸载并从 store 移除。返回剩余引用数（没有登记时 0）。</summary>
        public int Release(string sha256)
        {
            if (string.IsNullOrEmpty(sha256) || !_entries.TryGetValue(sha256, out Entry entry)) return 0;
            entry.References--;
            if (entry.References > 0) return entry.References;
            _entries.Remove(sha256);
            if (entry.Bundle != null)
            {
                try { entry.Bundle.Unload(true); } catch (Exception) { }
                _unloads++;
            }
            return 0;
        }

        /// <summary>当前引用中的 SHA（排序快照，诊断/证据用）。</summary>
        public IReadOnlyList<string> ActiveHashes()
        {
            var list = new List<string>(_entries.Count);
            foreach (KeyValuePair<string, Entry> pair in _entries)
                if (pair.Value.References > 0) list.Add(pair.Key);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        /// <summary>卸载所有 bundle 并清空（退出/测试）。</summary>
        public void Clear()
        {
            foreach (Entry entry in _entries.Values)
            {
                if (entry.Bundle == null) continue;
                try { entry.Bundle.Unload(true); } catch (Exception) { }
                _unloads++;
            }
            _entries.Clear();
        }
    }
}
