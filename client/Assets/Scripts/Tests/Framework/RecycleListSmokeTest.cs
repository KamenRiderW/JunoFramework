using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Align = JunoFramework.Game.UI.Controls.UiRecycleList.Align;
using Arrangement = JunoFramework.Game.UI.Controls.UiRecycleList.Arrangement;
using Direction = JunoFramework.Game.UI.Controls.UiRecycleList.ScrollDirection;
using Geometry = JunoFramework.Game.UI.Controls.UiRecycleList.Geometry;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 RecycleList 组：用演示背包测滚动复用列表的排布、滚动时复用格子、首尾相接、自动滚动和翻页吸附。
    /// 测的是 UiRecycleList；细项：
    /// - 规则（纯函数）：竖向、横向的列表和网格怎么排，看得到 / 要显示的范围，对齐和越界，没有数据；拖动阈值的换算和现在的设置。
    /// - 演示背包（Test/TestBackpack，5000 项）：只建看得到的格子、序号和位置对；滚动时复用（正好滚三行：新绑三行、回收三行、格子不增加；
    ///   连续滚两秒不露空）；ScrollTo 三种对齐、越界、平滑滚动和拖动打断、刚打开当帧就跳；SetCount 变少（删一项位置不动、收到末尾、变 0）、
    ///   变回来用备用的格子；Refresh / RefreshItem；点格子拿到的序号、射线打得到格子；视口变窄列数跟着变（有 ScrollTo 的要求时按要求对齐，玩家滚过之后保持最前面那一项）；
    ///   竖向列表格子宽度铺满；横向列表和网格；在 bind 回调里改个数。
    /// - 首尾相接、自动滚动、翻页吸附（重新打开一个 5000 项的背包测）：接缝两边的序号和位置、ScrollTo 走近路、跨过接缝的复用、
    ///   按整行挪回中间（格子不重新绑定，拖动中不挪）、约 3000 项时按当前每行个数取最后一行（只有 1 项）、项太少不循环、关掉时位置不动、代码开循环没去掉滚动条时打 [UI] 警告（控件不碰滚动条）、
    ///   横向循环；自动滚动匀速前进、不循环时不动、按住 / 拖动 / 隐藏时停、停稳后等够时间再走、在跑时不吸附；吸附到最近的一项、一次只翻一项（够远翻、
    ///   不够远弹回、甩得再快也只走一行、两个方向）、滚轮停下后吸附、循环时跨过接缝吸附、横向吸附。
    /// - 配置不对：ScrollRect 没设 Viewport 的列表打 [UI] 错误、什么也不显示；Setup 的组件模板上没有时返回 false（预期 2 条 [UI] UiRecycleList 错误）。
    /// - 视口的裁剪 UiRecycleListClip：静止时不每帧重新裁剪，滚动、新启用的图形、同一帧停用再启用、RefreshItem、外层的框、窗口挪动、格子里自己动的东西都裁对。
    /// 预期还有 1 条 [UI] UiRecycleList 警告（代码开循环没去掉滚动条）。所有平台都是 66 项 PASS。不切场景，结束时关掉背包。结果看 Console 里的 [RecycleListSmokeTest] 日志。
    /// </summary>
    public class RecycleListSmokeTest : MonoBehaviour
    {
        const string Tag = "[RecycleListSmokeTest]";
        const int ItemCount = 5000;

        TestBackpackPanel _panel;
        CancellationToken _ct;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            _ct = destroyCancellationToken;
            try
            {
                Rules();
                DragThreshold();
                await Open();
                Initial();
                await ScrollReuse();
                await ViewportClip();
                Alignment();
                await SmoothScroll();
                await Counts();
                await RefreshAndClick();
                await ViewportResize();
                await ListAndHorizontal();
                await JumpWhenOpened();
                await ChangeInsideCallback();
                await Reopen();
                await LoopScroll();
                await AutoScrollTests();
                await SnapTests();
                Broken();
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                if (_panel != null && !_panel.IsClosed) _panel.Close();
                Destroy(gameObject);
            }
        }

        // ---- 规则 ----

        static void Rules()
        {
            Debug.Log($"{Tag} -- Rules");
            var pad = new RectOffset(8, 8, 8, 8);
            var grid = Geometry.Plan(Direction.Vertical, Arrangement.Grid, new Vector2(648, 1000), new Vector2(110, 130), pad, new Vector2(10, 10), 0, 5000);
            Check(grid.Lanes == 5 && Near(grid.CrossStart, 8 + (632 - 590) / 2f) && grid.Lines == 1000 && Near(grid.Length, 16 + 1000 * 130 + 999 * 10) &&
                  Near(grid.MaxOffset, grid.Length - 1000) && Near(grid.ItemMain(12), 8 + 2 * 140) && Near(grid.ItemCross(12), grid.CrossStart + 2 * 120),
                "竖向网格：每行几个按视口宽度算（648 宽、110 的格子、间距 10 → 5 个），整体水平居中，总长度含两头留白，第 12 项在第 3 行第 3 个");

            var fixedLanes = Geometry.Plan(Direction.Vertical, Arrangement.Grid, new Vector2(648, 1000), new Vector2(110, 130), pad, new Vector2(10, 10), 3, 10);
            Check(fixedLanes.Lanes == 3 && fixedLanes.Lines == 4 && Near(fixedLanes.ItemCross(2), fixedLanes.CrossStart + 240), "写死每行 3 个：10 项排 4 行");

            var list = Geometry.Plan(Direction.Vertical, Arrangement.List, new Vector2(648, 1000), new Vector2(600, 96), pad, new Vector2(0, 8), 0, 100);
            Check(list.Lanes == 1 && Near(list.CellCross, 632) && Near(list.CellMain, 96) && Near(list.ItemMain(3), 8 + 3 * 104) && Near(list.OffsetFor(3, Align.Start), 3 * 104),
                "竖向列表：格子宽度铺满视口（减去留白），高度取模板的；对齐到开头时留出和留白一样的距离");

            var hGrid = Geometry.Plan(Direction.Horizontal, Arrangement.Grid, new Vector2(1000, 704), new Vector2(110, 130), pad, new Vector2(10, 10), 0, 5000);
            var hList = Geometry.Plan(Direction.Horizontal, Arrangement.List, new Vector2(1000, 150), new Vector2(110, 130), pad, new Vector2(10, 0), 0, 50);
            Check(hGrid.Lanes == 4 && Near(hGrid.CellMain, 110) && Near(hGrid.ItemMain(4), 8 + 120) && Near(hGrid.ItemCross(1), hGrid.CrossStart + 140) &&
                  hList.Lanes == 1 && Near(hList.CellCross, 134) && Near(hList.CellMain, 110),
                "横向：网格每列几个按视口高度算（704 高、130 的格子 → 4 个）、按列排；列表格子高度铺满视口、宽度取模板的");

            var simple = Geometry.Plan(Direction.Vertical, Arrangement.List, new Vector2(300, 300), new Vector2(300, 100), new RectOffset(), Vector2.zero, 0, 100);
            var at0 = simple.VisibleRange(0f);
            var at50 = simple.VisibleRange(50f);
            var shown = simple.ShownRange(0f, 1);
            var shownEnd = simple.ShownRange(simple.MaxOffset, 1);
            Check(at0.First == 0 && at0.Last == 2 && at50.First == 0 && at50.Last == 3 && shown.First == 0 && shown.Last == 4 && shownEnd.First == 96 && shownEnd.Last == 99,
                $"看得到的范围（只贴着边的不算）和要显示的范围（前后各多一行，两头收住）：{at0.First}-{at0.Last}、{at50.First}-{at50.Last}、{shown.First}-{shown.Last}、{shownEnd.First}-{shownEnd.Last}");

            Check(Near(simple.OffsetFor(10, Align.Start), 1000) && Near(simple.OffsetFor(10, Align.Center), 900) && Near(simple.OffsetFor(10, Align.End), 800) &&
                  simple.OffsetFor(-5, Align.Start) == 0f && Near(simple.OffsetFor(99999, Align.Start), simple.MaxOffset) && simple.OffsetFor(0, Align.End) == 0f,
                "对齐：开头、中间、末尾；超出范围的序号取最近的一项，位置收在 0 到最远之间");

            var empty = Geometry.Plan(Direction.Vertical, Arrangement.Grid, new Vector2(648, 1000), new Vector2(110, 130), pad, new Vector2(10, 10), 0, 0);
            Check(empty.Lines == 0 && Near(empty.Length, 16) && empty.MaxOffset == 0f && empty.VisibleRange(0f).First == -1 && empty.ShownRange(0f, 1).First == -1 &&
                  empty.OffsetFor(3, Align.Center) == 0f,
                "没有数据：没有行，长度只有留白，看得到、要显示的都没有");
        }

        static void DragThreshold()
        {
            Debug.Log($"{Tag} -- DragThreshold");
            Check(PersistentEventSystem.DragThresholdPixels(2f, 400f, 10) == 31 && PersistentEventSystem.DragThresholdPixels(2f, 0f, 10) == 10 &&
                  PersistentEventSystem.DragThresholdPixels(0f, 400f, 10) == 10 && PersistentEventSystem.DragThresholdPixels(0.01f, 96f, 10) == 1,
                "拖动阈值的换算：2 毫米在 400 dpi 是 31 像素；拿不到 DPI、没配时用默认值；至少 1 像素");
            var eventSystem = EventSystem.current;
            int expected = PersistentEventSystem.DragThresholdPixels(SystemSettings.Current.DragThresholdMillimeters, Screen.dpi, 10);
            Check(eventSystem != null && eventSystem.pixelDragThreshold == expected,
                $"常驻 EventSystem 的拖动阈值按 SystemSettings 和屏幕 DPI 设了：{(eventSystem != null ? eventSystem.pixelDragThreshold : -1)} 像素（{SystemSettings.Current.DragThresholdMillimeters} 毫米，{Screen.dpi} dpi）");
        }

        // ---- 演示背包 ----

        async UniTask Open()
        {
            Debug.Log($"{Tag} -- Open");
            _panel = await UiManager.Instance.OpenAsync<TestBackpackPanel>(AssetKeys.Test_TestBackpack, ItemCount, _ct);
            await Frames(2);
        }

        void Initial()
        {
            var grid = _panel.Grid;
            Check(_panel != null && !grid.IsBroken && !_panel.List.IsBroken && !_panel.RowList.IsBroken && !_panel.RowGrid.IsBroken &&
                  grid.Count == ItemCount && grid.FirstVisible == 0 && grid.Lanes >= 1,
                $"打开演示背包：四个列表都设好了、{ItemCount} 项，网格每行 {grid.Lanes} 个、从第 0 项开始");
            int most = MostCells(grid);
            Check(grid.CreatedCount == grid.ShownCount && grid.CreatedCount <= most && ActiveCells(grid) == grid.ShownCount,
                $"只建看得到的格子（加前后各一行）：{ItemCount} 项建了 {grid.CreatedCount} 个（最多 {most} 个）");
            Check(CellsRight(grid), "打开时每个看得到的格子显示的是对的那一项、摆在对的位置");
        }

        async UniTask ScrollReuse()
        {
            Debug.Log($"{Tag} -- ScrollReuse");
            var grid = _panel.Grid;
            var g = PlanOf(grid);
            float pitch = g.CellMain + g.SpacingMain;
            // 从中间某一行的半截开始（避开行的边界），正好往下滚三行：新进视野的三行绑定、滑出去的三行回收，格子不增加。
            float start = g.ItemMain(2500) - g.PaddingMainStart + pitch * 0.5f;
            SetScroll(grid, start);
            await Frames(2);
            int created = grid.CreatedCount, binds = _panel.BindCalls, recycled = _panel.RecycledCalls;
            SetScroll(grid, start + pitch * 3);
            await Frames(2);
            int newBinds = _panel.BindCalls - binds, newRecycled = _panel.RecycledCalls - recycled;
            Check(grid.CreatedCount == created && newBinds == 3 * grid.Lanes && newRecycled == 3 * grid.Lanes && CellsRight(grid),
                $"正好滚三行：只绑定新进视野的 {newBinds} 个、回收滑出去的 {newRecycled} 个（每行 {grid.Lanes} 个），格子还是 {grid.CreatedCount} 个");

            // 连续滚两秒（每帧不是整行），每一帧看得到的都有格子、格子数不超过上限。
            int most = MostCells(grid), gaps = 0, maxCreated = 0;
            float offset = grid.Offset;
            for (int frame = 0; frame < 120; frame++)
            {
                offset += pitch * 0.37f;
                SetScroll(grid, offset);
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                for (int i = grid.FirstVisible; i <= grid.LastVisible; i++)
                    if (!grid.TryGetItem<TestBackpackSlot>(i, out var slot) || slot.Index != i) gaps++;
                maxCreated = Mathf.Max(maxCreated, grid.CreatedCount);
            }
            Check(gaps == 0 && maxCreated <= most && CellsRight(grid), $"连续滚 120 帧：看得到的格子没有缺的（缺 {gaps} 次），最多建了 {maxCreated} 个（上限 {most}）");
        }

        /// <summary>
        /// 视口的裁剪 UiRecycleListClip：四个环境都拿得到 RectMask2D 的裁剪目标（防 IL2CPP 裁掉字段）；静止时完整的裁剪很少做；
        /// 滚动、格子里新启用一个图片、同一帧里同一个图形停用再启用以后，每个图形"矩形裁剪开没开、被没被剔掉"都和每帧完整裁剪的结果一样；
        /// RefreshItem、外层的框变小、整个窗口挪动以后下一帧就做了完整的；格子里的东西自己从框外动进框里，最多 SafetyIntervalFrames 帧露出来。7 项。
        /// </summary>
        async UniTask ViewportClip()
        {
            Debug.Log($"{Tag} -- ViewportClip");
            var grid = _panel.Grid;
            var clip = grid.ScrollRect.viewport.GetComponent<UiRecycleListClip>();
            Check(clip != null && clip.IsOptimized && _panel.List.ScrollRect.viewport.GetComponent<UiRecycleListClip>() != null,
                $"the backpack's viewports use UiRecycleListClip and it can read RectMask2D's clip targets ({(clip == null ? "missing" : clip.IsOptimized ? "readable" : "NOT readable")})");
            if (clip == null) return;
            UiRecycleListClip.DevAlwaysFullPass = false;
            try
            {
                await Frames(3);
                int before = clip.DevFullPasses;
                await Frames(30);
                int still = clip.DevFullPasses - before;
                Check(still <= 30 / UiRecycleListClip.SafetyIntervalFrames + 1, $"30 still frames clip fully {still} time(s) (RectMask2D: every frame)");

                // 滚到格子跨在视口边上的位置
                var g = PlanOf(grid);
                float pitch = g.CellMain + g.SpacingMain;
                SetScroll(grid, g.ItemMain(1200) - g.PaddingMainStart + pitch * 0.4f);
                await Frames(3);
                string scrolled = await DiffFromFullPass(grid);
                Check(scrolled == null, $"after scrolling, every graphic's clipping and culling match a full clipping{(scrolled == null ? "" : ": " + scrolled)}");

                // 静止时在一个看得到的格子里新启用一个图片：下一帧它有裁剪框
                grid.TryGetItem<TestBackpackSlot>(grid.FirstVisible, out var slot);
                var extra = new GameObject("ClipTestImage", typeof(RectTransform), typeof(Image));
                extra.transform.SetParent(slot.transform, false);
                ((RectTransform)extra.transform).sizeDelta = new Vector2(20f, 20f);
                await Frames(2);
                var extraImage = extra.GetComponent<Image>();
                string added = await DiffFromFullPass(grid);
                Check(extraImage.canvasRenderer.hasRectClipping && added == null, $"a graphic turned on inside a still list is clipped the next frame{(added == null ? "" : ": " + added)}");

                // 同一帧里同一个图形停用再启用（RemoveClippable 当场关掉了它的矩形裁剪，个数没变）
                var icon = slot.GetComponentInChildren<Image>();
                icon.enabled = false;
                icon.enabled = true;
                await Frames(2);
                Check(icon.canvasRenderer.hasRectClipping, "a graphic turned off and on in the same frame is clipped again the next frame");
                Destroy(extra);

                // RefreshItem、外层的框、整个窗口挪动：下一帧就做完整的
                await Frames(2);
                before = clip.DevFullPasses;
                grid.RefreshItem(grid.FirstVisible);
                await Frames(1);
                bool refreshed = clip.DevFullPasses > before;
                var panelRect = (RectTransform)_panel.transform;
                var outer = _panel.gameObject.AddComponent<RectMask2D>();
                outer.padding = new Vector4(0f, 0f, 0f, panelRect.rect.height * 0.6f);
                await Frames(2);
                before = clip.DevFullPasses;
                outer.padding = new Vector4(0f, 0f, 0f, panelRect.rect.height * 0.7f);
                await Frames(1);
                bool outerChanged = clip.DevFullPasses > before;
                string outerDiff = await DiffFromFullPass(grid);
                Destroy(outer);
                await Frames(2);
                before = clip.DevFullPasses;
                var position = panelRect.anchoredPosition;
                panelRect.anchoredPosition = position + new Vector2(0f, 40f);
                await Frames(1);
                bool moved = clip.DevFullPasses > before;
                panelRect.anchoredPosition = position;
                await Frames(2);
                Check(refreshed && outerChanged && outerDiff == null && moved,
                    $"RefreshItem ({refreshed}), an outer mask getting smaller ({outerChanged}{(outerDiff == null ? "" : ", " + outerDiff)}) and the window moving ({moved}) clip fully the next frame");

                // 格子里的东西自己从框外动进框里（列表不知道）：安全网最多 SafetyIntervalFrames 帧露出来
                var mover = slot.GetComponentInChildren<Image>().rectTransform;
                var home = mover.anchoredPosition;
                mover.anchoredPosition = home + new Vector2(0f, 5000f);
                await Frames(UiRecycleListClip.SafetyIntervalFrames + 2);
                bool hidden = mover.GetComponent<Image>().canvasRenderer.cull;
                mover.anchoredPosition = home;
                int frames = 0;
                while (mover.GetComponent<Image>().canvasRenderer.cull && frames < 3 * UiRecycleListClip.SafetyIntervalFrames)
                {
                    await Frames(1);
                    frames++;
                }
                Check(hidden && !mover.GetComponent<Image>().canvasRenderer.cull && frames <= UiRecycleListClip.SafetyIntervalFrames + 1,
                    $"something inside a cell moving back into the box by itself shows up within {UiRecycleListClip.SafetyIntervalFrames} frames ({frames} frames; culled while outside {hidden})");
            }
            finally
            {
                UiRecycleListClip.DevAlwaysFullPass = false;
            }
        }

        /// <summary>现在每个图形"矩形裁剪开没开、被没被剔掉"，和打开"每帧都做完整的"再过一帧的结果比；一样返回 null，不一样列出前几个。</summary>
        async UniTask<string> DiffFromFullPass(UiRecycleList list)
        {
            var graphics = list.ScrollRect.content.GetComponentsInChildren<MaskableGraphic>(false);
            var clipped = new bool[graphics.Length];
            var culled = new bool[graphics.Length];
            for (int i = 0; i < graphics.Length; i++)
            {
                clipped[i] = graphics[i].canvasRenderer.hasRectClipping;
                culled[i] = graphics[i].canvasRenderer.cull;
            }
            UiRecycleListClip.DevAlwaysFullPass = true;
            await Frames(1);
            UiRecycleListClip.DevAlwaysFullPass = false;
            var diffs = new System.Collections.Generic.List<string>();
            for (int i = 0; i < graphics.Length; i++)
                if (graphics[i] != null && (graphics[i].canvasRenderer.hasRectClipping != clipped[i] || graphics[i].canvasRenderer.cull != culled[i]))
                    diffs.Add($"{graphics[i].transform.parent.name}/{graphics[i].name} clip {clipped[i]}->{graphics[i].canvasRenderer.hasRectClipping} cull {culled[i]}->{graphics[i].canvasRenderer.cull}");
            return diffs.Count == 0 ? null : $"{diffs.Count} of {graphics.Length} differ: {string.Join("; ", diffs.GetRange(0, Math.Min(4, diffs.Count)))}";
        }

        void Alignment()
        {
            Debug.Log($"{Tag} -- Alignment");
            var grid = _panel.Grid;
            var g = PlanOf(grid);
            grid.ScrollTo(2502, Align.Start);
            float start = StartOf(grid, 2502);
            grid.ScrollTo(2502, Align.Center);
            float center = StartOf(grid, 2502) + g.CellMain / 2f;
            grid.ScrollTo(2502, Align.End);
            float end = StartOf(grid, 2502) + g.CellMain;
            Check(Near(start, g.PaddingMainStart) && Near(center, g.ViewportMain / 2f) && Near(end, g.ViewportMain - g.PaddingMainEnd),
                $"ScrollTo 第 2502 项：开头对齐时离视口顶 {start:F1}（留白 {g.PaddingMainStart}），居中时中线在 {center:F1}（视口一半 {g.ViewportMain / 2f:F1}），末尾对齐时底边在 {end:F1}");
            Check(CellsRight(grid), "跳过去以后看得到的格子都对");
            grid.ScrollTo(-10);
            bool top = grid.Offset == 0f && grid.FirstVisible == 0;
            grid.ScrollTo(999999, Align.End);
            Check(top && Near(grid.Offset, grid.MaxOffset) && grid.LastVisible == grid.Count - 1 && CellsRight(grid),
                "ScrollTo 超出范围：负数到最前面，太大到最后面（最后一项看得到）");
        }

        async UniTask SmoothScroll()
        {
            Debug.Log($"{Tag} -- SmoothScroll");
            var grid = _panel.Grid;
            grid.ScrollTo(0);
            grid.ScrollTo(3000, Align.Center, 0.3f);
            bool started = grid.IsScrollingTo && grid.Offset < 1f;
            float t0 = Time.realtimeSinceStartup;
            while (grid.IsScrollingTo && Time.realtimeSinceStartup - t0 < 3f) await UniTask.NextFrame(_ct);
            float took = Time.realtimeSinceStartup - t0;
            float target = PlanOf(grid).OffsetFor(3000, Align.Center);
            Check(started && !grid.IsScrollingTo && Near(grid.Offset, target) && took < 2f && CellsRight(grid),
                $"平滑滚动 0.3 秒：开始时还在原地，{took:F2} 秒后停在第 3000 项居中的位置（{grid.Offset:F0} / {target:F0}）");

            grid.ScrollTo(0, Align.Start, 0.5f);
            await Frames(3);
            var data = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
            ExecuteEvents.Execute(grid.gameObject, data, ExecuteEvents.beginDragHandler);
            ExecuteEvents.Execute(grid.gameObject, data, ExecuteEvents.endDragHandler);
            float stopped = grid.Offset;
            await Frames(3);
            Check(!grid.IsScrollingTo && stopped > 1f && Near(grid.Offset, stopped), $"平滑滚动中玩家一拖动就停（停在 {stopped:F0}，没有继续滚回开头）");
        }

        async UniTask Counts()
        {
            Debug.Log($"{Tag} -- Counts");
            var grid = _panel.Grid;
            grid.ScrollTo(2500, Align.Center);
            float before = grid.Offset;
            await Click(grid, 2500);
            _panel.RemoveSelected(); // 删掉第 2500 项：四个列表都 SetCount(4999)
            Check(grid.Count == ItemCount - 1 && Near(grid.Offset, before) && CellsRight(grid),
                "删掉中间的一项（SetCount 变少）：位置不动，看得到的格子按新的数据重新绑定");

            int created = grid.CreatedCount;
            grid.SetCount(100);
            Check(Near(grid.Offset, grid.MaxOffset) && grid.LastVisible == 99 && ActiveCells(grid) == grid.ShownCount && grid.ShownCount <= 100 &&
                  grid.CreatedCount == created && CellsRight(grid),
                $"个数变成 100（原来在第 2500 项）：收到末尾、最后看得到的是第 99 项，多出来的格子隐藏留着备用（显示 {grid.ShownCount} 个、建过 {grid.CreatedCount} 个）");
            grid.SetCount(0);
            Check(grid.ShownCount == 0 && ActiveCells(grid) == 0 && grid.Offset == 0f && grid.FirstVisible == -1 && grid.MaxOffset == 0f,
                "个数变成 0：什么也不显示，回到开头");
            grid.SetCount(_panel.Items.Count);
            Check(grid.ShownCount > 0 && grid.CreatedCount == created && grid.FirstVisible == 0 && CellsRight(grid),
                "又变回 4999 项：从开头显示，用的是留着备用的格子（没有新建）");
        }

        async UniTask RefreshAndClick()
        {
            Debug.Log($"{Tag} -- RefreshAndClick");
            var grid = _panel.Grid;
            grid.ScrollTo(1200, Align.Start);
            _panel.Shuffle(); // 数据换了顺序、个数不变：Refresh
            bool shuffled = CellsRight(grid);
            grid.TryGetItem<TestBackpackSlot>(1201, out var slot);
            int slotBinds = slot.BindCount, total = _panel.BindCalls;
            grid.RefreshItem(1201);
            grid.RefreshItem(4900); // 没在显示：什么也不做
            Check(shuffled && slot.BindCount == slotBinds + 1 && _panel.BindCalls == total + 1,
                "打乱顺序后 Refresh：看得到的格子都换成新顺序的数据；RefreshItem 只重新绑定那一项，没显示的不管");

            grid.ScrollTo(777, Align.Center);
            Check(RaycastHitsCell(grid, 777), "点得到：屏幕上第 777 项格子的中心，射线最先打到的是这个格子（Content 的嵌套画布带 GraphicRaycaster）");
            await Click(grid, 777);
            int id = _panel.Items[777].Id;
            bool selectedRight = _panel.SelectedId == id && OnlySelected(grid, id);
            grid.ScrollTo(3000, Align.Start); // 777 的格子被复用到别处：不能带着高亮
            bool reusedClean = OnlySelected(grid, id);
            await Click(grid, 3001);
            int id2 = _panel.Items[3001].Id;
            Check(selectedRight && reusedClean && _panel.SelectedId == id2 && OnlySelected(grid, id2),
                "点格子：拿到的是格子现在显示的那一项（created 里挂一次点击，复用后点的是新的序号），只有它高亮，格子复用后不带旧的高亮");
        }

        async UniTask ViewportResize()
        {
            Debug.Log($"{Tag} -- ViewportResize");
            var grid = _panel.Grid;
            var rt = (RectTransform)grid.transform;
            var original = rt.offsetMax;
            int lanes = grid.Lanes;
            try
            {
                // 有 ScrollTo 的要求：视口变窄后按要求重新对齐。
                grid.ScrollTo(2002, Align.Center);
                rt.offsetMax = new Vector2(original.x - rt.rect.width * 0.45f, original.y);
                await Frames(2);
                var g = PlanOf(grid);
                float center = StartOf(grid, 2002) + g.CellMain / 2f;
                Check(grid.Lanes < lanes && Near(center, g.ViewportMain / 2f) && CellsRight(grid),
                    $"视口变窄：每行从 {lanes} 个变成 {grid.Lanes} 个，刚 ScrollTo 过的第 2002 项还在正中");

                // 玩家自己滚过（位置不是列表设的）：视口变宽后保持原来最前面的那一项在最前面那一行。
                SetScroll(grid, grid.Offset + 37f);
                await Frames(2);
                int front = grid.FirstVisible;
                rt.offsetMax = original;
                await Frames(2);
                Check(grid.Lanes == lanes && grid.FirstVisible <= front && front < grid.FirstVisible + grid.Lanes && CellsRight(grid),
                    $"视口变回原来的宽度：每行 {grid.Lanes} 个，原来最前面的第 {front} 项还在最前面那一行（现在从第 {grid.FirstVisible} 项开始）");
            }
            finally
            {
                rt.offsetMax = original;
            }
        }

        async UniTask ListAndHorizontal()
        {
            Debug.Log($"{Tag} -- ListAndHorizontal");
            _panel.ShowPage(TestBackpackPanel.ListPage);
            await Frames(2);
            var list = _panel.List;
            list.ScrollTo(1500, Align.Start);
            var viewport = list.ScrollRect.viewport.rect;
            list.TryGetItem<TestBackpackSlot>(1500, out var row);
            Check(row != null && Near(((RectTransform)row.transform).rect.width, viewport.width - 16f) && list.FirstVisible == 1500 && CellsRight(list),
                $"竖向列表：格子宽度铺满视口（{(row != null ? ((RectTransform)row.transform).rect.width : -1):F0} = {viewport.width:F0} - 两边留白），跳到第 1500 项");

            _panel.ShowPage(TestBackpackPanel.RowPage);
            await Frames(2);
            var rows = _panel.RowList;
            rows.ScrollTo(1500, Align.Start);
            rows.TryGetItem<TestBackpackSlot>(1500, out var cell);
            float rowsHeight = rows.ScrollRect.viewport.rect.height;
            Check(cell != null && rows.Lanes == 1 && Near(((RectTransform)cell.transform).rect.height, rowsHeight - 16f) && rows.FirstVisible == 1500 &&
                  Near(StartOf(rows, 1500), 8f) && rows.ScrollRect.content.anchoredPosition.x < -1f && CellsRight(rows),
                "横向列表：格子高度铺满视口，跳到第 1500 项时它在最左边（留出留白），往右滚是内容往左移");

            var rowGrid = _panel.RowGrid;
            rowGrid.ScrollTo(1500, Align.Center);
            var hg = PlanOf(rowGrid);
            float height = rowGrid.ScrollRect.viewport.rect.height - 16f;
            bool lanesFit = rowGrid.Lanes * 130 + (rowGrid.Lanes - 1) * 10 <= height + 0.5f && (rowGrid.Lanes + 1) * 130 + rowGrid.Lanes * 10 > height;
            float middle = StartOf(rowGrid, 1500) + hg.CellMain / 2f;
            int created = rowGrid.CreatedCount;
            SetScroll(rowGrid, rowGrid.Offset + (hg.CellMain + hg.SpacingMain) * 2);
            await Frames(2);
            Check(lanesFit && Near(middle, hg.ViewportMain / 2f) && rowGrid.CreatedCount == created && CellsRight(rowGrid),
                $"横向网格：每列 {rowGrid.Lanes} 个（按视口高度放得下的最多个数），第 1500 项那一列居中，往右滚两列格子不增加");
            _panel.ShowPage(TestBackpackPanel.GridPage);
        }

        async UniTask JumpWhenOpened()
        {
            Debug.Log($"{Tag} -- JumpWhenOpened");
            _panel.Close();
            await Frames(1);
            _panel = await UiManager.Instance.OpenAsync<TestBackpackPanel>(AssetKeys.Test_TestBackpack, ItemCount, _ct);
            var grid = _panel.Grid;
            grid.ScrollTo(4000, Align.Center); // 打开的同一帧就跳
            await Frames(3);
            var g = PlanOf(grid);
            Check(grid.TryGetItem<TestBackpackSlot>(4000, out _) && Near(StartOf(grid, 4000) + g.CellMain / 2f, g.ViewportMain / 2f) && CellsRight(grid),
                "刚打开的界面当帧就 ScrollTo 第 4000 项：几帧后它在正中（画布尺寸定下来以后按要求重新对齐）");
        }

        async UniTask ChangeInsideCallback()
        {
            Debug.Log($"{Tag} -- ChangeInsideCallback");
            var grid = _panel.Grid;
            int target = grid.Lanes * 2; // 两行：当前视口里一定全部看得见
            bool changed = false;
            int binds = 0, outOfRange = 0;
            grid.SetCount(0); // 先清空：Setup 时不绑定，第一次绑定发生在下面的 SetCount 里
            grid.Setup<TestBackpackSlot>((slot, i) =>
            {
                binds++;
                if (i >= grid.Count) outOfRange++;
                _panel.Bind(slot, i);
                if (changed) return;
                changed = true;
                grid.SetCount(target); // 在 bind 回调里把个数改小：推迟到这一帧晚些时候
            });
            grid.ScrollTo(0);
            grid.SetCount(_panel.Items.Count);
            await Frames(2);
            Check(changed && grid.Count == target && outOfRange == 0 && grid.LastVisible == target - 1 && ActiveCells(grid) == grid.ShownCount && CellsRight(grid),
                $"在 bind 回调里改个数（SetCount {target}，两行）：推迟到这一帧晚些时候重新绑定、重新摆，回调没收到超出新个数的序号，之后看得到的格子都对（绑定了 {binds} 次）");
        }

        void Broken()
        {
            Debug.Log($"{Tag} -- Broken (expect 2 [UI] UiRecycleList errors)");
            var go = new GameObject("BrokenRecycleList", typeof(RectTransform));
            go.transform.SetParent(_panel.transform, false);
            var broken = go.AddComponent<UiRecycleList>(); // RequireComponent 自动加 ScrollRect，但没设 Viewport、Content
            broken.SetCount(10);
            broken.ScrollTo(5);
            broken.Refresh();
            bool setup = broken.Setup<TestBackpackSlot>((s, i) => { });
            Check(broken.IsBroken && !setup && broken.ShownCount == 0 && broken.FirstVisible == -1,
                "配置不对的列表（ScrollRect 没设 Viewport）：打一条 [UI] 错误、什么也不显示，调接口不出错");
            Destroy(go);

            var grid = _panel.Grid;
            bool wrongType = grid.Setup<Toggle>((t, i) => { });
            Check(!wrongType && grid.ShownCount == 0 && !grid.IsBroken, "Setup 的组件模板上没有（Toggle）：返回 false、打一条 [UI] 错误、列表不显示（换成对的类型再 Setup 就好）");
        }

        // ---- 首尾相接、自动滚动、翻页吸附 ----

        async UniTask Reopen()
        {
            Debug.Log($"{Tag} -- Reopen (fresh backpack for loop / auto scroll / snap)");
            _panel.Close();
            await Frames(1);
            _panel = await UiManager.Instance.OpenAsync<TestBackpackPanel>(AssetKeys.Test_TestBackpack, ItemCount, _ct);
            await Frames(2);
        }

        async UniTask LoopScroll()
        {
            Debug.Log($"{Tag} -- LoopScroll (expect 1 [UI] UiRecycleList warning)");
            var grid = _panel.Grid;
            var g = PlanOf(grid);
            float pitch = g.CellMain + g.SpacingMain;
            var originalMovement = grid.ScrollRect.movementType;

            _panel.SetLoop(true); // 演示背包按用法写：打开以后自己把网格的滚动条从 ScrollRect 上去掉、隐藏
            await Frames(2);
            Check(grid.IsLooping && _panel.List.IsLooping && _panel.RowList.IsLooping && _panel.RowGrid.IsLooping && grid.FirstVisible == 0 &&
                  grid.ScrollRect.verticalScrollbar == null && !_panel.GridScrollbar.gameObject.activeSelf &&
                  grid.ScrollRect.movementType == ScrollRect.MovementType.Unrestricted && LoopCellsRight(grid),
                "打开首尾相接：四个列表都在循环，位置没跳（最前面还是第 0 项），ScrollRect 不限制范围；演示背包自己把网格的滚动条摘下、隐藏（没有警告）");

            grid.ScrollTo(ItemCount - 1, Align.Start);
            int lastRow = (ItemCount - 1) / grid.Lanes * grid.Lanes;
            bool seam = grid.FirstVisible == lastRow && grid.LastVisible < grid.FirstVisible && grid.TryGetItem<TestBackpackSlot>(0, out _) &&
                        Near(StartOf(grid, 0), StartOf(grid, lastRow) + pitch);
            Check(seam && LoopCellsRight(grid), $"接缝：跳到最后一项（开头对齐），最后一行（第 {grid.FirstVisible} 项起）下面接着第 0 行，看得到的到第 {grid.LastVisible} 项");

            grid.ScrollTo(2, Align.Start, 0.3f);
            int farJumps = 0;
            float t0 = Time.realtimeSinceStartup;
            while (grid.IsScrollingTo && Time.realtimeSinceStartup - t0 < 3f)
            {
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                int first = grid.FirstVisible;
                if (first != lastRow && first != 0 && first != lastRow - grid.Lanes) farJumps++;
            }
            Check(farJumps == 0 && grid.FirstVisible == 0 && LoopCellsRight(grid), "ScrollTo 第 2 项走近路：从最后一行往下滚一行就到，没有滚回一千行之前");

            int gaps = 0, most = MostCells(grid);
            float maxLocal = 0f;
            grid.ScrollTo(ItemCount - 40, Align.Start);
            for (int frame = 0; frame < 90; frame++)
            {
                ScrollBy(grid, pitch * 0.37f);
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                if (!LoopCellsRight(grid)) gaps++;
                maxLocal = Mathf.Max(maxLocal, Mathf.Abs(grid.ScrollRect.content.anchoredPosition.y));
            }
            Check(gaps == 0 && grid.CreatedCount <= most && maxLocal < g.ViewportMain * 4f + pitch * 10f,
                $"连续滚 90 帧跨过接缝：每帧看得到的格子都对（不对 {gaps} 次），格子 {grid.CreatedCount} 个（上限 {most}），Content 的位置一直在几屏以内（最远 {maxLocal:F0}）");

            var center = PressData(grid); // 先按一下：Content 挪回正中（离正中不到半行）
            ExecuteEvents.Execute(grid.gameObject, center, ExecuteEvents.initializePotentialDrag);
            center.pointerDrag = null;
            ScrollBy(grid, Mathf.Min(pitch * 3.4f, g.ViewportMain * 0.8f)); // 再离开正中三四行，但不到一屏（竖屏仍是 3.4 行，平时不挪）
            await Frames(2);
            float beforeLocal = grid.ScrollRect.content.anchoredPosition.y;
            int beforeFirst = grid.FirstVisible, binds = _panel.BindCalls;
            float beforeStart = StartOf(grid, beforeFirst);
            var press = PressData(grid);
            ExecuteEvents.Execute(grid.gameObject, press, ExecuteEvents.initializePotentialDrag);
            press.pointerDrag = null; // 松手
            float moved = beforeLocal - grid.ScrollRect.content.anchoredPosition.y;
            Check(Mathf.Abs(moved) > pitch * 0.5f && Near(moved / pitch, Mathf.Round(moved / pitch)) && grid.FirstVisible == beforeFirst &&
                  Near(StartOf(grid, beforeFirst), beforeStart) && _panel.BindCalls == binds,
                $"按下时把 Content 按整行挪回正中（挪了 {moved / pitch:F1} 行）：画面不变，格子没有重新绑定");

            var drag = PressData(grid);
            ExecuteEvents.Execute(grid.gameObject, drag, ExecuteEvents.initializePotentialDrag);
            ExecuteEvents.Execute(grid.gameObject, drag, ExecuteEvents.beginDragHandler);
            ScrollBy(grid, g.ViewportMain * 2.5f);
            float dragged = grid.ScrollRect.content.anchoredPosition.y;
            await Frames(2);
            bool heldDuringDrag = Near(dragged, grid.ScrollRect.content.anchoredPosition.y);
            int draggedFirst = grid.FirstVisible;
            drag.pointerDrag = null;
            ExecuteEvents.Execute(grid.gameObject, drag, ExecuteEvents.endDragHandler);
            grid.ScrollRect.StopMovement();
            await Frames(2);
            float after = grid.ScrollRect.content.anchoredPosition.y;
            Check(heldDuringDrag && Mathf.Abs(after - dragged) > g.ViewportMain && grid.FirstVisible == draggedFirst && LoopCellsRight(grid),
                $"拖动中不挪（拖出两屏半，位置 {dragged:F0} 没被改），松手以后才按整行挪回中间（{after:F0}），画面不变");

            int last = grid.Lanes * 333; // 当前每行个数下的一个行首：count 不是每行个数的整数倍，最后一行只有这一项
            int count = last + 1;
            grid.SetCount(count);
            grid.ScrollTo(last, Align.Start);
            int rowCells = 0;
            for (int i = last; i < last + 5; i++)
                if (grid.TryGetItem<TestBackpackSlot>(i, out _)) rowCells++;
            Check(grid.IsLooping && grid.Count == count && grid.FirstVisible == last && rowCells == 1 && grid.TryGetItem<TestBackpackSlot>(0, out _) &&
                  Near(StartOf(grid, 0), StartOf(grid, last) + pitch) && LoopCellsRight(grid),
                $"{count} 项（{last} 是当前每行 {grid.Lanes} 个的行首，最后一行只有第 {last} 项）：下一圈从新的一行开始（第 0 项在下一行的第一个）");

            grid.SetCount(20);
            bool small = !grid.IsLooping && grid.ScrollRect.movementType == originalMovement && grid.FirstVisible == 0 && CellsRight(grid);
            grid.SetCount(ItemCount);
            Check(small && grid.IsLooping && grid.ScrollRect.movementType == ScrollRect.MovementType.Unrestricted,
                "项太少（20 项，一圈不够一屏）：照普通列表显示、ScrollRect 恢复回弹；变回 5000 项又开始循环");

            grid.ScrollTo(1234, Align.Start);
            int front = grid.FirstVisible;
            _panel.SetLoop(false);
            Check(!grid.IsLooping && grid.FirstVisible == front && grid.ScrollRect.movementType == originalMovement &&
                  grid.ScrollRect.verticalScrollbar == _panel.GridScrollbar && _panel.GridScrollbar.gameObject.activeSelf && CellsRight(grid),
                $"关掉首尾相接：最前面那一项（第 {front} 项）不动，ScrollRect 恢复原来的回弹；演示背包把滚动条挂回去、显示出来");

            grid.Loop = true; // 代码直接打开、没去掉滚动条：控件不碰它，下一帧打一条 [UI] 警告
            await Frames(3);
            Check(grid.IsLooping && grid.ScrollRect.verticalScrollbar == _panel.GridScrollbar && _panel.GridScrollbar.gameObject.activeSelf && grid.LoopsWithScrollbar,
                "代码打开首尾相接、没去掉滚动条：控件不替业务去掉（滚动条还挂着、还显示），打一条 [UI] 警告提醒");
            _panel.SetLoop(false);

            _panel.SetLoop(true);
            _panel.ShowPage(TestBackpackPanel.RowPage);
            await Frames(2);
            var rows = _panel.RowList;
            var rg = PlanOf(rows);
            rows.ScrollTo(ItemCount - 1, Align.Start);
            Check(rows.IsLooping && rows.FirstVisible == ItemCount - 1 && rows.TryGetItem<TestBackpackSlot>(0, out _) &&
                  Near(StartOf(rows, 0), StartOf(rows, ItemCount - 1) + rg.CellMain + rg.SpacingMain) && LoopCellsRight(rows),
                "横向循环：跳到最后一项（开头对齐），右边接着第 0 项");
            _panel.ShowPage(TestBackpackPanel.GridPage);
            await Frames(1);
        }

        async UniTask AutoScrollTests()
        {
            Debug.Log($"{Tag} -- AutoScroll");
            var grid = _panel.Grid;
            var g = PlanOf(grid);
            float pitch = g.CellMain + g.SpacingMain;
            float delay = grid.AutoScrollResumeDelay, ramp = grid.AutoScrollRampTime, speed = grid.AutoScrollSpeed;
            try
            {
                grid.AutoScrollResumeDelay = 0.3f;
                grid.AutoScrollRampTime = 0.1f;
                grid.AutoScrollSpeed = 3f; // 每秒 3 行，测试里看得清
                grid.ScrollTo(ItemCount - 10, Align.Start);
                _panel.SetAutoScroll(true);
                float enabled = grid.Offset;
                await Seconds(0.15f);
                bool waited = Near(enabled, grid.Offset) && !grid.IsAutoScrollMoving;
                await Seconds(0.3f);
                // 测量窗口两头都取在 PostLateUpdate（这一帧的自动滚动已经在 LateUpdate 里走完）：
                // 卡顿帧的 unscaledDeltaTime 要么在起点前（不算进来），要么在终点帧里（算进来），
                // 不会出现“墙钟过了 1.2 秒、滚动的步数却少了/多了最后一大帧”的偶发（时 Windows 上碰到过）。
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                double start = grid.Offset;
                float t0 = Time.realtimeSinceStartup;
                await Seconds(1.2f);
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                double travelled = Wrapped(grid.Offset - start, grid.MaxOffset);
                float expected = 3f * pitch * (Time.realtimeSinceStartup - t0);
                bool moving = grid.IsAutoScrollMoving, loopCells = LoopCellsRight(grid);
                bool ok = waited && moving && travelled > expected * 0.7f && travelled < expected * 1.3f && loopCells;
                // 偶发失败的诊断（时 Windows 开发包上碰到一次）：没过时写明是哪一条
                Check(ok, $"自动滚动：先等一会儿，再匀速往后滚（{travelled / pitch:F1} 行，按每秒 3 行应该约 {expected / pitch:F1} 行），跨过接缝序号接着走" +
                          (ok ? "" : $"（先等着没动 {waited}，还在滚 {moving}，接缝后的序号对 {loopCells}）"));

                grid.SetCount(20);
                await Seconds(0.6f);
                float still = grid.Offset;
                await Seconds(0.3f);
                bool notLooping = !grid.IsLooping && Near(still, grid.Offset) && !grid.IsAutoScrollMoving;
                grid.SetCount(ItemCount);
                Check(notLooping, "项太少不循环时自动滚动不动（开着也不动）");

                await Seconds(0.6f);
                var press = PressData(grid);
                ExecuteEvents.Execute(grid.gameObject, press, ExecuteEvents.initializePotentialDrag);
                await Frames(1);
                float pressed = grid.Offset;
                await Seconds(0.4f);
                bool stoppedWhilePressed = Near(pressed, grid.Offset) && grid.IsPressed;
                press.pointerDrag = null; // 松手
                await Seconds(0.15f);
                bool waitingAfter = Near(pressed, grid.Offset);
                await Seconds(0.6f);
                Check(stoppedWhilePressed && waitingAfter && grid.IsAutoScrollMoving && !Near(pressed, grid.Offset),
                    "手指按在列表上（按在格子上也算）就停；松手以后先等，等够了再接着滚");

                var drag = PressData(grid);
                ExecuteEvents.Execute(grid.gameObject, drag, ExecuteEvents.initializePotentialDrag);
                ExecuteEvents.Execute(grid.gameObject, drag, ExecuteEvents.beginDragHandler);
                await Frames(1);
                float dragging = grid.Offset;
                await Seconds(0.4f);
                bool stoppedWhileDragging = Near(dragging, grid.Offset) && !grid.IsAutoScrollMoving;
                drag.pointerDrag = null;
                ExecuteEvents.Execute(grid.gameObject, drag, ExecuteEvents.endDragHandler);
                grid.ScrollRect.StopMovement();
                await Seconds(0.8f);
                Check(stoppedWhileDragging && grid.IsAutoScrollMoving, "拖动时不自动滚动，松手停稳、等够时间后接着滚");

                _panel.ShowPage(TestBackpackPanel.ListPage); // 网格那一页隐藏
                float hidden = grid.Offset;
                await Seconds(0.5f);
                bool frozen = Near(hidden, grid.Offset);
                _panel.ShowPage(TestBackpackPanel.GridPage);
                await Frames(2);
                bool waitsAgain = Near(hidden, grid.Offset);
                await Seconds(0.6f);
                Check(frozen && waitsAgain && grid.IsAutoScrollMoving, "列表隐藏时不动；显示出来以后先等，再接着滚");

                _panel.SetSnap(UiRecycleList.SnapMode.Nearest);
                await DragAndRelease(grid, pitch * 0.4f, 0f);
                bool snapped = false;
                for (int i = 0; i < 20; i++)
                {
                    await Frames(1);
                    snapped |= grid.IsScrollingTo;
                }
                Check(!snapped && grid.IsAutoScrollActive, "自动滚动在跑时不吸附（开着吸附、拖完松手也不对齐，等一会儿接着滚）");
            }
            finally
            {
                _panel.SetSnap(UiRecycleList.SnapMode.Off);
                _panel.SetAutoScroll(false);
                grid.AutoScrollResumeDelay = delay;
                grid.AutoScrollRampTime = ramp;
                grid.AutoScrollSpeed = speed;
            }
        }

        async UniTask SnapTests()
        {
            Debug.Log($"{Tag} -- Snap");
            var grid = _panel.Grid;
            _panel.SetLoop(false);
            var g = PlanOf(grid);
            float pitch = g.CellMain + g.SpacingMain;
            // 吸附默认开头对齐（用户在 Windows 包上看过居中以后改的：居中会让最上面一行被切掉一截）。
            bool defaultStart = grid.SnapAlign == Align.Start && _panel.List.SnapAlign == Align.Start && _panel.RowList.SnapAlign == Align.Start &&
                                _panel.RowGrid.SnapAlign == Align.Start;
            try
            {
                _panel.SetSnap(UiRecycleList.SnapMode.Nearest);
                grid.SnapAlign = Align.Center;
                grid.ScrollTo(2500, Align.Center);
                await DragAndRelease(grid, pitch * 0.3f, 0f);
                await WaitSettled(grid);
                bool back = Near(StartOf(grid, 2500) + g.CellMain / 2f, g.ViewportMain / 2f);
                await DragAndRelease(grid, pitch * 0.7f, 0f);
                await WaitSettled(grid);
                Check(defaultStart && back && Near(StartOf(grid, 2500 + grid.Lanes) + g.CellMain / 2f, g.ViewportMain / 2f) && CellsRight(grid),
                    "吸附默认开头对齐；改成居中时：拖 0.3 行松手回到原来那一行居中，拖 0.7 行对齐到下一行居中");

                grid.SnapAlign = Align.Start;
                await DragAndRelease(grid, pitch * 0.6f, 0f);
                await WaitSettled(grid);
                int startRow = grid.FirstVisible;
                Check(Near(StartOf(grid, startRow), g.PaddingMainStart) && startRow % grid.Lanes == 0 && CellsRight(grid),
                    $"吸附（开头对齐）：停下时第 {startRow} 项那一行贴着视口开头（留出留白）");

                _panel.SetSnap(UiRecycleList.SnapMode.OnePage);
                int baseIndex = 100 / grid.Lanes * grid.Lanes; // 第 100 项附近的一行行首（吸附按整行对齐）
                grid.ScrollTo(baseIndex, Align.Start);
                await DragAndRelease(grid, pitch * 0.1f, 0f);
                await WaitSettled(grid);
                bool stay = grid.FirstVisible == baseIndex && Near(StartOf(grid, baseIndex), g.PaddingMainStart);
                await DragAndRelease(grid, pitch * 0.3f, 0f);
                await WaitSettled(grid);
                bool next = grid.FirstVisible == baseIndex + grid.Lanes;
                await DragAndRelease(grid, -pitch * 0.3f, 0f);
                await WaitSettled(grid);
                bool previous = grid.FirstVisible == baseIndex;
                Check(stay && next && previous && CellsRight(grid), "一次只翻一项：拨不到 1/5 行弹回，拨 0.3 行翻到下一行，往回拨 0.3 行翻回上一行");

                await DragAndRelease(grid, pitch * 0.1f, 8000f);
                await WaitSettled(grid);
                Check(grid.FirstVisible == baseIndex + grid.Lanes && Near(StartOf(grid, baseIndex + grid.Lanes), g.PaddingMainStart),
                    "一次只翻一项：甩得很快（每秒 8000）也只走一行");

                _panel.SetSnap(UiRecycleList.SnapMode.Nearest);
                grid.ScrollTo(300, Align.Start);
                ExecuteEvents.Execute(grid.gameObject, new PointerEventData(EventSystem.current) { scrollDelta = new Vector2(0f, -0.43f) }, ExecuteEvents.scrollHandler);
                await Frames(2);
                bool between = !Near(StartOf(grid, grid.FirstVisible), g.PaddingMainStart);
                await Seconds(0.3f); // 滚轮停下 0.15 秒后才开始吸附
                await WaitSettled(grid);
                Check(between && Near(StartOf(grid, grid.FirstVisible), g.PaddingMainStart) && grid.FirstVisible % grid.Lanes == 0,
                    "滚轮滚到两行之间，停下一会儿后吸附到最近的一行");

                _panel.SetLoop(true);
                _panel.SetSnap(UiRecycleList.SnapMode.OnePage);
                int lastRow = (ItemCount - 1) / grid.Lanes * grid.Lanes;
                grid.ScrollTo(lastRow, Align.Start);
                await DragAndRelease(grid, pitch * 0.3f, 0f);
                await WaitSettled(grid);
                Check(grid.FirstVisible == 0 && Near(StartOf(grid, 0), 0f) && LoopCellsRight(grid),
                    "循环时跨过接缝翻页：从最后一行往后拨，翻到第 0 行（循环时没有头尾，不留留白）");

                _panel.ShowPage(TestBackpackPanel.RowPage);
                await Frames(2);
                var rows = _panel.RowList;
                var rg = PlanOf(rows);
                rows.SnapAlign = Align.Start;
                rows.ScrollTo(10, Align.Start);
                await DragAndRelease(rows, (rg.CellMain + rg.SpacingMain) * 0.3f, 0f);
                await WaitSettled(rows);
                Check(rows.FirstVisible == 11 && Near(StartOf(rows, 11), 0f), "横向一次只翻一项：往左拨 0.3 张翻到下一张（第 11 项贴着左边）");
            }
            finally
            {
                _panel.ShowPage(TestBackpackPanel.GridPage);
                _panel.SetSnap(UiRecycleList.SnapMode.Off);
                _panel.SetLoop(false);
            }
        }

        /// <summary>模拟一次拖动：按下、开始拖、移动 delta（沿 Offset 方向）、松手；松手时惯性速度设成 velocity（沿 Offset 方向，每秒界面单位）。</summary>
        async UniTask DragAndRelease(UiRecycleList list, float delta, float velocity)
        {
            var data = PressData(list);
            ExecuteEvents.Execute(list.gameObject, data, ExecuteEvents.initializePotentialDrag);
            ExecuteEvents.Execute(list.gameObject, data, ExecuteEvents.beginDragHandler);
            ScrollBy(list, delta);
            await Frames(1);
            list.ScrollRect.velocity = list.Direction == Direction.Vertical ? new Vector2(0f, velocity) : new Vector2(-velocity, 0f);
            data.pointerDrag = null; // 松手
            ExecuteEvents.Execute(list.gameObject, data, ExecuteEvents.endDragHandler);
            if (velocity == 0f) list.ScrollRect.StopMovement();
        }

        /// <summary>等吸附滑完（最多 3 秒）。</summary>
        async UniTask WaitSettled(UiRecycleList list)
        {
            await Frames(2);
            float t0 = Time.realtimeSinceStartup;
            while ((list.IsScrollingTo || list.ScrollRect.velocity.sqrMagnitude > 1f) && Time.realtimeSinceStartup - t0 < 3f) await Frames(1);
            await Frames(1);
        }

        static PointerEventData PressData(UiRecycleList list) =>
            new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left, pointerDrag = list.gameObject };

        UniTask Seconds(float seconds) => UniTask.Delay(TimeSpan.FromSeconds(seconds), DelayType.Realtime, PlayerLoopTiming.Update, _ct);

        /// <summary>像玩家一样往后滚 delta（沿 Offset 方向，直接动 Content）。</summary>
        static void ScrollBy(UiRecycleList list, float delta)
        {
            var content = list.ScrollRect.content;
            var p = content.anchoredPosition;
            if (list.Direction == Direction.Vertical) p.y += delta;
            else p.x -= delta;
            content.anchoredPosition = p;
        }

        /// <summary>一圈里两个位置的差，按最短的那个方向算（循环时 Offset 在 0 到一圈之间转）。</summary>
        static double Wrapped(double difference, double cycle)
        {
            double d = difference % cycle;
            if (d < -cycle / 2) d += cycle;
            if (d > cycle / 2) d -= cycle;
            return d;
        }

        /// <summary>首尾相接时：从第一个看得到的到最后一个看得到的（跨过接缝时绕回 0），每个格子显示的是对的那一项，一行一行往下排、间隔一行。</summary>
        bool LoopCellsRight(UiRecycleList list)
        {
            var g = PlanOf(list);
            float pitch = g.CellMain + g.SpacingMain;
            int first = list.FirstVisible, last = list.LastVisible;
            if (first < 0 || last < 0) return Fail(list, "nothing visible");
            float firstStart = StartOf(list, first);
            int row = 0;
            for (int i = first, steps = 0; ; i = (i + 1) % list.Count, steps++)
            {
                if (steps > 500) return Fail(list, "visible range does not end");
                if (steps > 0 && (i == 0 || i % list.Lanes == 0)) row++;
                if (!list.TryGetItem<TestBackpackSlot>(i, out var slot)) return Fail(list, $"no cell for {i}");
                if (slot.Index != i || slot.ItemId != _panel.Items[i].Id) return Fail(list, $"cell for {i} shows {slot.Index} / item {slot.ItemId}");
                if (!Near(StartOf(list, i), firstStart + row * pitch)) return Fail(list, $"cell {i} at {StartOf(list, i):F1}, expected {firstStart + row * pitch:F1}");
                if (i == last) break;
            }
            return true;
        }

        // ---- 工具 ----

        UniTask Frames(int count) => UniTask.DelayFrame(count, PlayerLoopTiming.Update, _ct);

        static bool Near(float a, float b) => Mathf.Abs(a - b) < 0.5f;

        static Geometry PlanOf(UiRecycleList list) => list.PlanFor(list.ScrollRect.viewport.rect.size, list.Count);

        /// <summary>这个列表最多会建几个格子：每行几个 ×（一屏能露出的行数 + 1 + 前后各多的行）。</summary>
        static int MostCells(UiRecycleList list)
        {
            var g = PlanOf(list);
            float pitch = g.CellMain + g.SpacingMain;
            return g.Lanes * (Mathf.CeilToInt(g.ViewportMain / pitch) + 1 + 2 * list.ExtraLines);
        }

        /// <summary>像玩家一样滚到某个位置（直接动 Content，ScrollRect 在 LateUpdate 里通知列表）。</summary>
        static void SetScroll(UiRecycleList list, float offset)
        {
            var content = list.ScrollRect.content;
            var p = content.anchoredPosition;
            if (list.Direction == Direction.Vertical) p.y = offset;
            else p.x = -offset;
            content.anchoredPosition = p;
        }

        /// <summary>第 index 项的格子沿滚动方向离视口开头多远（界面单位；竖向从顶边往下、横向从左边往右）。</summary>
        static float StartOf(UiRecycleList list, int index)
        {
            if (!list.TryGetItem<TestBackpackSlot>(index, out var slot)) return float.NaN;
            var viewport = list.ScrollRect.viewport;
            var corners = new Vector3[4];
            ((RectTransform)slot.transform).GetWorldCorners(corners);
            var topLeft = viewport.InverseTransformPoint(corners[1]);
            var r = viewport.rect;
            return list.Direction == Direction.Vertical ? r.yMax - topLeft.y : topLeft.x - r.xMin;
        }

        /// <summary>每个看得到的格子：显示的是第几项、哪个道具对得上，位置和排布算出来的一样，确实和视口有重叠。</summary>
        bool CellsRight(UiRecycleList list)
        {
            var g = PlanOf(list);
            if (list.Count > 0 && list.FirstVisible < 0) return Fail(list, "nothing visible");
            for (int i = list.FirstVisible; i >= 0 && i <= list.LastVisible; i++)
            {
                if (!list.TryGetItem<TestBackpackSlot>(i, out var slot)) return Fail(list, $"no cell for {i}");
                if (slot.Index != i || slot.ItemId != _panel.Items[i].Id) return Fail(list, $"cell for {i} shows {slot.Index} / item {slot.ItemId}");
                float start = StartOf(list, i);
                if (!Near(start, g.ItemMain(i) - list.Offset)) return Fail(list, $"cell {i} at {start:F1}, expected {g.ItemMain(i) - list.Offset:F1}");
                if (start + g.CellMain <= 0f || start >= g.ViewportMain) return Fail(list, $"cell {i} is outside the viewport ({start:F1})");
            }
            return true;
        }

        static bool Fail(UiRecycleList list, string why)
        {
            Debug.Log($"{Tag} note: {list.name}: {why}");
            return false;
        }

        static int ActiveCells(UiRecycleList list)
        {
            int n = 0;
            foreach (Transform child in list.ScrollRect.content)
                if (child != list.Template && child.gameObject.activeSelf) n++;
            return n;
        }

        static async UniTask Click(UiRecycleList list, int index)
        {
            if (!list.TryGetItem<TestBackpackSlot>(index, out var slot))
            {
                Debug.Log($"{Tag} note: {list.name}: no cell to click at {index}");
                return;
            }
            if (!await SmokeTest.PressAsync(slot.Button)) Debug.Log($"{Tag} note: {list.name}: could not press the cell at {index}");
        }

        /// <summary>在第 index 项格子的中心做一次界面射线检测，最先打到的是不是这个格子（或它下面的东西）。</summary>
        static bool RaycastHitsCell(UiRecycleList list, int index)
        {
            if (!list.TryGetItem<TestBackpackSlot>(index, out var slot)) return false;
            var rt = (RectTransform)slot.transform;
            var root = rt.GetComponentInParent<Canvas>().rootCanvas;
            var camera = root.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;
            var screen = RectTransformUtility.WorldToScreenPoint(camera, rt.TransformPoint(rt.rect.center));
            var results = new System.Collections.Generic.List<RaycastResult>();
            EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = screen }, results);
            if (results.Count == 0) return Fail(list, $"raycast at {screen} hit nothing");
            if (!results[0].gameObject.transform.IsChildOf(slot.transform)) return Fail(list, $"raycast at {screen} hit {results[0].gameObject.name} first");
            return true;
        }

        static bool OnlySelected(UiRecycleList list, int itemId)
        {
            for (int i = Mathf.Max(0, list.FirstVisible - 10); i <= list.LastVisible + 10; i++)
                if (list.TryGetItem<TestBackpackSlot>(i, out var slot) && slot.IsSelected != (slot.ItemId == itemId)) return false;
            return true;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
