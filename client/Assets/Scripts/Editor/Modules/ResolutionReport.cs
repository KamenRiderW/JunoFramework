using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JunoFramework.EditorTools
{
    /// <summary>解析报告里的一条问题：规则 ID、严重程度、说明、模块路径和建议。</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class ResolutionIssue
    {
        public const string ErrorSeverity = "error";
        public const string WarningSeverity = "warning";

        [JsonProperty("ruleId", Order = 0)] public string RuleId = "";
        [JsonProperty("severity", Order = 1)] public string Severity = ErrorSeverity;
        [JsonProperty("message", Order = 2)] public string Message = "";
        [JsonProperty("modulePath", Order = 3, NullValueHandling = NullValueHandling.Ignore)] public string ModulePath;
        [JsonProperty("suggestion", Order = 4, NullValueHandling = NullValueHandling.Ignore)] public string Suggestion;
    }

    /// <summary>模块配置的解析报告：按规则 ID 列出阻断构建的错误和只提示的警告。</summary>
    public sealed class ResolutionReport
    {
        readonly List<ResolutionIssue> _errors = new List<ResolutionIssue>();
        readonly List<ResolutionIssue> _warnings = new List<ResolutionIssue>();

        public IReadOnlyList<ResolutionIssue> Errors => _errors;
        public IReadOnlyList<ResolutionIssue> Warnings => _warnings;
        public bool HasErrors => _errors.Count > 0;
        public bool Ok => !HasErrors;

        public void AddError(string ruleId, string message, string modulePath = null, string suggestion = null) =>
            Add(_errors, ResolutionIssue.ErrorSeverity, ruleId, message, modulePath, suggestion);

        public void AddWarning(string ruleId, string message, string modulePath = null, string suggestion = null) =>
            Add(_warnings, ResolutionIssue.WarningSeverity, ruleId, message, modulePath, suggestion);

        static void Add(List<ResolutionIssue> list, string severity, string ruleId, string message,
            string modulePath, string suggestion)
        {
            if (string.IsNullOrEmpty(ruleId) || string.IsNullOrEmpty(message)) return;
            foreach (var issue in list)
            {
                if (issue.RuleId == ruleId && issue.Message == message && issue.ModulePath == modulePath) return;
            }
            list.Add(new ResolutionIssue
            {
                RuleId = ruleId,
                Severity = severity,
                Message = message,
                ModulePath = modulePath,
                Suggestion = suggestion,
            });
        }

        /// <summary>报告本身（不含命令行 exit 和输出路径）的确定性 JSON。</summary>
        public string ToJson()
        {
            var root = new JObject
            {
                ["schemaVersion"] = JunoFrameworkModuleCatalog.SchemaVersion,
                ["ok"] = Ok,
                ["errorCount"] = _errors.Count,
                ["warningCount"] = _warnings.Count,
                ["errors"] = ToArray(_errors),
                ["warnings"] = ToArray(_warnings),
            };
            string json = root.ToString(Formatting.Indented);
            return json.Replace("\r\n", "\n") + "\n";
        }

        static JArray ToArray(List<ResolutionIssue> issues)
        {
            var array = new JArray();
            foreach (var issue in issues) array.Add(JObject.FromObject(issue));
            return array;
        }
    }

    /// <summary>一次解析的结果：canonical plan、raw plan 和报告；失败时 plan 为空。</summary>
    public sealed class ResolutionResult
    {
        public ResolutionResult(BuildPlan plan, BuildPlan rawPlan, ResolutionReport report)
        {
            Plan = plan;
            RawPlan = rawPlan;
            Report = report ?? new ResolutionReport();
        }

        public BuildPlan Plan { get; }
        public BuildPlan RawPlan { get; }
        public ResolutionReport Report { get; }
        public bool Ok => Report.Ok && Plan != null;

        public override string ToString() =>
            string.Format(CultureInfo.InvariantCulture, "Ok={0} errors={1} warnings={2}", Ok, Report.Errors.Count,
                Report.Warnings.Count);
    }

    internal static class ResolutionRules
    {
        public const string JsonMissing = "MOD-JSON-MISSING";
        public const string Schema = "MOD-SCHEMA";
        public const string Unknown = "MOD-UNKNOWN";
        public const string Duplicate = "MOD-DUPLICATE";
        public const string Conflict = "MOD-CONFLICT";
        public const string MissingDependency = "MOD-MISSING-DEP";
        public const string Cycle = "MOD-CYCLE";
        public const string Platform = "MOD-PLATFORM";
        public const string BuildTarget = "MOD-BUILD-TARGET";
        public const string Update = "MOD-UPDATE";
        public const string Backend = "MOD-BACKEND";
        public const string OldDistribution = "MOD-OLD-DISTRIBUTION";
        public const string ProductMissing = "MOD-PRODUCT-MISSING";
        public const string L3Strip = "MOD-L3-STRIP";
        public const string Native = "MOD-NATIVE";
    }
}
