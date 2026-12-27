using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// G6-S18 正反例：RunWithOptions 的产品模拟和负例调试钩子只对本次运行生效。
    /// 运行结束的 ClearRunOverrides（SmokeTestRunner.Finish 调用）之后，后续正常 Run 回到按程序集/编译宏推断，
    /// 不再沿用模拟的 profile/能力/Skip。
    /// </summary>
    public static class RunWithOptionsStateCheckTest
    {
        const string Tag = "[RunWithOptionsStateCheckTest]";
        const string RegistryTypeName = "JunoFramework.Tests.TestSuiteRegistry";
        const string CapabilitiesTypeName = "JunoFramework.Tests.TestCapabilities";
        const string TestFrameworkAssemblyName = "JunoFramework.Tests.Framework";
        const string TestFrameworkAsmdef = "Assets/Scripts/Tests/JunoFramework.Tests.Framework.asmdef";

        static int _pass, _fail;
        static readonly List<string> _failed = new List<string>();

        /// <summary>跑正反例并通过日志给出 PASS/FAIL 摘要。</summary>
        public static string Run()
        {
            _pass = _fail = 0;
            _failed.Clear();
            try
            {
                CheckRunOverrides();
            }
            catch (Exception e)
            {
                Fail($"测试自身异常：{e}");
            }
            Debug.Log($"{Tag} 完成：PASS {_pass} / FAIL {_fail}");
            return _fail == 0
                ? $"{Tag} PASS {_pass} / FAIL 0"
                : $"{Tag} PASS {_pass} / FAIL {_fail}；失败：{string.Join("；", _failed)}";
        }

        static void CheckRunOverrides()
        {
            Type registry = FindType(RegistryTypeName);
            Type capabilities = FindType(CapabilitiesTypeName);
            if (registry == null)
            {
                if (File.Exists(BuildPaths.Resolve(TestFrameworkAsmdef)))
                    Fail($"找不到 {RegistryTypeName}（{TestFrameworkAssemblyName} 存在但类型没加载）");
                else
                    Debug.Log($"{Tag} 跳过：没有 {TestFrameworkAsmdef}（只带框架层时没有框架测试），没有 RunWithOptions 状态可查。");
                return;
            }

            MethodInfo clearRunOverrides = Method(registry, "ClearRunOverrides", Type.EmptyTypes);
            MethodInfo clearEditorConfiguration = Method(registry, "ClearEditorConfiguration", Type.EmptyTypes);
            MethodInfo reset = Method(registry, "Reset", Type.EmptyTypes);
            MethodInfo configure = registry.GetMethod("ConfigureForEditor", BindingFlags.Public | BindingFlags.Static);
            PropertyInfo expectedProfile = Property(registry, "ExpectedProfile");
            PropertyInfo expectedCapabilities = Property(registry, "ExpectedCapabilities");
            PropertyInfo expectedSkipTags = Property(registry, "ExpectedSkipTags");
            bool membersFound = clearRunOverrides != null && clearEditorConfiguration != null && reset != null &&
                                configure != null && expectedProfile != null && expectedCapabilities != null &&
                                expectedSkipTags != null;
            Check(membersFound, "找到 ClearRunOverrides/ClearEditorConfiguration/Reset/ConfigureForEditor/Expected*（G6-S18 的接口）");
            if (!membersFound) return;

            try
            {
                // 基线：没有产品模拟时按程序集/编译宏推断（Editor 里是 Full + All）。
                clearEditorConfiguration.Invoke(null, null);
                reset.Invoke(null, null);
                string inferredProfile = expectedProfile.GetValue(null).ToString();
                var inferredCapabilities = CapabilityList(expectedCapabilities);
                Check(expectedSkipTags.GetValue(null) == null, "前置：没有产品模拟时 ExpectedSkipTags 为空");

                // 模拟 RunWithOptions(FrameworkOnly, [])。
                object frameworkOnly = Enum.Parse(configure.GetParameters()[0].ParameterType, "FrameworkOnly");
                configure.Invoke(null, new object[] { frameworkOnly, new List<string>(), null });
                reset.Invoke(null, null);
                Check(expectedProfile.GetValue(null).ToString() == "FrameworkOnly",
                    "配置生效：模拟后 ExpectedProfile=FrameworkOnly");
                Check(CapabilityList(expectedCapabilities).Count == 0, "配置生效：模拟后能力为空");

                // 运行结束的清除（SmokeTestRunner.Finish 调的就是这个）。
                clearRunOverrides.Invoke(null, null);
                Check(expectedProfile.GetValue(null).ToString() == inferredProfile,
                    $"反例：运行结束后后续 Run 回到推断 profile（{inferredProfile}），不再沿用 FrameworkOnly");
                Check(CapabilityList(expectedCapabilities).SequenceEqual(inferredCapabilities),
                    "反例：运行结束后能力回到推断值（Editor 默认 All），不再沿用空能力");
                Check(expectedSkipTags.GetValue(null) == null, "反例：运行结束后 ExpectedSkipTags 清空");

                // 清单级验证：Reset 之后正常 Run 按推断 profile/能力重建。
                reset.Invoke(null, null);
                Check(expectedProfile.GetValue(null).ToString() == inferredProfile &&
                      CapabilityList(expectedCapabilities).SequenceEqual(inferredCapabilities),
                    "反例：Reset 后正常 Run 的清单按推断 profile/能力重建");

                // 负例调试钩子也在运行结束时清掉，否则后续运行会继续假装缺模块/缺游戏测试。
                if (capabilities == null)
                {
                    Fail("找不到 JunoFramework.Tests.TestCapabilities，无法验证调试钩子清理");
                    return;
                }
                MethodInfo markMissing = Method(capabilities, "DebugMarkModuleMissing", new[] { typeof(string) });
                MethodInfo moduleAvailable = Method(capabilities, "ModuleAvailable", new[] { typeof(string) });
                PropertyInfo assumeMissing = capabilities.GetProperty("DebugAssumeGameTestsMissing", BindingFlags.Public | BindingFlags.Static);
                if (markMissing == null || moduleAvailable == null || assumeMissing == null)
                {
                    Fail("找不到 TestCapabilities 的调试钩子（DebugMarkModuleMissing/ModuleAvailable/DebugAssumeGameTestsMissing）");
                    return;
                }
                markMissing.Invoke(null, new object[] { "JUNOFRAMEWORK_MODULE_GAME_NET" });
                assumeMissing.SetValue(null, true);
                Check(!(bool)moduleAvailable.Invoke(null, new object[] { "JUNOFRAMEWORK_MODULE_GAME_NET" }),
                    "前置：DebugMarkModuleMissing 让模块看起来不可用");
                clearRunOverrides.Invoke(null, null);
                Check((bool)moduleAvailable.Invoke(null, new object[] { "JUNOFRAMEWORK_MODULE_GAME_NET" }),
                    "反例：运行结束清掉 DebugMarkModuleMissing");
                Check(!(bool)assumeMissing.GetValue(null), "反例：运行结束清掉 DebugAssumeGameTestsMissing");
            }
            finally
            {
                clearRunOverrides.Invoke(null, null);
                reset.Invoke(null, null);
            }
        }

        static List<string> CapabilityList(PropertyInfo property) =>
            ((IReadOnlyList<string>)property.GetValue(null) ?? Array.Empty<string>()).ToList();

        static MethodInfo Method(Type type, string name, Type[] parameters) =>
            type.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, parameters, null);

        static PropertyInfo Property(Type type, string name) =>
            type.GetProperty(name, BindingFlags.Public | BindingFlags.Static);

        static Type FindType(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type;
                try
                {
                    type = assembly.GetType(name, false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (type != null) return type;
            }
            try
            {
                return Assembly.Load(TestFrameworkAssemblyName).GetType(name, false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {what}");
            }
            else
            {
                _fail++;
                _failed.Add(what);
                Debug.LogError($"{Tag} FAIL {what}");
            }
        }

        static void Fail(string what) => Check(false, what);
    }
}
