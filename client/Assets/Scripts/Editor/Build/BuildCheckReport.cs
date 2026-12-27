using System;
using System.Collections.Generic;
using System.Text;

namespace JunoFramework.EditorTools
{
    /// <summary>一次 runner 执行的结构化报告：结果、校验问题、checksReport 和 Release 行。</summary>
    public sealed class BuildCheckReport
    {
        readonly List<BuildCheckResult> _results = new List<BuildCheckResult>();
        readonly List<string> _configurationProblems = new List<string>();

        /// <summary>这次执行的入口。</summary>
        public BuildCheckEntry Entry { get; }

        /// <summary>人类可读的操作名。</summary>
        public string Operation { get; }

        /// <summary>按执行顺序排列的结果；没执行到的 binding 不在里面。</summary>
        public IReadOnlyList<BuildCheckResult> Results => _results;

        /// <summary>检查表配置问题；空表示表通过 Validate。</summary>
        public IReadOnlyList<string> ConfigurationProblems => _configurationProblems;

        /// <summary>检查表是否通过 Validate。</summary>
        public bool ConfigurationValid => _configurationProblems.Count == 0;

        /// <summary>是否因为失败或表配置错误提前停下（Release 的逐项失败不算停下）。</summary>
        public bool Stopped { get; internal set; }

        /// <summary>是否有失败项。</summary>
        public bool HasFailures
        {
            get
            {
                foreach (var result in _results)
                    if (result.Failed) return true;
                return false;
            }
        }

        /// <summary>总体是否通过：表有效、没有失败项；Warning/Info 正常成功不影响它。</summary>
        public bool Ok => ConfigurationValid && !HasFailures;

        /// <summary>按执行顺序拼成功说明，每项一行、末尾带换行；没有说明时是空字符串（不是 null，避免调用方以为没跑过）。</summary>
        public string ChecksReport
        {
            get
            {
                var text = new StringBuilder();
                foreach (var result in _results)
                    if (!result.Failed && !string.IsNullOrEmpty(result.Report))
                        text.Append(result.Report).Append('\n');
                return text.ToString();
            }
        }

        /// <summary>按执行顺序渲染 Release 行；绑定没有行文本的项不输出。</summary>
        public IReadOnlyList<string> ReleaseLines
        {
            get
            {
                var lines = new List<string>();
                foreach (var result in _results)
                    if (!string.IsNullOrEmpty(result.Line)) lines.Add(result.Line);
                return lines;
            }
        }

        /// <summary>建一份空报告。</summary>
        public BuildCheckReport(BuildCheckEntry entry, string operation)
        {
            Entry = entry;
            Operation = operation;
        }

        /// <summary>建一份带表配置问题的报告（不执行任何 binding）。</summary>
        internal BuildCheckReport(BuildCheckEntry entry, string operation, IEnumerable<string> configurationProblems) : this(entry, operation)
        {
            if (configurationProblems == null) return;
            foreach (var problem in configurationProblems) _configurationProblems.Add(problem);
        }

        /// <summary>追加一项执行结果；由 runner 调用。</summary>
        internal void Add(BuildCheckResult result)
        {
            if (result != null) _results.Add(result);
        }
    }
}
