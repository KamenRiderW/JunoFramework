using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using JunoFramework.Game;
using JunoFramework.Game.UI.Controls;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 对图：把生成的窗口和示例图对齐着比，出一张对比图，算出每个图片节点偏了多少像素。
    /// docs/modules/ui-system.md 第 6 节。没有菜单，在编辑器代码里调。
    /// - 按设计分辨率（竖屏 720×1280 / 横屏 1280×720）、没有刘海离屏渲染：界面缩放是 1，和示例图 1:1。
    /// - 对齐：示例图对应的节点（一般是面板）拿它的切图在示例图里找位置，两边的中心对上；整屏的示例图对应 SafeArea，按框对齐。示例图透明的地方不比。
    /// - 主要的数：每个图片节点拿切图在示例图里找（原大小、生成的大小各找一次；拉伸了的九宫格按四个角找），和生成的位置、大小比，差超过 Tolerance 的算"偏了"，
    ///   给出"要挪多少"（按节点的轴心算，和描述的 pos 同向）。只比切图里不透明的像素、颜色差截断，压在上面的字不至于把位置拉偏；离生成的位置远的候选稍微扣分，几张一样的图认近的那张
    ///   （全图的候选按这张图在界面里用了几次留，生成的位置附近另找一遍）；几个节点还是认到同一处时，离得远的按"找不到"算。半透明的节点只作参考、不算偏了。
    /// - 文字的字体和示例图不同，不找，只给生成的字的位置，看叠加图。整张图的平均差只当参考（字体不同，线性颜色空间下半透明的混合也不同）。
    /// - 输出 TestOutput/UiCompare/界面名/round-NN.png 和 .txt（不进 git，每对一次加一轮）：从左到右是示例图、生成的、叠加（示例图 50%）、差异和框。
    /// 也管离屏渲染（Render、SetText、SetActive，原来的 UiPreviewRender 并进来）。正反例：菜单 JunoFramework/自检工具/正反例：对图（UiMockupCompareCheckTest）。
    /// </summary>
    public static class UiMockupCompare
    {
        public const string OutputRoot = "TestOutput/UiCompare";

        /// <summary>位置、大小差超过几个像素算"偏了"。</summary>
        public const int Tolerance = 4;

        /// <summary>整屏的示例图对应的节点（按框对齐）。</summary>
        public const string SafeAreaName = "SafeArea";

        public const string Good = "对得上";
        public const string Fair = "大致";
        public const string Lost = "找不到";

        /// <summary>差值（0 = 一样，1 = 完全不像）不到 GoodScore 算"对得上"，不到 FairScore 算"大致"，再高算找不到（位置不可信）。</summary>
        const float GoodScore = 0.12f;

        const float FairScore = 0.35f;

        /// <summary>颜色差（三个通道差的和，0–765）截断在这里：压在上面的字、盖住的部分只算有限的差，不至于把位置拉偏。示例图透明的地方按这么多算。</summary>
        const int ColorClip = 230;

        /// <summary>挑候选时离生成的位置每远 100 像素，差值加这么多：几张一样的图认近的那张；真的偏得远时，示例图里的那张照样比近处不像的强。</summary>
        const float DistancePenalty = 0.04f;

        /// <summary>细找时同一处会落在相邻的几个像素上：离得这么近的候选只留最像的，免得挑的时候被拉向生成的位置。</summary>
        const int MergeDistance = 6;

        /// <summary>节点的不透明度（颜色的 alpha × 上层 CanvasGroup 的）低于这个算半透明：示例图里和底下的颜色混在一起，比不准，位置只作参考、不算偏了。</summary>
        const float SemiTransparentAlpha = 0.9f;

        /// <summary>知道生成的位置时，在它附近这么大的范围里再找一遍（不靠全图的候选），偏得不远的节点一定找得到自己的那一处。</summary>
        const int LocalRadius = 24;

        const int MaxSamples = 1500;
        const int MaxCoarseSamples = 400;
        const int MinSamples = 12;

        /// <summary>全图粗找时最少留几个候选；同一张图在界面里用了 N 次时留 2N + 2 个（一排一样的图都进得了候选）。</summary>
        const int CoarseCandidates = 6;
        const int MinCorner = 4;
        const int Margin = 16;
        const int Gap = 8;
        const string Tag = "[UiMockupCompare]";
        static readonly Regex RoundPattern = new Regex(@"^round-(\d+)\.png$");

        public sealed class Options
        {
            /// <summary>输出放哪，默认 TestOutput/UiCompare/预制体名。</summary>
            public string OutDir;

            /// <summary>渲染前改内容（打开默认隐藏的部分、填示例文字），和 Render 的 setup 一样。</summary>
            public Action<GameObject> Setup;

            /// <summary>不打日志（正反例用）。</summary>
            public bool Quiet;
        }

        /// <summary>一个图片节点的结果。矩形都是示例图的像素、左下角为原点（报告里换成左上角为原点）。</summary>
        public sealed class NodeResult
        {
            public int Index;
            public string Path;
            public Rect Generated;
            public Rect? Found;
            public float Score = 1f;

            /// <summary>Good、Fair、Lost。</summary>
            public string Confidence = Lost;

            /// <summary>要挪多少（按节点的轴心算，y 向上，和描述的 pos 同向）。</summary>
            public Vector2Int Move;

            /// <summary>示例图里的大小减生成的大小。</summary>
            public Vector2Int SizeDiff;

            public bool Off;
            public string Note;

            /// <summary>半透明的节点（不透明度低于 0.9）：位置只作参考，不算偏了。</summary>
            public bool SemiTransparent;

            /// <summary>和编号是这个的节点认到了示例图里同一处（一样的图）：这个节点的位置不可信，按"找不到"算。0 = 没有。</summary>
            public int SameSpotAs;
        }

        public sealed class TextResult
        {
            public string Path;
            public Rect Generated;
        }

        public sealed class Result
        {
            public bool Ok => Errors.Count == 0;
            public readonly List<string> Errors = new List<string>();
            public readonly List<NodeResult> Images = new List<NodeResult>();
            public readonly List<TextResult> Texts = new List<TextResult>();
            public string PrefabPath;
            public string ImagePath;
            public string ReportPath;
            public int Round;

            /// <summary>渲染坐标 = 示例图坐标 + Shift。</summary>
            public Vector2Int Shift;

            /// <summary>示例图不透明的地方和生成的平均差（0–1），只当参考。</summary>
            public float MeanDiff;

            /// <summary>
            /// 对应的节点的切图在界面里还用在几处（别的图片节点用同一张图）：大于 0 时对齐可能认到示例图里别的那几处（找它时还不知道位置，
            /// 认不了"近的"），报告里写一条"注意"（文档验收里碰到的：拿一排一样的星星里的一颗对齐，认到了最左边那颗）。
            /// </summary>
            public int AnchorSharedSprite;

            public string Report;
            public int OffCount => Images.Count(n => n.Off);
            public int LostCount => Images.Count(n => n.Confidence == Lost);
            public NodeResult Find(string path) => Images.FirstOrDefault(n => n.Path == path);

            public override string ToString() => Ok ? Report : $"{Tag} 没对图：" + string.Join("；", Errors);
        }

        // ---- 入口 ----

        /// <summary>按布局描述对图：预制体是描述生成的那个，示例图和对应的节点照描述的 mockup。生成后要等编译完再对。</summary>
        public static Result Compare(string descriptionPath, Options options = null)
        {
            options ??= new Options();
            var result = new Result();
            if (!File.Exists(descriptionPath))
            {
                result.Errors.Add($"找不到描述文件 {descriptionPath}");
                return Finish(result, options);
            }
            var spec = UiLayoutSpecReader.Parse(File.ReadAllText(descriptionPath, Encoding.UTF8), out string parseError);
            if (spec == null)
            {
                result.Errors.Add(parseError);
                return Finish(result, options);
            }
            if (spec.Mockup == null || string.IsNullOrEmpty(spec.Mockup.Image))
            {
                result.Errors.Add("描述里没有 mockup（示例图）");
                return Finish(result, options);
            }
            string folder = string.IsNullOrEmpty(spec.Folder) ? UiPrefabBuilder.DefaultFolder : spec.Folder.TrimEnd('/');
            string anchor = string.IsNullOrEmpty(spec.Mockup.Node) ? SafeAreaName : SafeAreaName + "/" + spec.Mockup.Node;
            return Compare($"{folder}/{spec.Name}.prefab", spec.Mockup.Image, anchor, options);
        }

        /// <summary>
        /// 对图。anchorPath：示例图对应的节点（相对预制体根节点，如 "SafeArea/Panel"）；它要是一张图，或者和示例图一样大（整屏的写 "SafeArea"）。
        /// </summary>
        public static Result Compare(string prefabPath, string mockupPath, string anchorPath, Options options = null)
        {
            options ??= new Options();
            var result = new Result { PrefabPath = prefabPath };
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (prefab == null) result.Errors.Add($"找不到预制体 {prefabPath}（刚生成的要等编译完）");
            Pixels mockup = null;
            if (string.IsNullOrEmpty(mockupPath) || !File.Exists(mockupPath)) result.Errors.Add($"找不到示例图 {mockupPath}");
            else
            {
                mockup = Pixels.Load(mockupPath);
                if (mockup == null) result.Errors.Add($"读不了示例图 {mockupPath}（要是 PNG 或 JPG）");
            }
            if (!result.Ok) return Finish(result, options);

            var mode = ScreenFitSetup.ProjectMode;
            var design = GameScreen.DesignSizeOf(mode);
            var device = new UiLayoutPreview.Device("对图", Mathf.RoundToInt(design.x), Mathf.RoundToInt(design.y));
            using (var preview = new UiLayoutPreview(prefab, mode, options.Setup))
            {
                preview.Arrange(device);
                var root = preview.Instance.transform;
                var anchor = string.IsNullOrEmpty(anchorPath) ? root : root.Find(anchorPath);
                if (anchor == null)
                {
                    result.Errors.Add($"预制体里没有 {anchorPath}（示例图对应的节点）");
                    return Finish(result, options);
                }
                var texture = preview.RenderTexture2D();
                Pixels render;
                try
                {
                    render = Pixels.From(texture);
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }

                var targets = CollectImages(preview, root);
                var finder = new Finder(mockup);
                var sources = new Dictionary<Sprite, Pixels>();

                // 对齐
                var anchorTarget = targets.FirstOrDefault(t => t.Image.transform == anchor);
                Located anchorFound = null;
                if (anchorTarget != null)
                {
                    anchorFound = Locate(finder, anchorTarget, null, sources);
                    if (anchorFound == null)
                    {
                        result.Errors.Add($"在示例图里找不到 {anchorPath} 的切图（{anchorTarget.Note ?? "比示例图还大，或者几乎是透明的"}）");
                        return Finish(result, options);
                    }
                    result.Shift = ToInt(anchorTarget.Drawn.center - anchorFound.Rect.center);
                    result.AnchorSharedSprite = targets.Count(t => t != anchorTarget && t.Image.sprite == anchorTarget.Image.sprite);
                }
                else
                {
                    var box = preview.ScreenRect((RectTransform)anchor);
                    if (Mathf.Abs(box.width - mockup.W) > 2f || Mathf.Abs(box.height - mockup.H) > 2f)
                    {
                        result.Errors.Add($"{anchorPath} 不是一张图，大小（{box.width:F0}×{box.height:F0}）也和示例图（{mockup.W}×{mockup.H}）对不上，对不齐");
                        return Finish(result, options);
                    }
                    result.Shift = ToInt(box.center - new Vector2(mockup.W / 2f, mockup.H / 2f));
                }

                // 每个图片节点
                foreach (var target in targets)
                {
                    var generated = new Rect(target.Drawn.position - result.Shift, target.Drawn.size);
                    var node = new NodeResult { Index = result.Images.Count + 1, Path = target.Path, Generated = generated };
                    var found = target == anchorTarget ? anchorFound : Locate(finder, target, generated, sources);
                    node.Note = target.Note;
                    if (found != null)
                    {
                        node.Found = found.Rect;
                        node.Score = found.Score;
                        node.Confidence = found.Score < GoodScore ? Good : found.Score < FairScore ? Fair : Lost;
                        if (found.Note != null) node.Note = found.Note;
                        var pivot = target.Image.rectTransform.pivot;
                        node.Move = ToInt(found.Rect.min + Vector2.Scale(pivot, found.Rect.size) - (generated.min + Vector2.Scale(pivot, generated.size)));
                        node.SizeDiff = ToInt(found.Rect.size - generated.size);
                        node.Off = node.Confidence != Lost && (Mathf.Abs(node.Move.x) > Tolerance || Mathf.Abs(node.Move.y) > Tolerance ||
                                                               Mathf.Abs(node.SizeDiff.x) > Tolerance || Mathf.Abs(node.SizeDiff.y) > Tolerance);
                    }
                    if (target.Alpha < SemiTransparentAlpha)
                    {
                        node.SemiTransparent = true;
                        node.Off = false;
                        node.Note = $"半透明（不透明度 {target.Alpha:0.00}）：示例图里和底下的颜色混在一起，比不准，位置只作参考" + (node.Note != null ? "；" + node.Note : "");
                    }
                    target.Node = node;
                    result.Images.Add(node);
                }
                MarkSameSpots(result.Images);
                NoteInheritedOffsets(targets);

                // 文字：只给位置
                var mockupRect = new Rect(0, 0, mockup.W, mockup.H);
                foreach (var text in root.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (!text.enabled || IsListCopy(text.transform)) continue;
                    var rect = preview.TextScreenRect(text);
                    if (rect == null) continue;
                    var inMockup = new Rect(rect.Value.position - result.Shift, rect.Value.size);
                    if (inMockup.Overlaps(mockupRect)) result.Texts.Add(new TextResult { Path = PathOf(root, text.transform), Generated = inMockup });
                }

                result.MeanDiff = MeasureMeanDiff(mockup, render, result.Shift);
                string outDir = options.OutDir ?? $"{OutputRoot}/{prefab.name}";
                result.Round = NextRound(outDir);
                result.ImagePath = $"{outDir}/round-{result.Round:00}.png";
                result.ReportPath = $"{outDir}/round-{result.Round:00}.txt";
                Sheet(mockup, render, result).Save(result.ImagePath);
                result.Report = BuildReport(result, prefab.name, mockupPath, mockup, anchorPath, anchorFound, device);
                File.WriteAllText(result.ReportPath, result.Report, new UTF8Encoding(false));
            }
            return Finish(result, options);
        }

        // ---- 离屏渲染（原来的 UiPreviewRender） ----

        public static readonly Color DefaultBackground = UiLayoutPreview.DefaultBackground;

        /// <summary>
        /// 把界面预制体离屏渲染成 PNG（目录不存在会自动建）：不进 Play、不碰项目里的场景，按项目的屏幕模式、给定的屏幕大小（没有刘海）摆成运行时的样子（UiLayoutPreview）。
        /// setup 在渲染前改内容：打开默认隐藏的部分、填示例文字。从场景里拷出来的对象渲染有偏差（docs/modules/ui-system.md），场景里的界面以进 Play 截图为准。
        /// 要看两种模式、各种设备和刘海，用菜单 JunoFramework/检查/界面适配截图。
        /// </summary>
        public static void Render(string prefabPath, int width, int height, string outPath, Action<GameObject> setup = null, Color? background = null)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (prefab == null) throw new ArgumentException($"找不到预制体 {prefabPath}");
            using (var preview = new UiLayoutPreview(prefab, ScreenFitSetup.ProjectMode, setup, background))
            {
                preview.Arrange(new UiLayoutPreview.Device("preview", width, height));
                preview.RenderTo(outPath);
            }
        }

        /// <summary>按路径（相对预制体根节点，如 "SafeArea/Panel/Title"）设文字，旧版 Text 和 TextMeshPro 都行。找不到时抛异常。</summary>
        public static void SetText(GameObject root, string path, string text)
        {
            var t = root.transform.Find(path);
            if (t == null) throw new ArgumentException($"{root.name} 下没有 {path}");
            if (t.TryGetComponent(out Text legacy)) legacy.text = text;
            else if (t.TryGetComponent(out TMP_Text tmp)) tmp.text = text;
            else throw new ArgumentException($"{root.name}/{path} 上没有文字组件");
        }

        /// <summary>按路径设节点是否显示。找不到时抛异常。</summary>
        public static void SetActive(GameObject root, string path, bool active)
        {
            var t = root.transform.Find(path);
            if (t == null) throw new ArgumentException($"{root.name} 下没有 {path}");
            t.gameObject.SetActive(active);
        }

        // ---- 收集节点 ----

        sealed class Target
        {
            public Image Image;
            public string Path;

            /// <summary>画出来的矩形（渲染的像素，左下角为原点）：保持比例的图是实际画的那一块。</summary>
            public Rect Drawn;

            public string Note;
            public NodeResult Node;

            /// <summary>画出来的不透明度：颜色的 alpha × 上层 CanvasGroup 的 alpha。</summary>
            public float Alpha;

            /// <summary>界面里用同一张切图的图片节点有几个（含自己）：示例图里也会有这么多处一样的。</summary>
            public int Copies;
        }

        static List<Target> CollectImages(UiLayoutPreview preview, Transform root)
        {
            var targets = new List<Target>();
            foreach (var image in root.GetComponentsInChildren<Image>(false))
            {
                if (!image.enabled || image.sprite == null || IsListCopy(image.transform)) continue;
                float alpha = AlphaOf(image);
                if (alpha < 0.05f) continue;
                targets.Add(new Target { Image = image, Path = PathOf(root, image.transform), Drawn = DrawnRect(image, preview.ScreenRect(image.rectTransform)), Alpha = alpha });
            }
            foreach (var target in targets) target.Copies = targets.Count(t => t.Image.sprite == target.Image.sprite);
            return targets;
        }

        static float AlphaOf(Image image)
        {
            float alpha = image.color.a;
            for (var t = image.transform; t != null; t = t.parent)
            {
                if (!t.TryGetComponent(out CanvasGroup group) || !group.enabled) continue;
                alpha *= group.alpha;
                if (group.ignoreParentGroups) break;
            }
            return alpha;
        }

        /// <summary>
        /// 几个节点认到了示例图里同一处（一样的图，比如几张卡片上的同一个金币，示例图里有的变淡了、被盖住了，就认到了旁边完好的那张）：
        /// 离生成的位置最近的那个留着，别的位置不可信，按"找不到"算、不算偏了，报告里写认到了谁的位置。
        /// </summary>
        static void MarkSameSpots(List<NodeResult> nodes)
        {
            var owners = new List<NodeResult>();
            foreach (var node in nodes.Where(n => n.Found != null && n.Confidence != Lost)
                         .OrderBy(n => Vector2.Distance(n.Found.Value.center, n.Generated.center)))
            {
                var found = node.Found.Value;
                var owner = owners.FirstOrDefault(o => Mathf.Abs(o.Found.Value.center.x - found.center.x) <= MergeDistance &&
                                                       Mathf.Abs(o.Found.Value.center.y - found.center.y) <= MergeDistance &&
                                                       Mathf.Abs(o.Found.Value.width - found.width) <= Tolerance &&
                                                       Mathf.Abs(o.Found.Value.height - found.height) <= Tolerance);
                if (owner == null)
                {
                    owners.Add(node);
                    continue;
                }
                node.SameSpotAs = owner.Index;
                node.Confidence = Lost;
                node.Off = false;
                node.Note = $"认到了 {owner.Index}. {owner.Path} 的位置（一样的图），自己的那一处在示例图里没找到（样子变了、被盖住了），位置不可信" +
                            (node.Note != null ? "；" + node.Note : "");
            }
        }

        /// <summary>预览里复制出来填满列表的格子只比第一个。</summary>
        static bool IsListCopy(Transform t)
        {
            var list = t.GetComponentInParent<UiRecycleList>();
            var content = list != null && list.ScrollRect != null ? list.ScrollRect.content : null;
            if (content == null) return false;
            for (var p = t; p != null && p != list.transform; p = p.parent)
                if (p.parent == content) return p.name.StartsWith(UiLayoutPreview.PreviewCellPrefix) && p.name != UiLayoutPreview.PreviewCellPrefix + "0";
            return false;
        }

        static string PathOf(Transform root, Transform t)
        {
            var parts = new List<string>();
            for (var p = t; p != null && p != root; p = p.parent) parts.Add(p.name);
            parts.Reverse();
            if (parts.Count > 1 && parts[0] == SafeAreaName) parts.RemoveAt(0);
            return parts.Count == 0 ? root.name : string.Join("/", parts);
        }

        static Rect DrawnRect(Image image, Rect rect)
        {
            if (image.type != Image.Type.Simple || !image.preserveAspect) return rect;
            var size = image.sprite.rect.size;
            if (size.x <= 0f || size.y <= 0f || rect.height <= 0f) return rect;
            float aspect = size.x / size.y;
            var pivot = image.rectTransform.pivot;
            if (rect.width / rect.height > aspect)
            {
                float w = rect.height * aspect;
                return new Rect(rect.x + (rect.width - w) * pivot.x, rect.y, w, rect.height);
            }
            float h = rect.width / aspect;
            return new Rect(rect.x, rect.y + (rect.height - h) * pivot.y, rect.width, h);
        }

        /// <summary>子节点跟着父节点一起偏的，注明先改父节点。</summary>
        static void NoteInheritedOffsets(List<Target> targets)
        {
            foreach (var target in targets)
            {
                var node = target.Node;
                if (!node.Off) continue;
                // 只看最近的那个图片节点：它没偏时，子节点是自己偏的（再往上找会让人先改外层，改完中间那层反而偏了）
                for (var p = target.Image.transform.parent; p != null; p = p.parent)
                {
                    var parent = targets.FirstOrDefault(t => t.Image.transform == p)?.Node;
                    if (parent == null) continue;
                    if (parent.Off && (node.Move - parent.Move).sqrMagnitude <= 8 && node.SizeDiff == Vector2Int.zero)
                        node.Note = $"跟着 {parent.Index}. {parent.Path} 一起偏的，先改它";
                    break;
                }
            }
        }

        // ---- 找位置 ----

        sealed class Located
        {
            public Rect Rect;
            public float Score;
            public string Note;
        }

        /// <summary>
        /// 在示例图里找这个节点的切图。expected：生成的位置（示例图的坐标），几处都像时认离它近的；对齐用的节点还不知道位置，传 null。
        /// 拉伸了的九宫格按四个角找；别的拿整张切图找，原大小和生成的大小各找一次。找不了返回 null，原因写进 target.Note。
        /// </summary>
        static Located Locate(Finder finder, Target target, Rect? expected, Dictionary<Sprite, Pixels> sources)
        {
            var image = target.Image;
            if (image.type != Image.Type.Simple && image.type != Image.Type.Sliced)
            {
                target.Note = $"只比 Simple 和 Sliced 的图（这张是 {image.type}）";
                return null;
            }
            var source = SourceOf(image.sprite, sources);
            if (source == null)
            {
                target.Note = "读不了切图的原图";
                return null;
            }
            // 半透明的节点按不透明的样子找形状（乘上 alpha 的话不透明的像素不够、模板是空的）；位置只作参考，调用的地方注明
            var tint = image.color;
            if (target.Alpha < SemiTransparentAlpha) tint.a = 1f;
            source = source.Tint(tint);
            var drawn = new Vector2Int(Mathf.RoundToInt(target.Drawn.width), Mathf.RoundToInt(target.Drawn.height));
            bool native = Mathf.Abs(drawn.x - source.W) <= 1 && Mathf.Abs(drawn.y - source.H) <= 1;
            int count = Mathf.Max(CoarseCandidates, target.Copies * 2 + 2);
            Located found = null;
            if (!native && image.type == Image.Type.Sliced && image.hasBorder) found = LocateCorners(finder, target, source, expected, count);
            if (found != null) return found;

            var candidates = new List<(Hit Hit, Vector2Int Size)>();
            void Add(Pixels template)
            {
                Vector2Int? near = expected.HasValue ? ToInt(expected.Value.center - new Vector2(template.W, template.H) / 2f) : (Vector2Int?)null;
                var hits = finder.Search(template, count, near);
                if (hits != null) candidates.AddRange(hits.Select(h => (h, new Vector2Int(template.W, template.H))));
            }
            Add(source);
            if (!native && drawn.x >= MinCorner && drawn.y >= MinCorner) Add(source.Resize(drawn.x, drawn.y));
            if (candidates.Count == 0)
            {
                target.Note = "切图比示例图还大，或者几乎是透明的";
                return null;
            }
            var best = Pick(candidates, c => c.Hit.Score, c => new Rect(c.Hit.X, c.Hit.Y, c.Size.x, c.Size.y).center, expected?.center);
            return new Located { Rect = new Rect(best.Hit.X, best.Hit.Y, best.Size.x, best.Size.y), Score = best.Hit.Score };
        }

        /// <summary>拉伸了的九宫格：四个角各找一次（按生成时画出来的大小、和切图原大小各试一套），拼成框。</summary>
        static Located LocateCorners(Finder finder, Target target, Pixels source, Rect? expected, int count)
        {
            var image = target.Image;
            var sprite = image.sprite;
            float k = source.W / sprite.rect.width;
            var border = sprite.border * k; // 左、下、右、上（原图的像素）
            int l = Mathf.RoundToInt(border.x), b = Mathf.RoundToInt(border.y), r = Mathf.RoundToInt(border.z), t = Mathf.RoundToInt(border.w);
            if (l < MinCorner || b < MinCorner || r < MinCorner || t < MinCorner) return null;

            // 生成时画出来的边：边 / (pixelsPerUnit × 倍数)，两边加起来比框大时和 Unity 一样按比例缩小
            float s = 1f / (image.pixelsPerUnit * image.pixelsPerUnitMultiplier * k);
            var drawn = target.Drawn;
            float sx = (l + r) * s > drawn.width ? drawn.width / (l + r) : s;
            float sy = (b + t) * s > drawn.height ? drawn.height / (b + t) : s;
            var scales = new List<Vector2> { new Vector2(sx, sy) };
            if (Mathf.Abs(sx - 1f) > 0.05f || Mathf.Abs(sy - 1f) > 0.05f) scales.Add(Vector2.one);

            Located best = null;
            foreach (var scale in scales)
            {
                var corners = new (RectInt Source, Vector2 Expected)[4];
                int lw = Mathf.Max(1, Mathf.RoundToInt(l * scale.x)), rw = Mathf.Max(1, Mathf.RoundToInt(r * scale.x));
                int bh = Mathf.Max(1, Mathf.RoundToInt(b * scale.y)), th = Mathf.Max(1, Mathf.RoundToInt(t * scale.y));
                var e = expected ?? Rect.zero;
                corners[0] = (new RectInt(0, 0, l, b), new Vector2(e.xMin, e.yMin));
                corners[1] = (new RectInt(source.W - r, 0, r, b), new Vector2(e.xMax - rw, e.yMin));
                corners[2] = (new RectInt(0, source.H - t, l, t), new Vector2(e.xMin, e.yMax - th));
                corners[3] = (new RectInt(source.W - r, source.H - t, r, t), new Vector2(e.xMax - rw, e.yMax - th));
                var sizes = new[] { new Vector2Int(lw, bh), new Vector2Int(rw, bh), new Vector2Int(lw, th), new Vector2Int(rw, th) };
                var hits = new Hit[4];
                bool ok = true;
                for (int i = 0; i < 4 && ok; i++)
                {
                    var c = corners[i].Source;
                    var template = source.Crop(c.x, c.y, c.width, c.height).Resize(sizes[i].x, sizes[i].y);
                    var found = finder.Search(template, count, expected.HasValue ? ToInt(corners[i].Expected) : (Vector2Int?)null);
                    if (found == null || found.Count == 0) ok = false;
                    else hits[i] = Pick(found, h => h.Score, h => new Vector2(h.X, h.Y), expected.HasValue ? corners[i].Expected : null);
                }
                if (!ok) continue;
                float left = (hits[0].X + hits[2].X) / 2f, right = (hits[1].X + rw + hits[3].X + rw) / 2f;
                float bottom = (hits[0].Y + hits[1].Y) / 2f, top = (hits[2].Y + th + hits[3].Y + th) / 2f;
                if (right <= left || top <= bottom) continue;
                int spread = Mathf.Max(Mathf.Max(Mathf.Abs(hits[0].X - hits[2].X), Mathf.Abs(hits[1].X - hits[3].X)),
                    Mathf.Max(Mathf.Abs(hits[0].Y - hits[1].Y), Mathf.Abs(hits[2].Y - hits[3].Y)));
                var located = new Located { Rect = Rect.MinMaxRect(left, bottom, right, top), Score = hits.Average(h => h.Score) };
                if (spread > Tolerance)
                {
                    located.Note = $"四个角不在一个框上（差 {spread} 像素），框不可信";
                    located.Score = Mathf.Max(located.Score, FairScore);
                }
                if (best == null || located.Score < best.Score) best = located;
            }
            return best;
        }

        /// <summary>
        /// 挑一个候选：不知道生成的位置时取差值最小的；知道时先把离得很近的合并（只留最像的），再按"差值 + 离生成的位置的距离 × DistancePenalty"取最小的。
        /// </summary>
        static T Pick<T>(List<T> candidates, Func<T, float> score, Func<T, Vector2> position, Vector2? expected)
        {
            var ordered = candidates.OrderBy(score).ToList();
            if (expected == null) return ordered[0];
            var kept = new List<T>();
            foreach (var c in ordered)
            {
                var p = position(c);
                if (!kept.Any(k => Mathf.Abs(position(k).x - p.x) <= MergeDistance && Mathf.Abs(position(k).y - p.y) <= MergeDistance)) kept.Add(c);
            }
            return kept.OrderBy(c => score(c) + DistancePenalty * Vector2.Distance(position(c), expected.Value) / 100f).First();
        }

        static Pixels SourceOf(Sprite sprite, Dictionary<Sprite, Pixels> cache)
        {
            if (cache.TryGetValue(sprite, out var cached)) return cached;
            Pixels result = null;
            string path = AssetDatabase.GetAssetPath(sprite);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                var file = Pixels.Load(path);
                var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                if (file != null && imported != null && imported.width > 0)
                {
                    // 切图的 rect 是导入后的像素；原图比导入的大（导入时缩过）就按比例换算
                    float k = (float)file.W / imported.width;
                    var r = sprite.rect;
                    result = file.Crop(Mathf.RoundToInt(r.x * k), Mathf.RoundToInt(r.y * k), Mathf.RoundToInt(r.width * k), Mathf.RoundToInt(r.height * k));
                }
            }
            cache[sprite] = result;
            return result;
        }

        struct Hit
        {
            public int X, Y;
            public float Score;
        }

        /// <summary>
        /// 在示例图里找一张模板（左下角的位置）：只比模板里不透明的像素（抽样），颜色差截断、示例图透明的地方按最大差算。
        /// 模板够大时先在缩小 2 / 4 倍的图上全找一遍，取几个最像的（互相隔开），再回到原图在附近细找。
        /// </summary>
        sealed class Finder
        {
            readonly Pixels _mockup;
            readonly Dictionary<int, Pixels> _coarse = new Dictionary<int, Pixels>();

            public Finder(Pixels mockup) => _mockup = mockup;

            /// <summary>
            /// 返回几个候选（按差值从小到大）；模板放不进示例图、几乎是透明的返回 null。count：全图粗找留几个候选。
            /// near：知道生成的位置时模板左下角应在的地方，在它附近 LocalRadius 以内再找一遍、加进候选（一排一样的图多过 count 时，自己那一处照样在候选里）。
            /// </summary>
            public List<Hit> Search(Pixels template, int count = CoarseCandidates, Vector2Int? near = null)
            {
                var full = Template.Make(template, MaxSamples);
                if (full == null) return null;
                var range = full.Range(_mockup);
                if (range.width < 0 || range.height < 0) return null;

                int shortSide = Mathf.Min(template.W, template.H);
                int f = shortSide >= 48 ? 4 : shortSide >= 16 ? 2 : 1;
                var starts = new List<Vector2Int>();
                Pixels coarseMockup = null;
                Template coarse = null;
                var coarseRange = new RectInt(0, 0, -1, -1);
                if (f > 1)
                {
                    if (!_coarse.TryGetValue(f, out coarseMockup)) _coarse[f] = coarseMockup = _mockup.Downsample(f);
                    coarse = Template.Make(template.Downsample(f), MaxCoarseSamples);
                    if (coarse != null)
                    {
                        coarseRange = coarse.Range(coarseMockup);
                        if (coarseRange.width >= 0 && coarseRange.height >= 0)
                            foreach (var p in Best(coarseMockup, coarse, coarseRange, 2, count))
                                starts.Add(new Vector2Int(p.x * f, p.y * f));
                    }
                }
                var hits = new List<Hit>();
                if (starts.Count == 0)
                {
                    foreach (var p in Best(_mockup, full, range, 3, count)) hits.Add(new Hit { X = p.x, Y = p.y, Score = full.Score(_mockup, p.x, p.y) });
                }
                else
                {
                    foreach (var start in starts)
                    {
                        var local = Refine(full, range, start, f + 1);
                        if (local.Score < float.MaxValue) hits.Add(local);
                    }
                }
                if (near.HasValue)
                {
                    // 生成的位置附近：粗图上找最像的一处再回原图细找；模板太小、没有粗图时直接在原图上找
                    var start = near.Value;
                    int radius = LocalRadius;
                    if (coarse != null && coarseRange.width >= 0 && coarseRange.height >= 0)
                    {
                        int best = int.MaxValue;
                        int cx = Mathf.RoundToInt(near.Value.x / (float)f), cy = Mathf.RoundToInt(near.Value.y / (float)f), cr = LocalRadius / f + 1;
                        for (int y = Mathf.Max(coarseRange.yMin, cy - cr); y <= Mathf.Min(coarseRange.yMax, cy + cr); y++)
                        for (int x = Mathf.Max(coarseRange.xMin, cx - cr); x <= Mathf.Min(coarseRange.xMax, cx + cr); x++)
                        {
                            int cost = coarse.Cost(coarseMockup, x, y);
                            if (cost < best)
                            {
                                best = cost;
                                start = new Vector2Int(x * f, y * f);
                            }
                        }
                        radius = f + 1;
                    }
                    var local = Refine(full, range, start, radius);
                    if (local.Score < float.MaxValue) hits.Add(local);
                }
                return hits.GroupBy(h => (h.X, h.Y)).Select(g => g.First()).OrderBy(h => h.Score).ToList();
            }

            /// <summary>在原图上 start 周围 radius 以内逐个比，返回最像的（一个都放不下时 Score 是 MaxValue）。</summary>
            Hit Refine(Template full, RectInt range, Vector2Int start, int radius)
            {
                var local = new Hit { Score = float.MaxValue };
                for (int y = Mathf.Max(range.yMin, start.y - radius); y <= Mathf.Min(range.yMax, start.y + radius); y++)
                for (int x = Mathf.Max(range.xMin, start.x - radius); x <= Mathf.Min(range.xMax, start.x + radius); x++)
                {
                    float score = full.Score(_mockup, x, y);
                    if (score < local.Score) local = new Hit { X = x, Y = y, Score = score };
                }
                return local;
            }

            /// <summary>全找一遍，返回最像的 count 个位置（互相隔开 apart 以上）。range 的 xMax、yMax 是包含的。</summary>
            static List<Vector2Int> Best(Pixels mockup, Template template, RectInt range, int apart, int count)
            {
                int w = range.width + 1, h = range.height + 1;
                var costs = new int[w * h];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    costs[y * w + x] = template.Cost(mockup, range.xMin + x, range.yMin + y);
                var picked = new List<Vector2Int>();
                for (int n = 0; n < count; n++)
                {
                    int bestIndex = -1;
                    for (int i = 0; i < costs.Length; i++)
                        if (costs[i] != int.MaxValue && (bestIndex < 0 || costs[i] < costs[bestIndex])) bestIndex = i;
                    if (bestIndex < 0) break;
                    int bx = bestIndex % w, by = bestIndex / w;
                    picked.Add(new Vector2Int(range.xMin + bx, range.yMin + by));
                    for (int y = Mathf.Max(0, by - apart); y <= Mathf.Min(h - 1, by + apart); y++)
                    for (int x = Mathf.Max(0, bx - apart); x <= Mathf.Min(w - 1, bx + apart); x++)
                        costs[y * w + x] = int.MaxValue;
                }
                return picked;
            }
        }

        /// <summary>模板里抽样的不透明像素。</summary>
        sealed class Template
        {
            int[] _x, _y;
            byte[] _r, _g, _b;
            int _minX, _maxX, _minY, _maxY;

            public static Template Make(Pixels p, int maxSamples)
            {
                foreach (byte threshold in new byte[] { 230, 128 })
                {
                    int count = p.Data.Count(c => c.a >= threshold);
                    if (count < MinSamples) continue;
                    int step = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(count / (float)maxSamples)));
                    var picked = new List<int>();
                    for (int y = 0; y < p.H; y += step)
                    for (int x = 0; x < p.W; x += step)
                        if (p[x, y].a >= threshold) picked.Add(y * p.W + x);
                    if (picked.Count < MinSamples)
                    {
                        picked.Clear();
                        for (int i = 0; i < p.Data.Length; i++)
                            if (p.Data[i].a >= threshold) picked.Add(i);
                    }
                    var t = new Template
                    {
                        _x = picked.Select(i => i % p.W).ToArray(), _y = picked.Select(i => i / p.W).ToArray(),
                        _r = picked.Select(i => p.Data[i].r).ToArray(), _g = picked.Select(i => p.Data[i].g).ToArray(), _b = picked.Select(i => p.Data[i].b).ToArray()
                    };
                    t._minX = t._x.Min();
                    t._maxX = t._x.Max();
                    t._minY = t._y.Min();
                    t._maxY = t._y.Max();
                    return t;
                }
                return null;
            }

            /// <summary>模板放在哪些位置时抽样的像素都在示例图里（xMax、yMax 是包含的；放不下时宽或高是负的）。</summary>
            public RectInt Range(Pixels mockup) => new RectInt(-_minX, -_minY, mockup.W - 1 - _maxX + _minX, mockup.H - 1 - _maxY + _minY);

            public int Cost(Pixels mockup, int ox, int oy)
            {
                int sum = 0;
                var data = mockup.Data;
                int w = mockup.W;
                for (int i = 0; i < _x.Length; i++)
                {
                    var c = data[(oy + _y[i]) * w + ox + _x[i]];
                    int d;
                    if (c.a < 128) d = ColorClip;
                    else
                    {
                        d = Math.Abs(c.r - _r[i]) + Math.Abs(c.g - _g[i]) + Math.Abs(c.b - _b[i]);
                        if (d > ColorClip) d = ColorClip;
                    }
                    sum += d;
                }
                return sum;
            }

            public float Score(Pixels mockup, int ox, int oy) => Cost(mockup, ox, oy) / (float)(_x.Length * ColorClip);
        }

        // ---- 输出 ----

        static float MeasureMeanDiff(Pixels mockup, Pixels render, Vector2Int shift)
        {
            long sum = 0;
            int count = 0;
            for (int y = 0; y < mockup.H; y++)
            for (int x = 0; x < mockup.W; x++)
            {
                var m = mockup[x, y];
                if (m.a < 128 || !render.Contains(x + shift.x, y + shift.y)) continue;
                var r = render[x + shift.x, y + shift.y];
                sum += Math.Abs(m.r - r.r) + Math.Abs(m.g - r.g) + Math.Abs(m.b - r.b);
                count++;
            }
            return count == 0 ? 0f : sum / (765f * count);
        }

        static readonly Color32 GapColor = new Color32(30, 30, 30, 255);
        static readonly Color32 OffGenerated = new Color32(235, 64, 52, 255);
        static readonly Color32 OffFound = new Color32(70, 220, 100, 255);
        static readonly Color32 OkBox = new Color32(150, 150, 150, 255);
        static readonly Color32 LostBox = new Color32(255, 160, 40, 255);
        static readonly Color32 TextBox = new Color32(60, 210, 230, 255);
        static readonly Color32 Label = new Color32(255, 230, 60, 255);
        static readonly Color32 Outside = new Color32(24, 28, 34, 255);

        /// <summary>四栏：示例图（透明处画棋盘格）、生成的、叠加（示例图 50%）、差异（越亮差得越多）和框。示例图四周多留 Margin。</summary>
        static Pixels Sheet(Pixels mockup, Pixels render, Result result)
        {
            var shift = result.Shift;
            int x0 = Mathf.Max(0, shift.x - Margin), y0 = Mathf.Max(0, shift.y - Margin);
            int x1 = Mathf.Min(render.W, shift.x + mockup.W + Margin), y1 = Mathf.Min(render.H, shift.y + mockup.H + Margin);
            int w = Mathf.Max(1, x1 - x0), h = Mathf.Max(1, y1 - y0);
            var sheet = new Pixels(w * 4 + Gap * 3, h);
            for (int i = 0; i < sheet.Data.Length; i++) sheet.Data[i] = GapColor;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var r = render[x0 + x, y0 + y];
                int mx = x0 + x - shift.x, my = y0 + y - shift.y;
                var m = mockup.Contains(mx, my) ? mockup[mx, my] : default;
                var checker = ((x / 8 + y / 8) & 1) == 0 ? new Color32(205, 205, 205, 255) : new Color32(165, 165, 165, 255);
                sheet[x, y] = Over(m, checker, 1f);
                sheet[w + Gap + x, y] = r;
                sheet[(w + Gap) * 2 + x, y] = Over(m, r, 0.5f);
                Color32 diff = Outside;
                if (m.a >= 128)
                {
                    float d = (Math.Abs(m.r - r.r) + Math.Abs(m.g - r.g) + Math.Abs(m.b - r.b)) / 765f;
                    byte v = (byte)(40 + 215 * Mathf.Clamp01(d * 3f));
                    diff = new Color32(v, v, v, 255);
                }
                sheet[(w + Gap) * 3 + x, y] = diff;
            }

            // 框画在差异那一栏：示例图坐标 → 渲染坐标 → 这一栏
            var origin = new Vector2((w + Gap) * 3 - x0 + shift.x, -y0 + shift.y);
            RectInt ToSheet(Rect r) => new RectInt(Mathf.RoundToInt(r.x + origin.x), Mathf.RoundToInt(r.y + origin.y), Mathf.RoundToInt(r.width), Mathf.RoundToInt(r.height));
            var clip = new RectInt((w + Gap) * 3, 0, w, h);
            foreach (var text in result.Texts) DrawBox(sheet, ToSheet(text.Generated), TextBox, 1, clip);
            foreach (var node in result.Images.Where(n => !n.Off))
                DrawBox(sheet, ToSheet(node.Generated), node.Confidence == Lost ? LostBox : OkBox, 1, clip);
            foreach (var node in result.Images.Where(n => n.Off))
            {
                DrawBox(sheet, ToSheet(node.Found.Value), OffFound, 2, clip);
                DrawBox(sheet, ToSheet(node.Generated), OffGenerated, 2, clip);
            }
            foreach (var node in result.Images)
            {
                var box = ToSheet(node.Generated);
                DrawNumber(sheet, node.Index, box.xMin + 3, box.yMax - 3, clip);
            }
            return sheet;
        }

        static Color32 Over(Color32 top, Color32 bottom, float opacity)
        {
            float a = top.a / 255f * opacity;
            return new Color32((byte)(top.r * a + bottom.r * (1f - a)), (byte)(top.g * a + bottom.g * (1f - a)), (byte)(top.b * a + bottom.b * (1f - a)), 255);
        }

        static void DrawBox(Pixels p, RectInt r, Color32 color, int thickness, RectInt clip)
        {
            for (int t = 0; t < thickness; t++)
            {
                for (int x = r.xMin; x < r.xMax; x++)
                {
                    Plot(p, x, r.yMin + t, color, clip);
                    Plot(p, x, r.yMax - 1 - t, color, clip);
                }
                for (int y = r.yMin; y < r.yMax; y++)
                {
                    Plot(p, r.xMin + t, y, color, clip);
                    Plot(p, r.xMax - 1 - t, y, color, clip);
                }
            }
        }

        static void Plot(Pixels p, int x, int y, Color32 color, RectInt clip)
        {
            if (x >= clip.xMin && x < clip.xMax && y >= clip.yMin && y < clip.yMax) p[x, y] = color;
        }

        /// <summary>3×5 的数字，每一行从上到下，三位二进制从左到右。</summary>
        static readonly int[] Digits = { 0x7B6F, 0x2C97, 0x73E7, 0x73CF, 0x5BC9, 0x79CF, 0x79EF, 0x7249, 0x7BEF, 0x7BCF };

        const int DigitScale = 2;

        /// <summary>在 (x, top) 往右下画编号，底下垫一块深色。</summary>
        static void DrawNumber(Pixels p, int number, int x, int top, RectInt clip)
        {
            string text = number.ToString();
            int w = text.Length * 4 * DigitScale + DigitScale, h = 7 * DigitScale;
            for (int yy = top - h + 1; yy <= top; yy++)
            for (int xx = x; xx < x + w; xx++)
                Plot(p, xx, yy, GapColor, clip);
            for (int i = 0; i < text.Length; i++)
            {
                int bits = Digits[text[i] - '0'];
                for (int row = 0; row < 5; row++)
                for (int col = 0; col < 3; col++)
                {
                    if ((bits >> ((4 - row) * 3 + (2 - col)) & 1) == 0) continue;
                    for (int dy = 0; dy < DigitScale; dy++)
                    for (int dx = 0; dx < DigitScale; dx++)
                        Plot(p, x + DigitScale + (i * 4 + col) * DigitScale + dx, top - DigitScale - row * DigitScale - dy, Label, clip);
                }
            }
        }

        static int NextRound(string dir)
        {
            if (!Directory.Exists(dir)) return 1;
            int max = 0;
            foreach (var file in Directory.GetFiles(dir))
            {
                var match = RoundPattern.Match(Path.GetFileName(file));
                if (match.Success) max = Mathf.Max(max, int.Parse(match.Groups[1].Value));
            }
            return max + 1;
        }

        static string BuildReport(Result result, string name, string mockupPath, Pixels mockup, string anchorPath, Located anchorFound, UiLayoutPreview.Device device)
        {
            var sb = new StringBuilder();
            int lost = result.LostCount, sameSpot = result.Images.Count(n => n.SameSpotAs > 0), semi = result.Images.Count(n => n.SemiTransparent);
            sb.AppendLine($"{Tag} {name} 第 {result.Round} 轮：图片 {result.Images.Count} 个，偏了 {result.OffCount} 个（位置或大小差超过 {Tolerance} 像素）" +
                          (lost > 0 ? $"，找不到 {lost} 个" + (sameSpot > 0 ? $"（其中 {sameSpot} 个认到了别的节点的位置）" : "") : "") +
                          (semi > 0 ? $"，半透明只作参考 {semi} 个" : ""));
            sb.AppendLine($"对比图 {result.ImagePath}：从左到右是示例图、生成的、叠加（示例图 50%）、差异（越亮差得越多）；差异图上红框是生成的、绿框是示例图里找到的（偏了的），灰框是对上的，橙框是找不到的，青框是文字，数字是下面的编号");
            string align = anchorFound != null
                ? $"按 {anchorPath} 的切图对齐（{ConfidenceOf(anchorFound.Score)}，差值 {anchorFound.Score:F2}）"
                : $"按 {anchorPath} 的框对齐";
            sb.AppendLine($"示例图 {mockupPath}（{mockup.W}×{mockup.H}），{align}；按设计分辨率 {device.Width}×{device.Height}、没有刘海渲染");
            if (anchorFound != null && anchorFound.Score >= FairScore) sb.AppendLine("注意：对齐用的切图在示例图里找得不准，下面的数不可信");
            if (result.AnchorSharedSprite > 0)
                sb.AppendLine($"注意：对应的节点 {anchorPath} 的切图在界面里还用在 {result.AnchorSharedSprite} 处，对齐可能认到示例图里别的那几处、下面的数不可信："
                              + "换一个界面里只用一次的图片节点（一般是面板）");
            sb.AppendLine("坐标是示例图的像素，左上角为原点、y 向下；\"要挪\"是 y 向上，和描述的 pos 同向，按节点的轴心算");
            sb.AppendLine("图片：");
            foreach (var node in result.Images)
            {
                string head = $"  {node.Index}. {node.Path}：";
                if (node.Found == null)
                {
                    sb.AppendLine($"{head}没比 —— {node.Note}；生成的 {Describe(node.Generated, mockup.H)}");
                    continue;
                }
                string state = node.SameSpotAs > 0 ? "找不到"
                    : node.Confidence == Lost ? "找不到（样子或颜色和示例图不同，位置不可信）"
                    : node.SemiTransparent ? "只作参考"
                    : node.Off ? "偏了" : "对上了";
                var parts = new List<string> { $"生成的 {Describe(node.Generated, mockup.H)}", $"示例图里 {Describe(node.Found.Value, mockup.H)}（{node.Confidence}，差值 {node.Score:F2}）" };
                if (node.Off)
                {
                    if (node.Move != Vector2Int.zero) parts.Add($"要挪 ({node.Move.x}, {node.Move.y})");
                    if (node.SizeDiff != Vector2Int.zero) parts.Add($"大小改成 {node.Found.Value.width:F0}×{node.Found.Value.height:F0}（差 {node.SizeDiff.x:+0;-0;0}, {node.SizeDiff.y:+0;-0;0}）");
                }
                else if (node.SemiTransparent && node.Confidence != Lost && (node.Move != Vector2Int.zero || node.SizeDiff != Vector2Int.zero))
                    parts.Add($"差 ({node.Move.x}, {node.Move.y})、大小差 ({node.SizeDiff.x}, {node.SizeDiff.y})");
                if (node.Note != null) parts.Add(node.Note);
                sb.AppendLine($"{head}{state} —— {string.Join("；", parts)}");
            }
            if (result.Texts.Count > 0)
            {
                sb.AppendLine("文字（字体和示例图不同，不找，看叠加图）：");
                foreach (var text in result.Texts) sb.AppendLine($"  {text.Path}：生成的字占 {Describe(text.Generated, mockup.H)}");
            }
            sb.AppendLine($"整张图的平均差 {result.MeanDiff:P1}（只参考：字体不同、半透明的混合不同）");
            return sb.ToString().TrimEnd();
        }

        static string ConfidenceOf(float score) => score < GoodScore ? Good : score < FairScore ? Fair : Lost;

        static string Describe(Rect r, int mockupHeight) =>
            $"({Mathf.RoundToInt(r.xMin)}, {Mathf.RoundToInt(mockupHeight - r.yMax)}) {Mathf.RoundToInt(r.width)}×{Mathf.RoundToInt(r.height)}";

        static Vector2Int ToInt(Vector2 v) => new Vector2Int(Mathf.RoundToInt(v.x), Mathf.RoundToInt(v.y));

        static Result Finish(Result result, Options options)
        {
            if (options.Quiet) return result;
            if (result.Ok) Debug.Log(result.Report);
            else Debug.LogWarning(result.ToString());
            return result;
        }

        // ---- 像素 ----

        /// <summary>一张图的像素（左下角为原点，和 Texture2D 一样）。正反例也用它拼示例图。</summary>
        internal sealed class Pixels
        {
            public readonly int W, H;
            public readonly Color32[] Data;

            public Pixels(int w, int h, Color32[] data = null)
            {
                W = w;
                H = h;
                Data = data ?? new Color32[w * h];
            }

            public Color32 this[int x, int y]
            {
                get => Data[y * W + x];
                set => Data[y * W + x] = value;
            }

            public bool Contains(int x, int y) => x >= 0 && y >= 0 && x < W && y < H;

            /// <summary>读 PNG / JPG 文件（不经过 Unity 的导入，颜色是文件里的原样）。读不了返回 null。</summary>
            public static Pixels Load(string path)
            {
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                try
                {
                    return texture.LoadImage(File.ReadAllBytes(path)) ? From(texture) : null;
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }
            }

            public static Pixels From(Texture2D texture) => new Pixels(texture.width, texture.height, texture.GetPixels32());

            public void Save(string path)
            {
                var texture = new Texture2D(W, H, TextureFormat.RGBA32, false);
                try
                {
                    texture.SetPixels32(Data);
                    texture.Apply();
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllBytes(path, texture.EncodeToPNG());
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }
            }

            /// <summary>裁一块（超出的部分是透明的）。</summary>
            public Pixels Crop(int x, int y, int w, int h)
            {
                var result = new Pixels(w, h);
                for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                    if (Contains(x + i, y + j)) result.Data[j * w + i] = this[x + i, y + j];
                return result;
            }

            public Pixels Tint(Color color)
            {
                if (color == Color.white) return this;
                Color32 c = color;
                var result = new Pixels(W, H);
                for (int i = 0; i < Data.Length; i++)
                {
                    var d = Data[i];
                    result.Data[i] = new Color32((byte)(d.r * c.r / 255), (byte)(d.g * c.g / 255), (byte)(d.b * c.b / 255), (byte)(d.a * c.a / 255));
                }
                return result;
            }

            /// <summary>双线性缩放（按预乘的颜色插值，透明的边不发黑）。</summary>
            public Pixels Resize(int w, int h)
            {
                if (w == W && h == H) return this;
                var result = new Pixels(w, h);
                float sx = (float)W / w, sy = (float)H / h;
                for (int j = 0; j < h; j++)
                {
                    float fy = Mathf.Clamp((j + 0.5f) * sy - 0.5f, 0f, H - 1);
                    int ya = (int)fy, yb = Mathf.Min(ya + 1, H - 1);
                    float ty = fy - ya;
                    for (int i = 0; i < w; i++)
                    {
                        float fx = Mathf.Clamp((i + 0.5f) * sx - 0.5f, 0f, W - 1);
                        int xa = (int)fx, xb = Mathf.Min(xa + 1, W - 1);
                        float tx = fx - xa;
                        var acc = new Accumulator();
                        acc.Add(this[xa, ya], (1f - tx) * (1f - ty));
                        acc.Add(this[xb, ya], tx * (1f - ty));
                        acc.Add(this[xa, yb], (1f - tx) * ty);
                        acc.Add(this[xb, yb], tx * ty);
                        result.Data[j * w + i] = acc.ToColor(1f);
                    }
                }
                return result;
            }

            /// <summary>每 f×f 个像素平均成一个（预乘）。</summary>
            public Pixels Downsample(int f)
            {
                int w = W / f, h = H / f;
                var result = new Pixels(w, h);
                for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    var acc = new Accumulator();
                    for (int y = 0; y < f; y++)
                    for (int x = 0; x < f; x++)
                        acc.Add(this[i * f + x, j * f + y], 1f);
                    result.Data[j * w + i] = acc.ToColor(f * f);
                }
                return result;
            }

            struct Accumulator
            {
                float _r, _g, _b, _a;

                public void Add(Color32 c, float weight)
                {
                    float wa = weight * c.a;
                    _r += c.r * wa;
                    _g += c.g * wa;
                    _b += c.b * wa;
                    _a += wa;
                }

                public Color32 ToColor(float totalWeight)
                {
                    if (_a <= 0f) return default;
                    return new Color32((byte)Mathf.Clamp(Mathf.RoundToInt(_r / _a), 0, 255), (byte)Mathf.Clamp(Mathf.RoundToInt(_g / _a), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(_b / _a), 0, 255), (byte)Mathf.Clamp(Mathf.RoundToInt(_a / totalWeight), 0, 255));
                }
            }
        }
    }
}
