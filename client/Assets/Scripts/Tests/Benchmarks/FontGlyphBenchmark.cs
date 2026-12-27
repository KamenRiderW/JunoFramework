using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI;
using TMPro;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量中文补充字体一次来很多新字时生成字形要多久，看会不会卡。
    /// 动态字体第一次显示某个字时要在主线程上生成它的字形（光栅化、算 SDF、
    /// 放进字形图、传给 GPU），一次来很多新字（聊天、长公告）时会不会卡，看这个。触发：开发者面板 "Font Glyph Benchmark"、
    /// 命令行参数 -runFontGlyphBenchmark（安卓：am start ... -e unity "-runFontGlyphBenchmark"）、WebGL 网址参数 ?runFontGlyphBenchmark。
    /// 做法：等中文补充字体挂上；按 Unicode 顺序从 U+4E00 起取字体里有、还没生成过的汉字，每批 BatchSizes 个，各 Rounds 轮：
    /// 量 TMP_FontAsset.TryAddCharacters（生成这一批字形，含传图）的耗时；最后报字形图的页数和内存。
    /// 结果打 [FontGlyphBenchmark] 日志（一条 SUMMARY，再每行一条 "[FontGlyphBenchmark] | ..."），开发者模式下弹对话框；
    /// 测完（对话框关掉以后）显示一条中文提示 8 秒（SampleNotice，截图用）。只在 Editor 和开发包里有。
    /// 生成的字形留在内存里（和游戏里一样），重启后才会清掉。
    /// </summary>
    public sealed class FontGlyphBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Font Glyph Benchmark";
        public const string RunArgument = "-runFontGlyphBenchmark";

        /// <summary>测完显示的中文提示。</summary>
        public const string SampleNotice = "中文补充字体：你好，世界！欢迎来到游戏。";

        static readonly int[] BatchSizes = { 1, 10, 50, 200 };
        const int Rounds = 5;
        static readonly string[] OkButton = { "OK" };
        static bool _running;
        static int _nextCodePoint = 0x4E00;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            _nextCodePoint = 0x4E00;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Runtime glyph generation of the CJK fallback font.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("FontGlyphBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<FontGlyphBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            var ct = destroyCancellationToken;
            try
            {
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, cancellationToken: ct);
                await UiFonts.EnsureCjkAsync(ct);
                var font = UiFonts.CjkFont;
                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {SystemInfo.graphicsDeviceType}; font {font.name}, " +
                                   $"sampling {font.faceInfo.pointSize}, padding {font.atlasPadding}, atlas {font.atlasWidth}x{font.atlasHeight}, {font.atlasRenderMode}");
                summary.AppendLine($"before: {Describe(font)}");

                foreach (int size in BatchSizes)
                {
                    var times = new List<double>();
                    int added = 0;
                    for (int round = 0; round < Rounds; round++)
                    {
                        string batch = NextNewCharacters(font, size);
                        await UniTask.NextFrame(ct);
                        var sw = Stopwatch.StartNew();
                        font.TryAddCharacters(batch, out string missing);
                        times.Add(sw.Elapsed.TotalMilliseconds);
                        added += batch.Length - (missing?.Length ?? 0);
                    }
                    times.Sort();
                    double median = times[times.Count / 2];
                    summary.AppendLine($"{size} new glyphs: median {median:F2} ms ({median / size:F3} ms/glyph), min {times[0]:F2}, max {times[times.Count - 1]:F2} ms " +
                                       $"(added {added}/{size * Rounds})");
                }

                // 已经生成过的字：再次查找（显示同样的字时的开销）
                string again = CharactersInFont(font, 200);
                var swAgain = Stopwatch.StartNew();
                font.TryAddCharacters(again, out _);
                summary.AppendLine($"200 glyphs already generated: {swAgain.Elapsed.TotalMilliseconds:F2} ms");
                summary.AppendLine($"after: {Describe(font)}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e.Message}");
                Debug.LogError($"[FontGlyphBenchmark] failed: {e}");
            }
            finally
            {
                _running = false;
            }

            string text = summary.ToString();
            Debug.Log($"[FontGlyphBenchmark] SUMMARY\n{text}");
            foreach (var line in text.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"[FontGlyphBenchmark] | {line.TrimEnd()}");
            await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            // 对话框关掉以后显示一条中文提示（截图看中文补充字体在这个平台上的样子；普通模式没有对话框，马上显示）
            NoticeCenter.Show(SampleNotice, 8f);
            Destroy(gameObject);
        }

        /// <summary>从 U+4E00 起按顺序取字体文件里有、还没生成过字形的汉字。</summary>
        static string NextNewCharacters(TMP_FontAsset font, int count)
        {
            // 字体引擎一次只加载一个字体：先加载补充字体的文件，再用它判断哪些字有字形（挑字不计时）。
            UnityEngine.TextCore.LowLevel.FontEngine.LoadFontFace(font.sourceFontFile, font.faceInfo.pointSize);
            var sb = new StringBuilder(count);
            while (sb.Length < count && _nextCodePoint <= 0x9FA5)
            {
                char c = (char)_nextCodePoint++;
                if (font.characterLookupTable.ContainsKey(c)) continue;
                if (UnityEngine.TextCore.LowLevel.FontEngine.TryGetGlyphIndex(c, out uint index) && index != 0) sb.Append(c);
            }
            return sb.ToString();
        }

        static string CharactersInFont(TMP_FontAsset font, int count)
        {
            var sb = new StringBuilder(count);
            foreach (var pair in font.characterLookupTable)
            {
                if (pair.Key < 0x4E00) continue;
                sb.Append((char)pair.Key);
                if (sb.Length >= count) break;
            }
            return sb.ToString();
        }

        static string Describe(TMP_FontAsset font)
        {
            long bytes = 0;
            int pages = 0;
            if (font.atlasTextures != null)
                foreach (var tex in font.atlasTextures)
                {
                    if (tex == null || tex.width <= 1) continue;
                    pages++;
                    bytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(tex);
                }
            return $"{font.characterTable.Count} characters, {pages} atlas page(s), {bytes / 1024.0 / 1024.0:F2} MB";
        }
    }
}
