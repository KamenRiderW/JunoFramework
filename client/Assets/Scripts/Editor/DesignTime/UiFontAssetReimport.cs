using System;
using TMPro;
using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 字体资源（TMP_FontAsset）重新导入以后，重建 TMP 的字形/字符查找表。
    /// TMP 3.0.7 的查找表（m_CharacterLookupDictionary、m_GlyphLookupDictionary）只在 ReadFontAssetDefinition 里建；
    /// 重新导入把序列化的字形表、字符表、字形图换成磁盘上的版本时不会重建，内存里还留着旧的字形对象。
    /// 磁盘上是清空过的版本时，这些字形的 atlasIndex 指向已经不存在的第 2 张起的字形图，下一次排版在
    /// TMP_MaterialManager.GetFallbackMaterial 里抛 IndexOutOfRangeException：同一 Editor domain 连续跑正式包内容检查/界面适配检查，
    /// 中途字体资源被存盘又被还原（git checkout）来回导入时碰到过，根因见 docs/modules/ui-system.md。
    /// 导入后按现在的表重读一遍，和域重载后第一次用一样。只在编辑器里。
    /// </summary>
    [InitializeOnLoad]
    public sealed class UiFontAssetReimport : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            foreach (string path in importedAssets)
            {
                if (!path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) continue;
                if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) continue;
                if (AssetDatabase.GetMainAssetTypeAtPath(path) != typeof(TMP_FontAsset)) continue;
                var font = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(path);
                if (font != null) font.ReadFontAssetDefinition();
            }
        }
    }
}
