using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game.UI;
using TMPro;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 界面字体的编辑器工具：清掉动态字体里 Editor 生成的字形，并检查进安装包的 TMP 设置不带字体。
    /// docs/modules/ui-system.md "字体"。分三样：
    /// - 动态字体资源（TextMeshPro 的 Dynamic 模式）在 Editor 里显示文字时会把生成的字形写进资源本身。构建前清空（否则这些字形会被打进包，
    ///   包的内容随编辑器状态变），退出 Play 时也清空（少一些 git 里的无谓改动）；菜单 JunoFramework/资源/清掉字体里 Editor 生成的字形。
    ///   字体文件被重新导入时也清（用到这个文件的那几个，UiFontReimport）。
    /// - 退出 Play 时摘掉运行时挂上的中文补充字体（UiFonts 改的是 TMP 设置在内存里的补充字体列表）。
    /// - TMP 设置（Assets/TextMesh Pro/Resources/TMP Settings.asset）在 Resources 里，会进安装包：它不能引用任何字体、贴图集，
    ///   补充字体列表必须是空的（界面字体都在远程的 Addressables 里）。构建前检查。
    /// </summary>
    [InitializeOnLoad]
    public static class UiFontTools
    {
        public const string FontsFolder = AssetConventions.FontsFolder;
        public const string TmpSettingsPath = "Assets/TextMesh Pro/Resources/TMP Settings.asset";

        static UiFontTools()
        {
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode)
                {
                    UiFonts.Unregister();
                    // 保险：提交的状态本来就是空的，Play 里无论谁往里加过都清掉。
                    var fallbacks = TMP_Settings.instance != null ? TMP_Settings.fallbackFontAssets : null;
                    if (fallbacks != null && fallbacks.Count > 0) fallbacks.Clear();
                }
                else if (state == PlayModeStateChange.EnteredEditMode)
                {
                    ClearDynamicFontData();
                }
            };
        }

        internal static void ClearMenu()
        {
            int count = ClearDynamicFontData();
            Debug.Log($"[UiFontTools] 清空了 {count} 个动态字体资源里 Editor 生成的字形（{FontsFolder} 下的动态字体一共 {DynamicFonts().Count()} 个）。");
        }

        /// <summary>Assets/Fonts/ 下 Dynamic 模式的 TextMeshPro 字体资源。</summary>
        public static IEnumerable<TMP_FontAsset> DynamicFonts() =>
            AssetDatabase.FindAssets("t:" + nameof(TMP_FontAsset), new[] { FontsFolder.TrimEnd('/') })
                .Select(guid => AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(AssetDatabase.GUIDToAssetPath(guid)))
                .Where(font => font != null && font.atlasPopulationMode == AtlasPopulationMode.Dynamic);

        /// <summary>
        /// 清空动态字体资源里生成的字形和字形图（主图变成 0×0，多出来的字形图子资源从文件里摘掉），存盘。返回清空了几个（本来就是空的不算）。
        /// TMP 的 ClearFontAssetData 对第 2 张起的字形图只 DestroyImmediate、不从资源文件里摘掉，子资源会留在 .asset 里没人引用、跟着进包，这里自己摘。
        /// </summary>
        public static int ClearDynamicFontData() => ClearDynamicFontData(DynamicFonts());

        /// <summary>同上，只清给出的这几个（UiFontReimport：用到被重新导入的字体文件的那几个）。</summary>
        public static int ClearDynamicFontData(IEnumerable<TMP_FontAsset> fonts)
        {
            int cleared = 0;
            foreach (var font in fonts)
            {
                // 查找表可能是旧的（字体资源被重新导入过，见 UiFontAssetReimport）：先按现在的表重建，下面按表判断空不空。
                if (LookupIsStale(font)) font.ReadFontAssetDefinition();
                var extras = ExtraAtlases(font);
                bool empty = font.characterTable.Count == 0 && font.glyphTable.Count == 0 && extras.Count == 0 &&
                             (font.atlasTextures == null || font.atlasTextures.Length <= 1) &&
                             (font.atlasTexture == null || font.atlasTexture.width <= 1);
                if (empty) continue;
                // 先从文件里摘掉：还在 atlasTextures 里的那些 ClearFontAssetData 会 Destroy，摘要在那之前
                foreach (var texture in extras) AssetDatabase.RemoveObjectFromAsset(texture);
                font.ClearFontAssetData(true);
                foreach (var texture in extras)
                    if (texture != null) Object.DestroyImmediate(texture, true);
                EditorUtility.SetDirty(font);
                AssetDatabase.SaveAssetIfDirty(font);
                cleared++;
            }
            return cleared;
        }

        /// <summary>
        /// 主字形图以外的字形图子资源：文件里已经有的（早先清字形时留下的孤儿，或存过盘的第 2 张起的字形图），
        /// 加上 TMP 刚 AddObjectToAsset 进来、还没存盘的（atlasTextures 里已经是持久对象，文件里还看不到）。
        /// </summary>
        static List<Texture2D> ExtraAtlases(TMP_FontAsset font)
        {
            var main = font.atlasTextures != null && font.atlasTextures.Length > 0 ? font.atlasTextures[0] : font.atlasTexture;
            var extras = new HashSet<Texture2D>(AssetDatabase.LoadAllAssetRepresentationsAtPath(AssetDatabase.GetAssetPath(font)).OfType<Texture2D>());
            if (font.atlasTextures != null)
                foreach (var texture in font.atlasTextures)
                    if (texture != null && EditorUtility.IsPersistent(texture)) extras.Add(texture);
            if (main != null) extras.Remove(main);
            return extras.ToList();
        }

        /// <summary>
        /// 把查找表和现在的字形表对不上的字体资源按表重读一遍（<see cref="TMP_FontAsset.ReadFontAssetDefinition"/>），
        /// 和域重载后第一次用一样，返回重读了几个。字体资源被重新导入后 TMP 不会自己重建查找表（见 UiFontAssetReimport）：
        /// 磁盘上的表清空时，查找表里还留着旧的字形对象，atlasIndex 指向已经不存在的第 2 张起的字形图，排版时
        /// TMP_MaterialManager.GetFallbackMaterial 会越界。排版工具在用字体资源之前调一次，兜住别的来路的陈旧状态。
        /// </summary>
        public static int RebuildStaleLookups(IEnumerable<TMP_FontAsset> fonts)
        {
            int rebuilt = 0;
            var seen = new HashSet<int>();
            foreach (var font in fonts)
            {
                if (font == null || !seen.Add(font.GetInstanceID()) || !LookupIsStale(font)) continue;
                font.ReadFontAssetDefinition();
                rebuilt++;
            }
            return rebuilt;
        }

        /// <summary>
        /// 查找表里有没有和现在的字形表/字形图对不上的条目：字形没了，或者它用的字形图 index 超出了 atlasTextures、那个位置是空的（销毁了）。
        /// 查找表还没建时不算（第一次访问会自己按表建）。
        /// </summary>
        internal static bool LookupIsStale(TMP_FontAsset font)
        {
            var lookup = font.characterLookupTable;
            if (lookup == null || lookup.Count == 0) return false;
            int atlases = font.atlasTextures != null ? font.atlasTextures.Length : 0;
            foreach (var pair in lookup)
            {
                var glyph = pair.Value != null ? pair.Value.glyph : null;
                if (glyph == null || glyph.atlasIndex < 0 || glyph.atlasIndex >= atlases || font.atlasTextures[glyph.atlasIndex] == null)
                    return true;
            }
            return false;
        }

        /// <summary>TMP 设置不引用任何字体、贴图集，补充字体列表是空的。</summary>
        public static bool CheckTmpSettings(out string problem)
        {
            problem = null;
            var settings = AssetDatabase.LoadAssetAtPath<TMP_Settings>(TmpSettingsPath);
            if (settings == null)
            {
                problem = $"找不到 {TmpSettingsPath}（TextMeshPro 的设置，见 docs/modules/ui-system.md）";
                return false;
            }
            var so = new SerializedObject(settings);
            var issues = new List<string>();
            if (so.FindProperty("m_defaultFontAsset").objectReferenceValue != null) issues.Add("默认字体（Default Font Asset）要为空");
            if (so.FindProperty("m_defaultSpriteAsset").objectReferenceValue != null) issues.Add("默认贴图集（Default Sprite Asset）要为空");
            if (so.FindProperty("m_fallbackFontAssets").arraySize > 0) issues.Add("补充字体列表（Fallback Font Assets）要为空，中文补充字体由 UiFonts 在运行时挂上");
            if (issues.Count == 0) return true;
            problem = $"{TmpSettingsPath} 在 Resources 里、会进安装包，引用的字体会跟着进安装包：" + string.Join("；", issues);
            return false;
        }
    }
}
