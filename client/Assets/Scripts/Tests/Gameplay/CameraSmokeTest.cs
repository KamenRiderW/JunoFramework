using System;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Camera 组：在试验场景里测镜头视角按画面区域修正、摇杆转镜头、被柱子挡住时拉近。
    /// 说明在 docs/modules/input-camera-rendering-quality.md。进试验场景（主相机挂 CinemachineBrain + CameraFit，环绕相机跟着胶囊角色），看——
    /// CameraFit 把 Brain 写进来的视角按画面区域修正、视口是画面区域；画面比设计宽高比窄时修正后的视角确实变大（竖屏模式下测试临时把竖条收窄到 2:5，
    /// 不然 Editor、电脑、浏览器上的竖条正好是设计比例，不修正也一样过）；换虚拟相机的视角、两台虚拟相机之间的过渡也修正；
    /// 没有虚拟相机在用时退回 CameraFit 自己的设计视角；Brain 被关掉时马上套回设计视角；手柄右摇杆经 GameInput 转镜头（左右、上下）；挡住玩法输入时镜头不转；
    /// 柱子挡在镜头和角色之间时镜头拉近、挡的东西拿走后回到原来的距离（Deoccluder）；角色按镜头的朝向往前走、能跳。
    /// 自己加虚拟键盘、手柄，输入设置在测试期间换成"不管焦点都收"的副本；测完回主场景、还原。
    /// 结果看 Console 里的 [CameraSmokeTest] 日志。所有平台都是 14 项 PASS。
    /// </summary>
    public class CameraSmokeTest : MonoBehaviour
    {
        const string Tag = "[CameraSmokeTest]";
        const int Checks = 14; // 进不了场景时其余各项都记 FAIL，PASS + FAIL 数不变
        const float FovTolerance = 0.05f;

        InputSettings _settingsBefore;
        bool _blockInBackgroundBefore;
        Keyboard _keyboard;
        Gamepad _gamepad;
        CancellationToken _ct;
        int _checked;

        Camera _camera;
        CameraFit _fit;
        CinemachineBrain _brain;
        CinemachineCamera _orbitCamera;
        CinemachineOrbitalFollow _orbit;
        SandboxPlayer _player;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            _ct = destroyCancellationToken;
            try
            {
                Setup();
                if (await EnterSandbox())
                {
                    BrainLensFitted();
                    await NarrowContent();
                    await LensChange();
                    await Blend();
                    await NoVirtualCamera();
                    await BrainDisabled();
                    await LookStick();
                    await BlockStopsCamera();
                    await Deoccluder();
                    await PlayerMoves();
                }
                for (int i = _checked; i < Checks; i++) Check(false, "(skipped: the sandbox scene is not set up for the camera tests)");
                await ReturnToMain();
                Debug.Log($"{Tag} DONE");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                Teardown();
                Destroy(gameObject);
            }
        }

        // ---- 准备和收尾 ----

        void Setup()
        {
            // 同 InputSmokeTest：不管焦点都收输入，切后台不挡输入；换了设置之后再加设备
            _settingsBefore = InputSystem.settings;
            var settings = ScriptableObject.Instantiate(_settingsBefore);
            settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            InputSystem.settings = settings;
            _blockInBackgroundBefore = GameInput.BlockInBackground;
            GameInput.DevSetBlockInBackground(false);
            _keyboard = InputSystem.AddDevice<Keyboard>("CameraSmokeKeyboard");
            _gamepad = InputSystem.AddDevice<Gamepad>("CameraSmokeGamepad");
        }

        void Teardown()
        {
            foreach (var device in new InputDevice[] { _keyboard, _gamepad })
                if (device != null && device.added) InputSystem.RemoveDevice(device);
            if (_settingsBefore != null) InputSystem.settings = _settingsBefore;
            GameInput.DevSetBlockInBackground(_blockInBackgroundBefore);
        }

        async UniTask<bool> EnterSandbox()
        {
            Debug.Log($"{Tag} -- EnterSandbox");
            var ui = UiManager.Instance;
            GameFlow.EnterGameplayAsync(AssetKeys.Test_Sandbox).Forget();
            bool entered = await SmokeTest.WaitUntil(Tag, () => FindObjectOfType<SandboxEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked, 30f, _ct);
            if (entered)
            {
                _camera = UiManager.FindMainCamera(FindObjectOfType<SandboxEntry>().gameObject.scene);
                _fit = _camera != null ? _camera.GetComponent<CameraFit>() : null;
                _brain = _camera != null ? _camera.GetComponent<CinemachineBrain>() : null;
                _player = FindObjectOfType<SandboxPlayer>();
                await SmokeTest.WaitFor(() => _brain != null && _brain.ActiveVirtualCamera != null, 5f, _ct);
                _orbitCamera = _brain != null ? _brain.ActiveVirtualCamera as CinemachineCamera : null;
                _orbit = _orbitCamera != null ? _orbitCamera.GetComponent<CinemachineOrbitalFollow>() : null;
            }
            bool controller = _orbitCamera != null && _orbitCamera.TryGetComponent<GameInputAxisController>(out _);
            bool ok = entered && _fit != null && _brain != null && _orbit != null && controller && _player != null && _fit.UsedBrainLens;
            Check(ok, $"the sandbox main camera has a CinemachineBrain and CameraFit; the active virtual camera '{(_orbitCamera != null ? _orbitCamera.name : "none")}' " +
                      $"orbits the player and reads GameInput (entered {entered}, brain {_brain != null}, orbit {_orbit != null}, GameInputAxisController {controller}, " +
                      $"player {_player != null}, fit uses the brain lens {_fit != null && _fit.UsedBrainLens})");
            return ok;
        }

        async UniTask ReturnToMain()
        {
            var ui = UiManager.Instance;
            if (FindObjectOfType<SandboxEntry>() == null) return;
            GameFlow.ReturnToMainAsync().Forget();
            await SmokeTest.WaitUntil(Tag, () => FindObjectOfType<SandboxEntry>() == null && FindObjectOfType<SceneEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked, 30f, _ct);
            await NextFrames(5);
        }

        // ---- CameraFit 和 Brain ----

        void BrainLensFitted()
        {
            Debug.Log($"{Tag} -- BrainLensFitted");
            float lens = _brain.State.Lens.FieldOfView;
            float expected = Fitted(lens);
            Check(Mathf.Abs(_camera.fieldOfView - expected) < FovTolerance && _camera.rect == GameScreen.ViewportRect,
                $"CameraFit corrects the brain's lens for the content rect: lens {lens:F2}° -> camera {_camera.fieldOfView:F2}° (expected {expected:F2}°, " +
                $"aspect {ContentAspect():F3}, design {GameScreen.DesignAspect:F3}); viewport {_camera.rect} is the content rect");
        }

        /// <summary>
        /// 画面比设计宽高比窄时，修正后的视角确实比镜头大：项目是竖屏模式，Editor、电脑、浏览器上的竖条正好是设计比例，
        /// 不修正也一样过上一项。临时把竖屏的最大宽高比改成 2:5（反射改 SystemSettings，GameScreen 每帧开头看到就重算），竖条变窄，看视角跟着变大，再改回。
        /// 横屏模式的项目画面铺满，没法这样收窄：只核对按画面算的结果（同上一项）。
        /// </summary>
        async UniTask NarrowContent()
        {
            Debug.Log($"{Tag} -- NarrowContent");
            if (GameScreen.Mode != ScreenMode.Portrait)
            {
                float lens0 = _brain.State.Lens.FieldOfView;
                Check(Mathf.Abs(_camera.fieldOfView - Fitted(lens0)) < FovTolerance, $"(landscape mode: the content fills the screen, nothing to narrow) camera {_camera.fieldOfView:F2}° fits the content");
                return;
            }
            var field = typeof(SystemSettings).GetField("_portraitMaxAspect", BindingFlags.Instance | BindingFlags.NonPublic);
            var before = (Vector2)field.GetValue(SystemSettings.Current);
            float aspectBefore = ContentAspect();
            bool narrowed = false, widened = false;
            float lens = 0f, seen = 0f, expected = 0f, aspect = 0f;
            field.SetValue(SystemSettings.Current, new Vector2(2f, 5f));
            try
            {
                narrowed = await SmokeTest.WaitFor(() => Mathf.Abs(ContentAspect() - 0.4f) < 0.01f, 2f, _ct);
                await NextFrames(3);
                lens = _brain.State.Lens.FieldOfView;
                seen = _camera.fieldOfView;
                expected = Fitted(lens);
                aspect = ContentAspect();
                widened = narrowed && expected > lens + 1f && Mathf.Abs(seen - expected) < FovTolerance && _camera.rect == GameScreen.ViewportRect;
            }
            finally
            {
                field.SetValue(SystemSettings.Current, before);
            }
            bool restored = await SmokeTest.WaitFor(() => Mathf.Abs(ContentAspect() - aspectBefore) < 0.001f && Mathf.Abs(_camera.fieldOfView - Fitted(_brain.State.Lens.FieldOfView)) < FovTolerance, 2f, _ct);
            Check(widened && restored,
                $"with the content narrower than the design aspect ({aspect:F3} < {GameScreen.DesignAspect:F3}) the camera widens the brain's lens {lens:F2}° to {seen:F2}° " +
                $"(expected {expected:F2}°) to keep the design view; back after the content is restored ({restored})");
        }

        async UniTask LensChange()
        {
            Debug.Log($"{Tag} -- LensChange");
            float before = _orbitCamera.Lens.FieldOfView;
            SetLensFov(_orbitCamera, 40f);
            float expected = Fitted(40f);
            bool fitted = await SmokeTest.WaitFor(() => Mathf.Abs(_camera.fieldOfView - expected) < FovTolerance, 2f, _ct);
            float seen = _camera.fieldOfView;
            SetLensFov(_orbitCamera, before);
            bool back = await SmokeTest.WaitFor(() => Mathf.Abs(_camera.fieldOfView - Fitted(before)) < FovTolerance, 2f, _ct);
            Check(fitted && back, $"changing the virtual camera's lens to 40° gives the camera {seen:F2}° (expected {expected:F2}°) and back to {before:F0}° after");
        }

        /// <summary>两台虚拟相机之间过渡时，每一帧的视角也按画面修正。</summary>
        async UniTask Blend()
        {
            Debug.Log($"{Tag} -- Blend");
            var blendBefore = _brain.DefaultBlend;
            _brain.DefaultBlend = new CinemachineBlendDefinition(CinemachineBlendDefinition.Styles.Linear, 1f);
            var go = new GameObject("CameraSmokeTest Shot");
            go.transform.SetPositionAndRotation(_camera.transform.position, _camera.transform.rotation);
            var shot = go.AddComponent<CinemachineCamera>();
            SetLensFov(shot, 20f);
            shot.Priority = _orbitCamera.Priority.Value + 10;
            bool midBlendFitted = false;
            float lens = 0f, cameraFov = 0f;
            try
            {
                bool blending = await SmokeTest.WaitFor(() => _brain.IsBlending, 2f, _ct);
                if (blending)
                {
                    // 过渡到一半左右时看（Brain 刚写完这一帧的镜头、CameraFit 刚修正过）
                    await SmokeTest.WaitFor(() => !_brain.IsBlending || _brain.ActiveBlend.BlendWeight > 0.3f, 2f, _ct);
                    await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                    lens = _brain.State.Lens.FieldOfView;
                    cameraFov = _camera.fieldOfView;
                    midBlendFitted = _brain.IsBlending && lens > 20.5f && lens < 59.5f && Mathf.Abs(cameraFov - Fitted(lens)) < FovTolerance;
                }
                await SmokeTest.WaitFor(() => !_brain.IsBlending && (_brain.ActiveVirtualCamera as UnityEngine.Object) == shot, 3f, _ct);
            }
            finally
            {
                Destroy(go);
            }
            bool backToOrbit = await SmokeTest.WaitFor(() => !_brain.IsBlending && (_brain.ActiveVirtualCamera as UnityEngine.Object) == _orbitCamera, 4f, _ct);
            _brain.DefaultBlend = blendBefore;
            Check(midBlendFitted && backToOrbit,
                $"during a blend to a 20° shot the blended lens ({lens:F2}°) is corrected too (camera {cameraFov:F2}°, expected {Fitted(lens):F2}°); back on the orbit camera after ({backToOrbit})");
        }

        async UniTask NoVirtualCamera()
        {
            Debug.Log($"{Tag} -- NoVirtualCamera");
            _orbitCamera.gameObject.SetActive(false);
            float expected = Fitted(_fit.DesignFieldOfView);
            bool own = await SmokeTest.WaitFor(() => !_fit.UsedBrainLens && Mathf.Abs(_camera.fieldOfView - expected) < FovTolerance, 2f, _ct);
            float seen = _camera.fieldOfView;
            _orbitCamera.gameObject.SetActive(true);
            bool brain = await SmokeTest.WaitFor(() => _fit.UsedBrainLens && (_brain.ActiveVirtualCamera as UnityEngine.Object) == _orbitCamera && !_brain.IsBlending, 3f, _ct);
            Check(own && brain,
                $"with no active virtual camera CameraFit uses its own design view ({seen:F2}°, expected {expected:F2}°); the brain lens again once the orbit camera is back ({brain})");
        }

        /// <summary>Brain 被关掉（拍照模式、过场）：马上套回 CameraFit 自己的设计视角，不留着 Brain 最后写的镜头。</summary>
        async UniTask BrainDisabled()
        {
            Debug.Log($"{Tag} -- BrainDisabled");
            float lensBefore = _orbitCamera.Lens.FieldOfView;
            SetLensFov(_orbitCamera, 35f); // 和设计视角明显不同，才看得出套回去了
            await SmokeTest.WaitFor(() => Mathf.Abs(_camera.fieldOfView - Fitted(35f)) < FovTolerance, 2f, _ct);
            float lensFov = _camera.fieldOfView;
            float expected = Fitted(_fit.DesignFieldOfView);
            _brain.enabled = false;
            bool own = false;
            float seen = 0f;
            try
            {
                own = await SmokeTest.WaitFor(() => !_fit.UsedBrainLens && Mathf.Abs(_camera.fieldOfView - expected) < FovTolerance, 1f, _ct);
                seen = _camera.fieldOfView;
            }
            finally
            {
                _brain.enabled = true;
                SetLensFov(_orbitCamera, lensBefore);
            }
            bool back = await SmokeTest.WaitFor(() => _fit.UsedBrainLens && Mathf.Abs(_camera.fieldOfView - Fitted(_orbitCamera.Lens.FieldOfView)) < FovTolerance, 2f, _ct);
            Check(own && back && Mathf.Abs(lensFov - expected) > 1f,
                $"switching the brain off goes back to CameraFit's own design view at once ({lensFov:F2}° from the brain -> {seen:F2}°, expected {expected:F2}°); the brain lens again once it is on ({back})");
        }

        // ---- 镜头输入 ----

        async UniTask LookStick()
        {
            Debug.Log($"{Tag} -- LookStick");
            float yaw0 = CameraYaw(), x0 = _orbit.HorizontalAxis.Value;
            Pad(new Vector2(1f, 0f));
            bool turned = await SmokeTest.WaitFor(() => Mathf.DeltaAngle(x0, _orbit.HorizontalAxis.Value) > 10f, 3f, _ct);
            await SmokeTest.WaitFor(() => false, 0.3f, _ct); // 镜头跟上（瞄准有阻尼）
            float axisDelta = Mathf.DeltaAngle(x0, _orbit.HorizontalAxis.Value), yawDelta = Mathf.DeltaAngle(yaw0, CameraYaw());
            Pad(Vector2.zero);
            await SmokeTest.WaitFor(() => GameInput.Look == Vector2.zero, 1f, _ct);
            Check(turned && yawDelta > 5f, $"the right stick pushed right turns the camera right through GameInput (Look Orbit X +{axisDelta:F1}°, camera yaw +{yawDelta:F1}°)");

            float y0 = _orbit.VerticalAxis.Value;
            Pad(new Vector2(0f, 1f));
            bool up = await SmokeTest.WaitFor(() => _orbit.VerticalAxis.Value < y0 - 3f, 3f, _ct);
            float y1 = _orbit.VerticalAxis.Value;
            Pad(Vector2.zero);
            await SmokeTest.WaitFor(() => GameInput.Look == Vector2.zero, 1f, _ct);
            var v = _orbit.VerticalAxis;
            v.Value = y0; // 放回原来的高度，后面的检查按原来的镜头
            _orbit.VerticalAxis = v;
            Check(up, $"the right stick pushed up looks up (Look Orbit Y {y0:F1}° -> {y1:F1}°, inside {_orbit.VerticalAxis.Range})");
        }

        async UniTask BlockStopsCamera()
        {
            Debug.Log($"{Tag} -- BlockStopsCamera");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            Pad(new Vector2(1f, 0f));
            await SmokeTest.WaitFor(() => GameInput.Look.x > 0f, 2f, _ct);
            var block = GameInput.Block("test: camera stops while blocked", cts.Token);
            await NextFrames(2);
            float x0 = _orbit.HorizontalAxis.Value;
            float until = Time.realtimeSinceStartup + 0.3f;
            int frames = 0;
            while (Time.realtimeSinceStartup < until || frames < 5)
            {
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                frames++;
            }
            float drift = Mathf.Abs(Mathf.DeltaAngle(x0, _orbit.HorizontalAxis.Value));
            block.Dispose();
            bool resumed = await SmokeTest.WaitFor(() => Mathf.DeltaAngle(x0, _orbit.HorizontalAxis.Value) > 2f, 2f, _ct);
            Pad(Vector2.zero);
            await SmokeTest.WaitFor(() => GameInput.Look == Vector2.zero, 1f, _ct);
            Check(drift < 0.01f && resumed, $"while gameplay input is blocked the held stick does not turn the camera (moved {drift:F3}° in {frames} frames); it turns again after ({resumed})");
        }

        // ---- 不穿墙 ----

        async UniTask Deoccluder()
        {
            Debug.Log($"{Tag} -- Deoccluder");
            var target = _orbitCamera.Follow;
            float radius = _orbit.Radius;
            bool settled = await SmokeTest.WaitFor(() => Mathf.Abs(Distance(target) - radius) < 0.3f, 3f, _ct);
            float before = Distance(target);

            // 在镜头和角色中间放一面墙（默认层，和柱子一样）
            var from = target.position;
            var to = _camera.transform.position;
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.name = "CameraSmokeTest Wall";
            wall.transform.SetPositionAndRotation(Vector3.Lerp(from, to, 0.5f), Quaternion.LookRotation(to - from));
            wall.transform.localScale = new Vector3(4f, 4f, 0.3f);
            Physics.SyncTransforms();
            float pulled = 0f;
            bool inFront = false;
            try
            {
                bool pulledIn = await SmokeTest.WaitFor(() => Distance(target) < radius * 0.6f, 2f, _ct);
                await NextFrames(2);
                pulled = Distance(target);
                inFront = pulledIn && !Physics.Linecast(target.position, _camera.transform.position, 1, QueryTriggerInteraction.Ignore);
            }
            finally
            {
                Destroy(wall);
            }
            Check(settled && inFront, $"a wall between the camera and the player pulls the camera in front of it ({before:F2} m -> {pulled:F2} m, orbit radius {radius:F1} m)");

            await NextFrames(1);
            Physics.SyncTransforms();
            bool restored = await SmokeTest.WaitFor(() => Mathf.Abs(Distance(target) - radius) < 0.1f, 4f, _ct);
            Check(restored, $"after the wall is gone the camera goes back to the orbit radius ({Distance(target):F2} m)");
        }

        // ---- 角色 ----

        async UniTask PlayerMoves()
        {
            Debug.Log($"{Tag} -- PlayerMoves");
            var start = _player.transform.position;
            var forward = Vector3.ProjectOnPlane(_camera.transform.forward, Vector3.up).normalized;
            Keys(Key.W);
            bool moved = await SmokeTest.WaitFor(() => Flat(_player.transform.position - start).magnitude > 0.5f, 3f, _ct);
            Keys();
            var delta = Flat(_player.transform.position - start);
            float along = delta.sqrMagnitude > 0f ? Vector3.Dot(delta.normalized, forward) : 0f;
            await SmokeTest.WaitFor(() => GameInput.Move == Vector2.zero, 1f, _ct);
            Check(moved && along > 0.95f, $"W moves the sandbox player along the camera's forward ({delta.magnitude:F2} m, alignment {along:F3})");

            await SmokeTest.WaitFor(() => _player.IsGrounded, 2f, _ct);
            int jumps = _player.Jumps;
            float ground = _player.transform.position.y, top = ground;
            Keys(Key.Space);
            bool rose = await SmokeTest.WaitFor(() => (top = Mathf.Max(top, _player.transform.position.y)) > ground + 0.3f, 2f, _ct);
            Keys();
            bool landed = await SmokeTest.WaitFor(() => _player.IsGrounded && _player.transform.position.y < ground + 0.05f, 3f, _ct);
            Check(rose && landed && _player.Jumps == jumps + 1, $"Space makes the player jump once (rose {top - ground:F2} m, landed {landed}, jumps {_player.Jumps - jumps})");
        }

        // ---- 工具 ----

        void Keys(params Key[] keys) => InputSystem.QueueStateEvent(_keyboard, new KeyboardState(keys));

        void Pad(Vector2 rightStick) => InputSystem.QueueStateEvent(_gamepad, new GamepadState { rightStick = rightStick });

        static void SetLensFov(CinemachineCamera camera, float fov)
        {
            var lens = camera.Lens;
            lens.FieldOfView = fov;
            camera.Lens = lens;
        }

        static float ContentAspect()
        {
            var content = GameScreen.ContentRect;
            return content.height > 0f ? content.width / content.height : 0f;
        }

        static float Fitted(float designFov) => CameraFit.FitFieldOfView(designFov, GameScreen.DesignAspect, ContentAspect());

        float CameraYaw() => _camera.transform.eulerAngles.y;

        float Distance(Transform target) => Vector3.Distance(target.position, _camera.transform.position);

        static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        async UniTask NextFrames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
        }

        void Check(bool ok, string message)
        {
            _checked++;
            SmokeTest.Check(Tag, ok, message);
        }
    }
}
