using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 字体文件重新导入时，清掉还依赖旧文件的缓存和字形，免得查字和显示出错。
    /// 字体文件指 .ttf / .otf，比如 Unity 开着时跑了 make_font.py（docs/modules/ui-system.md 重新生成字体那条）。
    /// Unity 的字体引擎（FontEngine）按字体对象缓存加载过的字体；文件换掉、重新导入后字体对象不变，缓存却指向失效的数据：
    /// LoadFontFace 照样成功，查什么字都得到 0，脚本重新加载（进 Play）也清不掉。界面文字规矩、出包前的缺字检查、TMP 的动态字体都受影响。所以：
    /// 1. 马上清掉字体引擎的缓存（UnloadAllFontFaces；谁要用再重新加载）。
    /// 2. 马上清掉用这个字体文件的 TMP 字体资源的缺字名单：TMP 查不到的字记进去以后不再试（脚本重新加载时才清空），
    ///    生成字体以前查过的新字不清的话还当成缺字。TMP 没有公开接口，用反射；TMP 升级后找不到这个字段时打一条错误，其余照做。
    /// 3. 这次导入结束后（下一次编辑器更新），清掉用这个字体文件的动态字体资源里 Editor 生成的字形并存盘（UiFontTools.ClearDynamicFontData）：
    ///    它们是按旧文件的字形编号存的，新文件里编号会变，TMP 按编号复用已有字形时会显示成别的字。提交的状态本来就是空的。
    ///    用 update 不用 delayCall（编辑器失焦时 delayCall 一直不执行）；排着时脚本重新加载了，由静态构造按 SessionState 接着做。
    /// 只在编辑器里。TMP 自己的导入处理只管字体资源和贴图，不管字体文件。
    /// </summary>
    [InitializeOnLoad]
    public sealed class UiFontReimport : AssetPostprocessor
    {
        /// <summary>TMP_FontAsset 里"字体文件里没有的字"的名单（TextMeshPro 3.0.7：internal HashSet&lt;uint&gt;）。</summary>
        const string MissingUnicodesField = "m_MissingUnicodesFromFontFile";

        // 排着的第 3 步：重新导入的字体文件（换行分隔）、第 2 步清了几个缺字名单（日志用）
        const string PendingFilesKey = "JunoFramework.UiFontReimport.Files";
        const string PendingMissingKey = "JunoFramework.UiFontReimport.MissingCleared";

        static readonly FieldInfo MissingUnicodes =
            typeof(TMP_FontAsset).GetField(MissingUnicodesField, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        static bool _scheduled;

        static UiFontReimport()
        {
            if (PendingFiles().Count > 0) Schedule();
        }

        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            var fontFiles = new HashSet<string>(importedAssets.Where(IsFontFile), StringComparer.OrdinalIgnoreCase);
            if (fontFiles.Count == 0) return;

            FontEngine.UnloadAllFontFaces();
            int missingCleared = ClearMissingUnicodes(fontFiles, out string problem);
            if (problem != null) Debug.LogError($"[UiFontReimport] {problem}");

            fontFiles.UnionWith(PendingFiles());
            SessionState.SetString(PendingFilesKey, string.Join("\n", fontFiles));
            SessionState.SetInt(PendingMissingKey, SessionState.GetInt(PendingMissingKey, 0) + missingCleared);
            Schedule();
        }

        static void Schedule()
        {
            if (_scheduled) return;
            _scheduled = true;
            EditorApplication.update += ClearGlyphs;
        }

        /// <summary>第 3 步：清掉用这些字体文件的动态字体资源里 Editor 生成的字形，打一行日志。</summary>
        static void ClearGlyphs()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return; // 等编译、导入完
            EditorApplication.update -= ClearGlyphs;
            _scheduled = false;
            var fontFiles = PendingFiles();
            int missingCleared = SessionState.GetInt(PendingMissingKey, 0);
            SessionState.EraseString(PendingFilesKey);
            SessionState.EraseInt(PendingMissingKey);
            if (fontFiles.Count == 0) return;

            int glyphsCleared = UiFontTools.ClearDynamicFontData(UiFontTools.DynamicFonts().Where(font => UsesAny(font, fontFiles)));
            Debug.Log($"[UiFontReimport] 字体文件重新导入了（{string.Join("、", fontFiles.Select(Path.GetFileName))}）："
                      + $"清掉了字体引擎的缓存、{missingCleared} 个字体资源的缺字名单、{glyphsCleared} 个动态字体资源里 Editor 生成的字形。");
        }

        static HashSet<string> PendingFiles() =>
            new HashSet<string>(SessionState.GetString(PendingFilesKey, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase);

        static bool IsFontFile(string path) =>
            path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) && AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(Font);

        static bool UsesAny(TMP_FontAsset font, HashSet<string> fontFiles) =>
            font != null && font.sourceFontFile != null && fontFiles.Contains(AssetDatabase.GetAssetPath(font.sourceFontFile));

        /// <summary>第 2 步：清掉已加载的、用这些字体文件的 TMP 字体资源的缺字名单（只在内存里），返回清了几个（名单本来是空的不算）。</summary>
        static int ClearMissingUnicodes(HashSet<string> fontFiles, out string problem)
        {
            problem = null;
            var fonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>().Where(font => UsesAny(font, fontFiles)).ToList();
            if (fonts.Count == 0) return 0;
            if (MissingUnicodes == null || MissingUnicodes.FieldType != typeof(HashSet<uint>))
            {
                problem = $"找不到 TMP_FontAsset.{MissingUnicodesField}（TextMeshPro 版本变了），没法清 TMP 的缺字名单：重新生成字体以前查过的字，"
                          + "编辑器里还会当成缺字，进一次 Play 或重启 Unity 就好。要改这里，原因和做法见 docs/modules/ui-system.md。";
                return 0;
            }
            int cleared = 0;
            foreach (var font in fonts)
            {
                if (!(MissingUnicodes.GetValue(font) is HashSet<uint> set) || set.Count == 0) continue;
                set.Clear();
                cleared++;
            }
            return cleared;
        }
    }
}
