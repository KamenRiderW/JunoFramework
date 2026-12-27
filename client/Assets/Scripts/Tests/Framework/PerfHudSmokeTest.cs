using System;
using System.Collections.Generic;
using System.Diagnostics;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 PerfHud 组：测实时性能显示的开关和位置、不挡点击、每个数读得对、自己不分配内存。
    /// 测的是：开关（启动参数、经射线点面板上的轮换行）、四个角、不挡点击、左上角连点照样开面板；
    /// 每个能对照的数一个正面对照（每帧忙等 40 ms、40 个方块、每帧分配 10 KB、GC 两次、拿住 16 MB），各平台读得到哪些按表断言；
    /// 自己不分配（采样、格式化 + 重建网格各 1000 次）；字体贴图重建（UGUI 重建循环里、外）以后小窗跟着重画。
    /// 测完还原进来时的开关和位置（安卓、WebGL 带 -perfHud=1 跑整套时，后面的组都开着它跑）。
    /// 加了性能巡检用的 PerfSegment（分位数、卡顿帧、每帧 / 周期分配、按帧去重、不分配）和手动试玩的定时记录 PerfLog 的检查。
    /// 预期的额外日志：1 条 [Dev] 警告（-perfHud 写了不认识的值）。所有平台 26 项。
    /// </summary>
    public class PerfHudSmokeTest : MonoBehaviour
    {
        const string Tag = "[PerfHudSmokeTest]";
        const PerfItems All = (PerfItems)((1 << 11) - 1);
        const float BusyMs = 40f;
        const int AllocBytes = 10 * 1024;
        const int HoldBytes = 16 * 1024 * 1024;

        async void Start()
        {
            bool wasEnabled = PerfHud.Enabled;
            var wasCorner = PerfHud.Position;
            var overlay = DevOverlay.Instance;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                var hud = PerfHud.Instance;
                if (overlay == null || hud == null)
                {
                    Debug.LogError($"{Tag} FAIL: DevOverlay or PerfHud missing, start Play from the Boot scene");
                    return;
                }

                Startup(wasEnabled);
                ParseArgument();
                PerfHud.SetEnabled(false);
                PerfHud.SetPosition(PerfHud.Corner.TopLeft);
                Check(!hud.IsShowing && !hud.Stats.IsRunning, "off: the overlay is hidden and nothing is sampled");

                await TurnOnFromPanel(overlay, hud);
                await ShowsAllLines(hud);
                FormatAndColors(hud);
                await Corners(overlay, hud);
                CornerTapsStillOpenPanel(overlay, hud);
                await ClickPassesThrough(hud);
                await BusyFrames(hud);
                await DrawCalls(hud);
                await Allocations(hud);
                await GcCount(hud);
                await GcHeap(hud);
                OtherItems(hud);
                await NoAllocations(hud);
                SegmentStatistics();
                await SegmentLive();
                await SegmentNoAllocations();
                await PerfLogLines();
                await FontRebuildInsideRebuildLoop(hud);
                await FontRebuildOutsideRebuildLoop(hud);
                await TurnOffFromPanel(overlay, hud);

                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                if (overlay != null) overlay.ClosePanel();
                PerfHud.SetPosition(wasCorner);
                PerfHud.SetEnabled(wasEnabled);
                Destroy(gameObject);
            }
        }

        /// <summary>启动时开没开和 -perfHud 一致（没带参数是关；安卓、WebGL 带 -perfHud=1 跑整套）。</summary>
        static void Startup(bool enabledNow)
        {
            Debug.Log($"{Tag} -- Startup");
            string arg = PerfHud.StartupArgument;
            bool expected = arg == "1" || string.Equals(arg, "on", StringComparison.OrdinalIgnoreCase);
            Check(PerfHud.StartupEnabled == expected && enabledNow == expected,
                $"starts the way the launch argument says (-{PerfHud.Argument}={arg ?? "(none)"} -> {(expected ? "on" : "off")}, now {(enabledNow ? "on" : "off")})");
        }

        static void ParseArgument()
        {
            Debug.Log($"{Tag} -- ParseArgument (expect 1 [Dev] warning)");
            bool ok = PerfHud.ParseArgument("1") && PerfHud.ParseArgument("ON") && !PerfHud.ParseArgument("0") && !PerfHud.ParseArgument(null)
                      && !PerfHud.ParseArgument("full");
            Check(ok, "the launch argument: 1 / on turn it on, 0 / none keep it off, an unknown value keeps it off with a warning");
        }

        /// <summary>和玩家一样经射线点 Status 组、右列滚到 Perf HUD、点它：面板不关，Now 写 on，小窗出来、开始采样。</summary>
        static async UniTask TurnOnFromPanel(DevOverlay overlay, PerfHud hud)
        {
            Debug.Log($"{Tag} -- TurnOnFromPanel");
            overlay.OpenPanel();
            await UniTask.NextFrame();
            SmokeTest.RaycastClick(overlay.GroupButtonRect(DevGroups.Status.Name));
            await UniTask.NextFrame();
            bool clicked = await ClickRow(overlay, PerfHud.ToggleAction);
            Check(clicked && overlay.IsPanelOpen && overlay.NowTextOf(PerfHud.ToggleAction) == "on" && PerfHud.Enabled && hud.IsShowing && hud.Stats.IsRunning,
                $"clicking Perf HUD (through the EventSystem) keeps the panel open, shows 'on', shows the overlay and starts sampling (clicked {clicked})");
            overlay.ClosePanel();
        }

        static async UniTask TurnOffFromPanel(DevOverlay overlay, PerfHud hud)
        {
            Debug.Log($"{Tag} -- TurnOffFromPanel");
            overlay.OpenPanel();
            await UniTask.NextFrame();
            SmokeTest.RaycastClick(overlay.GroupButtonRect(DevGroups.Status.Name));
            await UniTask.NextFrame();
            bool clicked = await ClickRow(overlay, PerfHud.ToggleAction);
            Check(clicked && overlay.NowTextOf(PerfHud.ToggleAction) == "off" && !PerfHud.Enabled && !hud.IsShowing && !hud.Stats.IsRunning,
                "clicking it again turns it off: hidden, the counters are released");
            overlay.ClosePanel();
        }

        /// <summary>经射线点右列的一行；看不到时像用滚轮一样往下滚，直到点得到（最多 40 次）。</summary>
        static async UniTask<bool> ClickRow(DevOverlay overlay, string label)
        {
            var scroll = overlay.RowsScroll;
            scroll.verticalNormalizedPosition = 1f;
            await UniTask.NextFrame();
            for (int i = 0; i < 40; i++)
            {
                if (SmokeTest.RaycastClick(overlay.ActionButtonRect(label))) return true;
                ExecuteEvents.Execute(scroll.gameObject, new PointerEventData(EventSystem.current) { scrollDelta = new Vector2(0f, -1f) }, ExecuteEvents.scrollHandler);
                await UniTask.NextFrame();
            }
            return false;
        }

        /// <summary>结完一段以后显示 7 行；各平台读得到哪些和表一致（读不到的写 n/a）。</summary>
        static async UniTask ShowsAllLines(PerfHud hud)
        {
            Debug.Log($"{Tag} -- ShowsAllLines");
            await Windows(hud, 2);
            var s = hud.Stats.Latest;
            string text = hud.TextGraphic.Text;
            int lines = text.Split('\n').Length;
            Check(lines == 7 && s.Frames > 0 && s.Fps > 0f && text.StartsWith("FPS "), $"after a window it shows 7 lines ({lines}; {s.Frames} frames, {s.Fps:F1} fps)");

            var expected = ExpectedAvailable();
            Check(s.Available == expected, $"what this platform can read matches the table: {s.Available} (expected {expected}; missing {expected & ~s.Available}, extra {s.Available & ~expected})");
        }

        /// <summary>
        /// 各平台读得到哪些（读不到的显示 n/a；和 docs/modules/testing-and-dev-tools.md 的「开发者面板与性能工具」一致）：WebGL 上没有"系统报的内存"（计数一直是 0），别的环境
        /// （Editor、Windows 包、安卓真机）全都读得到。
        /// </summary>
        static PerfItems ExpectedAvailable()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return All & ~PerfItems.SystemMemory;
