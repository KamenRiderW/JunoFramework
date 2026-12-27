using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using JunoFramework.Game;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：系统设置规矩认不认得出 NaN、无穷、负数、低于下限、null 数组这些坏值，报没报资产路径、字段和值。
    /// 空数组（长度 0）不算坏值：规矩是每一项都有限、不低于下限，没有项就没有违反；只有 null 数组算坏值。
    /// 查的是 SystemSettingsCheck / SystemSettings.ValueProblems；坏值都在内存里造，不产生文件；最后一例看整个项目的资产。
    /// 结果看 [SystemSettingsCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// </summary>
    public static class SystemSettingsCheckTest
    {
        const string Tag = "[SystemSettingsCheckTest]";
        const string TestPath = "Assets/Test/SystemSettings.asset";
        static int _pass, _fail;
        static readonly List<Object> Created = new List<Object>();

        public static void Run()
        {
            _pass = _fail = 0;
            try
            {
                var defaults = Track(ScriptableObject.CreateInstance<SystemSettings>());
                Check(defaults.ValueProblems().Count == 0, $"默认值没有坏值：{Describe(defaults.ValueProblems())}");
                Check(SystemSettingsCheck.Check(defaults, TestPath, out string okProblem, out string okReport),
                    $"默认值通过：{okProblem ?? okReport}");
                Check(okReport != null && okReport.Contains(TestPath), $"报告带资产路径：{okReport}");

                // 字段/值/资产路径：坏值失败时三样都要在。
                var bad = Track(ScriptableObject.CreateInstance<SystemSettings>());
                Set(bad, "_defaultFrameRate", 0);
                Set(bad, "_catalogTimeBudgetSeconds", float.NaN);
                Check(!SystemSettingsCheck.Check(bad, TestPath, out string problem, out string report),
                    "默认帧率 0 + 时限 NaN：不通过");
                Check(report == null, "失败时没有报告");
                Check(problem != null && problem.Contains(TestPath), $"失败信息带资产路径：{problem}");
                Check(problem != null && problem.Contains("_defaultFrameRate"), $"失败信息带字段：{problem}");
                Check(problem != null && problem.Contains("0"), $"失败信息带字段的值：{problem}");
                Check(problem != null && problem.Contains("NaN"), $"失败信息带 NaN：{problem}");

                BadInt("_defaultFrameRate", 0, "_defaultFrameRate", "不能小于 1");
                BadInt("_fullDownloadBatchBundles", 0, "_fullDownloadBatchBundles", "不能小于 1");
                BadFloat("_reconnectGiveUpSeconds", 0.5f, "_reconnectGiveUpSeconds", "不能小于 1");
                BadInt("_uiVoices", 0, "_uiVoices", "不能小于 1");
                BadFloat("_catalogTimeBudgetSeconds", float.NaN, "_catalogTimeBudgetSeconds", "NaN");
                BadFloat("_catalogTimeBudgetSeconds", float.PositiveInfinity, "_catalogTimeBudgetSeconds", "Infinity");
                BadFloat("_connectTimeoutSeconds", -1f, "_connectTimeoutSeconds", "不能小于 0");
                BadFloat("_mobileDataAskMb", -50f, "_mobileDataAskMb", "不能小于 0");
                BadArray("_catalogRetryDelays", new[] { 1f, float.NaN }, "[1]", "NaN");
                BadArray("_downloadRetryDelays", new[] { -2f, 5f }, "[0]", "不能小于 0");
                BadArray("_reconnectDelays", new[] { 1f, float.PositiveInfinity }, "[1]", "Infinity");
                BadNullableArray("_catalogRetryDelays");
                EmptyArrays();
                BadVector("_portraitMaxAspect", new Vector2(0f, float.NaN), ".y", "NaN");
                BadVector("_portraitMaxAspect", new Vector2(-9f, 16f), ".x", "不能小于 0");
                BadWindowSizes("_landscapeWindowSizes", new[] { new Vector2Int(-5, 720) }, "[0].x");
                BadWindowSizes("_portraitWindowSizes", new[] { new Vector2Int(450, -800) }, "[0].y");

                FieldCoverage();
                ClampedProperties();
                OnValidateKeepsValues();

                bool projectOk = SystemSettingsCheck.Check(out string projectProblem, out string projectReport);
                Check(projectOk, projectOk
                    ? "整个项目：" + projectReport
                    : "整个项目：" + projectProblem);
                Check(projectReport != null && projectReport.Contains("Assets/Data/System/SystemSettings.asset"),
                    $"整个项目的报告带资产路径：{projectReport}");
            }
            finally
            {
                foreach (var o in Created) if (o != null) Object.DestroyImmediate(o);
                Created.Clear();
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // 每个数值/数组字段都要被检查到：逐个改成坏值（float 用 NaN、int 用 -1、向量分量用坏值、数组第 0 项坏），
        // 断言问题里点了这个字段。新加数值字段时这里自动带上；新类型要先在 SystemSettings.IsNumeric 和这里都支持。
        static void FieldCoverage()
        {
            var fields = typeof(SystemSettings).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .Where(f => f.IsDefined(typeof(SerializeField), false) && IsNumeric(f.FieldType))
                .ToList();
            Check(fields.Count >= 36, $"覆盖率：数出 {fields.Count} 个数值/数组字段（不少于 36）");
            foreach (var field in fields)
            {
                var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
                if (!TryBadValue(field.FieldType, out object value))
                {
                    Check(false, $"覆盖率：{field.Name} 的类型 {field.FieldType.Name} 造不出坏值");
                    continue;
                }
                field.SetValue(settings, value);
                var problems = settings.ValueProblems();
                Check(problems.Any(p => p.Contains(field.Name)),
                    $"覆盖率：{field.Name}（{field.FieldType.Name}）的坏值被查出来：{Describe(problems)}");
            }
        }

        // 致命值：属性按 1 回退，只打一次 [Settings] 错误，原始字段不被写回。
        static void ClampedProperties()
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, "_defaultFrameRate", 0);
            Set(settings, "_fullDownloadBatchBundles", -8);
            var errors = new List<string>();
            void Handler(string condition, string stackTrace, LogType type)
            {
                if (type == LogType.Error && condition.Contains("[Settings]")) errors.Add(condition);
            }
            Application.logMessageReceived += Handler;
            try
            {
                Check(settings.DefaultFrameRate == 1, $"DefaultFrameRate 0 回退成 1（{settings.DefaultFrameRate}）");
                Check(settings.DefaultFrameRate == 1, $"DefaultFrameRate 再读一次还是 1（{settings.DefaultFrameRate}）");
                Check(settings.FullDownloadBatchBundles == 1, $"FullDownloadBatchBundles -8 回退成 1（{settings.FullDownloadBatchBundles}）");
                Check(settings.FullDownloadBatchBundles == 1, $"FullDownloadBatchBundles 再读一次还是 1（{settings.FullDownloadBatchBundles}）");
                Check(errors.Count == 2, $"两个致命值各打一次错误日志（{errors.Count}）");
                Check(errors.Any(e => e.Contains("DefaultFrameRate") && e.Contains("0")) && errors.Any(e => e.Contains("FullDownloadBatchBundles") && e.Contains("-8")),
                    $"错误日志带字段和原值：{string.Join("；", errors)}");
                Check((int)Get(settings, "_defaultFrameRate") == 0 && (int)Get(settings, "_fullDownloadBatchBundles") == -8,
                    "属性回退不改写原始字段");
            }
            finally
            {
                Application.logMessageReceived -= Handler;
            }

            var good = Track(ScriptableObject.CreateInstance<SystemSettings>());
            errors.Clear();
            Application.logMessageReceived += Handler;
            try
            {
                Check(good.DefaultFrameRate == 60 && good.FullDownloadBatchBundles == 8, "正常值原样返回");
                Check(errors.Count == 0, $"正常值不打错误日志（{errors.Count}）");
            }
            finally
            {
                Application.logMessageReceived -= Handler;
            }
        }

        // Inspector 提示：OnValidate 打 [Settings] 警告、不写回坏值。
        static void OnValidateKeepsValues()
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, "_defaultFrameRate", 0);
            var warnings = new List<string>();
            void Handler(string condition, string stackTrace, LogType type)
            {
                if (type == LogType.Warning && condition.Contains("[Settings]")) warnings.Add(condition);
            }
            Application.logMessageReceived += Handler;
            try
            {
                MethodInfo onValidate = typeof(SystemSettings).GetMethod("OnValidate", BindingFlags.Instance | BindingFlags.NonPublic);
                Check(onValidate != null, "SystemSettings 有 OnValidate");
                onValidate?.Invoke(settings, null);
            }
            finally
            {
                Application.logMessageReceived -= Handler;
            }
            Check(warnings.Count == 1 && warnings[0].Contains("_defaultFrameRate"),
                $"OnValidate 对坏值打一条警告（{warnings.Count}：{string.Join("；", warnings)}）");
            Check((int)Get(settings, "_defaultFrameRate") == 0, "OnValidate 不写回资产");
            Check(settings.ValueProblems().Any(p => p.Contains("_defaultFrameRate")), "OnValidate 之后坏值还在");
        }

        static void BadFloat(string field, float value, string mustContain, string alsoContain)
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, field, value);
            var problems = settings.ValueProblems();
            Check(problems.Count == 1 && problems[0].Contains(mustContain) && problems[0].Contains(alsoContain),
                $"{field} = {value}：{Describe(problems)}");
        }

        static void BadInt(string field, int value, string mustContain, string alsoContain)
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, field, value);
            var problems = settings.ValueProblems();
            Check(problems.Count == 1 && problems[0].Contains(mustContain) && problems[0].Contains(alsoContain),
                $"{field} = {value}：{Describe(problems)}");
        }

        static void BadArray(string field, Array value, string index, string alsoContain)
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, field, value);
            var problems = settings.ValueProblems();
            Check(problems.Count == 1 && problems[0].Contains(field + index) && problems[0].Contains(alsoContain),
                $"{field}{index}：{Describe(problems)}");
        }

        static void BadNullableArray(string field)
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, field, null);
            var problems = settings.ValueProblems();
            Check(problems.Count == 1 && problems[0].Contains(field) && problems[0].Contains("空"),
                $"{field} = null：{Describe(problems)}");
        }

        // 空数组（长度 0）不算坏值——按约定，规矩是“每一项都有限、不低于下限”，
        // 没有项就没有违反；是否要求非空是每个字段自己的配置语义，本检查不扩成“必须非空”。null 数组仍算坏值（BadNullableArray）。
        static void EmptyArrays()
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, "_catalogRetryDelays", Array.Empty<float>());
            Set(settings, "_landscapeWindowSizes", Array.Empty<Vector2Int>());
            var problems = settings.ValueProblems();
            Check(problems.Count == 0, $"空数组不算坏值：{Describe(problems)}");
        }

        static void BadVector(string field, Vector2 value, string component, string alsoContain)
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, field, value);
            var problems = settings.ValueProblems();
            Check(problems.Count == 1 && problems[0].Contains(field + component) && problems[0].Contains(alsoContain),
                $"{field}{component}：{Describe(problems)}");
        }

        static void BadWindowSizes(string field, Vector2Int[] value, string component)
        {
            var settings = Track(ScriptableObject.CreateInstance<SystemSettings>());
            Set(settings, field, value);
            var problems = settings.ValueProblems();
            Check(problems.Count == 1 && problems[0].Contains(field + component) && problems[0].Contains("不能小于 0"),
                $"{field}{component}：{Describe(problems)}");
        }

        static bool TryBadValue(Type type, out object value)
        {
            if (type == typeof(float)) { value = float.NaN; return true; }
            if (type == typeof(int)) { value = -1; return true; }
            if (type == typeof(Vector2)) { value = new Vector2(float.NaN, 0f); return true; }
            if (type == typeof(Vector2Int)) { value = new Vector2Int(-1, 0); return true; }
            if (type == typeof(Vector3)) { value = new Vector3(float.NaN, 0f, 0f); return true; }
            if (type == typeof(Vector3Int)) { value = new Vector3Int(-1, 0, 0); return true; }
            if (type.IsArray)
            {
                Type element = type.GetElementType();
                if (!TryBadValue(element, out object item)) { value = null; return false; }
                Array array = Array.CreateInstance(element, 1);
                array.SetValue(item, 0);
                value = array;
                return true;
            }
            value = null;
            return false;
        }

        static bool IsNumeric(Type type)
        {
            if (type == typeof(float) || type == typeof(int) ||
                type == typeof(Vector2) || type == typeof(Vector2Int) ||
                type == typeof(Vector3) || type == typeof(Vector3Int)) return true;
            return type.IsArray && IsNumeric(type.GetElementType());
        }

        static object Get(SystemSettings settings, string field) =>
            typeof(SystemSettings).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(settings);

        static void Set(SystemSettings settings, string field, object value) =>
            typeof(SystemSettings).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(settings, value);

        static T Track<T>(T o) where T : Object
        {
            Created.Add(o);
            return o;
        }

        static string Describe(IReadOnlyList<string> problems) =>
            problems.Count == 0 ? "没有问题" : $"{problems.Count} 处：" + string.Join("；", problems);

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
