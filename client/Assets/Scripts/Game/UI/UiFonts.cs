using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using TMPro;
using UnityEngine;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 界面字体：管主字体和中文补充字体的加载和挂接，玩家名字这类事先不知道的汉字靠补充字体显示。
    /// 界面文字都用 TextMeshPro 的主字体 UI/Font/Main（Common 分组，只含 ASCII 和界面固定文字用到的字，
    /// 跟着界面下载、加载）；其他中文（玩家输入的、服务器下发的）由中文补充字体 UI/Font/CJK（UI_FontCjk 分组，GB2312 一二级汉字，约 1.5 MB）显示：
    /// - 登录界面出来后在后台下载、加载（PrefetchCjk，登录场景入口的 OnEnter 调），下好后常驻（PersistentScope），挂进 TextMeshPro 的
    ///   全局补充字体列表（TMP_Settings.fallbackFontAssets），并刷新正在显示的文字：之前显示成空白的字补上。
    /// - 进主场景前要下好（EnsureCjkAsync，主场景入口的 LoadAsync 里等）：主场景入口引用了补充字体，SceneLoader 的下载阶段会一起下载
    ///   （网络失败有提示和 Retry），所以这里多半当帧完成。
    /// - 主字体和样式表从登录界面出来起常驻（HoldMainFont）：动态字体生成过的字形切场景时不丢；而且 WebGL 上 Common 包卸载后重新加载时，
    ///   里面的主字体资源和样式表会报"脚本丢失"（The referenced script is missing）、界面文字全空（2026-09-27 实测，Windows 没有；根因没查清），常驻就不会重新加载。
    /// - 挂在全局列表而不是主字体上：主字体随 Common 包卸载、重新加载时不会丢，主字体资源本身也不被改。只改内存：
    ///   编辑器里退出 Play 时摘掉（UiFontsEditorGuard），构建前检查 TMP 设置里的补充字体列表是空的（不然补充字体会被打进安装包）。
    /// 失败处理：后台下载失败只打警告（下次 EnsureCjkAsync 会重试）；EnsureCjkAsync 失败抛给调用方。
    /// Editor 和开发包里另有缺字警告（第 8 项第 3 步）：补充字体挂上以后，显示了主字体和补充字体里都没有的字，打一条 [UI] Missing glyph 警告。
    /// </summary>
    public static class UiFonts
    {
        static UniTaskCompletionSource _cjk;
        static TMP_FontAsset _cjkFont;
        static bool _mainHeld;

        /// <summary>中文补充字体已经挂上。</summary>
        public static bool IsCjkReady => _cjkFont != null;

        /// <summary>中文补充字体正在下载、加载。</summary>
        public static bool IsCjkLoading => _cjk != null && _cjkFont == null;

        /// <summary>主字体和样式表已经常驻（Common 包不再卸载）。</summary>
        public static bool IsMainFontHeld => _mainHeld;

        /// <summary>挂上的中文补充字体；还没挂上时为 null。</summary>
        public static TMP_FontAsset CjkFont => _cjkFont;

        /// <summary>
        /// 让主字体和样式表常驻（加载进常驻作用域，所在的 Common 包从此不卸载）：动态字体生成过的字形在切场景时不会丢掉、重新生成。
        /// 登录界面出来时调用（那时 Common 已经随登录界面下载、加载，这里当帧完成）。失败只打警告。
        /// </summary>
        public static void HoldMainFont()
        {
            if (_mainHeld) return;
            _mainHeld = true;
            HoldMainFontAsync().Forget();
        }

        static async UniTaskVoid HoldMainFontAsync()
        {
            try
            {
                var scope = Services.PersistentScope;
                await scope.LoadAsync<TMP_FontAsset>(FrameworkKeys.UI_Font_Main, scope.Token);
                await scope.LoadAsync<Controls.UiTextStyleSheet>(FrameworkKeys.UI_TextStyles, scope.Token);
            }
            catch (Exception e)
            {
                _mainHeld = false;
                if (!(e is OperationCanceledException)) GameLog.Warn($"[UI] Could not keep the main font resident: {e.Message}");
            }
        }

        /// <summary>在后台下载、加载中文补充字体（已经开始或已经挂上时什么也不做）。失败只打警告。</summary>
        public static void PrefetchCjk()
        {
            EnsureCjkAsync().Forget(e =>
            {
                if (!(e is OperationCanceledException))
                    GameLog.Warn($"[UI] CJK fallback font prefetch failed, will retry when needed: {e.Message}");
            });
        }

        /// <summary>等中文补充字体挂上（还没开始就开始；上次失败了就重试）。取消只取消这次等待，不取消后台的加载。</summary>
        public static UniTask EnsureCjkAsync(CancellationToken ct = default)
        {
            if (_cjk == null)
            {
                _cjk = new UniTaskCompletionSource();
                LoadCjkAsync(_cjk).Forget();
            }
            return ct.CanBeCanceled ? _cjk.Task.AttachExternalCancellation(ct) : _cjk.Task;
        }

        static async UniTaskVoid LoadCjkAsync(UniTaskCompletionSource done)
        {
            try
            {
                // 跨场景的后台任务用常驻作用域的令牌（不能用场景里对象的 destroyCancellationToken）。
                var scope = Services.PersistentScope;
                var font = await scope.LoadAsync<TMP_FontAsset>(FrameworkKeys.UI_Font_CJK, scope.Token);
                Register(font);
                done.TrySetResult();
            }
            catch (Exception e)
            {
                if (_cjk == done) _cjk = null; // 下次调用时重试
                done.TrySetException(e);
            }
        }

        static void Register(TMP_FontAsset font)
        {
            // TextMeshPro 3.0.7 在编辑器里给动态字体开第二页字形图时直接用内部缓存 m_AtlasTexture（不存盘，进 Play 后是空的），
            // 没人读过 atlasTexture 属性时会空引用。先读一次把它填上（包里没有那段编辑器代码，读一次也没有副作用）。
            _ = font.atlasTexture;
            var fallbacks = TMP_Settings.fallbackFontAssets;
            if (fallbacks != null && !fallbacks.Contains(font)) fallbacks.Add(font);
            _cjkFont = font;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            InstallMissingGlyphCheck();
#endif
            RefreshTexts();
            GameLog.Info($"[UI] CJK fallback font ready: {font.name}.");
        }

        /// <summary>让所有 TextMeshPro 文字（含隐藏的）下次画的时候重新查字形：挂上补充字体后，之前缺的字补上。</summary>
        public static void RefreshTexts()
        {
            foreach (var text in UnityEngine.Object.FindObjectsOfType<TMP_Text>(true))
                text.havePropertiesChanged = true;
        }

        /// <summary>从全局补充字体列表里摘掉中文补充字体（编辑器退出 Play 时；字体资源本身由常驻作用域管）。</summary>
        public static void Unregister()
        {
            var fallbacks = TMP_Settings.instance != null ? TMP_Settings.fallbackFontAssets : null;
            if (fallbacks != null && _cjkFont != null) fallbacks.Remove(_cjkFont);
            _cjkFont = null;
            _cjk = null;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        // ---- 缺字警告（第 8 项第 3 步，只在 Editor 和开发包里）----
        // TextMeshPro 3.0.7 没有缺字事件（3.2 才有），它自带的缺字警告在补充字体挂上之前会刷屏，TMP 设置里关掉了。
        // 这里挂在 TMP 的"文字重新生成"事件上（播放器里也会发）：补充字体挂上以后，某个字在主字体和补充字体里都没有
        // （GB2312 以外的字、表情），打一条警告，每个字只打一次。补充字体挂上之前（或测试里暂时摘掉时）不查：中文本来就会先空白。
        // 界面固定文字用到的字由构建前检查保证在主字体里；这里兜住代码里拼出来的文字和服务器下发的文字。

        static readonly HashSet<int> _missingReported = new HashSet<int>();
        static bool _missingCheckInstalled;

        /// <summary>这次启动里报过缺字警告的字（Unicode 码位；测试用）。</summary>
        public static IReadOnlyCollection<int> MissingGlyphsReported => _missingReported;

        static void InstallMissingGlyphCheck()
        {
            if (_missingCheckInstalled) return;
            _missingCheckInstalled = true;
            TMPro_EventManager.TEXT_CHANGED_EVENT.Add(OnTextChanged);
        }

        static void OnTextChanged(UnityEngine.Object obj)
        {
            if (_cjkFont == null || !(obj is TMP_Text text)) return;
            var fallbacks = TMP_Settings.fallbackFontAssets;
            if (fallbacks == null || !fallbacks.Contains(_cjkFont)) return;
            // 直接看原文：富文本标签只有 ASCII，主字体里都有，不会误报。
            string s = text.text;
            if (string.IsNullOrEmpty(s)) return;
            for (int i = 0; i < s.Length; i++)
            {
                int code = s[i];
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    code = char.ConvertToUtf32(s[i], s[i + 1]);
                    i++;
                }
                if (IsInvisible(code) || _missingReported.Contains(code) || HasGlyph(text.font, (uint)code)) continue;
                _missingReported.Add(code);
                GameLog.Warn($"[UI] Missing glyph '{char.ConvertFromUtf32(code)}' (U+{code:X4}) in '{text.name}': " +
                                 "not in the main font or the CJK fallback font, shown as blank.", text);
            }
        }

        /// <summary>控制字符、空白、零宽字符：不画字形，不查。</summary>
        static bool IsInvisible(int code) =>
            code < 0x20 || code == 0x7F || code <= 0xFFFF && char.IsWhiteSpace((char)code)
            || code >= 0x200B && code <= 0x200F || code == 0x2060 || code == 0xFEFF || code == 0x00AD;

        /// <summary>文字重新生成后，能显示的字已经进了字体的字符表（动态字体在排版时生成）：查主字体、它自己的补充字体和全局补充字体。</summary>
        static bool HasGlyph(TMP_FontAsset font, uint unicode)
        {
            if (font != null)
            {
                if (font.characterLookupTable.ContainsKey(unicode)) return true;
                if (font.fallbackFontAssetTable != null)
                    foreach (var fallback in font.fallbackFontAssetTable)
                        if (fallback != null && fallback.characterLookupTable.ContainsKey(unicode)) return true;
            }
            var global = TMP_Settings.fallbackFontAssets;
            if (global != null)
                foreach (var fallback in global)
                    if (fallback != null && fallback.characterLookupTable.ContainsKey(unicode)) return true;
            return false;
        }
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            _cjk = null;
            _cjkFont = null;
            _mainHeld = false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (_missingCheckInstalled) TMPro_EventManager.TEXT_CHANGED_EVENT.Remove(OnTextChanged);
            _missingCheckInstalled = false;
            _missingReported.Clear();
#endif
        }
    }
}
