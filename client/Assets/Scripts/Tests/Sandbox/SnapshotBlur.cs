using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 截图模糊：截一帧画面、缩小几次变模糊，垫在弹窗后面；只用来验证做法，不是正式功能。
    /// **只验证做法，不是正式功能**（正式功能是弹窗上的一个开关，进游戏层待做，示例玩法做第一个要它的弹窗时做）。
    /// 一帧画完以后把屏幕截进贴图（3D 和界面一起，两种界面相机结构都一样：截的是最后的屏幕），缩小几次得到模糊效果（每次缩一半、双线性），
    /// 截出来上下颠倒的平台（SystemInfo.graphicsUVStartsAtTop）在第一次缩小时翻正。
    /// 开发者面板 "Blur Snapshot"：截一帧、模糊，铺满全屏垫在一个确认弹窗后面，点 OK 收掉（在手机、浏览器上看画面对不对）。
    /// 冒烟测试 Quality 组用 CaptureAsync 查方向和内容。
    /// </summary>
    public static class SnapshotBlur
    {
        public const string ActionLabel = "Blur Snapshot";

        /// <summary>截下来的图：Screen 是原样的整屏（已翻正），Blurred 是模糊后的小图。用完 Dispose。</summary>
        public sealed class Result : IDisposable
        {
            public RenderTexture Screen;
            public RenderTexture Blurred;

            /// <summary>截出来时是上下颠倒的（已经翻正）。</summary>
            public bool Flipped;

            public void Dispose()
            {
                if (Screen != null) RenderTexture.ReleaseTemporary(Screen);
                if (Blurred != null) RenderTexture.ReleaseTemporary(Blurred);
                Screen = Blurred = null;
            }
        }

        [GameInit(GameInitStage.Install)]
        static void Install() =>
            DevOverlay.RegisterAction(DevGroups.ScreenAndGraphics, ActionLabel, "Blurred snapshot behind a popup (prototype).", () => ShowAsync().Forget());

        /// <summary>等这一帧画完，截整屏、翻正，再缩小 downsamples 次（每次一半）得到模糊的图。runner 用来等"一帧画完"。</summary>
        public static async UniTask<Result> CaptureAsync(MonoBehaviour runner, int downsamples, CancellationToken ct)
        {
            await UniTask.WaitForEndOfFrame(runner, ct);
            int width = UnityEngine.Screen.width, height = UnityEngine.Screen.height;
            var raw = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            ScreenCapture.CaptureScreenshotIntoRenderTexture(raw);

            var result = new Result { Flipped = SystemInfo.graphicsUVStartsAtTop };
            result.Screen = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            if (result.Flipped) Graphics.Blit(raw, result.Screen, new Vector2(1f, -1f), new Vector2(0f, 1f));
            else Graphics.Blit(raw, result.Screen);
            RenderTexture.ReleaseTemporary(raw);

            var source = result.Screen;
            for (int i = 0; i < downsamples; i++)
            {
                width = Mathf.Max(1, width / 2);
                height = Mathf.Max(1, height / 2);
                var target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                target.filterMode = FilterMode.Bilinear;
                Graphics.Blit(source, target);
                if (source != result.Screen) RenderTexture.ReleaseTemporary(source);
                source = target;
            }
            result.Blurred = source != result.Screen ? source : null;
            return result;
        }

        /// <summary>把贴图读回来（小图用；测试看像素）。</summary>
        public static Texture2D ReadBack(RenderTexture texture)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = texture;
            var result = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false);
            result.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
            result.Apply();
            RenderTexture.active = previous;
            return result;
        }

        /// <summary>开发者面板：截一帧、模糊，垫在确认弹窗后面（弹窗自己的遮罩在它上面），点 OK 收掉。</summary>
        static async UniTask ShowAsync()
        {
            var ui = UiManager.Instance;
            if (ui == null) return;
            var go = new GameObject("SnapshotBlurBackground", typeof(RectTransform));
            UnityEngine.Object.DontDestroyOnLoad(go);
            Result shot = null;
            try
            {
                var runner = go.AddComponent<SnapshotBlurRunner>();
                await UniTask.Yield(); // 开发者面板收起之后再截
                await UniTask.Yield();
                shot = await CaptureAsync(runner, 3, runner.destroyCancellationToken);
                var canvas = go.AddComponent<Canvas>();
                ui.BindCanvas(canvas, UiManager.UiRenderLayer, ui.NextWindowUnderlaySorting); // 下一个进窗口栈的界面（下面的确认框）那一格的第 0 个号：垫在它下面
                var image = new GameObject("Blurred", typeof(RectTransform)).AddComponent<RawImage>();
                image.transform.SetParent(go.transform, false);
                var rect = (RectTransform)image.transform;
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                image.texture = shot.Blurred;
                image.raycastTarget = false;
                Debug.Log($"[SnapshotBlur] captured {shot.Screen.width}x{shot.Screen.height}, blurred {shot.Blurred.width}x{shot.Blurred.height}, flipped {shot.Flipped}, " +
                          $"UI camera {(ui.UsesSeparateCamera ? "separate" : "overlay")}, graphics {SystemInfo.graphicsDeviceType}");
                await ui.ConfirmAsync("Blur snapshot", $"Behind this popup: the screen blurred once ({SystemInfo.graphicsDeviceType}, flipped {shot.Flipped}).", "OK", "",
                    runner.destroyCancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                shot?.Dispose();
                UnityEngine.Object.Destroy(go);
            }
        }

        sealed class SnapshotBlurRunner : MonoBehaviour
        {
        }
    }
}
