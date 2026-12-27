using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：内容预算配置缺失、坏 JSON、未知 schemaVersion 和非法阈值时都按默认 80 MiB 降级。
    /// 监视前缀、豁免前缀、豁免组和阈值改文件后下一次 Load 立即生效。查的是 ContentBudgetConfig；不设硬上限，超 80 MB 只 Warning。
    /// 例外（docs/modules/testing-and-dev-tools.md 的「编辑器检查与正反例」）：默认 Run() 只跑合成夹具；RealConfig 读当前工程真实的
    /// ProjectSettings/JunoFrameworkContentBudget.json，只由 RunCurrentConfig() 跑，作为 G5/G6 证据入口，不注册常驻 test.*
    /// 工具，也没有对应菜单；结果看 [ContentBudgetCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// 配置夹具写在 Temp/JunoFramework/ContentBudgetCheckTest/ 下，跑完删除；项目真实的 ProjectSettings/JunoFrameworkContentBudget.json 只读不写。
    /// </summary>
    public static class ContentBudgetCheckTest
    {
        const string Tag = "[ContentBudgetCheckTest]";
        const string Folder = "Temp/JunoFramework/ContentBudgetCheckTest";
        static int _pass, _fail;
        static string _file;

        public static void Run()
        {
            _pass = _fail = 0;
            _file = Path.Combine(Folder, "JunoFrameworkContentBudget.json").Replace('\\', '/');
            string dir = Path.GetDirectoryName(_file);
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);

                Missing();
                Valid();
                ChangesTakeEffectImmediately();
                UnsupportedSchema();
                BadJson();
                InvalidValues();
                NormalizeAndEdgeCases();
                PatchGroupsExcluded();
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            Finish();
        }

        /// <summary>只跑当前工程真实预算配置一节；G5/G6 证据入口之一，不放进默认 Run()。</summary>
        public static void RunCurrentConfig()
        {
            _pass = _fail = 0;
            RealConfig();
            string summary = $"{Tag} CURRENT {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void Missing()
        {
            var config = ContentBudgetConfig.Load(_file);
            Check(config.Status == ContentBudgetStatus.Missing, "缺失文件：状态是 Missing");
            Check(config.WarnBytes == ContentBudgetConfig.DefaultWarnBytes, "缺失文件：阈值默认 DefaultWarnBytes");
            Check(config.WarnBytes == 83886080, "缺失文件：默认阈值是 83886080 B（80 MiB）");
            Check(!string.IsNullOrEmpty(config.Problem) && config.Problem.Contains("找不到") && config.Problem.Contains("83886080"),
                "缺失文件：Problem 有可读说明和默认阈值");
            Check(config.GroupPrefixes.Count == 0 && config.ExemptGroupPrefixes.Count == 0 && config.ExemptGroups.Count == 0,
                "缺失文件：监视前缀/豁免都为空");
            Check(!config.IsWatchedGroup("Shared_GameKit") && !config.ShouldWarn("Shared_GameKit", long.MaxValue),
                "缺失文件：没有配置前缀，不监视、不报警");
            Check(config.Describe().Contains("降级") && config.Describe().Contains("83886080"), "缺失文件：Describe 说明降级和默认阈值");
        }

        static void Valid()
        {
            Write(@"{
  ""schemaVersion"": 1,
  ""warnBytes"": 83886080,
  ""groupPrefixes"": [""Shared_GameKit""],
  ""exemptGroupPrefixes"": [""Scene_""],
  ""exemptGroups"": [""Shared_Shaders""]
}");
            var config = ContentBudgetConfig.Load(_file);
            Check(config.Status == ContentBudgetStatus.Loaded && config.Problem == null, "有效配置：状态是 Loaded、没有 Problem");
            Check(config.WarnBytes == 83886080, "有效配置：warnBytes 原样读成 83886080");
            Check(config.GroupPrefixes.SequenceEqual(new[] { "Shared_GameKit" }), "有效配置：监视前缀是 Shared_GameKit");
            Check(config.ExemptGroupPrefixes.SequenceEqual(new[] { "Scene_" }), "有效配置：豁免前缀是 Scene_");
            Check(config.ExemptGroups.SequenceEqual(new[] { "Shared_Shaders" }), "有效配置：豁免组是 Shared_Shaders");

            Check(config.IsWatchedGroup("Shared_GameKit"), "有效配置：Shared_GameKit 本身被监视");
            Check(config.IsWatchedGroup("Shared_GameKitEnv"), "有效配置：Shared_GameKitEnv 命中前缀");
            Check(config.IsWatchedGroup("Shared_GameKitShaders"), "有效配置：Shared_GameKitShaders 命中前缀");
            Check(!config.IsWatchedGroup("Common"), "有效配置：Common 不命中前缀");
            Check(!config.IsWatchedGroup("shared_gamekit"), "有效配置：前缀区分大小写");

            Check(config.IsExempt("Scene_Level01") && config.IsExempt("Scene_Anything"), "有效配置：Scene_ 前缀全部豁免");
            Check(config.IsExempt("Shared_Shaders"), "有效配置：Shared_Shaders 按完整组名豁免");
            Check(!config.IsExempt("Shared_ShadersExtra"), "有效配置：豁免组只按全名，不当前缀");
            Check(!config.IsWatchedGroup("Scene_Level01") && !config.IsWatchedGroup("Shared_Shaders"),
                "有效配置：豁免组即使命中监视前缀也不算受监视");

            Check(config.ShouldWarn("Shared_GameKitEnv", 83886081), "有效配置：超过阈值 1 B 就报警");
            Check(!config.ShouldWarn("Shared_GameKitEnv", 83886080), "有效配置：正好等于阈值不报警（超过才报）");
            Check(!config.ShouldWarn("Shared_GameKitEnv", 0) && !config.ShouldWarn("Shared_GameKitEnv", -1), "有效配置：0/负字节不报警");
            Check(!config.ShouldWarn("Shared_Shaders", long.MaxValue), "有效配置：豁免组即使超过阈值也不报警");
            Check(!config.ShouldWarn("Scene_Level01", long.MaxValue), "有效配置：Scene_ 前缀即使超过阈值也不报警");
            Check(!config.ShouldWarn("Common", long.MaxValue), "有效配置：不命中前缀的组不报警");
            Check(!config.ShouldWarn(null, 1) && !config.ShouldWarn("", 1), "有效配置：null/空组名不报警");

            string describe = config.Describe();
            Check(describe.Contains("83886080") && describe.Contains("80.00 MB") && describe.Contains("Shared_GameKit")
                  && describe.Contains("Scene_") && describe.Contains("Shared_Shaders") && describe.Contains("加载成功"),
                "有效配置：Describe 含阈值/可读字节/前缀/豁免/加载状态");
        }

        static void ChangesTakeEffectImmediately()
        {
            Write(@"{
  ""schemaVersion"": 1,
  ""warnBytes"": 1,
  ""groupPrefixes"": [""Shared_GameKit""],
  ""exemptGroupPrefixes"": [""Scene_""],
  ""exemptGroups"": [""Shared_Shaders""]
}");
            var tiny = ContentBudgetConfig.Load(_file);
            Check(tiny.WarnBytes == 1 && tiny.ShouldWarn("Shared_GameKitEnv", 2) && !tiny.ShouldWarn("Shared_GameKitEnv", 1),
                "改阈值立即生效：warnBytes=1 时 2 B 报警、1 B 不报");

            Write(@"{
  ""schemaVersion"": 1,
  ""warnBytes"": 1099511627776,
  ""groupPrefixes"": [""Shared_GameKit""],
  ""exemptGroupPrefixes"": [""Scene_""],
  ""exemptGroups"": [""Shared_Shaders""]
}");
            var huge = ContentBudgetConfig.Load(_file);
            Check(huge.WarnBytes == 1099511627776 && !huge.ShouldWarn("Shared_GameKitEnv", 500L * 1024 * 1024),
                "改阈值立即生效：warnBytes=1 TiB 时 500 MB 不报警");
        }

        static void UnsupportedSchema()
        {
            Write(@"{
  ""schemaVersion"": 2,
  ""warnBytes"": 1,
  ""groupPrefixes"": [""Shared_GameKit""]
}");
            var future = ContentBudgetConfig.Load(_file);
            Check(future.Status == ContentBudgetStatus.UnsupportedSchema, "未知 schemaVersion=2：状态是 UnsupportedSchema");
            Check(future.WarnBytes == ContentBudgetConfig.DefaultWarnBytes && future.GroupPrefixes.Count == 0,
                "未知 schemaVersion：整体降级到默认阈值，不按不认识的语义检查");
            Check(future.Problem != null && future.Problem.Contains("schemaVersion") && future.Problem.Contains("2"),
                "未知 schemaVersion：Problem 说清版本");

            Write(@"{""warnBytes"": 1, ""groupPrefixes"": [""Shared_GameKit""]}");
            var noSchema = ContentBudgetConfig.Load(_file);
            Check(noSchema.Status == ContentBudgetStatus.UnsupportedSchema && noSchema.Problem.Contains("schemaVersion"),
                "缺 schemaVersion（读成 0）：同样是 UnsupportedSchema");
        }

        static void BadJson()
        {
            Write(@"{""schemaVersion"": 1, ""warnBytes"": ");
            var truncated = ContentBudgetConfig.Load(_file);
            Check(truncated.Status == ContentBudgetStatus.InvalidJson, "坏 JSON（截断）：状态是 InvalidJson");
            Check(truncated.WarnBytes == ContentBudgetConfig.DefaultWarnBytes && truncated.GroupPrefixes.Count == 0,
                "坏 JSON：降级到默认阈值，不监视任何组");
            Check(truncated.Problem != null && truncated.Problem.Contains("不是合法 JSON"), "坏 JSON：Problem 有可读原因");

            File.WriteAllText(_file, "");
            var empty = ContentBudgetConfig.Load(_file);
            Check(empty.Status == ContentBudgetStatus.InvalidJson, "空文件：状态是 InvalidJson");

            File.WriteAllText(_file, "[]");
            var array = ContentBudgetConfig.Load(_file);
            Check(array.Status == ContentBudgetStatus.InvalidJson, "JSON 数组而不是对象：状态是 InvalidJson");
        }

        static void InvalidValues()
        {
            Write(@"{""schemaVersion"": 1, ""warnBytes"": 0, ""groupPrefixes"": [""Shared_GameKit""]}");
            var zero = ContentBudgetConfig.Load(_file);
            Check(zero.Status == ContentBudgetStatus.InvalidValues, "warnBytes=0：状态是 InvalidValues");
            Check(zero.WarnBytes == ContentBudgetConfig.DefaultWarnBytes, "warnBytes=0：降级到默认 80 MiB");
            Check(zero.Problem != null && zero.Problem.Contains("warnBytes"), "warnBytes=0：Problem 指向 warnBytes");

            Write(@"{""schemaVersion"": 1, ""warnBytes"": -5, ""groupPrefixes"": [""Shared_GameKit""]}");
            var negative = ContentBudgetConfig.Load(_file);
            Check(negative.Status == ContentBudgetStatus.InvalidValues && negative.WarnBytes == ContentBudgetConfig.DefaultWarnBytes,
                "warnBytes=-5：状态 InvalidValues，降级到默认 80 MiB");
        }

        static void NormalizeAndEdgeCases()
        {
            Write(@"{
  ""schemaVersion"": 1,
  ""warnBytes"": 1,
  ""groupPrefixes"": ["" Shared_GameKit "", """", ""Shared_GameKit"", ""  ""],
  ""exemptGroupPrefixes"": ["" Scene_ ""],
  ""exemptGroups"": []
}");
            var spaced = ContentBudgetConfig.Load(_file);
            Check(spaced.Status == ContentBudgetStatus.Loaded && spaced.GroupPrefixes.Count == 1
                  && spaced.GroupPrefixes[0] == "Shared_GameKit",
                "前缀去空白、去空项、去重");
            Check(spaced.ExemptGroupPrefixes.SequenceEqual(new[] { "Scene_" }), "豁免前缀也去空白");

            Write(@"{""schemaVersion"": 1, ""warnBytes"": 1}");
            var onlyThreshold = ContentBudgetConfig.Load(_file);
            Check(onlyThreshold.Status == ContentBudgetStatus.Loaded && onlyThreshold.GroupPrefixes.Count == 0
                  && !onlyThreshold.IsWatchedGroup("Shared_GameKit"),
                "只写阈值/不写前缀：是有效配置，但不检查任何组");

            Write(@"{""schemaVersion"": 1, ""warnBytes"": 1, ""groupPrefixes"": [""Shared_GameKit""], ""futureField"": true}");
            var futureField = ContentBudgetConfig.Load(_file);
            Check(futureField.Status == ContentBudgetStatus.Loaded && futureField.IsWatchedGroup("Shared_GameKitEnv"),
                "多出来的字段不影响读取（向前兼容）");
        }

        static void PatchGroupsExcluded()
        {
            Write(@"{""schemaVersion"": 1, ""warnBytes"": 1, ""groupPrefixes"": [""Patch_""]}");
            var config = ContentBudgetConfig.Load(_file);
            Check(config.Status == ContentBudgetStatus.Loaded
                  && !config.IsWatchedGroup("Patch_Shared_GameKit")
                  && !config.ShouldWarn("Patch_Shared_GameKit", long.MaxValue),
                "Patch_ 补丁组即使命中监视前缀，也由代码排除、不触发预算 Warning");
        }

        static void RealConfig()
        {
            Check(File.Exists(ContentBudgetConfig.FilePath), $"真实配置文件存在：{ContentBudgetConfig.FilePath}");
            var config = ContentBudgetConfig.Load();
            Check(config.Status == ContentBudgetStatus.Loaded, "真实配置：状态是 Loaded");
            Check(config.WarnBytes == 83886080, "真实配置：warnBytes 是 83886080");
            if (config.GroupPrefixes.Count == 0)
            {
                Check(!config.IsWatchedGroup("Any_Group__Probe"),
                    "真实配置：空 groupPrefixes 不监视任何组（framework-only）");
            }
            else
            {
                foreach (string prefix in config.GroupPrefixes)
                {
                    string probe = prefix + "__Probe";
                    Check(config.IsWatchedGroup(probe) == !config.IsExempt(probe),
                        $"真实配置：前缀 {prefix} 的命中/豁免组合正确（探针 {probe}）");
                }
            }
            foreach (string prefix in config.ExemptGroupPrefixes)
            {
                Check(!config.IsWatchedGroup(prefix + "__Probe"),
                    $"真实配置：豁免前缀 {prefix} 下的组不被监视");
            }
            foreach (string group in config.ExemptGroups)
            {
                Check(!config.IsWatchedGroup(group),
                    $"真实配置：豁免组 {group} 不被监视");
            }
        }

        static void Write(string json) => File.WriteAllText(_file, json);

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

        static void Finish()
        {
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }
    }
}
