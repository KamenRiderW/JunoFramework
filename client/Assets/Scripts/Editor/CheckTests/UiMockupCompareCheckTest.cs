using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using JunoFramework.Game;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：生成一个确认框，故意改掉一处裁成示例图，看对图报出的偏差对不对。
    /// 查的是对图工具 UiMockupCompare；菜单 JunoFramework/自检工具/正反例：对图，结果看 [UiMockupCompareCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// 先用 UiPrefabBuilder 生成一个确认框（九宫格的面板、一大一小两颗一样的星星、两个药丸形按钮、文字；生成到 Assets/Prefabs/Test/UiMockupCompareCheck/，不进 Addressables），
    /// 再把它渲染出来、改掉一处（挪星星、放大面板、星星换成原大小、挪按钮、右边多出透明的一条、整屏）裁成示例图，看对图报出的偏差对不对。反例：缺文件、对不齐。测完删掉。
    /// </summary>
    public static class UiMockupCompareCheckTest
    {
        const string Tag = "[UiMockupCompareCheckTest]";
        const string Folder = "Assets/Prefabs/Test/UiMockupCompareCheck";
        const string PrefabPath = Folder + "/CompareCheck.prefab";
        const string WorkDir = "Temp/UiMockupCompareCheck";
        const string Anchor = "SafeArea/Box";

        /// <summary>一排 8 个一样的金币（比全图粗找默认留的 6 个候选多）：测一排一样的图、几个节点认到同一处、半透明的节点。</summary>
        const string ManyPath = Folder + "/CompareMany.prefab";
        const int CoinCount = 8;

        /// <summary>允许的误差（像素）：示例图是同一套渲染裁出来的，位置应该一点不差，留 1 像素给四个角取平均。</summary>
        const int Slack = 1;

        static int _pass, _fail;

        public static void Run()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError($"{Tag} 先退出 Play。");
                return;
            }
            _pass = _fail = 0;
            string created = null;
            try
            {
                created = UiPrefabBuilderCheckTest.CreateFolders(Folder);
                if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true);
                Directory.CreateDirectory(WorkDir);
                var built = UiPrefabBuilder.BuildFromJson(Spec(), new UiPrefabBuilder.Options { Addressables = false, Quiet = true });
                Check(built.Ok, "生成对图用的界面" + (built.Ok ? "" : "：" + string.Join("；", built.Errors)));
                var many = UiPrefabBuilder.BuildFromJson(ManySpec(), new UiPrefabBuilder.Options { Addressables = false, Quiet = true });
                Check(many.Ok, "生成一排金币的界面" + (many.Ok ? "" : "：" + string.Join("；", many.Errors)));
                if (built.Ok)
                {
                    Good();
                    Errors();
                    RenderApi();
                }
                if (many.Ok) Many();
            }
            catch (Exception e)
            {
                Check(false, "出了异常：" + e);
            }
            finally
            {
                UiPrefabBuilder.ForgetRecord(PrefabPath);
                UiPrefabBuilder.ForgetRecord(ManyPath);
                AssetDatabase.DeleteAsset(created ?? Folder);
                if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true);
            }
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>
        /// 确认框：九宫格的面板 600×520、原大小的星星、缩小到 0.8 的同一颗星星（测试夹具 Assets/Textures/Test/UI/TestIconSprite.png，64×64）、红绿两个药丸形按钮（一样的形状，确定按钮里有一个金币图标）、标题和正文。
        /// 图标不压在按钮的圆角上：压住时九宫格按四个角找会找偏（docs/modules/ui-system.md 第 7 节的限制）。
        /// </summary>
        static string Spec() => (@"{
  'name': 'CompareCheck', 'panel': 'ConfirmPopup', 'folder': '" + Folder + @"', 'preload': [],
  'fields': { '_title': 'Box/Title', '_message': 'Box/Message', '_okButton': 'Box/Ok', '_cancelButton': 'Box/Cancel' },
  'nodes': [ { 'name': 'Box', 'type': 'image', 'sprite': 'Panels/PanelGrey', 'size': [600, 520], 'children': [
    { 'name': 'Title', 'type': 'text', 'anchor': 'top', 'pos': [0, -24], 'size': [400, 64], 'style': 'PopupTitle', 'fontSize': 40, 'keys': ['Common.Ok'], 'sample': 'Title' },
    { 'name': 'Message', 'type': 'text', 'anchor': 'top', 'pos': [0, -92], 'size': [400, 40], 'style': 'PopupBody', 'fontSize': 26, 'keys': ['Common.Ok'], 'sample': 'Message' },
    { 'name': 'Star', 'type': 'image', 'sprite': 'asset:Assets/Textures/Test/UI/TestIconSprite.png', 'pos': [130, 0] },
    { 'name': 'Small', 'type': 'image', 'sprite': 'asset:Assets/Textures/Test/UI/TestIconSprite.png', 'pos': [-140, 0], 'size': [51, 51] },
    { 'name': 'Cancel', 'type': 'button', 'role': 'close', 'sprite': 'Buttons/ButtonRed', 'anchor': 'bottom', 'pos': [-140, 30], 'size': [240, 64],
      'children': [ { 'name': 'Label', 'type': 'text', 'anchor': 'stretch', 'style': 'ButtonRed', 'fontSize': 28, 'key': 'Common.Cancel' } ] },
    { 'name': 'Ok', 'type': 'button', 'sprite': 'Buttons/ButtonGreen', 'anchor': 'bottom', 'pos': [140, 30], 'size': [240, 64],
      'children': [ { 'name': 'Label', 'type': 'text', 'anchor': 'stretch', 'style': 'ButtonGreen', 'fontSize': 28, 'key': 'Common.Ok' },
                    { 'name': 'Icon', 'type': 'image', 'sprite': 'Icons/IconCoin', 'pos': [-60, 0] } ] }
  ] } ]
}").Replace('\'', '"');

        /// <summary>同一个确认框，面板里多一排 8 个一样的金币（Coin1–Coin8，间距 60）。</summary>
        static string ManySpec()
        {
            var spec = JObject.Parse(Spec());
            spec["name"] = "CompareMany";
            var children = (JArray)spec["nodes"][0]["children"];
            for (int i = 1; i <= CoinCount; i++)
                children.Add(new JObject { ["name"] = "Coin" + i, ["type"] = "image", ["sprite"] = "Icons/IconCoin", ["pos"] = new JArray(-210 + (i - 1) * 60, -150) });
            return spec.ToString();
        }

        static void Good()
        {
            string same = Mockup("same", null);
            var first = Compare(same);
            Check(first.Ok && first.Images.Count == 6 && first.OffCount == 0 && first.LostCount == 0, $"原样：6 张图都对上 —— {Brief(first)}");
            Check(first.Find("Box")?.Confidence == UiMockupCompare.Good, $"原样：对齐用的面板（九宫格按四个角找）对得上 —— {Describe(first.Find("Box"))}");
            Check(first.Find("Box/Small")?.Confidence != UiMockupCompare.Lost && first.Find("Box/Small")?.Off == false,
                $"原样：缩小的星星不认成原大小的那颗 —— {Describe(first.Find("Box/Small"))}");
            Check(first.Texts.Count >= 4, $"原样：列出文字的位置（{first.Texts.Count} 个）");
            var mockup = UiMockupCompare.Pixels.Load(same);
            var sheet = first.Ok ? UiMockupCompare.Pixels.Load(first.ImagePath) : null;
            Check(sheet != null && File.Exists(first.ReportPath) && first.Round == 1 && sheet.W == (mockup.W + 32) * 4 + 24 && sheet.H == mockup.H + 32,
                $"原样：出四栏的对比图和报告（第 1 轮，图 {sheet?.W}×{sheet?.H}）");
            Check(Compare(same).Round == 2, "再对一次是第 2 轮");

            var moved = Compare(Mockup("star-moved", g => Shift(g, "Box/Star", 15, -9)));
            var star = moved.Find("Box/Star");
            Check(star != null && star.Off && Near(star.Move, 15, -9) && star.SizeDiff == Vector2Int.zero && moved.OffCount == 1,
                $"示例图里星星挪了 (15, -9)：只报它、要挪 (15, -9) —— {Describe(star)}");
            var within = Compare(Mockup("star-4", g => Shift(g, "Box/Star", 4, 0))).Find("Box/Star");
            var beyond = Compare(Mockup("star-5", g => Shift(g, "Box/Star", 5, 0))).Find("Box/Star");
            Check(within != null && !within.Off && beyond != null && beyond.Off && beyond.Move == new Vector2Int(5, 0),
                $"差 4 像素不算偏了、差 5 像素算（Tolerance = {UiMockupCompare.Tolerance}）—— 4：{Describe(within)}；5：{Describe(beyond)}");

            var bigger = Compare(Mockup("box-bigger", g => Grow(g, "Box", 40, 30)));
            var box = bigger.Find("Box");
            Check(box != null && box.Off && Near(box.SizeDiff, 40, 30) && Near(box.Move, 0, 0), $"示例图的面板大 40×30：报大小差 (40, 30)、按中心对齐不用挪 —— {Describe(box)}");
            Check(bigger.Find("Box/Star")?.Off == false && bigger.Find("Box/Small")?.Off == false, "面板大了，居中的星星照样对上");
            var ok = bigger.Find("Box/Ok");
            Check(ok != null && ok.Off && Near(ok.Move, 0, -15), $"面板大了，贴底的按钮跟着往下 15 —— {Describe(ok)}");

            Vector2 native = Vector2.zero;
            var full = Compare(Mockup("small-native", g =>
            {
                var rt = Node(g, "Box/Small");
                native = rt.GetComponent<Image>().sprite.rect.size;
                rt.sizeDelta = native;
            }));
            var small = full.Find("Box/Small");
            var expected = new Vector2Int(Mathf.RoundToInt(native.x - 51f), Mathf.RoundToInt(native.y - 51f));
            Check(small != null && small.Off && Near(small.SizeDiff, expected.x, expected.y) && Near(small.Move, 0, 0),
                $"生成的星星缩小了、示例图里是原大小：报大小差 {expected} —— {Describe(small)}");
            Check(full.Find("Box/Star")?.Off == false, "一样的另一颗星星不认错");

            var button = Compare(Mockup("ok-moved", g => Shift(g, "Box/Ok", -12, 0)));
            var okMoved = button.Find("Box/Ok");
            Check(okMoved != null && okMoved.Off && Near(okMoved.Move, -12, 0), $"确定按钮挪了 (-12, 0)：九宫格按四个角找到 —— {Describe(okMoved)}");
            Check(button.Find("Box/Cancel")?.Off == false, "形状一样、颜色不同的取消按钮不认错");
            var icon = button.Find("Box/Ok/Icon");
            Check(icon != null && icon.Off && icon.Note != null && icon.Note.Contains("跟着") && icon.Note.Contains("Box/Ok"),
                $"按钮里的图标跟着按钮一起偏：注明先改按钮 —— {Describe(icon)}");

            var gone = Compare(Mockup("ok-dark", g => Node(g, "Box/Ok").GetComponent<Image>().color = new Color(0.15f, 0.15f, 0.15f)));
            var dark = gone.Find("Box/Ok");
            Check(dark != null && dark.Confidence == UiMockupCompare.Lost && !dark.Off && gone.OffCount == 0 && gone.Find("Box/Cancel")?.Off == false,
                $"示例图里的确定按钮换了颜色（样子对不上）：报找不到、不算偏了，也不认成取消按钮 —— {Describe(dark)}");

            var wide = Compare(Mockup("extra-margin", null, extraRight: 40));
            Check(wide.Ok && wide.OffCount == 0 && wide.LostCount == 0 && wide.Find("Box")?.Move == Vector2Int.zero, $"示例图比面板宽（右边多 40 透明）：照样对齐、都对上 —— {Brief(wide)}");

            var byStar = Compare(same, "SafeArea/Box/Star");
            Check(first.AnchorSharedSprite == 0 && !first.Report.Contains("还用在") && byStar.AnchorSharedSprite == 1 && byStar.Report.Contains("还用在 1 处"),
                $"对应的节点的切图在界面里还用在别处（两颗一样的星星）：报告里写注意；用面板对齐的不写 —— {byStar.AnchorSharedSprite}");

            var screen = Compare(Mockup("full-screen", null, fullScreen: true), UiMockupCompare.SafeAreaName);
            Check(screen.Ok && screen.OffCount == 0 && screen.LostCount == 0 && screen.Shift == Vector2Int.zero, $"整屏的示例图按 SafeArea 的框对齐、都对上 —— {Brief(screen)}");
        }

        /// <summary>一排 8 个一样的金币：都认对、挪了的只报它；示例图里少了一个时认到旁边那个的不算偏了；半透明的只作参考。</summary>
        static void Many()
        {
            var same = CompareMany(MockupOf(ManyPath, "many-same", null), null);
            Check(same.Ok && Enumerable.Range(1, CoinCount).Select(i => same.Find($"Box/Coin{i}")).All(n => n != null && !n.Off && n.SameSpotAs == 0 && Near(n.Move, 0, 0))
                          && same.OffCount == 0 && same.LostCount == 0,
                $"一排 {CoinCount} 个一样的金币（比默认的 6 个候选多）：都认在自己的位置 —— {Brief(same)}");

            var last = CompareMany(MockupOf(ManyPath, "many-last-moved", g => Shift(g, $"Box/Coin{CoinCount}", 0, 6)), null);
            var moved = last.Find($"Box/Coin{CoinCount}");
            Check(moved != null && moved.Off && Near(moved.Move, 0, 6) && last.OffCount == 1,
                $"第 {CoinCount} 个金币挪了 (0, 6)：只报它、要挪 (0, 6) —— {Describe(moved)}");

            var hidden = CompareMany(MockupOf(ManyPath, "many-third-hidden", g => Node(g, "Box/Coin3").gameObject.SetActive(false)), null);
            var third = hidden.Find("Box/Coin3");
            Check(third != null && third.SameSpotAs > 0 && third.Confidence == UiMockupCompare.Lost && !third.Off && hidden.OffCount == 0 && third.Note.Contains("认到了"),
                $"示例图里没有第 3 个金币：它认到了旁边那个的位置，按找不到算、不算偏了 —— {Describe(third)}");

            Action<GameObject> faded = g => Node(g, "Box/Coin5").GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.5f);
            var semi = CompareMany(MockupOf(ManyPath, "many-fifth-faded", faded), faded);
            var fifth = semi.Find("Box/Coin5");
            Check(fifth != null && fifth.SemiTransparent && !fifth.Off && semi.OffCount == 0 && fifth.Note.Contains("半透明"),
                $"半透明的金币（不透明度 0.5）：只作参考、不算偏了 —— {Describe(fifth)}");
        }

        static void Errors()
        {
            string same = $"{WorkDir}/same.png";
            Expect("示例图不存在", Compare($"{WorkDir}/missing.png"), "找不到示例图");
            Expect("预制体不存在", UiMockupCompare.Compare(Folder + "/Missing.prefab", same, Anchor, Options()), "找不到预制体");
            Expect("对应的节点不存在", Compare(same, "SafeArea/Missing"), "没有 SafeArea/Missing");
            Expect("对应的节点不是图、大小也对不上", Compare(same, UiMockupCompare.SafeAreaName), "对不齐");
            string noMockup = $"{WorkDir}/no-mockup.json";
            File.WriteAllText(noMockup, Spec());
            Expect("描述里没写示例图", UiMockupCompare.Compare(noMockup, Options()), "没有 mockup");
            Expect("描述文件不存在", UiMockupCompare.Compare($"{WorkDir}/missing.json", Options()), "找不到描述文件");
        }

        /// <summary>原来 UiPreviewRender 的用法并进来以后照样能用。</summary>
        static void RenderApi()
        {
            string path = $"{WorkDir}/render.png";
            UiMockupCompare.Render(PrefabPath, 360, 640, path, g => UiMockupCompare.SetText(g, Anchor + "/Title", "Render"));
            var image = File.Exists(path) ? UiMockupCompare.Pixels.Load(path) : null;
            Check(image != null && image.W == 360 && image.H == 640, "Render：渲染成 PNG（360×640），SetText 能设文字");
            bool threw = false;
            try
            {
                UiMockupCompare.Render(PrefabPath, 64, 64, $"{WorkDir}/bad.png", g => UiMockupCompare.SetActive(g, "Nothing", true));
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Check(threw, "SetActive 的路径不存在时抛异常");
        }

        // ---- 工具 ----

        static UiMockupCompare.Options Options() => new UiMockupCompare.Options { OutDir = $"{WorkDir}/out", Quiet = true };

        static UiMockupCompare.Result Compare(string mockup, string anchor = Anchor) => UiMockupCompare.Compare(PrefabPath, mockup, anchor, Options());

        static UiMockupCompare.Result CompareMany(string mockup, Action<GameObject> setup)
        {
            var options = Options();
            options.Setup = setup;
            return UiMockupCompare.Compare(ManyPath, mockup, Anchor, options);
        }

        /// <summary>把界面渲染出来、按 change 改一处，裁出面板（右边多 extraRight 透明的），或者整屏，存成示例图。</summary>
        static string Mockup(string name, Action<GameObject> change, int extraRight = 0, bool fullScreen = false) => MockupOf(PrefabPath, name, change, extraRight, fullScreen);

        static string MockupOf(string prefabPath, string name, Action<GameObject> change, int extraRight = 0, bool fullScreen = false)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            var mode = ScreenFitSetup.ProjectMode;
            var design = GameScreen.DesignSizeOf(mode);
            using (var preview = new UiLayoutPreview(prefab, mode, change))
            {
                preview.Arrange(new UiLayoutPreview.Device("mockup", Mathf.RoundToInt(design.x), Mathf.RoundToInt(design.y)));
                var box = preview.ScreenRect((RectTransform)preview.Instance.transform.Find(Anchor));
                var texture = preview.RenderTexture2D();
                try
                {
                    var render = UiMockupCompare.Pixels.From(texture);
                    var crop = fullScreen
                        ? render
                        : render.Crop(Mathf.RoundToInt(box.x), Mathf.RoundToInt(box.y), Mathf.RoundToInt(box.width) + extraRight, Mathf.RoundToInt(box.height));
                    for (int y = 0; y < crop.H; y++)
                    for (int x = crop.W - extraRight; x < crop.W; x++)
                        crop[x, y] = default;
                    string path = $"{WorkDir}/{name}.png";
                    crop.Save(path);
                    return path;
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }
            }
        }

        /// <summary>path 相对 SafeArea，和报告里的一样。</summary>
        static RectTransform Node(GameObject root, string path) => (RectTransform)root.transform.Find(UiMockupCompare.SafeAreaName + "/" + path);

        static void Shift(GameObject root, string path, float x, float y) => Node(root, path).anchoredPosition += new Vector2(x, y);

        static void Grow(GameObject root, string path, float x, float y) => Node(root, path).sizeDelta += new Vector2(x, y);

        static bool Near(Vector2Int v, int x, int y) => Mathf.Abs(v.x - x) <= Slack && Mathf.Abs(v.y - y) <= Slack;

        static string Describe(UiMockupCompare.NodeResult n) =>
            n == null ? "没有这个节点" : $"{n.Confidence} {n.Score:F2}，要挪 {n.Move}，大小差 {n.SizeDiff}{(n.Off ? "，偏了" : "")}{(n.Note != null ? "，" + n.Note : "")}";

        static string Brief(UiMockupCompare.Result r) =>
            !r.Ok ? string.Join("；", r.Errors) : $"图片 {r.Images.Count}、偏了 {r.OffCount}、找不到 {r.LostCount}、平均差 {r.MeanDiff:P1}";

        static void Expect(string name, UiMockupCompare.Result result, string contains)
        {
            bool hit = !result.Ok && result.Errors.Exists(e => e.Contains(contains));
            Check(hit, $"{name}：报\"{contains}\"" + (hit ? "" : $"（实际：{(result.Ok ? "没报错" : string.Join("；", result.Errors))}）"));
        }

        static void Check(bool condition, string name)
        {
            if (condition)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {name}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL {name}");
            }
        }
    }
}
