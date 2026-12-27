using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using JunoFramework.Game;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：界面适配规矩认不认得出出了安全区、重叠、文字放不下和屏幕方向设错这些问题。
    /// 查的是 UiLayoutRules、ScreenFitSetup；滚动区域的裁剪和滚动复用列表的结构是第 12 项加的。菜单 JunoFramework/自检工具/正反例：界面适配规矩，
    /// 结果看 [UiLayoutRulesCheckTest] 日志（最后一行是 PASS / FAIL 数）。排布的规则用手搭的矩形测；画布、控件、UiModeLayout、滚动复用列表用临时对象测（测完销毁，
    /// 不产生文件）；Player Settings 的方向按两种模式各查一次；最后一例检查整个项目。
    /// </summary>
    public static class UiLayoutRulesCheckTest
    {
        const string Tag = "[UiLayoutRulesCheckTest]";
        static int _pass, _fail;
        static readonly List<GameObject> Temp = new List<GameObject>();

        static readonly Rect Content = new Rect(0, 0, 1080, 2373);
        static readonly Rect Safe = Rect.MinMaxRect(0, 60, 1080, 2263);

        public static void Run()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError($"{Tag} 先退出 Play。");
                return;
            }
            _pass = _fail = 0;
            try
            {
                Arrangement();
                CanvasSettings();
                SafeAreaFitterRule();
                ModeLayout();
                RecycleListSettings();
                Orientation();
                RegisteredCases();
            }
            finally
            {
                foreach (var go in Temp)
                    if (go != null) Object.DestroyImmediate(go);
                Temp.Clear();
            }

            bool projectOk = UiLayoutRules.Check(out string problem, out string report);
            Check(projectOk, projectOk ? "整个项目：" + report : "整个项目：" + problem);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // ---- 排布 ----

        static void Arrangement()
        {
            var button = Element("Button", UiLayoutRules.ElementKind.Selectable, new Rect(100, 300, 400, 100));
            ExpectLayout("能点的控件在安全区里", new[] { button }, null);
            ExpectLayout("能点的控件伸进刘海", new[] { Element("Top", UiLayoutRules.ElementKind.Selectable, new Rect(100, 2200, 400, 100)) }, "超出安全区");
            ExpectLayout("贴着安全区边缘（容差内）", new[] { Element("Edge", UiLayoutRules.ElementKind.Selectable, new Rect(-1, 59, 400, 100)) }, null);
            ExpectLayout("两个能点的控件重叠", new[] { button, Element("Other", UiLayoutRules.ElementKind.Selectable, new Rect(450, 350, 200, 100)) }, "重叠");
            ExpectLayout("两个能点的控件挨着（不重叠）", new[] { button, Element("Next", UiLayoutRules.ElementKind.Selectable, new Rect(500, 300, 200, 100)) }, null);
            var backdrop = Element("Backdrop", UiLayoutRules.ElementKind.Selectable, Safe);
            ExpectLayout("铺满安全区、画在下面的能点的控件（点窗口外面关闭）和上面的按钮重叠不算", new[] { backdrop, button }, null);
            ExpectLayout("铺满安全区的能点的控件画在上面照样报（会挡住下面的）", new[] { button, backdrop }, "重叠");
            ExpectLayout("两个铺满安全区的能点的控件照样报（上面的把下面的整个盖住）", new[] { backdrop, Element("TapAnywhere", UiLayoutRules.ElementKind.Selectable, Safe) }, "重叠");

            // 父子（例如输入框和它里面的东西）不算重叠：要真的 Transform。
            var parent = New("Parent").transform;
            var child = New("Child").transform;
            child.SetParent(parent, false);
            ExpectLayout("父子不算重叠", new[]
            {
                new UiLayoutRules.Element("Parent", UiLayoutRules.ElementKind.Selectable, new Rect(100, 300, 400, 100), null, parent),
                new UiLayoutRules.Element("Parent/Child", UiLayoutRules.ElementKind.Selectable, new Rect(120, 310, 100, 80), null, child),
            }, null);

            ExpectLayout("文字放得下", new[] { Text("Fits", new Rect(100, 300, 400, 60), new Rect(150, 300, 300, 60)) }, null);
            ExpectLayout("文字比框宽", new[] { Text("Wide", new Rect(100, 300, 400, 60), new Rect(80, 300, 440, 60)) }, "放不下");
            ExpectLayout("单行字的行高比框高一点（看不出来）", new[] { Text("Line", new Rect(100, 300, 400, 45), new Rect(150, 296, 300, 52)) }, null);
            ExpectLayout("文字挤成两行、高出框一倍", new[] { Text("Two lines", new Rect(100, 300, 400, 45), new Rect(150, 278, 300, 90)) }, "放不下");
            ExpectLayout("文字伸进刘海", new[] { Text("Title", new Rect(100, 2240, 800, 60), new Rect(300, 2240, 400, 60)) }, "超出安全区");

            ExpectLayout("框完整在画面里", new[] { Element("Box", UiLayoutRules.ElementKind.Image, new Rect(90, 500, 900, 900)) }, null);
            ExpectLayout("铺满宽度的横条（伸出画面也行）", new[] { Element("Bar", UiLayoutRules.ElementKind.Image, new Rect(-10, 500, 1100, 120)) }, null);
            ExpectLayout("框被画面边缘裁掉一截", new[] { Element("Cut", UiLayoutRules.ElementKind.Image, new Rect(-90, 500, 600, 900)) }, "裁掉");

            // 滚动区域：按视口裁剪后再查。
            var viewport = Rect.MinMaxRect(100, 300, 900, 1300);
            var whole = UiLayoutRules.ClipToMask(Element("Inside", UiLayoutRules.ElementKind.Selectable, new Rect(150, 400, 200, 100)), viewport);
            var half = UiLayoutRules.ClipToMask(Text("Half", new Rect(150, 250, 200, 100), new Rect(160, 260, 150, 80)), viewport);
            var gone = UiLayoutRules.ClipToMask(Element("Outside", UiLayoutRules.ElementKind.Selectable, new Rect(150, 100, 200, 100)), viewport);
            var textGone = UiLayoutRules.ClipToMask(Text("TextOutside", new Rect(150, 250, 200, 100), new Rect(160, 255, 150, 40)), viewport);
            Check(whole.HasValue && whole.Value.Rect == new Rect(150, 400, 200, 100) &&
                  half.HasValue && half.Value.Rect == Rect.MinMaxRect(150, 300, 350, 350) && half.Value.Content == Rect.MinMaxRect(160, 300, 310, 340) &&
                  !gone.HasValue && textGone.HasValue && !textGone.Value.Content.HasValue,
                "滚动区域的裁剪：完全在视口里的不变；露出一半的框和字都只留露出的部分；完全在外面的不算；字都被裁掉的不查字");
            var scrolledUnderNotch = Element("Cell", UiLayoutRules.ElementKind.Selectable, new Rect(100, 2150, 400, 200));
            ExpectLayout("滚动区域里伸到视口外（刘海那里）的格子，裁掉后不算超出安全区",
                new[] { UiLayoutRules.ClipToMask(scrolledUnderNotch, Rect.MinMaxRect(0, 100, 1080, 2200)).Value }, null);
            ExpectLayout("同一个格子不在滚动区域里就算超出安全区", new[] { scrolledUnderNotch }, "超出安全区");
            var truncatedInList = new UiLayoutRules.Element("Cell/Label", UiLayoutRules.ElementKind.Text, new Rect(100, 400, 400, 60), new Rect(100, 400, 400, 60), null, true);
            ExpectLayout("滚动区域里被截断的文字，裁剪后照样算截断", new[] { UiLayoutRules.ClipToMask(truncatedInList, viewport).Value }, "截断");

            // 多语言：被截断的文字、代码设置的文字用样例值排。
            ExpectLayout("文字被截断（Truncate、自动缩小到下限还放不下），字的范围在框里也算",
                new[] { new UiLayoutRules.Element("Cut", UiLayoutRules.ElementKind.Text, new Rect(100, 300, 400, 60), new Rect(100, 300, 400, 60), null, true) }, "截断");
            Check(UiLayoutRules.FillSamples("{name}    Lv.{level}") == "demo_user_long_name    Lv.20" && UiLayoutRules.FillSamples("+{unknown}") == "+" + UiLayoutRules.SampleDefault
                  && UiLayoutRules.FillSamples("{{x}} {gold}") == "{x} 1,234,567" && UiLayoutRules.FillSamples("Close") == "Close",
                $"样例值：按占位符的名字取，没列的用 {UiLayoutRules.SampleDefault}，花括号本身写成 {{{{ }}}}（{UiLayoutRules.FillSamples("{name}    Lv.{level}")}）");
        }

        static UiLayoutRules.Element Element(string name, UiLayoutRules.ElementKind kind, Rect rect) => new UiLayoutRules.Element(name, kind, rect);

        static UiLayoutRules.Element Text(string name, Rect box, Rect used) => new UiLayoutRules.Element(name, UiLayoutRules.ElementKind.Text, box, used);

        static void ExpectLayout(string name, IReadOnlyList<UiLayoutRules.Element> elements, string expected)
        {
            var problems = UiLayoutRules.EvaluateArrangement(elements, Content, Safe);
            bool ok = expected == null ? problems.Count == 0 : problems.Count > 0 && problems.All(p => p.Contains(expected));
            Check(ok, $"排布 / {name}：{(problems.Count == 0 ? "没问题" : string.Join("；", problems))}");
        }

        // ---- 画布设置 ----

        static void CanvasSettings()
        {
            var design = GameScreen.PortraitDesignSize;
            var good = New("Good", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(UiScreenFit));
            good.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceCamera; // 代码新建的画布在编辑模式下默认是世界空间
            var scaler = good.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = design;
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
            Expect("画布设置对", ScreenFitSetup.CanvasProblem(good.GetComponent<Canvas>(), design), null);

            var old = New("Old", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            var oldScaler = old.GetComponent<CanvasScaler>();
            oldScaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            oldScaler.referenceResolution = new Vector2(1280, 720);
            oldScaler.matchWidthOrHeight = 0.5f;
            string problem = ScreenFitSetup.CanvasProblem(old.GetComponent<Canvas>(), design);
            Expect("原来的设置（1280×720、宽高各半、没挂 UiScreenFit）", problem, "参考分辨率", "Expand", "UiScreenFit");

            Expect("横屏模式下竖屏的设计区不对", ScreenFitSetup.CanvasProblem(good.GetComponent<Canvas>(), GameScreen.LandscapeDesignSize), "参考分辨率");

            var nested = New("Nested", typeof(RectTransform), typeof(Canvas));
            nested.transform.SetParent(good.transform, false);
            var world = New("World", typeof(RectTransform), typeof(Canvas));
            world.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            var frame = New("Frame", typeof(ScreenFrame));
            var frameCanvas = New("FrameCanvas", typeof(RectTransform), typeof(Canvas));
            frameCanvas.transform.SetParent(frame.transform, false);
            Check(ScreenFitSetup.IsGameCanvas(good.GetComponent<Canvas>()) && !ScreenFitSetup.IsGameCanvas(nested.GetComponent<Canvas>()) &&
                  !ScreenFitSetup.IsGameCanvas(world.GetComponent<Canvas>()) && !ScreenFitSetup.IsGameCanvas(frameCanvas.GetComponent<Canvas>()),
                "要按设计区缩放的只有游戏界面的根画布：嵌套的画布、世界空间的画布、两边填充里的画布不算");
        }

        // ---- 能点的控件在安全区节点里 ----

        static void SafeAreaFitterRule()
        {
            var canvas = New("Hud", typeof(RectTransform), typeof(Canvas));
            var bare = New("Bare", typeof(RectTransform), typeof(Image), typeof(Button));
            bare.transform.SetParent(canvas.transform, false);
            var fitter = New("SafeArea", typeof(RectTransform), typeof(SafeAreaFitter));
            fitter.transform.SetParent(canvas.transform, false);
            var inside = New("Inside", typeof(RectTransform), typeof(Image), typeof(Button));
            inside.transform.SetParent(fitter.transform, false);
            var window = New("Window", typeof(RectTransform), typeof(Image), typeof(Game.UI.ConfirmPopup)); // 窗口预制体：根节点是 UiPanel，没有画布
            var windowButton = New("Close", typeof(RectTransform), typeof(Image), typeof(Button));
            windowButton.transform.SetParent(window.transform, false);
            var frame = New("Frame", typeof(ScreenFrame));
            var frameButton = New("Hint", typeof(RectTransform), typeof(Image), typeof(Button));
            frameButton.transform.SetParent(frame.transform, false);
            var loose = New("NotUi", typeof(RectTransform), typeof(Image), typeof(Button));
            Check(UiLayoutRules.OutsideSafeAreaFitter(bare.GetComponent<Button>()) && !UiLayoutRules.OutsideSafeAreaFitter(inside.GetComponent<Button>()) &&
                  UiLayoutRules.OutsideSafeAreaFitter(windowButton.GetComponent<Button>()) && !UiLayoutRules.OutsideSafeAreaFitter(frameButton.GetComponent<Button>()) &&
                  !UiLayoutRules.OutsideSafeAreaFitter(loose.GetComponent<Button>()),
                "能点的控件要在 SafeAreaFitter 里：画布下直接放的拦下，安全区节点里的放过；窗口预制体（没有画布、根节点是 UiPanel）里的也查；两边填充里的、不在界面里的不管");
        }

        // ---- 按模式换位置 ----

        static void ModeLayout()
        {
            var go = New("Panel", typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            var layout = go.AddComponent<UiModeLayout>();
            bool none = !layout.Has(ScreenMode.Landscape) && !layout.Has(ScreenMode.Portrait) && !layout.Apply(ScreenMode.Portrait);
            rt.anchorMin = new Vector2(0f, 0f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.offsetMin = new Vector2(20f, 30f);
            rt.offsetMax = new Vector2(-20f, -180f);
            layout.Record(ScreenMode.Landscape);
            rt.anchorMin = new Vector2(0f, 0.5f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.offsetMin = new Vector2(20f, 15f);
            rt.offsetMax = new Vector2(-20f, -180f);
            layout.Record(ScreenMode.Portrait);
            bool toLandscape = layout.Apply(ScreenMode.Landscape) && rt.anchorMax == new Vector2(0.5f, 1f) && rt.offsetMin == new Vector2(20f, 30f);
            bool again = !layout.Apply(ScreenMode.Landscape); // 已经是这个样子：没有改动
            bool toPortrait = layout.Apply(ScreenMode.Portrait) && rt.anchorMin == new Vector2(0f, 0.5f) && rt.offsetMin == new Vector2(20f, 15f);
            Check(none && toLandscape && again && toPortrait && layout.Has(ScreenMode.Landscape) && layout.Has(ScreenMode.Portrait),
                "UiModeLayout：没记过的模式不动；记下横屏、竖屏两套后能来回套用，已经是那个样子时不算改动");
        }

        // ---- 滚动复用列表的结构 ----

        static void RecycleListSettings()
        {
            var host = New("ListHost", typeof(RectTransform), typeof(Canvas));
            Expect("滚动复用列表：菜单建出来的结构（竖向）", NewList(host, UiRecycleList.ScrollDirection.Vertical).FindProblem(true), null);
            Expect("滚动复用列表：菜单建出来的结构（横向）", NewList(host, UiRecycleList.ScrollDirection.Horizontal).FindProblem(true), null);
            Expect("滚动复用列表：菜单建出来的 Content 上有嵌套画布", UiRecycleListEditor.NestedCanvasHint(NewList(host, UiRecycleList.ScrollDirection.Vertical)), null);

            var noNested = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            Object.DestroyImmediate(noNested.ScrollRect.content.GetComponent<GraphicRaycaster>());
            Object.DestroyImmediate(noNested.ScrollRect.content.GetComponent<Canvas>());
            Expect("滚动复用列表：Content 上没有嵌套画布（Inspector 提示）", UiRecycleListEditor.NestedCanvasHint(noNested), "嵌套画布");
            Expect("滚动复用列表：Content 上没有嵌套画布（出包前检查不管，运行时能用）", noNested.FindProblem(true), null);

            // Viewport 的裁剪：菜单建的是 UiRecycleListClip；普通的 RectMask2D 只在 Inspector 里提示、按钮换掉
            Expect("滚动复用列表：菜单建出来的 Viewport 上是 UiRecycleListClip", UiRecycleListEditor.ClipHint(NewList(host, UiRecycleList.ScrollDirection.Vertical)), null);
            var plainMask = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            var plainViewport = plainMask.ScrollRect.viewport.gameObject;
            Object.DestroyImmediate(plainViewport.GetComponent<UiRecycleListClip>());
            plainViewport.AddComponent<RectMask2D>().padding = new Vector4(1f, 2f, 3f, 4f);
            Expect("滚动复用列表：Viewport 上是普通的 RectMask2D（Inspector 提示）", UiRecycleListEditor.ClipHint(plainMask), "UiRecycleListClip");
            Expect("滚动复用列表：Viewport 上是普通的 RectMask2D（出包前检查不管，运行时能用）", plainMask.FindProblem(true), null);
            UiRecycleListEditor.ReplaceClip(plainMask);
            var replaced = plainViewport.GetComponent<RectMask2D>();
            Expect("滚动复用列表：按钮换成 UiRecycleListClip，字段值保留",
                replaced is UiRecycleListClip && replaced.padding == new Vector4(1f, 2f, 3f, 4f) ? null : $"换完是 {replaced?.GetType().Name}，padding {replaced?.padding}", null);

            var noViewport = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            noViewport.ScrollRect.viewport = null;
            Expect("滚动复用列表：ScrollRect 没设 Viewport", noViewport.FindProblem(true), "Viewport");

            var noMask = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            Object.DestroyImmediate(noMask.ScrollRect.viewport.GetComponent<RectMask2D>());
            Expect("滚动复用列表：视口没有裁剪", noMask.FindProblem(true), "RectMask2D");

            var layoutGroup = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            layoutGroup.ScrollRect.content.gameObject.AddComponent<VerticalLayoutGroup>();
            Expect("滚动复用列表：Content 上有 LayoutGroup", layoutGroup.FindProblem(true), "布局组件");

            var sizeFitter = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            sizeFitter.ScrollRect.content.gameObject.AddComponent<ContentSizeFitter>();
            Expect("滚动复用列表：Content 上有 ContentSizeFitter", sizeFitter.FindProblem(true), "布局组件");

            var bothAxes = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            bothAxes.ScrollRect.horizontal = true;
            Expect("滚动复用列表：竖向列表的 ScrollRect 两个轴都开着", bothAxes.FindProblem(true), "只开 Vertical");

            var wrongAxis = NewList(host, UiRecycleList.ScrollDirection.Horizontal);
            wrongAxis.ScrollRect.horizontal = false;
            wrongAxis.ScrollRect.vertical = true;
            Expect("滚动复用列表：横向列表的 ScrollRect 开的是竖向", wrongAxis.FindProblem(true), "只开 Horizontal");

            var shown = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            shown.Template.gameObject.SetActive(true);
            Expect("滚动复用列表：格子模板没隐藏（出包前检查要求隐藏）", shown.FindProblem(true), "隐藏");
            Expect("滚动复用列表：格子模板没隐藏（运行时自己会隐藏，不算问题）", shown.FindProblem(false), null);

            var extraChild = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            New("Decoration", typeof(RectTransform)).transform.SetParent(extraChild.ScrollRect.content, false);
            Expect("滚动复用列表：Content 下除了模板还有别的", extraChild.FindProblem(true), "只能有格子模板");

            var noTemplate = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            SetField(noTemplate, "_template", null);
            Expect("滚动复用列表：没设格子模板", noTemplate.FindProblem(true), "没设格子模板");

            var flat = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            flat.Template.sizeDelta = new Vector2(560f, 0f);
            Expect("滚动复用列表：竖向的格子模板高度是 0", flat.FindProblem(true), "高度");

            var noRaycaster = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            Object.DestroyImmediate(noRaycaster.ScrollRect.content.GetComponent<GraphicRaycaster>());
            Expect("滚动复用列表：Content 上加了嵌套画布、没有 GraphicRaycaster（运行时也算问题：格子点不到）", noRaycaster.FindProblem(false), "GraphicRaycaster");
            noRaycaster.ScrollRect.content.gameObject.AddComponent<GraphicRaycaster>();
            Expect("滚动复用列表：Content 上的嵌套画布带 GraphicRaycaster", noRaycaster.FindProblem(true), null);

            var loose = NewList(New("NoHost", typeof(RectTransform)), UiRecycleList.ScrollDirection.Vertical);
            var looseCanvas = loose.ScrollRect.content.GetComponent<Canvas>();
            looseCanvas.renderMode = RenderMode.ScreenSpaceCamera;
            Check(!ScreenFitSetup.IsGameCanvas(looseCanvas) && ScreenFitSetup.IsRecycleListCanvas(looseCanvas),
                "滚动复用列表 Content 上的嵌套画布不算要按设计区缩放的根画布（窗口预制体里没有外层画布时也一样）");

            var thinGrid = NewList(host, UiRecycleList.ScrollDirection.Horizontal);
            var so = new SerializedObject(thinGrid);
            so.FindProperty("_arrangement").enumValueIndex = (int)UiRecycleList.Arrangement.Grid;
            so.ApplyModifiedPropertiesWithoutUndo();
            thinGrid.Template.sizeDelta = new Vector2(160f, 0f);
            Expect("滚动复用列表：横向网格的格子模板高度是 0", thinGrid.FindProblem(true), "网格", "高度");

            // 首尾相接和滚动条：配着滚动条只提醒、不算问题；Inspector 勾上首尾相接时去掉滚动条（字段留空、物体隐藏）。
            var looped = NewList(host, UiRecycleList.ScrollDirection.Vertical);
            var bar = New("Scrollbar", typeof(RectTransform), typeof(Scrollbar)).GetComponent<Scrollbar>();
            bar.transform.SetParent(looped.transform, false);
            looped.ScrollRect.verticalScrollbar = bar;
            Expect("滚动复用列表：没勾首尾相接、配着滚动条（不提醒）", UiLayoutRules.LoopScrollbarReminder(looped), null);
            var loopSo = new SerializedObject(looped);
            loopSo.FindProperty("_loop").boolValue = true;
            loopSo.ApplyModifiedPropertiesWithoutUndo();
            Expect("滚动复用列表：勾了首尾相接、还配着滚动条（提醒）", UiLayoutRules.LoopScrollbarReminder(looped), "首尾相接", "滚动条");
            Expect("滚动复用列表：勾了首尾相接、还配着滚动条（只提醒，不算问题）", looped.FindProblem(true), null);
            UiRecycleListEditor.RemoveScrollbars(looped);
            Check(looped.ScrollRect.verticalScrollbar == null && !bar.gameObject.activeSelf && UiLayoutRules.LoopScrollbarReminder(looped) == null,
                "滚动复用列表：Inspector 勾上首尾相接时去掉滚动条（ScrollRect 的字段留空、滚动条物体隐藏），之后不再提醒");
        }

        static UiRecycleList NewList(GameObject parent, UiRecycleList.ScrollDirection direction)
        {
            var list = UiRecycleListEditor.Build(parent.transform, direction);
            foreach (var t in list.GetComponentsInChildren<Transform>(true)) t.gameObject.hideFlags = HideFlags.HideAndDontSave;
            return list;
        }

        static void SetField(Object target, string field, Object value)
        {
            var so = new SerializedObject(target);
            so.FindProperty(field).objectReferenceValue = value;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        // ---- Player Settings 的方向 ----

        static void Orientation()
        {
            var project = ScreenFitSetup.ProjectMode;
            var other = project == ScreenMode.Portrait ? ScreenMode.Landscape : ScreenMode.Portrait;
            string ok = ScreenFitSetup.OrientationProblem(project);
            string mismatch = ScreenFitSetup.OrientationProblem(other);
            Check(ok == null && mismatch != null && mismatch.Contains("竖屏"),
                $"Player Settings 的方向和项目的屏幕模式（{project}）一致；换成 {other} 模式就对不上：{mismatch}");
        }

        // ---- 工具 ----

        static GameObject New(string name, params System.Type[] components)
        {
            var go = new GameObject(name, components) { hideFlags = HideFlags.HideAndDontSave };
            Temp.Add(go);
            return go;
        }

        // ---- [UiLayoutCases] 的收集 ----

        // 下面这些方法都不带 [UiLayoutCases]：直接传给 ExplicitCases(methods)，不进项目真实的检查和排布图。
        static IEnumerable<UiLayoutRules.Case> GoodCases() => new[] { new UiLayoutRules.Case("CheckTest-Good", "Assets/Prefabs/UI/ConfirmPopup.prefab") };
        static IEnumerable<UiLayoutRules.Case> WithParameter(int x) => new UiLayoutRules.Case[0];
        static IEnumerable<UiLayoutRules.Case> Generic<T>() => new UiLayoutRules.Case[0];
        static string WrongReturnType() => "";
        static IEnumerable<UiLayoutRules.Case> Throwing() => throw new InvalidOperationException("expected test exception from a [UiLayoutCases] method");

        static class GenericHolder<T>
        {
            public static IEnumerable<UiLayoutRules.Case> Cases() => new UiLayoutRules.Case[0];
        }

        sealed class InstanceHolder
        {
            public IEnumerable<UiLayoutRules.Case> NotStatic() => new UiLayoutRules.Case[0];
        }

        static MethodInfo Method(string name) =>
            typeof(UiLayoutRulesCheckTest).GetMethod(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        static bool Throws(MethodInfo method)
        {
            try
            {
                UiLayoutRules.ExplicitCases(new[] { method });
                return false;
            }
            catch (InvalidOperationException e)
            {
                return e.Message.StartsWith("[UiLayoutCases]"); // 要是写明了哪个方法的提示，不是 .NET 自己的异常
            }
        }

        static void RegisteredCases()
        {
            var framework = UiLayoutRules.ExplicitCases(new MethodInfo[0]);
            var withGood = UiLayoutRules.ExplicitCases(new[] { Method(nameof(GoodCases)) });
            Check(framework.Count > 0 && withGood.Count == framework.Count + 1 && withGood.Any(c => c.Name == "CheckTest-Good"),
                $"[UiLayoutCases] 登记的方法返回的界面状态收进明确列出的（框架自己的 {framework.Count} 个之后）");
            var badNames = new[] { nameof(WithParameter), nameof(Generic), nameof(WrongReturnType), nameof(Throwing) };
            var notThrown = badNames.Where(n => !Throws(Method(n))).ToList();
            if (!Throws(typeof(InstanceHolder).GetMethod(nameof(InstanceHolder.NotStatic)))) notThrown.Add("NotStatic");
            bool genericHolder = Throws(typeof(GenericHolder<>).GetMethod(nameof(GenericHolder<int>.Cases)));
            Check(notThrown.Count == 0 && genericHolder,
                $"[UiLayoutCases] 写错的方法（不是静态、有参数、泛型、在泛型类里、返回类型不对、本身抛异常）要抛写明是哪个方法的提示，检查停下{(notThrown.Count > 0 ? "；没抛的：" + string.Join("、", notThrown) : "")}");
            var duplicates = UiLayoutRules.DuplicateCaseNames(new[]
            {
                new UiLayoutRules.Case("Toast", "Assets/Prefabs/UI/Toast.prefab"), new UiLayoutRules.Case("toast", "Assets/Prefabs/Other/Toast.prefab"),
                new UiLayoutRules.Case("Main Menu", "a.prefab"), new UiLayoutRules.Case("Main_Menu", "b.prefab"), new UiLayoutRules.Case("Growth", "c.prefab"),
            });
            Check(duplicates.Count == 2 && duplicates.Any(d => d.Contains("toast")) && duplicates.Any(d => d.Contains("Main_Menu")) && !duplicates.Any(d => d.Contains("Growth")),
                $"界面状态的名字重复要报（按存成文件的名字比、不分大小写）：{string.Join("；", duplicates)}");
            // 项目：登记的方法返回的都收进来了、名字不重复
            var explicitCases = UiLayoutRules.ExplicitCases();
            var registered = TypeCache.GetMethodsWithAttribute<UiLayoutCasesAttribute>()
                .SelectMany(m => (IEnumerable<UiLayoutRules.Case>)m.Invoke(null, null)).Select(c => c.Name).ToList();
            var all = UiLayoutRules.AllCases();
            var projectDuplicates = UiLayoutRules.DuplicateCaseNames(all);
            Check(registered.All(n => explicitCases.Any(c => c.Name == n)) && projectDuplicates.Count == 0,
                $"项目：[UiLayoutCases] 登记的 {registered.Count} 个界面状态都收进来了，{all.Count} 个界面状态的名字不重复{(projectDuplicates.Count > 0 ? "：" + string.Join("；", projectDuplicates) : "")}");
            // 项目：登记过别的状态的界面，默认状态照样查
            var listedPrefabs = explicitCases.Where(c => c.SceneRoot == null && c.AssetPath.EndsWith(".prefab") && !UiLayoutRules.IsTestPath(c.AssetPath))
                .Select(c => c.AssetPath).Distinct().ToList();
            var withoutDefault = listedPrefabs.Where(p => !all.Any(c => c.AssetPath == p && c.Setup == null)).ToList();
            Check(listedPrefabs.Count > 0 && withoutDefault.Count == 0,
                $"项目：登记过别的状态的 {listedPrefabs.Count} 个界面也按默认状态查{(withoutDefault.Count > 0 ? "；没查默认状态的：" + string.Join("、", withoutDefault) : "")}");
        }

        static void Expect(string name, string problem, params string[] contains)
        {
            // contains 为 null（调用时直接传 null）或空：应该没问题；否则问题里要包含每一个词。
            bool ok = contains == null || contains.Length == 0 || contains[0] == null ? problem == null : problem != null && contains.All(problem.Contains);
            Check(ok, $"{name}：{problem ?? "没问题"}");
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS: {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: {message}");
            }
        }
    }
}
