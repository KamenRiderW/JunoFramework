using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JunoFramework.Game;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 离线排布：不进 Play，按某个屏幕模式和某台设备把界面摆成运行时的样子，给检查和截图用。
    /// 离线排布一个界面：不进 Play、不碰项目里的场景，在预览场景里按某个屏幕模式、某台设备（屏幕大小 + 刘海）把界面摆成运行时的样子——
    /// 画面区域（竖屏模式在宽屏上是中间竖条，GameScreen.PlanContentRect）、安全区、界面缩放（设计区完整放进安全区，GameScreen.PlanUiScale）、
    /// SafeAreaFitter 的锚点、UiModeLayout 的摆法都和运行时一致。用来量位置（UiLayoutRules 的几何检查）和出截图（RenderTo）。
    /// 滚动复用列表（UiRecycleList）在编辑模式下不会自己建格子：这里按视口把格子模板复制出来填满（FillRecycleList）。
    /// 不带画布的界面（UI 系统的窗口、弹窗）放进一个宿主画布，和运行时放进 UiManager 各层的画布一样。
    /// 用法：new UiLayoutPreview(预制体或场景里的对象, 模式, 摆内容的回调) → Arrange(设备) → ScreenRect / RenderTo → Dispose。
    /// </summary>
    public sealed class UiLayoutPreview : IDisposable
    {
        /// <summary>一台设备：屏幕像素和安全区的缩进（左、下、右、上，像素）。</summary>
        public readonly struct Device
        {
            public Device(string name, int width, int height, Vector4 insets = default)
            {
                Name = name;
                Width = width;
                Height = height;
                Insets = insets;
            }

            public string Name { get; }
            public int Width { get; }
            public int Height { get; }
            public Vector4 Insets { get; }

            public Rect SafeArea => Rect.MinMaxRect(Insets.x, Insets.y, Width - Insets.z, Height - Insets.w);

            public override string ToString() => $"{Name} {Width}×{Height}";
        }

        /// <summary>竖屏模式要看的设备：竖着拿的手机（铺满）、平板和电脑（中间竖条）。刘海按常见机型估的。</summary>
        public static readonly Device[] PortraitDevices =
        {
            new Device("手机 9:16", 1080, 1920),
            new Device("测试机 20:9 挖孔", 1080, 2373, new Vector4(0, 0, 0, 110)),
            new Device("iPhone 19.5:9 刘海", 1179, 2556, new Vector4(0, 102, 0, 177)),
            new Device("手机 21:9", 1080, 2520, new Vector4(0, 0, 0, 120)),
            new Device("iPad 4:3（竖条）", 2048, 1536, new Vector4(0, 40, 0, 0)),
            new Device("MatePad 16:10（竖条）", 2560, 1600),
            new Device("Surface 3:2（竖条）", 2880, 1920),
            new Device("折叠屏展开（竖条）", 2208, 1768),
            new Device("电脑浏览器（竖条）", 1920, 945),
            new Device("Windows 竖窗口 9:16", 540, 960),
        };

        /// <summary>横屏模式要看的设备：横着的手机（刘海在侧边）、平板、电脑。</summary>
        public static readonly Device[] LandscapeDevices =
        {
            new Device("16:9", 1920, 1080),
            new Device("测试机 20:9 挖孔", 2373, 1080, new Vector4(110, 0, 0, 0)),
            new Device("iPhone 19.5:9 刘海", 2556, 1179, new Vector4(177, 63, 177, 0)),
            new Device("手机 21:9", 2520, 1080, new Vector4(120, 0, 0, 0)),
            new Device("iPad 4:3", 2048, 1536, new Vector4(0, 40, 0, 0)),
            new Device("MatePad 16:10", 2560, 1600),
            new Device("折叠屏展开", 2208, 1768),
            new Device("电脑浏览器", 1920, 945),
            new Device("小笔记本浏览器", 1366, 657),
            new Device("Windows 窗口 1280×720", 1280, 720),
        };

        public static Device[] DevicesFor(ScreenMode mode) => mode == ScreenMode.Portrait ? PortraitDevices : LandscapeDevices;

        public static readonly Color DefaultBackground = new Color(0.11f, 0.22f, 0.31f, 1f);

        /// <summary>预览里复制出来填满滚动复用列表的格子叫"Preview 0"、"Preview 1"……</summary>
        internal const string PreviewCellPrefix = "Preview ";

        readonly Scene _scene;
        readonly Camera _camera;
        readonly float _portraitMaxAspect;
        RenderTexture _target;

        public ScreenMode Mode { get; }
        public GameObject Instance { get; }
        public Device CurrentDevice { get; private set; }

        /// <summary>当前设备上的画面区域、安全区（渲染目标的像素）和界面缩放。</summary>
        public Rect ContentRect { get; private set; }

        public Rect SafeArea { get; private set; }
        public float Scale { get; private set; }

        /// <summary>
        /// source：预制体资源或场景里的对象（会复制一份）。setup 在套用模式摆法之后、排布之前调（打开默认隐藏的部分、填示例文字）。
        /// </summary>
        public UiLayoutPreview(GameObject source, ScreenMode mode, Action<GameObject> setup = null, Color? background = null)
        {
            Mode = mode;
            var settings = AssetDatabase.LoadAssetAtPath<SystemSettings>(ScreenFitSetup.SystemSettingsPath);
            _portraitMaxAspect = settings != null ? settings.PortraitMaxAspect : SystemSettings.Current.PortraitMaxAspect;
            _scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var cameraGo = new GameObject("PreviewCamera");
                SceneManager.MoveGameObjectToScene(cameraGo, _scene);
                _camera = cameraGo.AddComponent<Camera>();
                cameraGo.AddComponent<UniversalAdditionalCameraData>();
                _camera.scene = _scene;
                _camera.clearFlags = CameraClearFlags.SolidColor;
                _camera.backgroundColor = background ?? DefaultBackground;
                // 相机要开着：走相机的画布遇到关着的相机会当成不走相机，尺寸跟着 Game 视图走。预览场景里的相机不会自己渲染。

                if (PrefabUtility.IsPartOfPrefabAsset(source)) Instance = (GameObject)PrefabUtility.InstantiatePrefab(source, _scene);
                else
                {
                    Instance = Object.Instantiate(source);
                    Instance.name = source.name;
                    SceneManager.MoveGameObjectToScene(Instance, _scene);
                }
                // 滚动复用列表 Content 上的嵌套画布不算界面自己的画布（窗口预制体里有列表时也要放进宿主画布）。
                if (!Instance.GetComponentsInChildren<Canvas>(true).Any(c => !ScreenFitSetup.IsRecycleListCanvas(c)))
                {
                    var host = new GameObject("PreviewCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
                    SceneManager.MoveGameObjectToScene(host, _scene);
                    host.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceCamera; // 预览场景里新建的画布默认是世界空间
                    Instance.transform.SetParent(host.transform, false);
                }
                foreach (var layout in Instance.transform.root.GetComponentsInChildren<UiModeLayout>(true)) layout.Apply(mode);
                setup?.Invoke(Instance);
                // 字体资源可能在这之前被重新导入过、TMP 的查找表还是旧的（见 UiFontAssetReimport）：先按现在的表重建，免得排版时越界。
                var fonts = new List<TMPro.TMP_FontAsset>();
                foreach (var text in Instance.transform.root.GetComponentsInChildren<TMPro.TMP_Text>(true))
                    if (text.font != null) fonts.Add(text.font);
                if (TMPro.TMP_Settings.fallbackFontAssets != null) fonts.AddRange(TMPro.TMP_Settings.fallbackFontAssets);
                UiFontTools.RebuildStaleLookups(fonts);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>按这台设备排布（见类的说明）。</summary>
        public void Arrange(Device device)
        {
            CurrentDevice = device;
            if (_target == null || _target.width != device.Width || _target.height != device.Height)
            {
                if (_target != null)
                {
                    _camera.targetTexture = null;
                    _target.Release();
                    Object.DestroyImmediate(_target);
                }
                _target = new RenderTexture(device.Width, device.Height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                _camera.targetTexture = _target;
            }
            var screen = new Vector2Int(device.Width, device.Height);
            ContentRect = GameScreen.PlanContentRect(Mode, screen, _portraitMaxAspect);
            var safe = GameScreen.Intersect(device.SafeArea, ContentRect);
            SafeArea = safe.width > 0f && safe.height > 0f ? safe : ContentRect;
            Scale = GameScreen.PlanUiScale(GameScreen.DesignSizeOf(Mode), SafeArea);
            _camera.rect = new Rect(ContentRect.x / screen.x, ContentRect.y / screen.y, ContentRect.width / screen.x, ContentRect.height / screen.y);

            var root = Instance.transform.root;
            foreach (var canvas in root.GetComponentsInChildren<Canvas>(true))
            {
                if (!ScreenFitSetup.IsGameCanvas(canvas)) continue;
                // 换了渲染目标的大小，画布不会自己重算尺寸：先解开再绑上相机，逼它按新的像素区域重算。
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.worldCamera = null;
                canvas.renderMode = RenderMode.ScreenSpaceCamera;
                canvas.worldCamera = _camera;
                canvas.planeDistance = 10f;
                if (canvas.TryGetComponent(out CanvasScaler scaler))
                {
                    scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
                    scaler.scaleFactor = Scale;
                }
                canvas.scaleFactor = Scale; // 编辑模式下 CanvasScaler 不一定会自己更新，直接设到画布上
            }
            var anchors = GameScreen.SafeAnchors(SafeArea, ContentRect);
            foreach (var fitter in root.GetComponentsInChildren<SafeAreaFitter>(true))
            {
                var rt = (RectTransform)fitter.transform;
                rt.anchorMin = anchors.min;
                rt.anchorMax = anchors.max;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
            }
            Refresh();
        }

        /// <summary>重新计算布局、文字（内容改了以后调）。</summary>
        public void Refresh()
        {
            Canvas.ForceUpdateCanvases();
            foreach (var list in Instance.transform.root.GetComponentsInChildren<UiRecycleList>(true)) FillRecycleList(list);
            foreach (var rect in Instance.transform.root.GetComponentsInChildren<RectTransform>(true))
                if (rect.GetComponent<LayoutGroup>() != null) LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
            foreach (var text in Instance.transform.root.GetComponentsInChildren<TMPro.TMP_Text>(true))
                if (text.isActiveAndEnabled) text.ForceMeshUpdate();
            Canvas.ForceUpdateCanvases();
        }

        /// <summary>
        /// 按现在的视口把滚动复用列表填满：格子模板复制出"从最前面开始看得到的"那么多（露出半截的那一行也摆上），摆法和运行时一样（UiRecycleList.Place）。
        /// 上一次填的先删掉（换设备时视口大小变了）。配置不对的列表不填（设置检查会报）。只在预览场景里用。
        /// </summary>
        static void FillRecycleList(UiRecycleList list)
        {
            var content = list.ScrollRect.content;
            if (content == null || list.Template == null) return;
            for (int i = content.childCount - 1; i >= 0; i--)
            {
                var child = content.GetChild(i);
                if (child != list.Template) Object.DestroyImmediate(child.gameObject);
            }
            if (list.FindProblem(false) != null) return;
            UiRecycleList.PrepareContent(content, list.Direction);
            var viewport = list.ScrollRect.viewport.rect.size;
            int count = list.PlanFor(viewport, 100000).ShownRange(0f, 0).Last + 1;
            var geometry = list.PlanFor(viewport, count);
            UiRecycleList.SizeContent(content, geometry);
            for (int i = 0; i < count; i++)
            {
                var cell = Object.Instantiate(list.Template, content, false);
                cell.name = PreviewCellPrefix + i;
                cell.gameObject.SetActive(true);
                UiRecycleList.Place(cell, geometry, i);
            }
        }

        /// <summary>节点在屏幕上的矩形（像素，左下角为原点）。</summary>
        public Rect ScreenRect(RectTransform rt)
        {
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            Vector2 a = RectTransformUtility.WorldToScreenPoint(_camera, corners[0]);
            Vector2 b = RectTransformUtility.WorldToScreenPoint(_camera, corners[2]);
            return Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
        }

        /// <summary>文字实际占的矩形（像素）：TextMeshPro 的 textBounds 换算到屏幕。没有可见字符时返回 null。</summary>
        public Rect? TextScreenRect(TMPro.TMP_Text text)
        {
            if (text.textInfo == null || text.textInfo.characterCount == 0) return null;
            var bounds = text.textBounds;
            if (bounds.size.x <= 0f && bounds.size.y <= 0f) return null;
            var t = text.rectTransform;
            Vector2 a = RectTransformUtility.WorldToScreenPoint(_camera, t.TransformPoint(bounds.min));
            Vector2 b = RectTransformUtility.WorldToScreenPoint(_camera, t.TransformPoint(bounds.max));
            return Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
        }

        /// <summary>渲染成 PNG（画面区域外面画成黑色，和运行时默认的两边填充一样）。目录不存在会自动建。</summary>
        public void RenderTo(string path) => File.WriteAllBytes(Ensure(path), RenderPng());

        /// <summary>渲染成贴图（调用方负责销毁）。</summary>
        public Texture2D RenderTexture2D()
        {
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = _target;
                GL.Clear(true, true, Color.black);
                RenderTexture.active = previous;
                _camera.Render();
                RenderTexture.active = _target;
                var texture = new Texture2D(_target.width, _target.height, TextureFormat.RGBA32, false);
                texture.ReadPixels(new Rect(0, 0, _target.width, _target.height), 0, 0);
                texture.Apply();
                return texture;
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        byte[] RenderPng()
        {
            var texture = RenderTexture2D();
            try
            {
                return texture.EncodeToPNG();
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        static string Ensure(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            return path;
        }

        public void Dispose()
        {
            if (_camera != null) _camera.targetTexture = null;
            if (_target != null)
            {
                _target.Release();
                Object.DestroyImmediate(_target);
                _target = null;
            }
            if (_scene.IsValid()) EditorSceneManager.ClosePreviewScene(_scene);
        }
    }
}
