using System;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板 Input 组的按钮：看输入的状态，开关屏幕上的摇杆和按钮，切单指、多指；另有把每次按键打进日志的启动参数。
    /// 按钮和输入诊断：
    /// - "Input"：显示 GameInput.Describe()（配置、谁在挡着、最近用的设备、各动作的值、所有输入设备）。
    /// - "Input: Touch Controls"（轮换行）：触屏控件 Auto → On → Off 轮换（以后放进设置界面）。
    /// - "Input: Single Touch"（轮换行）：单指触控 按配置 → 强制单指 → 强制多指 轮换（不保存，给手动试）。
    /// 轮换行点了不关面板，现在的值写在那一行，不再弹 "Input" 的内容。
    /// - 启动参数 -logInputEvents=1（WebGL ?logInputEvents=1）：输入设备的增减、每一次按钮状态的变化（任何设备的任何按钮）都打 [InputLog] 日志，
    ///   查"这台设备上按了某个键输入系统到底收到了什么"用（比如安卓的返回键）。日志很多，平时不开。
    /// </summary>
    public static class InputDevActions
    {
        public const string InputAction = "Input";
        public const string TouchControlsAction = "Input: Touch Controls";
        public const string SingleTouchAction = "Input: Single Touch";
        public const string LogArgument = "logInputEvents";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            var group = DevGroups.Input;
            DevOverlay.RegisterAction(group, InputAction, "Devices, action maps, blocks, touches.", Show);
            DevOverlay.RegisterSetting(group, TouchControlsAction, "On-screen controls auto / on / off.", TouchControlsState, () =>
            {
                GameInput.TouchControlsMode = GameInput.TouchControlsMode switch
                {
                    TouchControlsMode.Auto => TouchControlsMode.On,
                    TouchControlsMode.On => TouchControlsMode.Off,
                    _ => TouchControlsMode.Auto,
                };
                Debug.Log($"[Dev] Input: touch controls {TouchControlsState()}.");
            });
            DevOverlay.RegisterSetting(group, SingleTouchAction, "Touch by config / force single / force multi.", SingleTouchState, () =>
            {
                GameInput.DevSetSingleTouch(GameInput.DevSingleTouch switch
                {
                    null => true,
                    true => false,
                    _ => null,
                });
                Debug.Log($"[Dev] Input: touch {SingleTouchState()} (not saved).");
            });
            if (DevArguments.Value(LogArgument) == "1") StartLogging();
        }

        static void Show() => DevOverlay.ShowPanelDialogAsync(InputAction, GameInput.Describe(), DevHooks.CloseButtons).Forget();

        static string TouchControlsState() =>
            $"{GameInput.TouchControlsMode} ({(GameInput.WantsTouchControls ? "shown" : "hidden")}{(GameInput.TouchControlsMode == TouchControlsMode.Auto ? GameInput.IsTouchDevice ? " on a touch device" : " off touch devices" : "")})";

        static string SingleTouchState()
        {
            string mode = GameInput.IsSingleTouch ? "single" : "multi";
            return GameInput.DevSingleTouch switch
            {
                true => "forced single",
                false => "forced multi",
                _ => $"by config ({mode} now)",
            };
        }

        static bool _logging;

        static void StartLogging()
        {
            // 只挂一次：Dev 面板里重复点、或同一次 Play 里 Install 再进来，都不叠加第二份。
            if (_logging) return;
            _logging = true;
            foreach (var device in InputSystem.devices) Debug.Log($"[InputLog] device present: {Describe(device)}");
            // 先 -= 再 +=：Domain Reload 关着时静态事件订阅会留到下一次 Play，重复 += 会让每份日志出现两次。
            InputSystem.onDeviceChange -= OnDeviceChange;
            InputSystem.onDeviceChange += OnDeviceChange;
            InputSystem.onEvent -= OnEvent;
            InputSystem.onEvent += OnEvent;
            Debug.Log($"[InputLog] logging input events\n{GameInput.Describe()}");
        }

        static void OnDeviceChange(InputDevice device, InputDeviceChange change) =>
            Debug.Log($"[InputLog] device {change}: {Describe(device)}");

        /// <summary>每次 Play 开始时清掉上一次留下的静态订阅（关 Domain Reload 时静态字段和事件都还在）：下一次 StartLogging 只挂一份。</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetLogging()
        {
            if (_logging)
            {
                InputSystem.onDeviceChange -= OnDeviceChange;
                InputSystem.onEvent -= OnEvent;
            }
            _logging = false;
        }

        static void OnEvent(InputEventPtr eventPtr, InputDevice device)
        {
            // 键盘上的任何事件（文字、输入法、状态）都记一行：看引擎有没有往这个设备送东西
            if (device is Keyboard) Debug.Log($"[InputLog] {device.displayName} (id {device.deviceId}) event {eventPtr.type} (frame {Time.frameCount})");
            if (!eventPtr.IsA<StateEvent>() && !eventPtr.IsA<DeltaStateEvent>()) return;
            try
            {
                foreach (var control in eventPtr.EnumerateChangedControls(device))
                {
                    if (!(control is ButtonControl)) continue;
                    Debug.Log($"[InputLog] {control.path} = {control.ReadValueFromEventAsObject(eventPtr)} (frame {Time.frameCount})");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[InputLog] could not read an event of {device?.displayName}: {e.Message}");
            }
        }

        static string Describe(InputDevice device) =>
            $"{device.displayName} (layout {device.layout}, id {device.deviceId}{(device.enabled ? "" : ", disabled")}{(string.IsNullOrEmpty(device.description.interfaceName) ? "" : $", {device.description.interfaceName}")})";
    }
}
