using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game.Audio;
using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 编辑器里查音效表：按类别列出项目里所有音效表的声音名字，检查和 Inspector 共用。
    /// 音效表是项目里所有的 SoundTable 资源。
    /// </summary>
    public static class SoundTables
    {
        static List<string> _paths;

        /// <summary>项目里所有音效表（Assets 下）。路径缓存到项目里的资源有变化为止（Inspector 每次重画都要用）。</summary>
        public static List<SoundTable> All()
        {
            if (_paths == null)
            {
                _paths = AssetDatabase.FindAssets("t:" + nameof(SoundTable), new[] { "Assets" })
                    .Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p).ToList();
                EditorApplication.projectChanged -= Invalidate;
                EditorApplication.projectChanged += Invalidate;
            }
            return _paths.Select(AssetDatabase.LoadAssetAtPath<SoundTable>).Where(t => t != null).ToList();
        }

        static void Invalidate() => _paths = null;

        /// <summary>所有表里这几类（空 = 全部）的名字，排好序、去重。</summary>
        public static List<string> Names(IReadOnlyList<SoundKind> kinds) =>
            All().SelectMany(t => t.Entries).Where(e => e != null && !string.IsNullOrEmpty(e.Name) && SoundNameAttribute.Allows(kinds, e.Kind))
                .Select(e => e.Name).Distinct().OrderBy(n => n).ToList();

        /// <summary>按名字在所有表里找（第一个）。</summary>
        public static SoundTable.Entry Find(string soundName, out SoundTable table)
        {
            foreach (var t in All())
            {
                var entry = t.Find(soundName);
                if (entry == null) continue;
                table = t;
                return entry;
            }
            table = null;
            return null;
        }
    }
}
