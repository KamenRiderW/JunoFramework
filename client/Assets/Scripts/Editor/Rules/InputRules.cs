using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using JunoFramework.Game;
using JunoFramework.Game.Input;
using Unity.Cinemachine;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using UnityEngine.InputSystem;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 输入规矩：构建前检查输入配置、动作名和动作资源对得上，以及有没有绕过 GameInput 的输入组件。
    /// docs/modules/input-camera-rendering-quality.md。Addressables 完整构建和热更构建前（出包也经过它）、正式包内容检查都会跑，
    /// 也可以用菜单 JunoFramework/检查/输入规矩。正反例：菜单 JunoFramework/自检工具/正反例：输入规矩（InputRulesCheckTest）。
    /// 1. 输入配置：Addressables 里有 key 为 FrameworkKeys.Input_GameInput 的 GameInputConfig，它引用了输入动作资源，资源里有配置写的玩法那一组。
    /// 2. 动作名：标了 [InputActionNames] 的类里的 const string（随包、热更、测试程序集都找）不是空的，都是玩法那一组里的动作，
    ///    大小写也一样（GameInput 按名字取时区分大小写，找不到打 [Input] 错误、读到 0）。
    /// 3. 框架预先放好的动作类型对（GameInput 的属性按这个读）：Move、Look 是二维的值（Value / Pass Through，Vector2），Jump、Attack、Interact、Pause 是按键（Button）。
    /// 4. 配置里不受挡的动作（UnblockedActions）都在玩法那一组里。
    /// 5. 场景、预制体（Assets 下全部）里没有 Cinemachine 自带的输入控制器 CinemachineInputAxisController：它直接读 Input System 的动作，
    ///    绕过 GameInput（挡住玩法输入时镜头不停、触屏的转镜头区域转不了）；虚拟相机的镜头输入用 GameInputAxisController
    ///    （Cinemachine 菜单建 FreeLook 这类相机时会自动加上自带的那个，要换掉）。按文件内容查脚本的 guid，不用打开场景。
    /// 输入配置和动作资源在 Common 分组里，能热更；热更代码也能加新的动作名常量，所以完整构建、热更构建前都查。
    /// </summary>
    public static class InputRules
    {
        /// <summary>框架预先放好的动作要的类型：二维值的、按键的。</summary>
        static readonly string[] VectorActions = { GameInputActions.Move, GameInputActions.Look };
        static readonly string[] ButtonActions = { GameInputActions.Jump, GameInputActions.Attack, GameInputActions.Interact, GameInputActions.Pause };

        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log("[InputRules] " + report);
            else Debug.LogError("[InputRules] " + problem);
        }

        /// <summary>检查整个项目。没问题返回 true（report 写着查了什么）；有问题时 problem 列出每一处。</summary>
        public static bool Check(out string problem, out string report)
        {
            report = null;
            var config = FindConfig(AddressableAssetSettingsDefaultObject.Settings, out string configPath, out string configProblem);
            var constants = ActionNameConstants();
            var problems = config == null
                ? new List<string> { configProblem }
                : Problems(constants, config.Actions, config.GameplayMap, config.UnblockedActions, configPath);
            string stockGuid = ScriptGuid(typeof(CinemachineInputAxisController));
            int files = 0;
            if (stockGuid == null) problems.Add($"找不到 {nameof(CinemachineInputAxisController)} 的脚本（Cinemachine 升级后改了名字？），查不了场景、预制体里的镜头输入");
            else
            {
                foreach (string path in SceneAndPrefabFiles())
                {
                    files++;
                    problems.AddRange(StockInputControllersIn(path, File.ReadAllText(path), stockGuid));
                }
            }
            if (problems.Count > 0)
            {
                problem = $"输入规矩有 {problems.Count} 处不对（docs/modules/input-camera-rendering-quality.md）：\n- " + string.Join("\n- ", problems);
                return false;
            }
            problem = null;
            int classes = constants.Select(c => c.owner.Substring(0, c.owner.LastIndexOf('.'))).Distinct().Count();
            report = $"输入：{constants.Count} 个动作名（{classes} 个标了 [InputActionNames] 的类）都在 {config.Actions.name} 的 {config.GameplayMap} 一组里，" +
                     $"框架预先放好的动作类型对，不受挡的 {string.Join("、", config.UnblockedActions ?? new string[0])} 也在（{configPath}）；" +
                     $"{files} 个场景和预制体里没有 Cinemachine 自带的输入控制器";
            return true;
        }

        /// <summary>规则 5：一个场景 / 预制体文件里的 CinemachineInputAxisController（stockGuid 是它的脚本的 guid，按 m_Script 那一行找）。</summary>
        public static IEnumerable<string> StockInputControllersIn(string path, string text, string stockGuid)
        {
            int count = 0, at = 0;
            string needle = $"guid: {stockGuid},";
            while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
            {
                count++;
                at += needle.Length;
            }
            if (count > 0)
                yield return $"{path}：有 {count} 个 Cinemachine 自带的 {nameof(CinemachineInputAxisController)}（直接读 Input System，挡住玩法输入时镜头不停），" +
                             $"换成 {nameof(GameInputAxisController)}（镜头输入从 GameInput 读）";
        }

        /// <summary>某个组件类的脚本资源的 guid（包里的也找）；找不到返回 null。</summary>
        public static string ScriptGuid(Type type)
        {
            foreach (string guid in AssetDatabase.FindAssets($"t:MonoScript {type.Name}"))
            {
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(guid));
                if (script != null && script.GetClass() == type) return guid;
            }
            return null;
        }

        static IEnumerable<string> SceneAndPrefabFiles() =>
            AssetDatabase.FindAssets("t:Scene t:Prefab", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(".unity", StringComparison.Ordinal) || p.EndsWith(".prefab", StringComparison.Ordinal)).Distinct().OrderBy(p => p);

        /// <summary>Addressables 里 key 为 Input/GameInput 的输入配置。找不到时 problem 写着原因。</summary>
        public static GameInputConfig FindConfig(AddressableAssetSettings settings, out string path, out string problem)
        {
            path = null;
            problem = null;
            if (settings == null)
            {
                problem = "找不到 Addressables 设置，查不了输入配置";
                return null;
            }
            var entry = settings.groups.Where(g => g != null).SelectMany(g => g.entries).FirstOrDefault(e => e.address == FrameworkKeys.Input_GameInput);
            if (entry == null)
            {
                problem = $"Addressables 里没有 key 为 {FrameworkKeys.Input_GameInput} 的输入配置（GameInputConfig，放 Common 分组；没有它玩法动作全部读到 0）";
                return null;
            }
            path = entry.AssetPath;
            var config = AssetDatabase.LoadAssetAtPath<GameInputConfig>(path);
            if (config == null) problem = $"key {FrameworkKeys.Input_GameInput} 对应的 {path} 不是 GameInputConfig";
            return config;
        }

        /// <summary>标了 [InputActionNames] 的类里的 const string：(类名.字段名, 值)。</summary>
        public static List<(string owner, string name)> ActionNameConstants()
        {
            var result = new List<(string owner, string name)>();
            foreach (var type in TypeCache.GetTypesWithAttribute<InputActionNamesAttribute>().OrderBy(t => t.FullName))
            {
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    if (field.IsLiteral && field.FieldType == typeof(string)) result.Add(($"{type.FullName}.{field.Name}", (string)field.GetRawConstantValue()));
            }
            return result;
        }

        /// <summary>
        /// 动作名、动作类型、不受挡的动作对不对（规则 2–4）。where 是配置的位置（出现在问题说明里）。正反例直接调它，用内存里建的动作资源。
        /// </summary>
        public static List<string> Problems(IEnumerable<(string owner, string name)> constants, InputActionAsset actions, string mapName,
            IEnumerable<string> unblocked, string where)
        {
            var problems = new List<string>();
            if (actions == null)
            {
                problems.Add($"{where} 没有引用输入动作资源");
                return problems;
            }
            var map = actions.actionMaps.FirstOrDefault(m => m.name == mapName);
            if (map == null)
            {
                problems.Add($"输入动作资源 {actions.name} 里没有玩法那一组 \"{mapName}\"（{where} 的 Gameplay Map）");
                return problems;
            }
            InputAction Find(string name) => map.actions.FirstOrDefault(a => a.name == name);
            foreach (var (owner, name) in constants)
            {
                if (string.IsNullOrEmpty(name)) problems.Add($"{owner} 是空的");
                else if (Find(name) == null)
                {
                    var other = map.actions.FirstOrDefault(a => string.Equals(a.name, name, StringComparison.OrdinalIgnoreCase));
                    problems.Add(other != null
                        ? $"{owner} = \"{name}\"，{actions.name} 的 {mapName} 一组里叫 \"{other.name}\"（大小写不一样，GameInput 按名字取时区分大小写）"
                        : $"{owner} = \"{name}\" 不是 {actions.name} 的 {mapName} 一组里的动作（按这个名字取会打 [Input] 错误、读到 0）");
                }
            }
            foreach (string name in VectorActions)
            {
                var action = Find(name);
                if (action != null && (action.type == InputActionType.Button || action.expectedControlType != "Vector2"))
                    problems.Add($"{actions.name} 的 {name} 要是二维的值（Action Type 选 Value 或 Pass Through，Control Type 选 Vector2），现在是 {action.type} / {(string.IsNullOrEmpty(action.expectedControlType) ? "(任意)" : action.expectedControlType)}");
            }
            foreach (string name in ButtonActions)
            {
                var action = Find(name);
                if (action != null && action.type != InputActionType.Button)
                    problems.Add($"{actions.name} 的 {name} 要是按键（Action Type 选 Button），现在是 {action.type}");
            }
            foreach (string name in unblocked ?? Enumerable.Empty<string>())
            {
                if (Find(name) == null) problems.Add($"{where} 里不受挡的动作 \"{name}\" 不在 {actions.name} 的 {mapName} 一组里");
            }
            return problems;
        }
    }
}
