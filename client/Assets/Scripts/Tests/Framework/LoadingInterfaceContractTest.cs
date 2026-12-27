using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using JunoFramework.Game.Contracts;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 加载界面纯 C# 契约测试：切换阈值策略、登记/场景映射/冲突/撤销/重置、首场景覆盖。
    /// 不注册到 TestSuiteRegistry，冒烟计数不变；默认只打 Unity 日志，外部设置环境变量 JUNOFRAMEWORK_LOADING_TEST_LOG_DIR 时另把日志写入该目录。
    /// </summary>
    public static class LoadingInterfaceContractTest
    {
        const string Tag = "[LoadingInterfaceContractTest]";

        static readonly List<string> Lines = new List<string>();
        static readonly List<string> LoadingErrors = new List<string>();
        static int _pass;
        static int _fail;
        static bool _listening;

        public static string Run()
        {
            Lines.Clear();
            LoadingErrors.Clear();
            _pass = 0;
            _fail = 0;
            Application.logMessageReceived += OnLog;
            _listening = true;
            try
            {
                LoadingInterfaceRegistry.Reset();
                StartupSceneProvider.Reset();
                SwapPolicyContract();
                StartupSceneProviderContract();
                RegistryContract();
                RegistryChangeContract();
                StateContract();
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }
            finally
            {
                LoadingInterfaceRegistry.Reset();
                StartupSceneProvider.Reset();
                if (_listening)
                {
                    Application.logMessageReceived -= OnLog;
                    _listening = false;
                }
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            Lines.Add(summary);
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
            WriteOptionalLog();
            return summary;
        }

        static void WriteOptionalLog()
        {
            string dir;
            try
            {
                dir = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_LOADING_TEST_LOG_DIR");
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "pure.log"), string.Join("\n", Lines) + "\n", new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: 可选日志写入失败：{e.Message}");
            }
        }

        static void SwapPolicyContract()
        {
            const float threshold = 0.90f;
            Check(Math.Abs(LoadingInterfaceSwapPolicy.DefaultThreshold - 0.90f) < 1e-6f, "默认阈值常量是 0.90");
            Check(LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.899f, threshold), "0.899 < 0.90：允许切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.900f, threshold), "0.900 == 0.90：不切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.901f, threshold), "0.901 > 0.90：不切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, true, 0.10f, threshold), "Ending 为 true：不切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(false, false, 0.10f, threshold), "已隐藏（visible=false）：不切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(false, true, 0.10f, threshold), "隐藏且 Ending：不切换");
            Check(LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.499f, 0.50f), "非默认阈值 0.5：0.499 允许");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.50f, 0.50f), "非默认阈值 0.5：0.500 不切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.501f, 0.50f), "非默认阈值 0.5：0.501 不切换");
            Check(LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.949f, 0.95f), "非默认阈值 0.95：0.949 允许");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.95f, 0.95f), "非默认阈值 0.95：0.950 不切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0f, 0f), "阈值 0：任何进度都不切换");
            Check(LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.999f, 1f), "阈值 1：0.999 允许");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 1f, 1f), "阈值 1：1.0 不切换");
            Check(!LoadingInterfaceSwapPolicy.ShouldSwap(true, false, 0.10f, float.NaN), "NaN 阈值：不切换");
        }

        static void StartupSceneProviderContract()
        {
            StartupSceneProvider.Reset();
            Check(StartupSceneProvider.Current == null, "首场景覆盖默认 null");
            ClearErrors();
            Check(StartupSceneProvider.SetFirstScene("Scene/OverrideA"), "登记首场景返回 true");
            Check(StartupSceneProvider.Current == "Scene/OverrideA" && LoadingErrors.Count == 0, "登记后 Current 生效且无错误日志");
            int before = LoadingErrors.Count;
            Check(!StartupSceneProvider.SetFirstScene(null), "null 首场景被拒绝");
            Check(!StartupSceneProvider.SetFirstScene(""), "空首场景被拒绝");
            Check(!StartupSceneProvider.SetFirstScene("   "), "空白首场景被拒绝");
            Check(LoadingErrors.Count == before + 3 && StartupSceneProvider.Current == "Scene/OverrideA", "非法首场景各记一条错误并保留原值");
            StartupSceneProvider.Reset();
            Check(StartupSceneProvider.Current == null, "Reset 清掉首场景覆盖");
        }

        static void RegistryContract()
        {
            LoadingInterfaceRegistry.Reset();
            ClearErrors();
            Check(LoadingInterfaceRegistry.FrameworkPublic == "FrameworkPublic", "内置公共界面 id 固定为 FrameworkPublic");
            LoadingInterfaceSnapshot empty = LoadingInterfaceRegistry.Snapshot();
            Check(empty.IsEmpty && empty.Interfaces.Count == 0 && empty.Mappings.Count == 0, "Reset 后快照为空");
            Check(!LoadingInterfaceRegistry.TryResolve("Scene/Unmapped", out _) && LoadingErrors.Count == 0, "未映射场景解析失败且不记错误");

            Check(LoadingInterfaceRegistry.TryGet(LoadingInterfaceRegistry.FrameworkPublic, out LoadingInterfaceDescriptor pub)
                  && pub.IsFrameworkPublic && pub.Id == LoadingInterfaceRegistry.FrameworkPublic && pub.PrefabKey == string.Empty,
                "内置公共界面可以用保留 id 查到（无预制体 key）");
            Check(!LoadingInterfaceRegistry.TryGet("MissingInterface", out _), "未登记的 id 查不到");
            Check(LoadingErrors.Count == 0, "查询不记错误");

            int before = LoadingErrors.Count;
            Check(!LoadingInterfaceRegistry.Register("", "UI/Key"), "空界面 id 登记被拒绝");
            Check(!LoadingInterfaceRegistry.Register(null, "UI/Key"), "null 界面 id 登记被拒绝");
            Check(!LoadingInterfaceRegistry.Register("TestInterface", ""), "空 prefab key 登记被拒绝");
            Check(!LoadingInterfaceRegistry.Register("TestInterface", null), "null prefab key 登记被拒绝");
            Check(!LoadingInterfaceRegistry.Register(LoadingInterfaceRegistry.FrameworkPublic, "UI/Any"), "覆盖内置公共界面被拒绝");
            Check(LoadingErrors.Count == before + 5, "非法登记各记一条错误日志");
            Check(LoadingInterfaceRegistry.Snapshot().IsEmpty, "被拒绝的登记不进快照");

            ClearErrors();
            Check(LoadingInterfaceRegistry.Register("TestInterface", "UI/TestPrefab") && LoadingErrors.Count == 0, "登记自定义界面成功且无错误");
            Check(LoadingInterfaceRegistry.Register("TestInterface", "UI/TestPrefab") && LoadingErrors.Count == 0,
                "重复登记同值 = no-op（绝不 Error）");
            before = LoadingErrors.Count;
            Check(!LoadingInterfaceRegistry.Register("TestInterface", "UI/OtherPrefab") && LoadingErrors.Count == before + 1,
                "重复登记异值 = 一条 Error");
            Check(ContainsError("already registered with prefab key 'UI/TestPrefab'") && ContainsError("UI/OtherPrefab"),
                "异值冲突错误带上双方来源");
            Check(LoadingInterfaceRegistry.TryGet("TestInterface", out LoadingInterfaceDescriptor first)
                  && first.PrefabKey == "UI/TestPrefab", "异值冲突保留先登记的");
            LoadingInterfaceSnapshot one = LoadingInterfaceRegistry.Snapshot();
            Check(one.Interfaces.Count == 1 && one.Interfaces[0].Id == "TestInterface" && one.Interfaces[0].PrefabKey == "UI/TestPrefab",
                "快照包含已登记界面");
            Check(!LoadingInterfaceRegistry.TryResolve("Scene/NoMapping", out _), "只登记界面没映射时解析失败");

            ClearErrors();
            Check(!LoadingInterfaceRegistry.MapScene("", "TestInterface") && LoadingErrors.Count == 1, "空场景 key 映射被拒绝并记错误");
            Check(!LoadingInterfaceRegistry.MapScene(null, "TestInterface") && LoadingErrors.Count == 2, "null 场景 key 映射被拒绝并记错误");
            Check(!LoadingInterfaceRegistry.MapScene("Scene/A", "") && LoadingErrors.Count == 3, "空界面 id 映射被拒绝并记错误");
            Check(!LoadingInterfaceRegistry.MapScene("Scene/A", null) && LoadingErrors.Count == 4, "null 界面 id 映射被拒绝并记错误");

            ClearErrors();
            Check(LoadingInterfaceRegistry.MapScene("Scene/A", "TestInterface") && LoadingErrors.Count == 0, "场景映射登记成功且无错误");
            Check(LoadingInterfaceRegistry.MapScene("Scene/A", "TestInterface") && LoadingErrors.Count == 0,
                "重复场景映射同值 = no-op（绝不 Error）");
            Check(LoadingInterfaceRegistry.TryResolve("Scene/A", out LoadingInterfaceDescriptor resolved)
                  && resolved.Id == "TestInterface" && resolved.PrefabKey == "UI/TestPrefab" && !resolved.IsFrameworkPublic,
                "映射场景解析到目标界面");
            Check(LoadingInterfaceRegistry.Register("SecondInterface", "UI/SecondPrefab"), "登记第二套界面");
            before = LoadingErrors.Count;
            Check(!LoadingInterfaceRegistry.MapScene("Scene/A", "SecondInterface") && LoadingErrors.Count == before + 1,
                "重复场景映射异值 = 一条 Error");
            Check(ContainsError("already mapped to loading interface 'TestInterface'") && ContainsError("SecondInterface"),
                "映射异值冲突错误带上双方来源");
            Check(LoadingInterfaceRegistry.TryResolve("Scene/A", out resolved) && resolved.Id == "TestInterface", "映射冲突保留先映射的");

            ClearErrors();
            Check(LoadingInterfaceRegistry.MapScene("Scene/B", "SecondInterface"), "登记第二个场景映射");
            Check(LoadingInterfaceRegistry.MapScene("Scene/C", "UnknownInterface"), "允许映射到未登记 id（解析时检查）");
            Check(LoadingInterfaceRegistry.MapScene("Scene/P", LoadingInterfaceRegistry.FrameworkPublic), "允许显式映射到框架公共界面");
            Check(LoadingErrors.Count == 0, "映射登记本身不因未知 id 记错误");
            before = LoadingErrors.Count;
            Check(!LoadingInterfaceRegistry.TryResolve("Scene/C", out _) && LoadingErrors.Count == before + 1,
                "映射到未知 id 解析失败并记一条错误");
            Check(ContainsError("mapped to unknown loading interface 'UnknownInterface'"), "未知 id 解析错误说明场景和 id");
            Check(LoadingInterfaceRegistry.TryResolve("Scene/B", out resolved) && resolved.Id == "SecondInterface" && resolved.PrefabKey == "UI/SecondPrefab",
                "第二个场景解析正确");
            Check(LoadingInterfaceRegistry.TryResolve("Scene/P", out resolved) && resolved.IsFrameworkPublic
                  && resolved.Id == LoadingInterfaceRegistry.FrameworkPublic, "显式映射到公共界面解析成功");
            Check(LoadingErrors.Count == before + 1, "成功解析不额外记错误");

            Check(LoadingInterfaceRegistry.Register("AlphaInterface", "UI/AlphaPrefab"), "登记按 id 排序用的界面");
            LoadingInterfaceSnapshot snapshot = LoadingInterfaceRegistry.Snapshot();
            Check(snapshot.Interfaces.Count == 3
                  && snapshot.Interfaces[0].Id == "AlphaInterface"
                  && snapshot.Interfaces[1].Id == "SecondInterface"
                  && snapshot.Interfaces[2].Id == "TestInterface",
                "快照界面按 id 排序");
            Check(snapshot.Mappings.Count == 4
                  && snapshot.Mappings[0].SceneKey == "Scene/A"
                  && snapshot.Mappings[1].SceneKey == "Scene/B"
                  && snapshot.Mappings[2].SceneKey == "Scene/C"
                  && snapshot.Mappings[3].SceneKey == "Scene/P",
                "快照场景映射按场景 key 排序");

            ClearErrors();
            Check(LoadingInterfaceRegistry.Unregister("TestInterface") && LoadingErrors.Count == 0, "注销已登记界面成功");
            Check(!LoadingInterfaceRegistry.TryGet("TestInterface", out _), "注销后界面查不到");
            Check(!LoadingInterfaceRegistry.TryResolve("Scene/A", out _) && LoadingErrors.Count == 0,
                "注销连带清掉映射到它的场景，解析回退且不报未知 id 错误");
            Check(LoadingInterfaceRegistry.Snapshot().Mappings.Count == 3 && !LoadingInterfaceRegistry.Snapshot().IsEmpty,
                "注销后其他映射仍保留");
            Check(!LoadingInterfaceRegistry.Unregister("TestInterface") && LoadingErrors.Count == 0, "重复注销返回 false 无错误");
            before = LoadingErrors.Count;
            Check(!LoadingInterfaceRegistry.Unregister(LoadingInterfaceRegistry.FrameworkPublic) && LoadingErrors.Count == before + 1,
                "注销内置公共界面被拒绝并记错误");
            Check(!LoadingInterfaceRegistry.Unregister("") && LoadingErrors.Count == before + 2, "空 id 注销被拒绝");
            Check(!LoadingInterfaceRegistry.Unregister(null) && LoadingErrors.Count == before + 3, "null id 注销被拒绝");

            ClearErrors();
            Check(LoadingInterfaceRegistry.RemoveMapping("Scene/B") && LoadingErrors.Count == 0, "删掉场景映射成功");
            Check(!LoadingInterfaceRegistry.TryResolve("Scene/B", out _) && LoadingErrors.Count == 0, "删掉映射后解析失败无错误");
            Check(!LoadingInterfaceRegistry.RemoveMapping("Scene/B") && LoadingErrors.Count == 0, "重复删映射返回 false 无错误");
            Check(!LoadingInterfaceRegistry.RemoveMapping("") && LoadingErrors.Count == 1, "空场景删映射被拒绝并记错误");
            Check(!LoadingInterfaceRegistry.RemoveMapping(null) && LoadingErrors.Count == 2, "null 场景删映射被拒绝并记错误");

            LoadingInterfaceRegistry.Reset();
            ClearErrors();
            Check(LoadingInterfaceRegistry.Snapshot().IsEmpty && LoadingErrors.Count == 0, "Reset 清空自定义界面和映射");
            Check(LoadingInterfaceRegistry.TryGet(LoadingInterfaceRegistry.FrameworkPublic, out pub) && pub.IsFrameworkPublic,
                "Reset 后内置公共界面仍可用");
            Check(!LoadingInterfaceRegistry.TryResolve("Scene/C", out _) && LoadingErrors.Count == 0,
                "Reset 后旧映射不再解析且不报错误");
        }

        static void RegistryChangeContract()
        {
            LoadingInterfaceRegistry.Reset();
            int changed = 0;
            Action handler = () => changed++;
            LoadingInterfaceRegistry.Changed += handler;
            try
            {
                int version = LoadingInterfaceRegistry.Version;
                Check(LoadingInterfaceRegistry.Register("ChangeA", "UI/ChangeA"), "change contract: register interface");
                int afterRegister = LoadingInterfaceRegistry.Version;
                Check(afterRegister == version + 1 && changed == 1, "registering a new interface bumps Version and fires Changed once");
                Check(LoadingInterfaceRegistry.Register("ChangeA", "UI/ChangeA") && LoadingInterfaceRegistry.Version == afterRegister
                      && changed == 1, "same-value register is a no-op (no Version bump, no Changed)");
                Check(LoadingInterfaceRegistry.MapScene("Scene/Change", "ChangeA"), "change contract: map scene");
                int afterMap = LoadingInterfaceRegistry.Version;
                Check(afterMap == afterRegister + 1 && changed == 2, "mapping a scene bumps Version and fires Changed once");
                Check(LoadingInterfaceRegistry.MapScene("Scene/Change", "ChangeA") && LoadingInterfaceRegistry.Version == afterMap
                      && changed == 2, "same-value mapping is a no-op (no Version bump, no Changed)");
                Check(LoadingInterfaceRegistry.RemoveMapping("Scene/Change") && LoadingInterfaceRegistry.Version == afterMap + 1 && changed == 3,
                    "removing a mapping bumps Version and fires Changed once");
                Check(!LoadingInterfaceRegistry.RemoveMapping("Scene/Change") && LoadingInterfaceRegistry.Version == afterMap + 1
                      && changed == 3, "removing a missing mapping is a no-op");
                LoadingInterfaceRegistry.MapScene("Scene/Change", "ChangeA");
                int beforeUnregister = LoadingInterfaceRegistry.Version;
                Check(LoadingInterfaceRegistry.Unregister("ChangeA") && LoadingInterfaceRegistry.Version == beforeUnregister + 1
                      && changed == 5 && LoadingInterfaceRegistry.Snapshot().IsEmpty,
                    "unregistering bumps Version, fires Changed once and clears mappings");
                int beforeNoopUnregister = LoadingInterfaceRegistry.Version;
                Check(!LoadingInterfaceRegistry.Unregister("ChangeA") && LoadingInterfaceRegistry.Version == beforeNoopUnregister
                      && changed == 5, "unregistering a missing interface is a no-op");
                LoadingInterfaceRegistry.Reset();
                Check(LoadingInterfaceRegistry.Version == beforeNoopUnregister + 1 && changed == 6,
                    "Reset bumps Version and fires Changed");
            }
            finally
            {
                LoadingInterfaceRegistry.Changed -= handler;
                LoadingInterfaceRegistry.Reset();
            }
        }

        static void StateContract()
        {
            var state = new LoadingInterfaceState(
                true, 0.5f, 0.4f, null, "message", false, true, "prompt", "Yes", null, true, 0.25f, true);
            Check(state.IsVisible && state.ProgressValue == 0.5f && state.DisplayedProgress == 0.4f && state.Stage == "",
                "状态快照保留数值、阶段 null 归一为空串");
            Check(state.Message == "message" && !state.BarVisible && state.PromptVisible && state.PromptMessage == "prompt"
                  && state.PromptFirstButton == "Yes" && state.PromptSecondButton == null && state.PromptAwaiting
                  && state.FadeAlpha == 0.25f && state.Ending,
                "状态快照保留消息/提示/淡入淡出/收尾字段");
            var defaults = default(LoadingInterfaceState);
            Check(!defaults.IsVisible && !defaults.Ending && defaults.PromptSecondButton == null
                  && string.IsNullOrEmpty(defaults.Stage),
                "状态快照默认值安全");
        }

        static void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Assert && type != LogType.Exception) return;
            if (condition == null || condition.IndexOf("[Loading]", StringComparison.Ordinal) < 0) return;
            LoadingErrors.Add(condition);
        }

        static void ClearErrors() => LoadingErrors.Clear();

        static bool ContainsError(string part)
        {
            foreach (string error in LoadingErrors)
                if (error != null && error.IndexOf(part, StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        static void Check(bool ok, string message)
        {
            if (ok) _pass++;
            else _fail++;
            string line = $"{Tag} {(ok ? "PASS" : "FAIL")}: {message}";
            Lines.Add(line);
            if (ok) Debug.Log(line);
            else Debug.LogError(line);
        }
    }
}
