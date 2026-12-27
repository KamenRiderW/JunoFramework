using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：输入规矩认不认得出动作名写错、缺了玩法那一组、没引用动作资源这些问题。
    /// 查的是 InputRules；菜单 JunoFramework/自检工具/正反例：输入规矩，结果看 [InputRulesCheckTest] 日志
    /// （最后一行是 PASS / FAIL 数）。动作资源、场景文本都在内存里建，不产生文件；最后两例看整个项目。
    /// </summary>
    public static class InputRulesCheckTest
    {
        const string Tag = "[InputRulesCheckTest]";
        const string Map = "Gameplay";
        const string Where = "测试配置";
        static int _pass, _fail;

        static readonly (string owner, string name)[] Framework =
        {
            ("GameInputActions.Move", GameInputActions.Move), ("GameInputActions.Look", GameInputActions.Look),
            ("GameInputActions.Jump", GameInputActions.Jump), ("GameInputActions.Attack", GameInputActions.Attack),
            ("GameInputActions.Interact", GameInputActions.Interact), ("GameInputActions.Pause", GameInputActions.Pause),
        };

        public static void Run()
        {
            _pass = _fail = 0;
            var pause = new[] { GameInputActions.Pause };

            Expect("框架的动作都在、类型对", Asset(), Framework, pause, 0);
            Expect("资源里多出来的动作不算问题", AssetWith(("Dodge", InputActionType.Button, null)), Framework, pause, 0);
            Expect("热更加的动作名在资源里", AssetWith(("Dodge", InputActionType.Button, null)), Framework.Append(("Hot.Names.Dodge", "Dodge")), pause, 0);
            Expect("动作名不在资源里", Asset(), Framework.Append(("Hot.Names.Dash", "Dash")), pause, 1, "不是");
            Expect("大小写不一样", Asset(), Framework.Append(("Hot.Names.JumpLower", "jump")), pause, 1, "大小写");
            Expect("空的名字", Asset(), Framework.Append(("Hot.Names.Empty", "")), pause, 1, "空的");
            Expect("Move 是按键", AssetReplacing(("Move", InputActionType.Button, null)), Framework, pause, 1, "二维");
            Expect("Look 是一维的值", AssetReplacing(("Look", InputActionType.Value, "Axis")), Framework, pause, 1, "二维");
            Expect("Look 用 Pass Through + Vector2 可以", AssetReplacing(("Look", InputActionType.PassThrough, "Vector2")), Framework, pause, 0);
            Expect("Jump 是值", AssetReplacing(("Jump", InputActionType.Value, "Button")), Framework, pause, 1, "按键");
            Expect("资源里缺了框架的 Interact", AssetWithout(GameInputActions.Interact), Framework, pause, 1, "Interact");
            Expect("不受挡的动作不在资源里", Asset(), Framework, new[] { GameInputActions.Pause, "Menu" }, 1, "不受挡");

            var noMap = Asset();
            var mapProblems = InputRules.Problems(Framework, noMap, "Gameplay2", pause, Where);
            Check(mapProblems.Count == 1 && mapProblems[0].Contains("没有玩法那一组"), $"没有玩法那一组：{Describe(mapProblems)}");
            Object.DestroyImmediate(noMap);
            var nullProblems = InputRules.Problems(Framework, null, Map, pause, Where);
            Check(nullProblems.Count == 1 && nullProblems[0].Contains("没有引用"), $"没引用动作资源：{Describe(nullProblems)}");

            // 规则 5：场景、预制体里 Cinemachine 自带的输入控制器（按脚本 guid 找）
            string stockGuid = InputRules.ScriptGuid(typeof(Unity.Cinemachine.CinemachineInputAxisController));
            string ownGuid = InputRules.ScriptGuid(typeof(GameInputAxisController));
            Check(stockGuid != null && ownGuid != null && stockGuid != ownGuid, $"找得到两种输入控制器的脚本 guid（自带 {stockGuid}，GameInputAxisController {ownGuid}）");
            string Yaml(string guid) => $"--- !u!114 &1\nMonoBehaviour:\n  m_Script: {{fileID: 11500000, guid: {guid}, type: 3}}\n";
            var stock = InputRules.StockInputControllersIn("Test.prefab", Yaml(stockGuid) + Yaml(stockGuid), stockGuid).ToList();
            Check(stock.Count == 1 && stock[0].Contains("2 个") && stock[0].Contains(nameof(GameInputAxisController)), $"预制体里有自带的输入控制器：{Describe(stock)}");
            var own = InputRules.StockInputControllersIn("Test.prefab", Yaml(ownGuid), stockGuid).ToList();
            Check(own.Count == 0, $"预制体里用 GameInputAxisController：{Describe(own)}");

            var constants = InputRules.ActionNameConstants();
            bool hasFramework = Framework.All(f => constants.Any(c => c.name == f.name && c.owner.EndsWith(f.owner)));
            Check(hasFramework, $"找得到项目里的动作名常量：{constants.Count} 个（{string.Join(", ", constants.Select(c => c.owner))}）");
            bool projectOk = InputRules.Check(out string problem, out string report);
            Check(projectOk, projectOk ? "整个项目：" + report : "整个项目：" + problem);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>
        /// 内存里的动作资源：玩法那一组里是框架的六个动作（类型对），再加 extra；replace 换掉同名的一个，remove 去掉一个。
        /// </summary>
        static InputActionAsset Asset() => Build(null, null, new (string, InputActionType, string)[0]);

        static InputActionAsset AssetWith(params (string name, InputActionType type, string layout)[] extra) => Build(null, null, extra);

        static InputActionAsset AssetReplacing((string name, InputActionType type, string layout) replace) =>
            Build(replace, null, new (string, InputActionType, string)[0]);

        static InputActionAsset AssetWithout(string remove) => Build(null, remove, new (string, InputActionType, string)[0]);

        static InputActionAsset Build((string name, InputActionType type, string layout)? replace, string remove,
            (string name, InputActionType type, string layout)[] extra)
        {
            var actions = new List<(string name, InputActionType type, string layout)>
            {
                (GameInputActions.Move, InputActionType.Value, "Vector2"), (GameInputActions.Look, InputActionType.Value, "Vector2"),
                (GameInputActions.Jump, InputActionType.Button, null), (GameInputActions.Attack, InputActionType.Button, null),
                (GameInputActions.Interact, InputActionType.Button, null), (GameInputActions.Pause, InputActionType.Button, null),
            };
            if (replace is { } r) actions[actions.FindIndex(a => a.name == r.name)] = r;
            if (remove != null) actions.RemoveAll(a => a.name == remove);
            actions.AddRange(extra);
            var asset = ScriptableObject.CreateInstance<InputActionAsset>();
            asset.name = "TestActions";
            var map = asset.AddActionMap(Map);
            foreach (var (name, type, layout) in actions) map.AddAction(name, type, expectedControlLayout: layout);
            return asset;
        }

        static void Expect(string name, InputActionAsset asset, IEnumerable<(string owner, string name)> constants, string[] unblocked, int expected, string mustContain = null)
        {
            var problems = InputRules.Problems(constants, asset, Map, unblocked, Where);
            Object.DestroyImmediate(asset);
            bool ok = problems.Count == expected && (mustContain == null || problems.Any(p => p.Contains(mustContain)));
            Check(ok, $"{name}：{Describe(problems)}");
        }

        static string Describe(List<string> problems) => problems.Count == 0 ? "没有问题" : $"{problems.Count} 处：" + string.Join("；", problems);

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
