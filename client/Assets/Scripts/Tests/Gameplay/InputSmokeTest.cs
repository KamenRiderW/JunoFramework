using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using JunoFramework.Game.Native;
using JunoFramework.Game.Quality;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using InputTouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Input 组：用模拟的键盘、手柄、鼠标、触屏发输入，看读到的动作、触屏控件和返回键对不对。
    /// 和补充，说明在 docs/modules/input-camera-rendering-quality.md。用自己加的虚拟键盘、手柄、鼠标、触屏发事件，看 GameInput 读到的值——
    /// 配置、键盘、手柄、暂停键、同一次输入更新里按下又松开（还是一次按下、记得到设备）、转镜头、挡住和放开（按着的键松开、暂停键照常、
    /// 放开后马上读到、挡住时按着的键放开后要重新按）、申请要绑生命周期、切后台、不认识的动作名只报一次、鼠标按在界面上不算攻击（含同一次更新里按下又松开）、
    /// 指针按下（鼠标、触屏；新的触摸按在界面上在 EventSystem 之前读也认得出；几根手指同时按下先给不在界面上的）、开发者按键、
    /// 打字（输入框有焦点时挡住玩法输入、暂停键、返回键和开发者按键，不开界面导航、不清选中）、界面的键盘手柄导航只在挡住时收、
    /// 单指触控（第 21 项：申请和撤销、第二根手指整段丢掉——平台的样子和完整的 TouchState 各一遍、第一根抬起后新的手指照常、切换单指多指、设备复位、整块快照）、
    /// 触屏控件（显示和隐藏、固定位置的摇杆、从摇杆上开始拖出去仍然控制、摇杆范围外的触摸转镜头、按钮、左上角拖动也转镜头、
    /// 摇杆按着时另外的手指点按钮和转镜头、单指时另外的手指不响应、界面输入模块丢掉触摸时三样照样跟着各自的手指、挡住时藏起来）、
    /// URP 渲染调试界面的快捷方式（第 23 项：默认关着；正面对照、开发者面板的按钮只建一份画布、自己关掉和打开面板时回到关着、切场景时关掉）、
    /// 返回键（Esc；能退出的平台上弹退出确认、再按关掉；安卓包上 Esc 不算返回键）；安卓包上另外测原生返回键：转发层编进包时走一遍测试钩子，
    /// 没编进包时（编译开关默认关）检查它不在。
    /// 输入设置在测试期间换成一份"不管焦点都收输入"的副本（自动化跑的时候编辑器、窗口常常不在前台），测完换回、加的设备去掉。
    /// 本机真实的鼠标、笔、触屏在测试期间关掉、测完打开（人在用电脑时它们的输入也会进来，鼠标一动界面输入模块就丢掉测试的触摸）。
    /// 从主场景跑（Run Smoke Tests 里在屏幕那一组之前）：指针那几项在主场景里找没有界面的地方点；触屏控件那几项进试验场景测
    /// （场景自己的界面盖在触屏控件上面，主界面会挡住摇杆和按钮；试验场景进来时自己打开触屏控件），测完回主场景。
    /// 打字那几项临时建一个输入框：手机上会弹出软键盘（TMP 的输入框在手机上没有软键盘就保持不住焦点），测完收起。
    /// 触摸都照平台的样子发（36 字节，TestTouches）：单指触控的过滤第一版只认完整的 56 字节，Editor 里全过、真机上不起作用。
    /// 结果看 Console 里的 [InputSmokeTest] 日志。预期的额外日志：1 条 [Input] 错误（故意按不认识的名字取动作）。
    /// PASS 数：58；安卓开发包 59（多原生返回键的测试钩子）。
    /// </summary>
    public class InputSmokeTest : MonoBehaviour
    {
        const string Tag = "[InputSmokeTest]";
        const int Frames = 30; // 等一个结果最多几帧

        InputSettings _settingsBefore;
        Keyboard _keyboard;
        Mouse _mouse;
        Gamepad _gamepad;
        Touchscreen _touch;
        CancellationToken _ct;
        int _nextTouchId = 100;
        Canvas _canvas; // 打字、导航那几项临时放输入框、按钮的画布（没有 Raycaster，不影响指针那几项）
        readonly List<InputDevice> _disabledPointers = new List<InputDevice>(); // 测试期间关掉的本机真实的指针设备
        bool _debuggerShortcutsAtStart; // URP 渲染调试界面的快捷方式在测试开始时开没开（默认关着）

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            _ct = destroyCancellationToken;
            var modeBefore = GameInput.TouchControlsMode;
            bool blockInBackgroundBefore = GameInput.BlockInBackground;
            var singleTouchBefore = GameInput.DevSingleTouch;
            TouchControlsPanel panel = null;
            try
            {
                GameInput.DevSetSingleTouch(null); // 开发者面板上强制过的话先放开：测试用申请切单指
                Setup();
                await ConfigLoaded();
                await KeyboardMove();
                await KeyboardJump();
                await GamepadStick();
                await GamepadButtons();
                await SameUpdateTap();
                await PauseKey();
                await LookMouse();
                await LookStick();
                await BlockAndRelease();
                await HeldKeyAcrossBlock();
                BlockLifetime();
                BlockNeedsLifetime();
                await Background();
                UnknownActionReportsOnce();
                await Pointers();
                await DeveloperKey();
                await Typing();
                await Navigation();
                await RenderingDebuggerShortcuts();
                await SingleTouch();
                panel = await TouchControls();
                await BackKey();
#if UNITY_ANDROID && !UNITY_EDITOR
                await NativeBackKeyHook();
#endif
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
                if (panel != null && !panel.IsClosed) panel.Close();
                GameInput.TouchControlsMode = modeBefore;
                GameInput.DevSetBlockInBackground(blockInBackgroundBefore);
                GameInput.DevSetSingleTouch(singleTouchBefore);
                if (_canvas != null) Destroy(_canvas.gameObject);
                Teardown();
                Destroy(gameObject);
            }
        }

        // ---- 准备和收尾 ----

        void Setup()
        {
            // 不管焦点都收输入（这两个一起设时 Input System 认为"不管焦点"）；在换了设置之后加设备，免得被当成后台时加的设备关掉
            _settingsBefore = InputSystem.settings;
            var settings = ScriptableObject.Instantiate(_settingsBefore);
            settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            InputSystem.settings = settings;
            GameInput.DevSetBlockInBackground(false);
            DisableRealPointers();
            // URP 的渲染调试界面（Rendering Debugger）开着快捷方式时三根手指同时点两下就打开（EnhancedTouch 的触摸数是 3、每个的 tapCount 是 2），
            // 触屏控件那几项三根手指在同样的位置点过几次，会切出它、盖住摇杆。快捷方式默认关着（RenderingDebugger）：
            // 记下开始时的状态（RenderingDebuggerShortcuts 查），兜底再关一次；测完不还原
            _debuggerShortcutsAtStart = RenderingDebugger.ShortcutsEnabled;
            RenderingDebugger.DevClose();
            _keyboard = InputSystem.AddDevice<Keyboard>("InputSmokeKeyboard");
            _mouse = InputSystem.AddDevice<Mouse>("InputSmokeMouse");
            _gamepad = InputSystem.AddDevice<Gamepad>("InputSmokeGamepad");
            _touch = InputSystem.AddDevice<Touchscreen>("InputSmokeTouchscreen");
        }

        void Teardown()
        {
            foreach (var device in new InputDevice[] { _keyboard, _mouse, _gamepad, _touch })
                if (device != null && device.added) InputSystem.RemoveDevice(device);
            RestoreRealPointers();
            RenderingDebugger.DevClose();
            if (_settingsBefore != null) InputSystem.settings = _settingsBefore;
        }

        /// <summary>中途停 Play 时 Start 的 finally 不一定跑到：关掉的本机设备在这里也打开。</summary>
        void OnDestroy() => RestoreRealPointers();

        /// <summary>
        /// 关掉本机真实的鼠标、笔、触屏：输入设置换成了"不管焦点都收"，人在用电脑时它们的输入也进游戏，
        /// 鼠标一动界面输入模块就把测试的触摸指针去掉，转镜头那几项会被打断。只关原来开着的（触摸模拟这类本来就会关掉鼠标）。
        /// </summary>
        void DisableRealPointers()
        {
            foreach (var device in InputSystem.devices)
                if (device.native && device.enabled && device is UnityEngine.InputSystem.Pointer) _disabledPointers.Add(device);
            foreach (var device in _disabledPointers) InputSystem.DisableDevice(device);
        }

        void RestoreRealPointers()
        {
            foreach (var device in _disabledPointers)
                if (device.added && !device.enabled) InputSystem.EnableDevice(device);
            _disabledPointers.Clear();
        }

        // ---- 键盘、手柄 ----

        async UniTask ConfigLoaded()
        {
            Debug.Log($"{Tag} -- ConfigLoaded");
            bool all = GameInput.HasAction(GameInputActions.Move) && GameInput.HasAction(GameInputActions.Look) && GameInput.HasAction(GameInputActions.Jump)
                       && GameInput.HasAction(GameInputActions.Attack) && GameInput.HasAction(GameInputActions.Interact) && GameInput.HasAction(GameInputActions.Pause);
            bool free = await SmokeTest.WaitFor(() => !GameInput.IsBlocked, 3f, _ct); // 前面的组留下的窗口、Loading 关掉以后
            Check(GameInput.IsReady && all && free,
                $"the input config is loaded with the framework actions and nothing blocks input ({GameInput.Config?.name}; {GameInput.BlockCount} block request(s))");
        }

        async UniTask KeyboardMove()
        {
            Debug.Log($"{Tag} -- KeyboardMove");
            Keys(Key.W);
            bool forward = await Seen(() => Near(GameInput.Move, new Vector2(0f, 1f)));
            Keys();
            bool stopped = await Seen(() => GameInput.Move == Vector2.zero);
            Check(forward && stopped, $"W moves forward (Move = (0, 1)) and releasing stops (Move = {GameInput.Move})");
        }

        async UniTask KeyboardJump()
        {
            Debug.Log($"{Tag} -- KeyboardJump");
            Keys(Key.Space);
            bool pressed = await Seen(() => GameInput.JumpPressed);
            bool held = GameInput.JumpHeld;
            Keys();
            bool released = await Seen(() => !GameInput.JumpHeld);
            Check(pressed && held && released, $"Space: JumpPressed for a frame, JumpHeld while held, not held after release ({pressed}, {held}, {released})");
        }

        async UniTask GamepadStick()
        {
            Debug.Log($"{Tag} -- GamepadStick");
            Pad(new GamepadState { leftStick = new Vector2(0.8f, 0f) });
            bool right = await Seen(() => GameInput.Move.x > 0.5f && Mathf.Abs(GameInput.Move.y) < 0.01f);
            Vector2 value = GameInput.Move;
            Pad(new GamepadState());
            bool stopped = await Seen(() => GameInput.Move == Vector2.zero);
            Check(right && stopped, $"the gamepad left stick moves (Move = {value}) and centering stops");
        }

        async UniTask GamepadButtons()
        {
            Debug.Log($"{Tag} -- GamepadButtons");
            bool jump = await Tap(() => Pad(new GamepadState().WithButton(GamepadButton.South)), () => Pad(new GamepadState()), () => GameInput.JumpPressed);
            bool attack = await Tap(() => Pad(new GamepadState().WithButton(GamepadButton.West)), () => Pad(new GamepadState()), () => GameInput.AttackPressed);
            bool interact = await Tap(() => Pad(new GamepadState().WithButton(GamepadButton.North)), () => Pad(new GamepadState()), () => GameInput.InteractPressed);
            bool device = GameInput.LastDeviceName == _gamepad.displayName;
            Check(jump && attack && interact && device,
                $"gamepad South / West / North press Jump / Attack / Interact ({jump}, {attack}, {interact}); last device '{GameInput.LastDeviceName}'");
        }

        /// <summary>同一次输入更新里按下又松开（笔记本触控板轻点、低帧率时快点）：还是一次按下，最近用的设备也记得到。</summary>
        async UniTask SameUpdateTap()
        {
            Debug.Log($"{Tag} -- SameUpdateTap");
            string before = GameInput.LastDeviceName; // 上一项用的是手柄
            Keys(Key.Space);
            Keys();
            bool jump = await Seen(() => GameInput.JumpPressed);
            await NextFrames(2);
            Check(jump && GameInput.LastDeviceName == _keyboard.displayName && before != _keyboard.displayName,
                $"Space pressed and released within one input update is a Jump and records the keyboard as the last device ({jump}, '{before}' -> '{GameInput.LastDeviceName}')");
        }

        async UniTask PauseKey()
        {
            Debug.Log($"{Tag} -- PauseKey");
            bool key = await Tap(() => Keys(Key.P), () => Keys(), () => GameInput.PausePressed);
            bool start = await Tap(() => Pad(new GamepadState().WithButton(GamepadButton.Start)), () => Pad(new GamepadState()), () => GameInput.PausePressed);
            Check(key && start, $"P and the gamepad Start press Pause ({key}, {start})");
        }

        async UniTask LookMouse()
        {
            Debug.Log($"{Tag} -- LookMouse");
            var at = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            MouseAt(at, Vector2.zero, false);
            await NextFrames(2);
            Vector2 look = Vector2.zero;
            bool turned = false;
            for (int i = 0; i < 5 && !turned; i++)
            {
                MouseAt(at, new Vector2(40f, 0f), false);
                turned = await Seen(() => (look = GameInput.Look).x > 0f, 3);
            }
            MouseAt(at, Vector2.zero, false);
            await NextFrames(2);
            Check(turned, $"moving the mouse turns the camera (Look = {look} degrees)");
        }

        async UniTask LookStick()
        {
            Debug.Log($"{Tag} -- LookStick");
            Vector2 look = Vector2.zero;
            Pad(new GamepadState { rightStick = new Vector2(1f, 0f) });
            bool turned = await Seen(() => (look = GameInput.Look).x > 0f);
            Pad(new GamepadState());
            bool stopped = await Seen(() => GameInput.Look == Vector2.zero);
            Check(turned && stopped, $"the gamepad right stick turns (Look = {look} degrees this frame) and centering stops");
        }

        // ---- 挡住 ----

        async UniTask BlockAndRelease()
        {
            Debug.Log($"{Tag} -- BlockAndRelease");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            Keys(Key.W);
            await Seen(() => GameInput.Move.y > 0.9f);
            var block = GameInput.Block("test: block gameplay input", cts.Token);
            bool released = await Seen(() => GameInput.Move == Vector2.zero);
            bool blocked = GameInput.IsBlocked && GameInput.BlockCount == 1;
            bool jumpIgnored = !await Tap(() => Keys(Key.W, Key.Space), () => Keys(Key.W), () => GameInput.JumpPressed, 6);
            Check(blocked && released && jumpIgnored, $"blocking releases the held W (Move = {GameInput.Move}) and ignores Jump; one request ({GameInput.BlockCount})");

            bool pause = await Tap(() => Keys(Key.W, Key.P), () => Keys(Key.W), () => GameInput.PausePressed);
            Check(pause, "the pause key still works while gameplay input is blocked (unblocked action)");

            block.Dispose();
            block.Dispose(); // 重复 Dispose 没影响
            bool resumed = await Seen(() => Near(GameInput.Move, new Vector2(0f, 1f)));
            Keys();
            await Seen(() => GameInput.Move == Vector2.zero);
            Check(resumed && !GameInput.IsBlocked && GameInput.BlockCount == 0, "after the block is released the still-held W moves again without pressing it again");
        }

        /// <summary>挡住时按着的键：放开挡住以后还按着，不算一次按下；松开再按才算。</summary>
        async UniTask HeldKeyAcrossBlock()
        {
            Debug.Log($"{Tag} -- HeldKeyAcrossBlock");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            Keys(Key.Space);
            bool pressed = await Seen(() => GameInput.JumpPressed);
            var block = GameInput.Block("test: a key held across a block", cts.Token);
            bool releasedByBlock = await Seen(() => !GameInput.JumpHeld);
            block.Dispose();
            bool heldAfter = false;
            bool pressedAfter = await Seen(() =>
            {
                heldAfter |= GameInput.JumpHeld;
                return GameInput.JumpPressed;
            }, 6);
            Keys();
            await NextFrames(2);
            bool again = await Tap(() => Keys(Key.Space), () => Keys(), () => GameInput.JumpPressed);
            Check(pressed && releasedByBlock && !pressedAfter && again,
                $"Space held across a block is not a Jump after the block is released (pressed {pressedAfter}, held {heldAfter}); pressing it again is ({again})");
        }

        static void BlockLifetime()
        {
            Debug.Log($"{Tag} -- BlockLifetime");
            using var cts = new CancellationTokenSource();
            GameInput.Block("test: bound to a lifetime", cts.Token);
            bool blocked = GameInput.IsBlocked;
            cts.Cancel();
            Check(blocked && !GameInput.IsBlocked && GameInput.BlockCount == 0, "a block bound to a lifetime is released when the lifetime ends");
        }

        static void BlockNeedsLifetime()
        {
            Debug.Log($"{Tag} -- BlockNeedsLifetime");
            bool threw = false;
            try
            {
                GameInput.Block("test: no lifetime", CancellationToken.None);
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Check(threw && GameInput.BlockCount == 0, "a block without a lifetime is rejected (ArgumentException)");
        }

        async UniTask Background()
        {
            Debug.Log($"{Tag} -- Background");
            var method = typeof(GameInput).GetMethod("SetBackground", BindingFlags.Static | BindingFlags.NonPublic);
            GameInput.DevSetBlockInBackground(true);
            method?.Invoke(null, new object[] { true, _ct });
            bool blocked = GameInput.IsBlocked;
            method?.Invoke(null, new object[] { false, _ct });
            bool back = !GameInput.IsBlocked;
            GameInput.DevSetBlockInBackground(false);
            method?.Invoke(null, new object[] { true, _ct });
            bool notWhenOff = !GameInput.IsBlocked;
            method?.Invoke(null, new object[] { false, _ct });
            await NextFrames(1);
            Check(method != null && blocked && back && notWhenOff, $"going to the background blocks input and coming back releases it; not when BlockInBackground is off ({blocked}, {back}, {notWhenOff})");
        }

        static void UnknownActionReportsOnce()
        {
            Debug.Log($"{Tag} -- UnknownActionReportsOnce");
            const string name = "InputSmokeNoSuchAction";
            bool first = GameInput.WasPressed(name) || GameInput.IsHeld(name);
            bool second = GameInput.WasPressed(name) || GameInput.ReadFloat(name) != 0f || GameInput.ReadVector2(name) != Vector2.zero;
            Check(!first && !second && !GameInput.HasAction(name), "an unknown action name reads as zero and is reported once (one [Input] error expected)");
        }

        // ---- 指针、开发者按键 ----

        async UniTask Pointers()
        {
            Debug.Log($"{Tag} -- Pointers");
            var free = FindPoint(over: false);
            var overUi = FindPoint(over: true);
            if (free == null || overUi == null)
            {
                Check(false, $"found a point with no UI ({free}) and a point over UI ({overUi}) on screen {Screen.width}x{Screen.height}");
                for (int i = 0; i < 6; i++) Check(false, "(skipped: no points to press)");
                return;
            }
            Debug.Log($"{Tag} pressing at {free.Value} (no UI) and {overUi.Value} (over '{TopHitName(overUi.Value)}')");

            // 鼠标在空地方按下：算指针按下、算攻击
            Vector2 position = default;
            bool over = true, attack = false;
            MouseAt(free.Value, Vector2.zero, false);
            await NextFrames(2);
            MouseAt(free.Value, Vector2.zero, true);
            bool down = await Seen(() =>
            {
                attack |= GameInput.AttackPressed;
                return GameInput.TryGetPointerDown(out position, out over);
            });
            attack |= GameInput.AttackPressed;
            MouseAt(free.Value, Vector2.zero, false);
            await NextFrames(2);
            Check(down && !over && attack && (position - free.Value).magnitude < 2f,
                $"a mouse press on a spot without UI is a pointer down at {position} (not over UI) and an Attack ({attack})");

            // 鼠标按在界面上：指针按下照报（带"在界面上"），但不算攻击
            bool attackOverUi = false;
            over = false;
            MouseAt(overUi.Value, Vector2.zero, false);
            await NextFrames(2);
            MouseAt(overUi.Value, Vector2.zero, true);
            bool downOverUi = await Seen(() =>
            {
                attackOverUi |= GameInput.AttackPressed;
                return GameInput.TryGetPointerDown(out _, out over);
            });
            await NextFrames(2);
            attackOverUi |= GameInput.AttackPressed;
            MouseAt(overUi.Value, Vector2.zero, false);
            await NextFrames(2);
            Check(downOverUi && over && !attackOverUi, $"a mouse press over UI is a pointer down over UI and not an Attack ({downOverUi}, {over}, {attackOverUi})" +
                                                       (downOverUi && over && !attackOverUi ? "" : "; " + UiInputState()));

            // 同一次输入更新里按下又松开（触控板轻点）：在界面上还是不算攻击，在空地方算、记得到鼠标
            bool quickOverDown = false, quickOverUi = false, quickOverAttack = false;
            MouseAt(overUi.Value, Vector2.zero, false);
            await NextFrames(2);
            MouseAt(overUi.Value, Vector2.zero, true);
            MouseAt(overUi.Value, Vector2.zero, false);
            await Seen(() =>
            {
                quickOverAttack |= GameInput.AttackPressed;
                if (GameInput.TryGetPointerDown(out _, out bool o))
                {
                    quickOverDown = true;
                    quickOverUi = o;
                }
                return false;
            }, 6);
            Check(quickOverDown && quickOverUi && !quickOverAttack,
                $"a mouse press and release within one input update over UI is a pointer down over UI and not an Attack ({quickOverDown}, {quickOverUi}, {quickOverAttack})");

            string deviceBefore = GameInput.LastDeviceName;
            bool quickAttack = false;
            MouseAt(free.Value, Vector2.zero, false);
            await NextFrames(2);
            MouseAt(free.Value, Vector2.zero, true);
            MouseAt(free.Value, Vector2.zero, false);
            await Seen(() =>
            {
                quickAttack |= GameInput.AttackPressed;
                return false;
            }, 6);
            Check(quickAttack && GameInput.LastDeviceName == _mouse.displayName,
                $"a mouse press and release within one input update on a spot without UI is an Attack ({quickAttack}) and records the mouse ('{deviceBefore}' -> '{GameInput.LastDeviceName}')");

            // 触屏按下：指针按下（触屏优先）
            int id = _nextTouchId++;
            Vector2 touchPosition = default;
            TouchAt(id, InputTouchPhase.Began, free.Value);
            bool touchDown = await Seen(() => GameInput.TryGetPointerDown(out touchPosition, out _));
            TouchAt(id, InputTouchPhase.Ended, free.Value);
            await NextFrames(3);
            Check(touchDown && (touchPosition - free.Value).magnitude < 2f, $"a touch is a pointer down at {touchPosition}");

            // 新的触摸按在界面上：在 EventSystem 这一帧处理之前读（探针的执行顺序在它前面）也认得出
            var probe = gameObject.AddComponent<InputSmokeProbe>();
            try
            {
                int uid = _nextTouchId++;
                TouchAt(uid, InputTouchPhase.Began, overUi.Value);
                bool probed = await Seen(() => probe.Down);
                bool probedOver = probe.OverUi;
                TouchAt(uid, InputTouchPhase.Ended, overUi.Value);
                await NextFrames(3);
                Check(probed && probedOver, $"a new touch over UI is a pointer down over UI even when read before the EventSystem runs ({probed}, {probedOver})");

                // 两根手指同时按下，第一根在界面上：给不在界面上的那根
                probe.Clear();
                int a = _nextTouchId++, b = _nextTouchId++;
                TouchAt(a, InputTouchPhase.Began, overUi.Value);
                TouchAt(b, InputTouchPhase.Began, free.Value);
                bool both = await Seen(() => probe.Down);
                Vector2 chosen = probe.Position;
                bool chosenOver = probe.OverUi;
                TouchAt(a, InputTouchPhase.Ended, overUi.Value);
                TouchAt(b, InputTouchPhase.Ended, free.Value);
                await NextFrames(3);
                Check(both && !chosenOver && (chosen - free.Value).magnitude < 2f,
                    $"two touches starting together, the first over UI: the one not over UI is reported ({chosen}, over UI {chosenOver})");
            }
            finally
            {
                Destroy(probe);
            }
        }

        async UniTask DeveloperKey()
        {
            Debug.Log($"{Tag} -- DeveloperKey");
            bool firstAsk = GameInput.KeyPressed(Key.F2); // 第一次问时才开始监听，这一帧总是 false
            await NextFrames(1);
            bool pressed = await Tap(() => Keys(Key.F2), () => Keys(), () => GameInput.KeyPressed(Key.F2));
            Check(!firstAsk && pressed, "KeyPressed(F2) starts listening on the first ask and then reports the press");
        }

        // ---- URP 的渲染调试界面----

        const string DebugCanvasName = "[Debug Canvas]";
        const string DebugUpdaterName = "[Debug Updater]";

        /// <summary>
        /// URP 渲染调试界面的三个快捷方式默认关着（RenderingDebugger）。先做正面对照：开着快捷方式时，测试的键盘 Ctrl + Backspace、手柄 R3 + L3、
        /// 触屏三根手指点两下各能切出它；默认关着时同样的三个操作都切不出来，也没有 [Debug Updater]。开发者面板的按钮（DevOpen）连点两次只有一份调试画布；
        /// 用它自己的快捷方式关掉、打开开发者面板，都回到关着。切场景时关掉在触屏控件那几项里查（那里进试验场景）。
        /// </summary>
        async UniTask RenderingDebuggerShortcuts()
        {
            Debug.Log($"{Tag} -- RenderingDebuggerShortcuts");
            Check(!_debuggerShortcutsAtStart && !RenderingDebugger.IsOpen && GameObject.Find(DebugUpdaterName) == null,
                "URP's Rendering Debugger shortcuts are off by default (no [Debug Updater])");

            bool keyboard = await DebuggerOpensWith(KeyboardShortcut, true);
            Check(keyboard, "positive control: with its shortcuts on, Ctrl + Backspace on the test keyboard opens the Rendering Debugger");
            bool gamepad = await DebuggerOpensWith(GamepadShortcut, true);
            Check(gamepad, "positive control: with its shortcuts on, R3 + L3 on the test gamepad opens it");
            bool touch = await DebuggerOpensWith(ThreeFingerDoubleTap, true);
            Check(touch, "positive control: with its shortcuts on, a three-finger double tap on the test touchscreen opens it" + (touch ? "" : $" ({_tapTrace})"));

            bool k = await DebuggerOpensWith(KeyboardShortcut, false);
            bool g = await DebuggerOpensWith(GamepadShortcut, false);
            bool t = await DebuggerOpensWith(ThreeFingerDoubleTap, false);
            Check(!k && !g && !t && !RenderingDebugger.ShortcutsEnabled && GameObject.Find(DebugUpdaterName) == null,
                $"with the shortcuts off (the default) none of the three opens it (keyboard {k}, gamepad {g}, touch {t}), and there is no [Debug Updater]");

            // 开发者面板的按钮：连点两次只有一份调试画布（displayRuntimeUI 每设一次 true 都新建一份）
            RenderingDebugger.DevOpen();
            RenderingDebugger.DevOpen();
            int canvases = CountDebugCanvases();
            Check(RenderingDebugger.IsOpen && RenderingDebugger.ShortcutsEnabled && canvases == 1,
                $"opening it twice (the panel button) makes one debug canvas ({canvases}) and turns its own shortcuts on");

            await NextFrames(2);
            await KeyboardShortcut();
            Check(!RenderingDebugger.IsOpen && !RenderingDebugger.ShortcutsEnabled && GameObject.Find(DebugUpdaterName) == null,
                "closing it with its own shortcut turns the shortcuts off again (no [Debug Updater])");

            // 调试画布排在开发者面板上面：打开面板时关掉它
            RenderingDebugger.DevOpen();
            var overlay = DevOverlay.Instance;
            overlay.OpenPanel();
            bool closedByPanel = !RenderingDebugger.IsOpen && !RenderingDebugger.ShortcutsEnabled;
            overlay.ClosePanel();
            await NextFrames(2);
            Check(closedByPanel && CountDebugCanvases() == 0, "opening the developer panel closes the Rendering Debugger (it would cover the panel)");
        }

        /// <summary>开（shortcutsOn）或不开它的快捷方式，做一遍 gesture，看调试界面切出来没有；做完回到默认的关着。</summary>
        async UniTask<bool> DebuggerOpensWith(Func<UniTask> gesture, bool shortcutsOn)
        {
            RenderingDebugger.DevClose();
            if (shortcutsOn) RenderingDebugger.DevEnableShortcutsForTest();
            await NextFrames(2);
            await gesture();
            bool opened = RenderingDebugger.IsOpen;
            RenderingDebugger.DevClose();
            await NextFrames(2);
            return opened;
        }

        /// <summary>测试键盘上按住左 Ctrl 再按 Backspace，松开。</summary>
        async UniTask KeyboardShortcut()
        {
            Keys(Key.LeftCtrl);
            await NextFrames(2);
            Keys(Key.LeftCtrl, Key.Backspace);
            await NextFrames(3);
            Keys();
            await NextFrames(2);
        }

        /// <summary>测试手柄上按住右摇杆再按左摇杆，松开。</summary>
        async UniTask GamepadShortcut()
        {
            Pad(new GamepadState().WithButton(GamepadButton.RightStick));
            await NextFrames(2);
            Pad(new GamepadState().WithButton(GamepadButton.RightStick).WithButton(GamepadButton.LeftStick));
            await NextFrames(3);
            Pad(new GamepadState());
            await NextFrames(2);
        }

        string _tapTrace = "";

        /// <summary>
        /// 测试触屏上三根手指同时点两下（按下、下一帧抬起，两遍），点在没有界面的地方，三根手指挨着。
        /// 触屏的每个槽位接着数点击次数，最后一次点击后 tapTime + multiTapDelayTime（约 0.95 秒）才清零：Editor 里一帧只有几毫秒，前面几项刚点过的槽位
        /// 还带着点击次数，两下以后不是正好 2。先等清零（按真实时间），失败时 _tapTrace 里是每一步各槽位的点击次数。
        /// </summary>
        async UniTask ThreeFingerDoubleTap()
        {
            var settings = InputSystem.settings;
            await UniTask.Delay(TimeSpan.FromSeconds(settings.defaultTapTime + settings.multiTapDelayTime + 0.1f), DelayType.Realtime, cancellationToken: _ct);
            var at = FindPoint(false) ?? FindPoint(true) ?? new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            var trace = new List<string> { $"at {at}, pressed {TestTouches.PressedCount(_touch)}, taps {SlotTaps()}" };
            for (int round = 0; round < 2; round++)
            {
                int first = _nextTouchId;
                _nextTouchId += 3;
                for (int i = 0; i < 3; i++) TouchAt(first + i, InputTouchPhase.Began, at + new Vector2(i * 6f, 0f));
                await NextFrames(1);
                trace.Add($"down {SlotTaps()}");
                for (int i = 0; i < 3; i++) TouchAt(first + i, InputTouchPhase.Ended, at + new Vector2(i * 6f, 0f));
                await NextFrames(1);
                trace.Add($"up {SlotTaps()} open {RenderingDebugger.IsOpen}");
            }
            await NextFrames(2);
            _tapTrace = string.Join("; ", trace);
        }

        /// <summary>测试触屏前四个槽位的点击次数（诊断用）。</summary>
        string SlotTaps()
        {
            var parts = new List<string>();
            for (int i = 0; i < 4 && i < _touch.touches.Count; i++) parts.Add(_touch.touches[i].tapCount.ReadValue().ToString());
            return string.Join("/", parts);
        }

        /// <summary>场景里的调试画布有几份（它建在当时的场景的根上）。</summary>
        static int CountDebugCanvases()
        {
            int count = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
                foreach (var root in SceneManager.GetSceneAt(i).GetRootGameObjects())
                    if (root.name == DebugCanvasName) count++;
            return count;
        }

        // ---- 打字、界面导航（C2）----

        /// <summary>
        /// 输入框有焦点时挡住玩法输入、暂停键、返回键、开发者按键；不开界面导航、不清选中。虚拟键盘的按键不会打进输入框
        /// （输入框读的是 IMGUI 的事件），所以按了以后它还是有焦点，最后用 DeactivateInputField 结束编辑。
        /// </summary>
        async UniTask Typing()
        {
            Debug.Log($"{Tag} -- Typing");
            var font = FindObjectOfType<TextMeshProUGUI>()?.font;
            if (font == null)
            {
                Check(false, "found a TMP font for the test input field (from a text in the main scene)");
                for (int i = 0; i < 3; i++) Check(false, "(skipped: no input field)");
                return;
            }
            var field = CreateTextField(font);
            var eventSystem = EventSystem.current;
            try
            {
                field.ActivateInputField();
                bool typing = await Seen(() => GameInput.IsTyping, 60); // 手机上要等软键盘弹出
                Check(typing && GameInput.IsBlocked && GameInput.BlockCount == 0,
                    $"a focused text input field is typing: gameplay input is blocked without a block request ({typing}, {GameInput.IsBlocked}, {GameInput.BlockCount})");

                bool pause = await Tap(() => Keys(Key.P), () => Keys(), () => GameInput.PausePressed, 6);
                bool back = await Tap(() => Keys(Key.Escape), () => Keys(), () => GameInput.BackPressed, 6);
                bool devKey = await Tap(() => Keys(Key.F2), () => Keys(), () => GameInput.KeyPressed(Key.F2), 6);
                bool move = await Tap(() => Keys(Key.W), () => Keys(), () => GameInput.Move != Vector2.zero, 6);
                bool stillTyping = GameInput.IsTyping;
                bool navigation = PersistentEventSystem.NavigationEnabled;
                bool selected = eventSystem != null && eventSystem.currentSelectedGameObject == field.gameObject;
                Check(!pause && !back && !devKey && !move && stillTyping,
                    $"while typing, P (pause), Esc (back), F2 (developer key) and W (move) do nothing ({pause}, {back}, {devKey}, {move}; still typing {stillTyping})");
                Check(!navigation && selected, $"typing does not turn on UI navigation or clear the selection (navigation {navigation}, field selected {selected})");

                field.DeactivateInputField();
                bool ended = await Seen(() => !GameInput.IsTyping && !GameInput.IsBlocked);
                await NextFrames(2);
                bool pauseAgain = await Tap(() => Keys(Key.P), () => Keys(), () => GameInput.PausePressed);
                Check(ended && pauseAgain, $"after editing ends gameplay input is free and P is Pause again ({ended}, {pauseAgain})");
            }
            finally
            {
                if (eventSystem != null && eventSystem.currentSelectedGameObject == field.gameObject) eventSystem.SetSelectedGameObject(null);
                Destroy(field.gameObject);
            }
        }

        /// <summary>界面的键盘、手柄导航和确认：玩法输入没挡住时不收（选中的按钮按手柄 South 不会被点），挡住时收、打开时清掉选中。</summary>
        async UniTask Navigation()
        {
            Debug.Log($"{Tag} -- Navigation");
            var eventSystem = EventSystem.current;
            var go = new GameObject("InputSmokeButton", typeof(RectTransform));
            go.transform.SetParent(TestCanvas().transform, false);
            var button = go.AddComponent<Button>();
            int clicks = 0;
            button.onClick.AddListener(() => clicks++);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            IDisposable block = null;
            try
            {
                bool offWhilePlaying = !PersistentEventSystem.NavigationEnabled;
                eventSystem.SetSelectedGameObject(go);
                await Tap(() => Pad(new GamepadState().WithButton(GamepadButton.South)), () => Pad(new GamepadState()), () => clicks > 0, 6);
                int clicksWhilePlaying = clicks;
                Check(offWhilePlaying && clicksWhilePlaying == 0,
                    $"while gameplay input is not blocked, UI navigation and submit are off: the gamepad South does not click the selected button (off {offWhilePlaying}, clicks {clicksWhilePlaying})");

                block = GameInput.Block("test: UI navigation while blocked", cts.Token);
                bool on = await Seen(() => PersistentEventSystem.NavigationEnabled);
                bool cleared = eventSystem.currentSelectedGameObject == null;
                eventSystem.SetSelectedGameObject(go);
                bool clicked = await Tap(() => Pad(new GamepadState().WithButton(GamepadButton.South)), () => Pad(new GamepadState()), () => clicks > clicksWhilePlaying);
                block.Dispose();
                block = null;
                bool offAgain = await Seen(() => !PersistentEventSystem.NavigationEnabled);
                Check(on && cleared && clicked && offAgain,
                    $"while blocked, UI navigation and submit are on (the selection from before is cleared, South clicks the selected button) and off again after ({on}, {cleared}, {clicked}, {offAgain})");
            }
            finally
            {
                block?.Dispose();
                if (eventSystem != null && eventSystem.currentSelectedGameObject == go) eventSystem.SetSelectedGameObject(null);
                Destroy(go);
            }
        }

        /// <summary>临时的画布（叠在最上面、没有 Raycaster：不挡指针那几项的射线检测），测完删掉。</summary>
        Canvas TestCanvas()
        {
            if (_canvas != null) return _canvas;
            var go = new GameObject("InputSmokeCanvas");
            go.transform.SetParent(transform, false);
            _canvas = go.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            return _canvas;
        }

        /// <summary>
        /// 建一个最简单的 TMP 输入框（照 TMP_DefaultControls 的结构：文字区 + 文字）。先关着建、设好字体再打开：项目的 TMP 设置没有默认字体，
        /// 文字组件开着的时候没字体会打警告。
        /// </summary>
        TMP_InputField CreateTextField(TMP_FontAsset font)
        {
            var root = new GameObject("InputSmokeTextField", typeof(RectTransform));
            root.SetActive(false);
            root.transform.SetParent(TestCanvas().transform, false);
            var area = new GameObject("Text Area", typeof(RectTransform));
            area.transform.SetParent(root.transform, false);
            area.AddComponent<RectMask2D>();
            var textGo = new GameObject("Text", typeof(RectTransform));
            textGo.transform.SetParent(area.transform, false);
            var text = textGo.AddComponent<TextMeshProUGUI>();
            text.font = font;
            var field = root.AddComponent<TMP_InputField>();
            field.textViewport = (RectTransform)area.transform;
            field.textComponent = text;
            root.SetActive(true);
            return field;
        }

        // ---- 单指触控 ----

        /// <summary>
        /// 单指触控在设备这一层看：申请和撤销；第二根手指从按下到抬起整段丢掉、第一根照常（平台的样子 36 字节、完整的 TouchState 各一遍）；
        /// 第一根抬起后新的手指照常、同一个编号再按下重新判断；切换单指 / 多指时按着的手指照常结束、正在丢的照样丢完；设备复位后新的手指照常；
        /// 整块触屏的快照不当成手指。在主场景没有界面的地方按（不会点开入口）；触屏控件上的那一项在 TouchControls 里，主界面入口的那一项在 Ui 组。
        /// </summary>
        async UniTask SingleTouch()
        {
            Debug.Log($"{Tag} -- SingleTouch");
            var p = FindPoint(false) ?? new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            var step = new Vector2(6f, 4f);

            // 申请：默认多指（配置开着多指），申请时单指、开发者面板看得到；Dispose、生命周期结束都撤销；不绑生命周期的拒绝
            bool multiByDefault = !GameInput.IsSingleTouch;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct))
            {
                var request = GameInput.RequireSingleTouch("test: single touch", cts.Token);
                string describe = GameInput.Describe();
                bool single = GameInput.IsSingleTouch && describe.Contains("Touch: single") && describe.Contains("test: single touch");
                request.Dispose();
                bool offByDispose = !GameInput.IsSingleTouch;
                GameInput.RequireSingleTouch("test: single touch until cancelled", cts.Token);
                bool onAgain = GameInput.IsSingleTouch;
                cts.Cancel();
                bool offByLifetime = !GameInput.IsSingleTouch;
                bool threw = false;
                try
                {
                    GameInput.RequireSingleTouch("test: no lifetime", CancellationToken.None);
                }
                catch (ArgumentException)
                {
                    threw = true;
                }
                Check(multiByDefault && single && offByDispose && onAgain && offByLifetime && threw && !GameInput.IsSingleTouch,
                    "multi-touch by default (config on); RequireSingleTouch turns single touch on and shows in Describe; Dispose and the end of the lifetime turn it off; " +
                    $"a request without a lifetime is rejected ({multiByDefault}, {single}, {offByDispose}, {onAgain}, {offByLifetime}, {threw})");
            }

            using var singleCts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var hold = GameInput.RequireSingleTouch("test: single touch", singleCts.Token);
            try
            {
                // 第二根手指整段丢掉，第一根照常：平台的样子（36 字节）、完整的 TouchState（56 字节）各一遍
                foreach (bool full in new[] { false, true })
                {
                    int a = _nextTouchId++, b = _nextTouchId++, droppedBefore = GameInput.DroppedTouches;
                    var send = full ? (Action<int, InputTouchPhase, Vector2>)((id, phase, at) => TestTouches.QueueFull(_touch, id, phase, at)) : TouchAt;
                    send(a, InputTouchPhase.Began, p);
                    await NextFrames(2);
                    bool aDown = TestTouches.PressedAt(_touch, a).HasValue;
                    send(b, InputTouchPhase.Began, p + step);
                    await NextFrames(2);
                    bool bIgnored = TestTouches.PressedCount(_touch) == 1 && !TestTouches.PressedAt(_touch, b).HasValue && GameInput.DroppedTouches == droppedBefore + 1;
                    send(b, InputTouchPhase.Moved, p + step * 3f);
                    send(a, InputTouchPhase.Moved, p + step * 2f);
                    await NextFrames(2);
                    var aAt = TestTouches.PressedAt(_touch, a);
                    bool aMoves = aAt.HasValue && Near(aAt.Value, p + step * 2f) && TestTouches.PressedCount(_touch) == 1;
                    send(b, InputTouchPhase.Ended, p + step * 3f);
                    await NextFrames(2);
                    bool aKept = TestTouches.PressedAt(_touch, a).HasValue && TestTouches.PressedCount(_touch) == 1;
                    send(a, InputTouchPhase.Ended, p + step * 2f);
                    await NextFrames(2);
                    bool allUp = TestTouches.PressedCount(_touch) == 0 && GameInput.DroppedTouches == droppedBefore + 1;
                    Check(aDown && bIgnored && aMoves && aKept && allUp,
                        $"single touch ({(full ? "full 56-byte TouchState events" : "36-byte events like the platforms send")}): a second finger is ignored from press to lift " +
                        $"(the device state and the count see one finger) while the first one moves and lifts normally ({aDown}, {bIgnored}, {aMoves}, {aKept}, {allUp})");
                }

                // 第一根抬起后新的手指照常（正在丢的那根还按着也一样）；正在丢的那根的后续照样丢；同一个编号再按下重新判断
                {
                    int a = _nextTouchId++, b = _nextTouchId++, c = _nextTouchId++, droppedBefore = GameInput.DroppedTouches;
                    TouchAt(a, InputTouchPhase.Began, p);
                    await NextFrames(2);
                    TouchAt(b, InputTouchPhase.Began, p + step);
                    await NextFrames(2);
                    TouchAt(a, InputTouchPhase.Ended, p);
                    await NextFrames(2);
                    TouchAt(c, InputTouchPhase.Began, p + step * 2f);
                    await NextFrames(2);
                    bool cTaken = TestTouches.PressedAt(_touch, c).HasValue && TestTouches.PressedCount(_touch) == 1;
                    TouchAt(b, InputTouchPhase.Moved, p + step * 3f);
                    await NextFrames(2);
                    bool bStillIgnored = !TestTouches.PressedAt(_touch, b).HasValue && TestTouches.PressedCount(_touch) == 1;
                    TouchAt(b, InputTouchPhase.Ended, p + step * 3f);
                    await NextFrames(2);
                    TouchAt(b, InputTouchPhase.Began, p + step); // 同一个编号又按下，c 还按着：丢
                    await NextFrames(2);
                    bool bAgainIgnored = !TestTouches.PressedAt(_touch, b).HasValue && GameInput.DroppedTouches == droppedBefore + 2;
                    TouchAt(b, InputTouchPhase.Ended, p + step);
                    TouchAt(c, InputTouchPhase.Ended, p + step * 2f);
                    await NextFrames(2);
                    TouchAt(b, InputTouchPhase.Began, p + step); // 没有别的手指：照常
                    await NextFrames(2);
                    bool bTakenAlone = TestTouches.PressedAt(_touch, b).HasValue;
                    TouchAt(b, InputTouchPhase.Ended, p + step);
                    await NextFrames(2);
                    Check(cTaken && bStillIgnored && bAgainIgnored && bTakenAlone && TestTouches.PressedCount(_touch) == 0,
                        "single touch: after the first finger lifts a new finger works even while the ignored one is still down, the ignored one stays ignored until it lifts, " +
                        $"and a finger id pressed again is judged again ({cTaken}, {bStillIgnored}, {bAgainIgnored}, {bTakenAlone})");
                }

                // 切换：多指时两根按着、切到单指，两根照常移动、结束；单指时丢着一根、切到多指，那根照样丢到抬起，新的手指照常
                {
                    hold.Dispose();
                    int a = _nextTouchId++, b = _nextTouchId++;
                    TouchAt(a, InputTouchPhase.Began, p);
                    TouchAt(b, InputTouchPhase.Began, p + step);
                    await NextFrames(2);
                    bool bothDown = TestTouches.PressedCount(_touch) == 2;
                    hold = GameInput.RequireSingleTouch("test: single touch", singleCts.Token);
                    TouchAt(b, InputTouchPhase.Moved, p + step * 3f);
                    await NextFrames(2);
                    var bAt = TestTouches.PressedAt(_touch, b);
                    bool bMovesAfterSwitch = bAt.HasValue && Near(bAt.Value, p + step * 3f);
                    TouchAt(a, InputTouchPhase.Ended, p);
                    TouchAt(b, InputTouchPhase.Ended, p + step * 3f);
                    await NextFrames(2);
                    bool bothEnded = TestTouches.PressedCount(_touch) == 0;

                    int c = _nextTouchId++, d = _nextTouchId++, e = _nextTouchId++;
                    TouchAt(c, InputTouchPhase.Began, p);
                    await NextFrames(2);
                    TouchAt(d, InputTouchPhase.Began, p + step);
                    await NextFrames(2);
                    hold.Dispose();
                    TouchAt(d, InputTouchPhase.Moved, p + step * 2f);
                    await NextFrames(2);
                    bool dStillIgnored = !TestTouches.PressedAt(_touch, d).HasValue && TestTouches.PressedCount(_touch) == 1;
                    TouchAt(d, InputTouchPhase.Ended, p + step * 2f);
                    TouchAt(e, InputTouchPhase.Began, p + step * 3f);
                    await NextFrames(2);
                    bool eTaken = TestTouches.PressedAt(_touch, e).HasValue && TestTouches.PressedCount(_touch) == 2;
                    TouchAt(c, InputTouchPhase.Ended, p);
                    TouchAt(e, InputTouchPhase.Ended, p + step * 3f);
                    await NextFrames(2);
                    hold = GameInput.RequireSingleTouch("test: single touch", singleCts.Token);
                    Check(bothDown && bMovesAfterSwitch && bothEnded && dStillIgnored && eTaken && TestTouches.PressedCount(_touch) == 0,
                        "switching: two fingers down under multi-touch keep moving and end normally after switching to single; a finger ignored under single " +
                        $"stays ignored after switching to multi while a new finger works ({bothDown}, {bMovesAfterSwitch}, {bothEnded}, {dStillIgnored}, {eTaken})");
                }

                // 设备复位（失焦等）：按着的手指被取消、不经过事件；之后新的手指照常（"别的手指按着没有"读设备的状态，不自己记）
                {
                    int a = _nextTouchId++, b = _nextTouchId++, f = _nextTouchId++;
                    TouchAt(a, InputTouchPhase.Began, p);
                    await NextFrames(2);
                    TouchAt(b, InputTouchPhase.Began, p + step);
                    await NextFrames(2);
                    InputSystem.ResetDevice(_touch);
                    await NextFrames(2);
                    bool cleared = TestTouches.PressedCount(_touch) == 0;
                    TouchAt(f, InputTouchPhase.Began, p + step * 2f);
                    await NextFrames(2);
                    bool fTaken = TestTouches.PressedAt(_touch, f).HasValue;
                    TouchAt(b, InputTouchPhase.Ended, p + step); // 复位前丢着的那根抬起：照样丢，不影响 f
                    await NextFrames(2);
                    bool fKept = TestTouches.PressedAt(_touch, f).HasValue && TestTouches.PressedCount(_touch) == 1;
                    TouchAt(f, InputTouchPhase.Ended, p + step * 2f);
                    await NextFrames(2);
                    Check(cleared && fTaken && fKept && TestTouches.PressedCount(_touch) == 0,
                        $"single touch: after a device reset cancels the fingers, a new finger works and the lift of the finger ignored before the reset is still ignored ({cleared}, {fTaken}, {fKept})");
                }

                // 整块触屏的快照（平台不发，测试工具才发）：不当成手指、不打错误，之后的过滤照常
                {
                    int a = _nextTouchId++, b = _nextTouchId++, droppedBefore = GameInput.DroppedTouches;
                    TouchAt(a, InputTouchPhase.Began, p);
                    await NextFrames(2);
                    TestTouches.QueueSnapshot(_touch);
                    await NextFrames(2);
                    bool kept = TestTouches.PressedAt(_touch, a).HasValue && TestTouches.PressedCount(_touch) == 1 && GameInput.DroppedTouches == droppedBefore;
                    TouchAt(b, InputTouchPhase.Began, p + step);
                    await NextFrames(2);
                    bool bIgnored = !TestTouches.PressedAt(_touch, b).HasValue && GameInput.DroppedTouches == droppedBefore + 1;
                    TouchAt(b, InputTouchPhase.Ended, p + step);
                    TouchAt(a, InputTouchPhase.Ended, p);
                    await NextFrames(2);
                    Check(kept && bIgnored && TestTouches.PressedCount(_touch) == 0,
                        $"single touch: a whole-touchscreen snapshot event is not taken for a finger, and a second finger after it is still ignored ({kept}, {bIgnored})");
                }
            }
            finally
            {
                hold.Dispose();
            }
            await NextFrames(2);
        }

        // ---- 触屏控件 ----

        /// <summary>
        /// 在试验场景里测（场景自己的界面盖在触屏控件上面，主场景的界面会挡住摇杆和按钮）：进试验场景时它自己打开触屏控件，测完回主场景。
        /// </summary>
        async UniTask<TouchControlsPanel> TouchControls()
        {
            Debug.Log($"{Tag} -- TouchControls");
            GameInput.TouchControlsMode = TouchControlsMode.Off;
            var ui = UiManager.Instance;
            // 开着 URP 的渲染调试界面切场景：调试画布跟着场景销毁，快捷方式也要回到关着
            RenderingDebugger.DevOpen();
            bool debuggerOpen = RenderingDebugger.IsOpen;
            GameFlow.EnterGameplayAsync(AssetKeys.Test_Sandbox).Forget();
            bool entered = await SmokeTest.WaitUntil(Tag, () => FindObjectOfType<SandboxEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked, 30f, _ct);
            Check(debuggerOpen && entered && !RenderingDebugger.IsOpen && !RenderingDebugger.ShortcutsEnabled && CountDebugCanvases() == 0,
                "switching scenes with the Rendering Debugger open closes it and turns its shortcuts off");
            TouchControlsPanel panel = null;
            if (entered) await SmokeTest.WaitFor(() => (panel = ui.Find(AssetKeys.UI_TouchControls) as TouchControlsPanel) != null, 5f, _ct); // 异步加载、打开
            if (!entered || panel == null)
            {
                Check(false, $"the sandbox scene opens the touch controls by itself (entered {entered}, panel {panel != null})");
                for (int i = 0; i < 8; i++) Check(false, "(skipped: no touch controls)");
                await ReturnToMain();
                return null;
            }
            await NextFrames(2);
            bool hiddenWhenOff = !panel.IsShowing;
            GameInput.TouchControlsMode = TouchControlsMode.On;
            bool shownWhenOn = await Seen(() => panel.IsShowing);
            Check(hiddenWhenOff && shownWhenOn && panel.Layer == UiLayer.Controls && !panel.BlocksGameplayInput && !panel.HandlesBack,
                "the sandbox scene opens the touch controls (Controls layer, do not block input or take the back key); hidden when Off, shown when On");
            await NextFrames(2);

            // 摇杆（固定位置）：在底盘中心按下、往右拖到底；底盘不动
            var stickBase = panel.Stick.Base;
            Vector3 baseBefore = stickBase.position;
            var press = ScreenOf(stickBase, stickBase.rect.center);
            var pushed = ScreenOf(stickBase, stickBase.rect.center + new Vector2(panel.Stick.Radius * 2f, 0f));
            int id = _nextTouchId++;
            // 偶发失败的诊断：每帧记一行摇杆、触屏设备、EventSystem 的状态，失败时打出来
            var far = ScreenOf(stickBase, stickBase.rect.center + new Vector2(panel.Stick.Radius * 4f, panel.Stick.Radius * 3f));
            var trace = new List<string> { $"screen {Screen.width}x{Screen.height}, content {GameScreen.ContentRect}, focused {Application.isFocused}, " +
                                           $"press {press}, pushed {pushed}, far {far}, stick base {ScreenRectOf(stickBase)}, touch id {id}" };
            bool Traced(Func<bool> condition)
            {
                bool ok = condition();
                if (trace.Count < 200) trace.Add(StickSnapshot(panel) + (ok ? " → met" : ""));
                return ok;
            }
            TouchAt(id, InputTouchPhase.Began, press);
            trace.Add($"queued Began at f{Time.frameCount}");
            await NextFrames(2);
            TouchAt(id, InputTouchPhase.Moved, (press + pushed) * 0.5f);
            trace.Add($"queued Moved (half) at f{Time.frameCount}");
            await NextFrames(1);
            TouchAt(id, InputTouchPhase.Moved, pushed);
            trace.Add($"queued Moved (pushed) at f{Time.frameCount}");
            bool moving = await Seen(() => Traced(() => GameInput.Move.x > 0.8f));
            Vector2 move = GameInput.Move;
            string device = GameInput.LastDeviceName;
            bool baseStayed = (stickBase.position - baseBefore).sqrMagnitude < 0.01f;

            // 按住以后拖出底盘、拖到很远：还是它在控制（方向跟着手指，值是满的）
            TouchAt(id, InputTouchPhase.Moved, far);
            trace.Add($"queued Moved (far) at f{Time.frameCount}");
            bool stillHeld = await Seen(() => Traced(() => GameInput.Move.x > 0.6f && GameInput.Move.y > 0.4f && panel.Stick.IsHeld));
            Vector2 farMove = GameInput.Move;
            TouchAt(id, InputTouchPhase.Ended, far);
            trace.Add($"queued Ended at f{Time.frameCount}");
            bool stopped = await Seen(() => Traced(() => GameInput.Move == Vector2.zero));
            Check(moving && stopped && baseStayed && !panel.Stick.IsHeld && device == "Touch Controls",
                $"pushing the fixed touch stick to the right moves (Move = {move}, from '{device}'), the stick base does not move ({baseStayed}), lifting the finger stops" +
                (moving ? "" : "; " + UiInputState()));
            Check(stillHeld, $"after starting on the stick, dragging far outside it still drives the stick (Move = {farMove})");
            if (!(moving && stopped && stillHeld && !panel.Stick.IsHeld))
                Debug.Log($"{Tag} touch stick trace (the stick checks failed; {UiInputState()}):\n  " + string.Join("\n  ", trace));

            // 摇杆的触摸范围外面（底盘上方，原来"按下处出现"的区域里）：不推摇杆，拖动转镜头
            var outside = ScreenOf(stickBase, stickBase.rect.center + new Vector2(0f, panel.Stick.HitRadius + 40f));
            Vector2 lookBefore = panel.LookArea.TotalDelta, outsideLook = Vector2.zero;
            int oid = _nextTouchId++;
            TouchAt(oid, InputTouchPhase.Began, outside);
            await NextFrames(2);
            bool notStick = !panel.Stick.IsHeld && GameInput.Move == Vector2.zero;
            bool outsideTurns = false;
            for (int step = 1; step <= 6 && !outsideTurns; step++)
            {
                TouchAt(oid, InputTouchPhase.Moved, outside + new Vector2(30f * step, 0f));
                outsideTurns = await Seen(() => (outsideLook = GameInput.Look).x > 0f, 3);
                notStick &= !panel.Stick.IsHeld && GameInput.Move == Vector2.zero;
            }
            TouchAt(oid, InputTouchPhase.Ended, outside + new Vector2(180f, 0f));
            await NextFrames(2);
            Check(notStick && outsideTurns && panel.LookArea.TotalDelta.x > lookBefore.x,
                $"a touch just outside the stick's range does not move; dragging it turns the camera (not the stick {notStick}, Look = {outsideLook})");

            // 按钮："跳""攻击""互动"各点一下
            var jumpButton = (RectTransform)panel.transform.Find("Content/SafeArea/Buttons/JumpButton");
            bool jump = await TapTouchButton(panel, "JumpButton", () => GameInput.JumpPressed);
            bool attack = await TapTouchButton(panel, "AttackButton", () => GameInput.AttackPressed);
            bool interact = await TapTouchButton(panel, "InteractButton", () => GameInput.InteractPressed);
            Check(jump && attack && interact, $"tapping the touch Jump, Attack and Interact buttons presses them ({jump}, {attack}, {interact})");

            // 左上角拖动（原来哪个都不认的地方；转镜头区域铺满屏幕）：转镜头
            var look = (RectTransform)panel.LookArea.transform;
            var start = ScreenOf(look, new Vector2(Mathf.Lerp(look.rect.xMin, look.rect.xMax, 0.25f), Mathf.Lerp(look.rect.yMin, look.rect.yMax, 0.7f)));
            Vector2 before = panel.LookArea.TotalDelta, turned = Vector2.zero;
            int lid = _nextTouchId++;
            TouchAt(lid, InputTouchPhase.Began, start);
            await NextFrames(2);
            bool turning = false;
            for (int step = 1; step <= 6 && !turning; step++)
            {
                TouchAt(lid, InputTouchPhase.Moved, start + new Vector2(30f * step, 0f));
                turning = await Seen(() => (turned = GameInput.Look).x > 0f, 3);
            }
            TouchAt(lid, InputTouchPhase.Ended, start + new Vector2(180f, 0f));
            await NextFrames(2);
            Check(turning && panel.LookArea.TotalDelta.x > before.x, $"dragging in the top-left area turns the camera: the look area covers the screen (Look = {turned} degrees in a frame)" +
                (turning ? "" : $"; start {start} on screen {Screen.width}x{Screen.height}, total {before} → {panel.LookArea.TotalDelta}, {StickSnapshot(panel)}, {UiInputState()}"));

            // 多指：一根手指按着摇杆时，另一根点"跳"、再一根拖镜头，三样都响应，摇杆的值不变
            int ms = _nextTouchId++;
            TouchAt(ms, InputTouchPhase.Began, press);
            await NextFrames(2);
            TouchAt(ms, InputTouchPhase.Moved, pushed);
            bool multiHeld = await Seen(() => GameInput.Move.x > 0.8f && panel.Stick.IsHeld);
            bool stickKept = true, multiJump = false, multiTurn = false;
            Vector2 multiLook = Vector2.zero;
            var jumpAt = jumpButton != null ? ScreenOf(jumpButton, jumpButton.rect.center) : Vector2.zero;
            if (jumpButton != null)
            {
                int mj = _nextTouchId++;
                multiJump = await Tap(() => TouchAt(mj, InputTouchPhase.Began, jumpAt), () => TouchAt(mj, InputTouchPhase.Ended, jumpAt),
                    () => (stickKept &= StickPushedRight(panel)) && GameInput.JumpPressed, 10);
            }
            int ml = _nextTouchId++;
            TouchAt(ml, InputTouchPhase.Began, start);
            await NextFrames(2);
            for (int step = 1; step <= 6 && !multiTurn; step++)
            {
                TouchAt(ml, InputTouchPhase.Moved, start + new Vector2(30f * step, 0f));
                multiTurn = await Seen(() => (stickKept &= StickPushedRight(panel)) && (multiLook = GameInput.Look).x > 0f, 3);
            }
            TouchAt(ml, InputTouchPhase.Ended, start + new Vector2(180f, 0f));
            TouchAt(ms, InputTouchPhase.Ended, pushed);
            bool multiReleased = await Seen(() => !panel.Stick.IsHeld && GameInput.Move == Vector2.zero);
            await NextFrames(2);
            Check(multiHeld && multiJump && multiTurn && stickKept && multiReleased,
                "with one finger holding the stick, another taps Jump and a third drags the camera: all three respond and the stick keeps its value " +
                $"(held {multiHeld}, jump {multiJump}, Look = {multiLook}, stick kept {stickKept}, released {multiReleased})");

            // 单指触控：一根手指按着摇杆时，另一根点"跳"、拖镜头都不响应，摇杆的值不变；松开摇杆后再点"跳"照常
            using (var singleCts = CancellationTokenSource.CreateLinkedTokenSource(_ct))
            using (GameInput.RequireSingleTouch("test: single touch on the touch controls", singleCts.Token))
            {
                int ss = _nextTouchId++;
                TouchAt(ss, InputTouchPhase.Began, press);
                await NextFrames(2);
                TouchAt(ss, InputTouchPhase.Moved, pushed);
                bool sHeld = await Seen(() => StickPushedRight(panel));
                bool sKept = true, sJump = false, sTurn = false;
                if (jumpButton != null)
                {
                    int sj = _nextTouchId++;
                    await Tap(() => TouchAt(sj, InputTouchPhase.Began, jumpAt), () => TouchAt(sj, InputTouchPhase.Ended, jumpAt), () =>
                    {
                        sKept &= StickPushedRight(panel);
                        sJump |= GameInput.JumpPressed || GameInput.IsHeld(GameInputActions.Jump);
                        return false;
                    }, 10);
                }
                Vector2 sLookBefore = panel.LookArea.TotalDelta;
                int sl = _nextTouchId++;
                TouchAt(sl, InputTouchPhase.Began, start);
                await NextFrames(2);
                for (int step = 1; step <= 6; step++)
                {
                    TouchAt(sl, InputTouchPhase.Moved, start + new Vector2(30f * step, 0f));
                    await Seen(() =>
                    {
                        sKept &= StickPushedRight(panel);
                        sTurn |= GameInput.Look != Vector2.zero;
                        return false;
                    }, 2);
                }
                TouchAt(sl, InputTouchPhase.Ended, start + new Vector2(180f, 0f));
                await NextFrames(2);
                sTurn |= panel.LookArea.TotalDelta != sLookBefore;
                TouchAt(ss, InputTouchPhase.Ended, pushed);
                bool sReleased = await Seen(() => !panel.Stick.IsHeld && GameInput.Move == Vector2.zero);
                bool sJumpAfter = await TapTouchButton(panel, "JumpButton", () => GameInput.JumpPressed);
                Check(sHeld && sKept && !sJump && !sTurn && sReleased && sJumpAfter,
                    "with single touch, while one finger holds the stick another finger's Jump tap and camera drag are ignored and the stick keeps its value; " +
                    $"after lifting, Jump works again (held {sHeld}, stick kept {sKept}, jump {sJump}, turned {sTurn}, released {sReleased}, jump after {sJumpAfter})");
            }

            // 界面输入模块丢掉触摸：某一帧里鼠标有输入时，最近用过的那个指针（这里是转镜头的手指）被鼠标接管，
            // 其余触摸的指针被去掉，都不发抬起。摇杆、"跳"、转镜头各被一根手指按着时让鼠标单独动一下，先确认摇杆、"跳"的指针真被丢了
            // （被接管的那个按编号还查得到：模块没更新它的编号表），再看三样照样跟着各自的手指
            var jumpTouch = jumpButton != null ? jumpButton.GetComponent<TouchButton>() : null;
            var up = ScreenOf(stickBase, stickBase.rect.center + new Vector2(0f, panel.Stick.Radius * 2f));
            int ds = _nextTouchId++, dj = _nextTouchId++, dl = _nextTouchId++;
            // 诊断：每帧记摇杆、触摸和界面输入模块跟踪的指针，这一项没过时打出来
            var dropTrace = new List<string>();
            void Note(string what)
            {
                if (dropTrace.Count < 150) dropTrace.Add($"{what}: {StickSnapshot(panel)} || UI {UiPointers()}");
            }
            bool Noted(string what, Func<bool> condition)
            {
                bool ok = condition();
                Note(what + (ok ? " met" : ""));
                return ok;
            }
            TouchAt(ds, InputTouchPhase.Began, press);
            await NextFrames(2);
            TouchAt(ds, InputTouchPhase.Moved, pushed);
            bool dHeld = await Seen(() => StickPushedRight(panel));
            bool dJumpHeld = false;
            if (jumpTouch != null)
            {
                TouchAt(dj, InputTouchPhase.Began, jumpAt);
                dJumpHeld = await Seen(() => jumpTouch.IsHeld && GameInput.IsHeld(GameInputActions.Jump));
            }
            TouchAt(dl, InputTouchPhase.Began, start);
            await NextFrames(2);
            TouchAt(dl, InputTouchPhase.Moved, start + new Vector2(30f, 0f));
            bool dTurning = await Seen(() => GameInput.Look.x > 0f, 5);
            await NextFrames(1);
            bool tracked = TouchOverUi(ds) && TouchOverUi(dl) && (jumpTouch == null || TouchOverUi(dj));
            Note("before mouse");
            var mouseTo = _mouse.position.ReadValue() + new Vector2(7f, 5f);
            MouseAt(mouseTo, new Vector2(7f, 5f), false);
            await NextFrames(1);
            Note("mouse +1");
            await NextFrames(1);
            Note("mouse +2");
            bool dropped = !TouchOverUi(ds) && (jumpTouch == null || !TouchOverUi(dj));
            TouchAt(ds, InputTouchPhase.Moved, up);
            bool follows = await Seen(() => Noted("follow", () => GameInput.Move.y > 0.8f && Mathf.Abs(GameInput.Move.x) < 0.3f && panel.Stick.IsHeld));
            bool lookKeeps = false;
            for (int step = 2; step <= 7 && !lookKeeps; step++)
            {
                TouchAt(dl, InputTouchPhase.Moved, start + new Vector2(30f * step, 0f));
                lookKeeps = await Seen(() => GameInput.Look.x > 0f, 3);
            }
            bool jumpReleased = false, jumpAgain = false;
            if (jumpTouch != null)
            {
                TouchAt(dj, InputTouchPhase.Ended, jumpAt);
                jumpReleased = await Seen(() => !jumpTouch.IsHeld && !GameInput.IsHeld(GameInputActions.Jump));
                int dj2 = _nextTouchId++;
                jumpAgain = await Tap(() => TouchAt(dj2, InputTouchPhase.Began, jumpAt), () => TouchAt(dj2, InputTouchPhase.Ended, jumpAt), () => GameInput.JumpPressed, 10);
            }
            TouchAt(dl, InputTouchPhase.Ended, start + new Vector2(210f, 0f));
            TouchAt(ds, InputTouchPhase.Ended, up);
            bool dReleased = await Seen(() => Noted("release", () => !panel.Stick.IsHeld && GameInput.Move == Vector2.zero));
            int ds2 = _nextTouchId++;
            TouchAt(ds2, InputTouchPhase.Began, press);
            Note($"queued new press #{ds2}");
            await NextFrames(1);
            Note("press +1");
            await NextFrames(1);
            Note("press +2");
            TouchAt(ds2, InputTouchPhase.Moved, pushed);
            bool againPushed = await Seen(() => Noted("push again", () => StickPushedRight(panel)));
            TouchAt(ds2, InputTouchPhase.Ended, pushed);
            bool againReleased = await Seen(() => Noted("release again", () => !panel.Stick.IsHeld && GameInput.Move == Vector2.zero));
            bool again = againPushed && againReleased;
            await NextFrames(2);
            if (!(dHeld && dJumpHeld && dTurning && tracked && dropped && follows && lookKeeps && jumpReleased && jumpAgain && dReleased && again))
                Debug.Log($"{Tag} touch drop trace (pushed again {againPushed}, released again {againReleased}):\n  " + string.Join("\n  ", dropTrace));
            Check(dHeld && dJumpHeld && dTurning && tracked && dropped && follows && lookKeeps && jumpReleased && jumpAgain && dReleased && again,
                $"after mouse input makes the UI input module drop the touches without a pointer up (held {dHeld}, Jump held {dJumpHeld}, turning {dTurning}, " +
                $"tracked before {tracked}, dropped {dropped}): the stick follows its finger to a new direction ({follows}), lets go when it lifts ({dReleased}) " +
                $"and takes a new press ({again}); Jump lets go when its finger lifts ({jumpReleased}) and the next tap counts ({jumpAgain}); " +
                $"the camera finger keeps turning ({lookKeeps})");

            // 挡住时藏起来，放开后又显示
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var block = GameInput.Block("test: touch controls hide while blocked", cts.Token);
            bool hidden = await Seen(() => !panel.IsShowing);
            block.Dispose();
            bool shownAgain = await Seen(() => panel.IsShowing);
            await ReturnToMain();
            Check(hidden && shownAgain,
                "the touch controls hide while gameplay input is blocked and come back after");
            return panel;
        }

        async UniTask ReturnToMain()
        {
            GameInput.TouchControlsMode = TouchControlsMode.Off;
            var ui = UiManager.Instance;
            GameFlow.ReturnToMainAsync().Forget();
            await SmokeTest.WaitUntil(Tag, () => FindObjectOfType<SandboxEntry>() == null && FindObjectOfType<SceneEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked, 30f, _ct);
            await NextFrames(5);
        }

        // ---- 返回键 ----

        async UniTask BackKey()
        {
            Debug.Log($"{Tag} -- BackKey");
            var ui = UiManager.Instance;
#if UNITY_ANDROID && !UNITY_EDITOR
            // 安卓包上返回键只认原生转发层：有的手机上 Unity 会把返回键当成 Esc 送进新输入系统，所以 Esc 不算
            bool back = await Tap(() => Keys(Key.Escape), () => Keys(), () => GameInput.BackPressed, 10);
            bool asked = await Seen(() => ui.IsOpen(UiManager.ConfirmPopupKey), 10);
            Check(!back && !asked, $"on Android builds Esc is not the back key: only the native back key handler counts (back {back}, quit confirmation {asked})");
#else
            bool back = await Tap(() => Keys(Key.Escape), () => Keys(), () => GameInput.BackPressed);
            bool confirmOk = await ExpectQuitConfirmAndClose(ui, () => Keys(Key.Escape), () => Keys());
            Check(back && confirmOk, $"Esc is the back key{(GameFlow.CanQuit ? ": it opens the quit confirmation and Esc again closes it" : " (this platform cannot quit, so no confirmation)")}");
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        /// <summary>
        /// 安卓的原生返回键（编译开关是第 21 项补充）：转发层编进包时，测试钩子按一下是 BackPressed、弹退出确认，再按一下关掉；
        /// 没编进包时（默认）转发层不在：Mode 是 not_compiled、测试钩子按不了、没有返回键。
        /// </summary>
        async UniTask NativeBackKeyHook()
        {
            Debug.Log($"{Tag} -- NativeBackKeyHook");
            var ui = UiManager.Instance;
            string mode = NativeBackKey.Mode;
            if (!NativeBackKey.IsUsed)
            {
                bool pressed = NativeBackKey.DevPress();
                bool backed = await Seen(() => GameInput.BackPressed, 10);
                bool asked = await Seen(() => ui.IsOpen(UiManager.ConfirmPopupKey), 10);
                Check(NativeBackKey.IsCompiledOut && mode == NativeBackKey.ModeNotCompiled && !pressed && !backed && !asked,
                    $"the Android back key handler is not in this build ({NativeBackKey.CompileSymbol} off): mode '{mode}', the test hook cannot press ({pressed}), no back key ({backed}, {asked})");
                return;
            }
            bool sent = NativeBackKey.DevPress();
            bool back = await Seen(() => GameInput.BackPressed, Frames);
            string source = NativeBackKey.LastSource;
            bool confirmOk = await ExpectQuitConfirmAndClose(ui, () => NativeBackKey.DevPress(), () => { });
            Check(sent && back && confirmOk && mode.Contains(NativeBackKey.SourceKeyEvent) && source == "test",
                $"the Android back key from native code (test hook) is GameInput.BackPressed and closes the quit confirmation again (mode '{mode}', last from '{source}')");
        }
#endif

        /// <summary>能退出的平台：返回键弹了退出确认，再按一下返回键（press、release）关掉。不能退出的平台（WebGL）：不弹。</summary>
        async UniTask<bool> ExpectQuitConfirmAndClose(UiManager ui, Action press, Action release)
        {
            if (!GameFlow.CanQuit) return !await Seen(() => ui.IsOpen(UiManager.ConfirmPopupKey), 10);
            if (!await Seen(() => ui.IsOpen(UiManager.ConfirmPopupKey), 60)) return false;
            await NextFrames(2);
            await Tap(press, release, () => GameInput.BackPressed, Frames);
            return await Seen(() => !ui.IsOpen(UiManager.ConfirmPopupKey), 60);
        }

        // ---- 发输入 ----

        void Keys(params Key[] keys) => InputSystem.QueueStateEvent(_keyboard, new KeyboardState(keys));

        void Pad(GamepadState state) => InputSystem.QueueStateEvent(_gamepad, state);

        void MouseAt(Vector2 position, Vector2 delta, bool left, bool right = false)
        {
            var state = new MouseState { position = position, delta = delta };
            if (left) state = state.WithButton(MouseButton.Left);
            if (right) state = state.WithButton(MouseButton.Right);
            InputSystem.QueueStateEvent(_mouse, state);
        }

        /// <summary>照平台的样子发一根手指的事件（36 字节，TestTouches）。</summary>
        void TouchAt(int id, InputTouchPhase phase, Vector2 position) => TestTouches.Queue(_touch, id, phase, position);

        /// <summary>按下（down）、看 condition 有没有在 frames 帧里成立过、松开（up）。</summary>
        async UniTask<bool> Tap(Action down, Action up, Func<bool> condition, int frames = Frames)
        {
            down();
            bool seen = await Seen(condition, frames);
            up();
            await NextFrames(2);
            return seen;
        }

        /// <summary>每帧最后（所有脚本的 Update 之后）看一次 condition，frames 帧里成立过就返回 true。</summary>
        async UniTask<bool> Seen(Func<bool> condition, int frames = Frames)
        {
            for (int i = 0; i < frames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
                if (condition()) return true;
            }
            return false;
        }

        async UniTask NextFrames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
        }

        // ---- 工具 ----

        static Vector2 ScreenOf(RectTransform rt, Vector2 local) =>
            RectTransformUtility.WorldToScreenPoint(UiManager.Instance.Camera, rt.TransformPoint(local));

        /// <summary>界面输入的状态（失败时打出来看）：EventSystem、当前的输入模块和它的动作、输入设置、设备。</summary>
        static string UiInputState()
        {
            var all = FindObjectsOfType<EventSystem>(true);
            var current = EventSystem.current;
            var module = current != null ? current.currentInputModule : null;
            var ui = module as UnityEngine.InputSystem.UI.InputSystemUIInputModule;
            var devices = new List<string>();
            foreach (var d in InputSystem.devices) devices.Add(d.name + (d.enabled ? "" : "(disabled)"));
            int pointControls = ui != null && ui.point != null && ui.point.action != null ? ui.point.action.controls.Count : -1;
            var uiCamera = UiManager.Instance != null ? UiManager.Instance.Camera : null;
            int centerHits = -1;
            if (current != null)
            {
                var hits = new List<RaycastResult>();
                current.RaycastAll(new PointerEventData(current) { position = GameScreen.ContentRect.center }, hits);
                centerHits = hits.Count;
            }
            return $"UI camera {(uiCamera != null ? $"enabled {uiCamera.isActiveAndEnabled}, rect {uiCamera.rect}, mask {uiCamera.cullingMask}, separate {UiManager.Instance.UsesSeparateCamera}, attached to '{(UiManager.Instance.AttachedCamera != null ? UiManager.Instance.AttachedCamera.name : "none")}'" : "none")}; " +
                   $"{centerHits} UI hit(s) at the content center; " +
                   $"UI input: {all.Length} event system(s), current '{(current != null ? current.name : "none")}' (enabled {(current != null && current.isActiveAndEnabled)}, focused {(current != null && current.isFocused)}), " +
                   $"module {(module != null ? module.GetType().Name : "none")} (ready {PersistentEventSystem.InputModuleReady}, point bound to {pointControls} control(s), " +
                   $"actions '{(ui != null && ui.actionsAsset != null ? ui.actionsAsset.name : "none")}'), settings {InputSystem.settings.backgroundBehavior} / {InputSystem.settings.editorInputBehaviorInPlayMode}, " +
                   $"devices [{string.Join(", ", devices)}]";
        }

        /// <summary>诊断用的一行：帧、摇杆按没按着和它的值、Move、EventSystem、触屏设备上每个触摸的编号、阶段和位置。</summary>
        string StickSnapshot(TouchControlsPanel panel)
        {
            var line = new System.Text.StringBuilder();
            var current = EventSystem.current;
            line.Append($"f{Time.frameCount} held {panel.Stick.IsHeld} value {panel.Stick.Value} move {GameInput.Move} es '{(current != null ? current.name : "none")}'" +
                        $"{(current != null && !current.isActiveAndEnabled ? "(disabled)" : "")} showing {panel.IsShowing} blocked {GameInput.IsBlocked}");
            foreach (var touch in _touch.touches)
            {
                int touchId = touch.touchId.ReadValue();
                if (touchId != 0) line.Append($" | #{touchId} {touch.phase.ReadValue()} {touch.position.ReadValue()}");
            }
            foreach (var device in InputSystem.devices)
                if (device is UnityEngine.InputSystem.Pointer && device.wasUpdatedThisFrame) line.Append($" | updated '{device.name}'{(device.native ? " (native)" : "")}{(device.enabled ? "" : " (disabled)")}");
            return line.ToString();
        }

        static bool StickPushedRight(TouchControlsPanel panel) => panel.Stick.IsHeld && GameInput.Move.x > 0.8f;

        /// <summary>用一根新手指点一下触屏控件上的按钮（Buttons 下的名字），pressed 在 10 帧里成立过就返回 true。</summary>
        async UniTask<bool> TapTouchButton(TouchControlsPanel panel, string name, Func<bool> pressed)
        {
            var button = (RectTransform)panel.transform.Find("Content/SafeArea/Buttons/" + name);
            if (button == null) return false;
            var at = ScreenOf(button, button.rect.center);
            int id = _nextTouchId++;
            bool seen = await Tap(() => TouchAt(id, InputTouchPhase.Began, at), () => TouchAt(id, InputTouchPhase.Ended, at), pressed, 10);
            await NextFrames(2);
            return seen;
        }

        /// <summary>诊断：物体在层级里的路径（场景名:根/…/它）。</summary>
        static string PathOf(GameObject go)
        {
            if (go == null) return "-";
            var path = go.name;
            for (var t = go.transform.parent; t != null; t = t.parent) path = t.name + "/" + path;
            return go.scene.name + ":" + path;
        }

        /// <summary>诊断：界面输入模块现在跟踪的指针（编号表里的编号、事件里的类型、编号、设备、进入和按下的物体）。反射读 Input System 的内部字段，读不到写 n/a。</summary>
        static string UiPointers()
        {
            try
            {
                var module = EventSystem.current != null ? EventSystem.current.currentInputModule : null;
                if (module == null) return "no module";
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var type = module.GetType();
                object states = type.GetField("m_PointerStates", flags)?.GetValue(module), ids = type.GetField("m_PointerIds", flags)?.GetValue(module);
                if (states == null || ids == null) return "n/a";
                int length = (int)states.GetType().GetField("length", flags).GetValue(states);
                var line = new System.Text.StringBuilder($"current {type.GetField("m_CurrentPointerId", flags)?.GetValue(module)}, {length}:");
                for (int i = 0; i < length; i++)
                {
                    var model = Item(states, i);
                    var data = model.GetType().GetField("eventData", flags).GetValue(model) as UnityEngine.InputSystem.UI.ExtendedPointerEventData;
                    if (data == null) continue;
                    line.Append($" [{Item(ids, i)}: {data.pointerType} {data.pointerId} touch {data.touchId} '{(data.device != null ? data.device.name : "-")}' " +
                                $"enter '{PathOf(data.pointerEnter)}' press '{(data.pointerPress != null ? data.pointerPress.name : "-")}']");
                }
                return line.ToString();

                object Item(object inlined, int index)
                {
                    var t = inlined.GetType();
                    return index == 0 ? t.GetField("firstValue", flags).GetValue(inlined) : ((Array)t.GetField("additionalValues", flags).GetValue(inlined)).GetValue(index - 1);
                }
            }
            catch (Exception e)
            {
                return $"n/a ({e.GetType().Name})";
            }
        }

        /// <summary>
        /// 界面输入模块还在跟踪测试触屏上这根手指（而且它在某个界面上）。触摸的指针编号是"设备编号 &lt;&lt; 24 + 触摸编号"
        /// （Input System 的 ExtendedPointerEventData，内部的）；算错的话"丢掉之前"那一步就对不上，测试会报出来。
        /// 设备编号累计到 128 以上时这个编号在 int 里溢出成负数，模块会把负数当成"任意指针"；这时改按触摸编号查这个手指，
        /// 仍只查这一根手指。
        /// </summary>
        bool TouchOverUi(int touchId)
        {
            var eventSystem = EventSystem.current;
            if (eventSystem == null) return false;
            long combined = ((long)_touch.deviceId << 24) + touchId;
            int pointerId = combined <= int.MaxValue ? (int)combined : touchId;
            return eventSystem.IsPointerOverGameObject(pointerId);
        }

        static Rect ScreenRectOf(RectTransform rect)
        {
            Vector2 min = ScreenOf(rect, rect.rect.min), max = ScreenOf(rect, rect.rect.max);
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        /// <summary>这一点最上面的界面物体的名字（日志里看按到了什么）。</summary>
        static string TopHitName(Vector2 point)
        {
            var eventSystem = EventSystem.current;
            if (eventSystem == null) return "(no event system)";
            var hits = new List<RaycastResult>();
            eventSystem.RaycastAll(new PointerEventData(eventSystem) { position = point }, hits);
            return hits.Count > 0 && hits[0].gameObject != null ? hits[0].gameObject.name : "(nothing)";
        }

        /// <summary>
        /// 屏幕上找一个点：over = false 时下面没有界面，true 时下面有界面（按网格找，靠中间的优先）。有界面的点优先找不响应点击、按下、拖动的
        /// （标题、背景这些），免得测试点开了主界面的入口；找不到才用会响应的。
        /// </summary>
        static Vector2? FindPoint(bool over)
        {
            var eventSystem = EventSystem.current;
            if (eventSystem == null) return null;
            var hits = new List<RaycastResult>();
            Vector2? best = null, bestActive = null;
            float bestDistance = float.MaxValue, bestActiveDistance = float.MaxValue;
            var center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            for (int y = 1; y < 24; y++)
            for (int x = 1; x < 16; x++)
            {
                var p = new Vector2(Screen.width * x / 16f, Screen.height * y / 24f);
                hits.Clear();
                eventSystem.RaycastAll(new PointerEventData(eventSystem) { position = p }, hits);
                if ((hits.Count > 0) != over) continue;
                float d = (p - center).sqrMagnitude;
                var top = over ? hits[0].gameObject : null;
                bool active = top != null && (ExecuteEvents.GetEventHandler<IPointerClickHandler>(top) != null
                                              || ExecuteEvents.GetEventHandler<IPointerDownHandler>(top) != null
                                              || ExecuteEvents.GetEventHandler<IDragHandler>(top) != null);
                if (active)
                {
                    if (d < bestActiveDistance)
                    {
                        bestActiveDistance = d;
                        bestActive = p;
                    }
                }
                else if (d < bestDistance)
                {
                    bestDistance = d;
                    best = p;
                }
            }
            return best ?? bestActive;
        }

        static bool Near(Vector2 a, Vector2 b) => (a - b).sqrMagnitude < 0.0001f;

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