#else
            return All;
#endif
        }

        /// <summary>排出来的样子：一段假的统计排成固定的 7 行（数字字段用占数字宽的空格右对齐，读不到的写 n/a）；第一行按帧率 / 目标变色。</summary>
        static void FormatAndColors(PerfHud hud)
        {
            Debug.Log($"{Tag} -- FormatAndColors");
            const long mb = 1048576;
            var fake = Fake(59.94f, 60, All & ~PerfItems.SystemMemory);
            hud.ShowSnapshot(fake);
            string text = hud.TextGraphic.Text.Replace(DevMonoText.DigitSpace, '_');
            const string expected =
                "FPS _59.9 / _60  _16.7 ms  max _33.4 ms\n" +
                "CPU main __6.21 ms  render __3.10 ms\n" +
                "Draw ____45  SetPass ___12  Batches ____40\n" +
                "Tris 123.5K  Verts 1234.6K\n" +
                "Mem sys __n/a  unity __420 MB  gfx __180 MB\n" +
                "GC heap __34.1 / __48.0 MB  collections ___3\n" +
                "Alloc/frame avg ____0 B  max __1.5 KB  frames __1/_30";
            var normal = hud.TextGraphic.LineColor(1);
            bool sameAsOthers = Same(hud.TextGraphic.LineColor(0), normal);
            hud.ShowSnapshot(Fake(50f, 60, All));
            var warn = hud.TextGraphic.LineColor(0);
            hud.ShowSnapshot(Fake(40f, 60, All));
            var bad = hud.TextGraphic.LineColor(0);
            hud.ShowSnapshot(Fake(40f, 0, All));
            bool unknownTarget = Same(hud.TextGraphic.LineColor(0), normal) && hud.TextGraphic.Text.Replace(DevMonoText.DigitSpace, '_').StartsWith("FPS _40.0 /   -");
            hud.ShowSnapshot(hud.Stats.Latest);
            Check(text == expected && sameAsOthers && !Same(warn, normal) && !Same(bad, normal) && !Same(warn, bad) && unknownTarget,
                $"a snapshot is laid out as 7 fixed lines, n/a where it can't be read; the FPS line turns yellow / red below 95% / 75% of the target, plain when the target is unknown; got:\n{text}");

            static PerfSnapshot Fake(float fps, int target, PerfItems available) => new PerfSnapshot(
                30, fps, 16.68f, 33.4f, target, 6.214f, 3.1f, 45f, 12f, 40f, 123456, 1234567,
                812 * mb, 420 * mb, 180 * mb, (long)(34.1 * mb), 48 * mb, 0, 1536, 1, 3, available);
        }

        static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        /// <summary>经射线点 Perf HUD: Position 四次：每次换一个角，都在安全区里、在那个角上；四次以后回到左上。</summary>
        static async UniTask Corners(DevOverlay overlay, PerfHud hud)
        {
            Debug.Log($"{Tag} -- Corners");
            overlay.OpenPanel();
            await UniTask.NextFrame();
            SmokeTest.RaycastClick(overlay.GroupButtonRect(DevGroups.Status.Name));
            await UniTask.NextFrame();
            var order = new[] { PerfHud.Corner.TopRight, PerfHud.Corner.BottomLeft, PerfHud.Corner.BottomRight, PerfHud.Corner.TopLeft };
            bool all = true;
            var details = new List<string>();
            foreach (var corner in order)
            {
                bool clicked = await ClickRow(overlay, PerfHud.PositionAction);
                await UniTask.NextFrame();
                var rect = ScreenRect(hud.Rect);
                var safe = Screen.safeArea;
                bool inside = rect.xMin >= safe.xMin - 1f && rect.xMax <= safe.xMax + 1f && rect.yMin >= safe.yMin - 1f && rect.yMax <= safe.yMax + 1f;
                bool right = corner == PerfHud.Corner.TopRight || corner == PerfHud.Corner.BottomRight;
                bool top = corner == PerfHud.Corner.TopLeft || corner == PerfHud.Corner.TopRight;
                bool atCorner = (right ? rect.center.x > safe.center.x : rect.center.x < safe.center.x) && (top ? rect.center.y > safe.center.y : rect.center.y < safe.center.y);
                bool ok = clicked && PerfHud.Position == corner && overlay.NowTextOf(PerfHud.PositionAction) == PerfHud.CornerName(corner) && inside && atCorner;
                all &= ok;
                details.Add($"{PerfHud.CornerName(corner)} {(ok ? "ok" : $"FAILED (clicked {clicked}, inside {inside}, at the corner {atCorner}, {rect})")}");
            }
            overlay.ClosePanel();
            Check(all, $"Perf HUD: Position (clicked through the EventSystem) goes round the four corners of the safe area and back to top left: {string.Join("; ", details)}");
        }

        static Rect ScreenRect(RectTransform rect)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners); // 开发者画布是 Screen Space Overlay：世界坐标就是屏幕像素
            return Rect.MinMaxRect(corners[0].x, corners[0].y, corners[2].x, corners[2].y);
        }

        /// <summary>小窗开着、在左上角时，左上角连点 5 下照样打开面板（那个判定直接读指针按下，不经射线）。点的位置在小窗里面。</summary>
        static void CornerTapsStillOpenPanel(DevOverlay overlay, PerfHud hud)
        {
            Debug.Log($"{Tag} -- CornerTapsStillOpenPanel");
            overlay.ClosePanel();
            var rect = ScreenRect(hud.Rect);
            var point = new Vector2(rect.xMin + 4f, rect.yMax - 4f);
            bool inHud = rect.Contains(point) && hud.IsShowing && PerfHud.Position == PerfHud.Corner.TopLeft;
            bool inCorner = CornerTapDetector.IsInCorner(point, Screen.safeArea);
            float t0 = Time.unscaledTime + 20f; // 和真实点击、DevMode 组喂的时间错开
            for (int i = 0; i < CornerTapDetector.RequiredTaps; i++)
                overlay.HandleTap(point, t0 + i * 0.1f);
            bool opened = overlay.IsPanelOpen;
            overlay.ClosePanel();
            Check(inHud && inCorner && opened, $"with the overlay in the top-left corner, 5 taps on it still open the panel (in the overlay {inHud}, in the corner {inCorner}, opened {opened})");
        }

        /// <summary>小窗不挡点击：它正下方放一个铺满屏幕的按钮（排在开发者画布下面的测试画布里），经射线点小窗中间，按钮收到了点击。</summary>
        static async UniTask ClickPassesThrough(PerfHud hud)
        {
            Debug.Log($"{Tag} -- ClickPassesThrough");
            var go = new GameObject("PerfHudTestCanvas");
            try
            {
                var canvas = go.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 31999;
                go.AddComponent<GraphicRaycaster>();
                int clicks = 0;
                var button = DevUi.CreateButton("Under", go.transform, "under", 16, () => clicks++);
                var rect = (RectTransform)button.transform;
                DevUi.Stretch(rect);
                await UniTask.NextFrame(); // 新建的画布下一次画布更新才铺满屏幕
                var hit = SmokeTest.RaycastClick(hud.Rect, hud.Rect.rect.center);
                Check(clicks == 1 && hit != null && hit.transform.IsChildOf(rect),
                    $"a click on the overlay goes to the button under it (hit {(hit != null ? hit.name : "nothing")}, clicks {clicks})");
            }
            finally
            {
                Destroy(go);
            }
        }

        /// <summary>每帧忙等 40 ms：平均帧时间、最长的一帧至少这么长，帧率跟着掉；主线程的 CPU 时间也至少这么长（读不到的平台断言写 n/a）。</summary>
        static async UniTask BusyFrames(PerfHud hud)
        {
            Debug.Log($"{Tag} -- BusyFrames");
            var go = new GameObject("PerfHudTestBusy");
            go.AddComponent<Busy>();
            PerfSnapshot s;
            try
            {
                await Windows(hud, 3);
                s = hud.Stats.Latest;
            }
            finally
            {
                Destroy(go);
            }
            Check(s.FrameMs >= BusyMs * 0.95f && s.FrameMaxMs >= BusyMs && s.Fps <= 1000f / (BusyMs * 0.95f),
                $"busy-waiting {BusyMs} ms a frame: frame time {s.FrameMs:F1} ms (max {s.FrameMaxMs:F1}), {s.Fps:F1} fps");
            bool expectCpu = (ExpectedAvailable() & PerfItems.Cpu) != 0;
            Check(expectCpu ? s.Has(PerfItems.Cpu) && s.MainThreadMs >= BusyMs * 0.9f : !s.Has(PerfItems.Cpu) && hud.TextGraphic.Text.Contains("main n/a"),
                expectCpu ? $"the main thread CPU time includes the busy wait ({s.MainThreadMs:F1} ms)" : "CPU time can't be read here and shows n/a");
        }

        /// <summary>一台测试相机（画到一张小的 RenderTexture 上）前放 40 个方块，每个一份界面默认材质：Draw Calls、三角形、顶点都跟着多。</summary>
        static async UniTask DrawCalls(PerfHud hud)
        {
            Debug.Log($"{Tag} -- DrawCalls");
            var root = new GameObject("PerfHudTestDraws");
            var texture = new RenderTexture(64, 64, 16);
            var materials = new List<Material>();
            try
            {
                root.transform.position = new Vector3(0f, -10000f, 0f);
                var cameraObject = new GameObject("Camera");
                cameraObject.transform.SetParent(root.transform, false);
                cameraObject.transform.localPosition = new Vector3(0f, 0f, -20f);
                var camera = cameraObject.AddComponent<Camera>();
                cameraObject.AddComponent<UniversalAdditionalCameraData>(); // 用代码建的相机要手动加（docs/platforms.md）
                camera.targetTexture = texture;
                camera.farClipPlane = 50f;
                camera.clearFlags = CameraClearFlags.SolidColor;

                var cubes = new GameObject("Cubes");
                cubes.transform.SetParent(root.transform, false);
                cubes.SetActive(false);
                for (int i = 0; i < 40; i++)
                {
                    var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    Destroy(cube.GetComponent<Collider>());
                    cube.transform.SetParent(cubes.transform, false);
                    cube.transform.localPosition = new Vector3((i % 8 - 3.5f) * 1.6f, ((float)(i / 8) - 2f) * 1.6f, 0f);
                    var material = new Material(Canvas.GetDefaultCanvasMaterial()); // 界面的默认着色器一定在包里；每个一份，不合批
                    materials.Add(material);
                    cube.GetComponent<MeshRenderer>().sharedMaterial = material;
                }

                await Windows(hud, 2);
                var before = hud.Stats.Latest;
                cubes.SetActive(true);
                await Windows(hud, 2);
                var after = hud.Stats.Latest;
                var need = PerfItems.DrawCalls | PerfItems.Triangles | PerfItems.Vertices;
                bool expect = (ExpectedAvailable() & need) == need;
                float draws = after.DrawCalls - before.DrawCalls;
                double triangles = after.Triangles - before.Triangles, vertices = after.Vertices - before.Vertices;
                Check(expect ? after.Has(need) && draws >= 20f && triangles >= 240 && vertices >= 480 : (after.Available & need) == (ExpectedAvailable() & need),
                    $"40 cubes in front of a test camera: draw calls +{draws:F0}, triangles +{triangles:F0}, vertices +{vertices:F0}");
            }
            finally
            {
                Destroy(root);
                texture.Release();
                Destroy(texture);
                foreach (var m in materials) Destroy(m);
            }
        }

        /// <summary>每帧分配 10 KB：每帧分配的平均值至少这么多，有分配的帧数 > 0。</summary>
        static async UniTask Allocations(PerfHud hud)
        {
            Debug.Log($"{Tag} -- Allocations");
            var go = new GameObject("PerfHudTestAlloc");
            go.AddComponent<Allocate>();
            PerfSnapshot s;
            try
            {
                await Windows(hud, 2);
                s = hud.Stats.Latest;
            }
            finally
            {
                Destroy(go);
            }
            Check(s.Has(PerfItems.Allocations) && s.AllocAverage >= AllocBytes && s.AllocMax >= AllocBytes && s.AllocFrames > 0,
                $"allocating {(Allocate.Last?.Length ?? AllocBytes) / 1024} KB a frame: {s.AllocAverage} bytes a frame on average, max {s.AllocMax}, {s.AllocFrames} of {s.Frames} frames");
        }

        /// <summary>连着两帧各 GC.Collect() 一次：GC 次数多 2 次以上。</summary>
        static async UniTask GcCount(PerfHud hud)
        {
            Debug.Log($"{Tag} -- GcCount");
            await Windows(hud, 1);
            int before = hud.Stats.Latest.GcCount;
            GC.Collect();
            await UniTask.NextFrame();
            GC.Collect();
            await UniTask.NextFrame();
            await Windows(hud, 1);
            int after = hud.Stats.Latest.GcCount;
            Check(after - before >= 2, $"two GC.Collect() calls show up in the GC count ({before} -> {after})");
        }

        /// <summary>前后各 GC.Collect() 一次、中间拿住 16 MB 的数组：托管堆已用多 15 MB 以上。</summary>
        static async UniTask GcHeap(PerfHud hud)
        {
            Debug.Log($"{Tag} -- GcHeap");
            GC.Collect();
            await UniTask.NextFrame();
            await Windows(hud, 1);
            var before = hud.Stats.Latest;
            var hold = new byte[HoldBytes];
            hold[HoldBytes - 1] = 1;
            GC.Collect();
            await UniTask.NextFrame();
            await Windows(hud, 1);
            var after = hud.Stats.Latest;
            GC.KeepAlive(hold);
            long grown = after.GcUsed - before.GcUsed;
            bool expect = (ExpectedAvailable() & PerfItems.GcMemory) != 0;
            Check(expect ? after.Has(PerfItems.GcMemory) && grown >= 15L * 1024 * 1024 : !after.Has(PerfItems.GcMemory),
                $"holding a 16 MB array grows the managed heap in use by {grown / 1048576.0:F1} MB");
        }

        /// <summary>没有可靠的正面对照的几项（SetPass、Batches、渲染线程、系统 / Unity / 显存）：表里读得到的都大于 0。</summary>
        static void OtherItems(PerfHud hud)
        {
            Debug.Log($"{Tag} -- OtherItems");
            var s = hud.Stats.Latest;
            var expected = ExpectedAvailable();
            var bad = new List<string>();
            void Need(PerfItems item, bool positive)
            {
                if ((expected & item) != 0 && !(s.Has(item) && positive)) bad.Add(item.ToString());
            }
            Need(PerfItems.SetPassCalls, s.SetPassCalls > 0);
            Need(PerfItems.Batches, s.Batches > 0);
            Need(PerfItems.Cpu, s.RenderThreadMs > 0);
            Need(PerfItems.SystemMemory, s.SystemMemory > 0);
            Need(PerfItems.TotalMemory, s.TotalMemory > 0);
            Need(PerfItems.GfxMemory, s.GfxMemory > 0);
            Need(PerfItems.GcMemory, s.GcReserved >= s.GcUsed && s.GcUsed > 0);
            Check(bad.Count == 0, $"the items without a positive control read above 0 where the table says they can be read (SetPass {s.SetPassCalls:F0}, batches {s.Batches:F0}, " +
                                  $"render thread {s.RenderThreadMs:F2} ms, sys {s.SystemMemory / 1048576} MB, unity {s.TotalMemory / 1048576} MB, gfx {s.GfxMemory / 1048576} MB, " +
                                  $"heap {s.GcUsed / 1048576}/{s.GcReserved / 1048576} MB){(bad.Count > 0 ? "; wrong: " + string.Join(", ", bad) : "")}");
        }

        /// <summary>
        /// 自己不分配：同一帧里每帧的采样跑 1000 次、一次刷新（格式化、量大小、标记重建 + Rebuild(PreRender)，画布更新时 UGUI 调的就是它）跑 1000 次，
        /// "GC Allocated In Frame" 前后相减是 0（别的线程恰好分配时最多试三遍）；先用 1000 个 100 字节的数组确认计数会动。采样用测试自己 new 的一份。用时打进说明。
        /// </summary>
        static async UniTask NoAllocations(PerfHud hud)
        {
            Debug.Log($"{Tag} -- NoAllocations");
            const int count = 1000;
            using var stats = new PerfStats();
            stats.Start();
            var text = hud.TextGraphic;
            var longest = Fake(999.9f, 1234567890L, 99);
            for (int frame = 0; frame < 10; frame++)
            {
                stats.Sample();
                hud.ShowSnapshot(longest); // 先跑热：最长的内容让缓冲区、顶点列表长到够用
                text.SetVerticesDirty();
                text.Rebuild(CanvasUpdate.PreRender);
                await UniTask.NextFrame();
            }

            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long sampling = -1, refreshing = -1;
            int attempts = 0;
            var watch = new Stopwatch();
            double sampleUs = 0, refreshUs = 0;
            while (attempts < 3 && (sampling != 0 || refreshing != 0))
            {
                attempts++;
                long before = recorder.CurrentValue;
                watch.Restart();
                for (int i = 0; i < count; i++) stats.Sample();
                sampleUs = watch.Elapsed.TotalMilliseconds * 1000.0 / count;
                sampling = recorder.CurrentValue - before;

                before = recorder.CurrentValue;
                watch.Restart();
                for (int i = 0; i < count; i++)
                {
                    hud.ShowSnapshot(Fake(10f + i % 990, (long)i * 7919, i % 60));
                    text.SetVerticesDirty();
                    text.Rebuild(CanvasUpdate.PreRender);
                }
                refreshUs = watch.Elapsed.TotalMilliseconds * 1000.0 / count;
                refreshing = recorder.CurrentValue - before;
                if (sampling != 0 || refreshing != 0) await UniTask.NextFrame();
            }
            long probeBefore = recorder.CurrentValue;
            var probe = new object[1000];
            for (int i = 0; i < probe.Length; i++) probe[i] = new byte[100];
            bool measurable = recorder.Valid && recorder.CurrentValue - probeBefore >= 100000;
            GC.KeepAlive(probe);
            hud.ShowSnapshot(hud.Stats.Latest);
            Check(measurable && sampling == 0, $"sampling allocates nothing: {count} samples {sampling} bytes (attempt {attempts}; {sampleUs:F2} us each; the counter moves for 1000 arrays of 100 bytes {measurable})");
            Check(measurable && refreshing == 0, $"refreshing allocates nothing: {count} times formatting + rebuilding the mesh {refreshing} bytes ({refreshUs:F1} us each)");

            static PerfSnapshot Fake(float fps, long big, int small) => new PerfSnapshot(
                30, fps, 1000f / fps, 2000f / fps, 60, fps / 10f, fps / 20f, small, small, small, big, big * 2,
                big, big / 2, big / 3, big / 4, big / 2, small * 100, big % 5000000, small, small, All);
        }

        /// <summary>
        /// 字体贴图在 UGUI 重建图形的循环里重建（同一个字体的旧版 Text 请求新的字号）：小窗在循环里直接重建网格，不报"循环里标重建"的错
        /// （冒烟测试的汇总会把那条错误算成意外的错误）。换几个字号，直到真的重建了一次。
        /// </summary>
        /// <summary>
        /// PerfSegment 的统计：用测试的口子喂一段已知的帧——120 帧 16.67 ms 里有 3 帧 50 ms（卡顿帧 3、最大 50、95 分位还是 16.67）、
        /// 每 20 帧分配 600 B（周期性的，不是每帧都有）、CPU 一帧 20 ms 其余 5 ms；再喂一段每帧都分配的，要认成"每帧都有"。
        /// </summary>
        static void SegmentStatistics()
        {
            Debug.Log($"{Tag} -- SegmentStatistics");
            using var segment = new PerfSegment(256);
            segment.Begin();
            for (int i = 0; i < 120; i++)
            {
                double at = i / 60.0;
                segment.DevAddFrame(i == 30 || i == 60 || i == 90 ? 50.0 : 16.67, at, i % 20 == 0 ? 600 : 0);
                segment.DevAddCpu(i == 45 ? 20.0 : 5.0, 2.0, 1.0, at);
            }
            var r = segment.End(16.67);
            bool frames = r.Frames == 120 && r.JankyFrames == 3 && Math.Abs(r.FrameMax - 50.0) < 0.001 && Math.Abs(r.FrameP95 - 16.67) < 0.001 && r.FrameBlock2Se > 0;
            bool cpu = r.CpuSamples == 120 && Math.Abs(r.MainP95 - 5.0) < 0.001 && Math.Abs(r.MainMax - 20.0) < 0.001 && Math.Abs(r.RenderAvg - 2.0) < 0.001 && Math.Abs(r.WaitAvg - 1.0) < 0.001;
            bool periodic = r.AllocFrames == 6 && r.AllocTotal == 3600 && r.AllocMax == 600 && !r.EveryFrameAlloc;

            segment.Begin();
            for (int i = 0; i < 60; i++) segment.DevAddFrame(16.67, i / 60.0, 128);
            var every = segment.End(16.67);
            Check(frames && cpu && periodic && every.EveryFrameAlloc && every.AllocFrames == 60,
                $"PerfSegment: janky {r.JankyFrames}, frame p95 {r.FrameP95:F2} / max {r.FrameMax:F1}, main p95 {r.MainP95:F2} / max {r.MainMax:F1}, " +
                $"periodic allocations {r.AllocFrames} frames {r.AllocTotal} B (every frame {r.EveryFrameAlloc}); a segment allocating each frame counts as every frame {every.EveryFrameAlloc}");
        }

        /// <summary>真跑 1 秒：有帧；CPU 的样本按帧去重（不比帧多），Frame Timing Stats 开着时有样本；分项不是负的；对象个数读得到。</summary>
        static async UniTask SegmentLive()
        {
            Debug.Log($"{Tag} -- SegmentLive");
            using var segment = new PerfSegment();
            segment.Begin();
            await UniTask.NextFrame();
            segment.Begin();
            float end = Time.realtimeSinceStartup + 1f;
            while (Time.realtimeSinceStartup < end)
            {
                await UniTask.NextFrame();
                segment.Sample();
            }
            var r = segment.End(1000.0 / 60);
            bool timing = !FrameTimingManager.IsFeatureEnabled() || r.CpuSamples > 0;
            Check(r.Frames > 10 && r.CpuSamples <= r.Frames && timing && r.UrpMs >= 0 && r.UiMs >= 0 && r.ScriptMs >= 0 && r.UniTaskMs >= 0 && r.Memory.GameObjects > 0,
                $"a live second: {r.Frames} frames, {r.CpuSamples} CPU samples (deduplicated, not more than frames), split urp {r.UrpMs:F2} ui {r.UiMs:F2} scripts {r.ScriptMs:F2} unitask {r.UniTaskMs:F2} ms, {r.Memory.GameObjects} game objects");
        }

        /// <summary>PerfSegment.Sample 每帧跑：同一帧里 1000 次不分配（量法同上面的 NoAllocations）。</summary>
        static async UniTask SegmentNoAllocations()
        {
            Debug.Log($"{Tag} -- SegmentNoAllocations");
            using var segment = new PerfSegment(4096);
            segment.Begin();
            for (int i = 0; i < 5; i++)
            {
                segment.Sample();
                await UniTask.NextFrame();
            }
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = -1;
            int attempts = 0;
            while (attempts < 3 && allocated != 0)
            {
                attempts++;
                long before = recorder.CurrentValue;
                for (int i = 0; i < 1000; i++) segment.Sample();
                allocated = recorder.CurrentValue - before;
                if (allocated != 0) await UniTask.NextFrame();
            }
            Check(recorder.Valid && allocated == 0, $"PerfSegment.Sample allocates nothing: 1000 samples {allocated} bytes (attempt {attempts})");
        }

        /// <summary>手动试玩的定时记录（-perfLog 走的是同一个 Start）：每 1 秒一行 "[Perf] | …"，列数和表头一样；Stop 以后不再记。</summary>
        static async UniTask PerfLogLines()
        {
            Debug.Log($"{Tag} -- PerfLogLines");
            string line = null;
            Application.LogCallback capture = (message, stack, type) =>
            {
                if (line == null && message.StartsWith(PerfLog.Prefix, StringComparison.Ordinal)) line = message;
            };
            Application.logMessageReceived += capture;
            try
            {
                PerfLog.Start(1f);
                await SmokeTest.WaitFor(() => line != null, 4f);
            }
            finally
            {
                Application.logMessageReceived -= capture;
                PerfLog.Stop();
            }
            int columns = line != null ? line.Substring(PerfLog.Prefix.Length).Split('|').Length : 0;
            int expected = PerfLog.Header.Split('|').Length;
            Check(line != null && columns == expected && !PerfLog.IsRunning, $"the perf log writes a line every second with {columns} columns (header has {expected}); stopped {!PerfLog.IsRunning}: {line}");
        }

        static async UniTask FontRebuildInsideRebuildLoop(PerfHud hud)
        {
            Debug.Log($"{Tag} -- FontRebuildInsideRebuildLoop");
            var text = hud.TextGraphic;
            int rebuilds = text.TextureRebuilds, builds = text.MeshBuilds;
            var go = new GameObject("PerfHudTestFontCanvas");
            try
            {
                var canvas = go.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = -1000;
                var legacy = DevUi.CreateText("Glyphs", go.transform, AllAscii(), 120, TextAnchor.UpperLeft);
                DevUi.Stretch(legacy.rectTransform);
                legacy.horizontalOverflow = HorizontalWrapMode.Overflow;
                legacy.verticalOverflow = VerticalWrapMode.Overflow;
                for (int size = 120; size <= 300 && text.TextureRebuilds == rebuilds; size += 30)
                {
                    legacy.fontSize = size;
                    await UniTask.NextFrame();
                    await UniTask.NextFrame();
                }
            }
            finally
            {
                Destroy(go);
            }
            await UniTask.NextFrame();
            Check(text.TextureRebuilds > rebuilds && text.MeshBuilds > builds,
                $"a font texture rebuild inside UGUI's rebuild loop rebuilds the overlay's mesh there (rebuilds {text.TextureRebuilds - rebuilds}, meshes {text.MeshBuilds - builds})");
        }

        /// <summary>字体贴图在别处重建（这里是 Update 里直接请求一大批字）：小窗标"要重建"，下一次画布更新时重画。</summary>
        static async UniTask FontRebuildOutsideRebuildLoop(PerfHud hud)
        {
            Debug.Log($"{Tag} -- FontRebuildOutsideRebuildLoop");
            var text = hud.TextGraphic;
            int rebuilds = text.TextureRebuilds, builds = text.MeshBuilds;
            string glyphs = AllAscii();
            for (int size = 100; size <= 400 && text.TextureRebuilds == rebuilds; size += 25)
                DevUi.Font.RequestCharactersInTexture(glyphs, size, FontStyle.Normal);
            bool rebuilt = text.TextureRebuilds > rebuilds;
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            Check(rebuilt && text.MeshBuilds > builds,
                $"a font texture rebuild outside the rebuild loop marks the overlay dirty and it redraws (rebuilds {text.TextureRebuilds - rebuilds}, meshes {text.MeshBuilds - builds})");
        }

        static string AllAscii()
        {
            var chars = new char['~' - ' ' + 1];
            for (int i = 0; i < chars.Length; i++) chars[i] = (char)(' ' + i);
            return new string(chars);
        }

        /// <summary>等小窗再结 n 段（最多 n × 3 秒）。</summary>
        static async UniTask Windows(PerfHud hud, int n)
        {
            int target = hud.Stats.Windows + n;
            await SmokeTest.WaitUntil(Tag, () => hud.Stats.Windows >= target, n * 3f);
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);

        /// <summary>每帧忙等 BusyMs 毫秒。</summary>
        sealed class Busy : MonoBehaviour
        {
            readonly Stopwatch _watch = new Stopwatch();

            void Update()
            {
                _watch.Restart();
                while (_watch.Elapsed.TotalMilliseconds < BusyMs) { }
            }
        }

        /// <summary>每帧分配 AllocBytes 字节（留一份引用，免得被优化掉）。</summary>
        sealed class Allocate : MonoBehaviour
        {
            /// <summary>上一帧分配的那块（留着引用，免得分配被优化掉）。</summary>
            public static byte[] Last { get; private set; }

            void Update() => Last = new byte[AllocBytes];
        }
    }
}
