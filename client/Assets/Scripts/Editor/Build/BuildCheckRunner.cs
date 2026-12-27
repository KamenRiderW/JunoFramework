using System;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>按表执行一个入口的检查：顺序、角色、异常策略和失败即停/全部跑完。</summary>
    public sealed class BuildCheckRunner
    {
        readonly BuildCheckTable _table;

        /// <summary>用一张检查表建 runner；表在执行前会先过 Validate。</summary>
        public BuildCheckRunner(BuildCheckTable table)
        {
            _table = table ?? throw new ArgumentNullException(nameof(table));
        }

        /// <summary>
        /// 执行一个入口的检查。Build/Preflight 遇到 Precondition/Check/Prepare/Cleanup 失败就停；
        /// Release 逐项跑完（CatchToAbort 例外）。返回结构化报告，不打印中止文本。
        /// </summary>
        public BuildCheckReport Run(BuildCheckEntry entry, BuildCheckContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (context.Entry != entry)
                throw new ArgumentException($"context.Entry 是 {context.Entry}，不是要执行的 {entry}。", nameof(context));

            var problems = _table.Validate();
            if (problems.Count > 0)
            {
                var invalid = new BuildCheckReport(entry, context.Operation, problems) { Stopped = true };
                return invalid;
            }

            var report = new BuildCheckReport(entry, context.Operation);
            bool stopOnFailure = entry != BuildCheckEntry.Release;
            foreach (var binding in _table.BindingsFor(context))
            {
                if (binding.Role == BuildCheckRole.Cleanup && report.HasFailures) continue;

                var result = RunBinding(binding, context, out bool abort);
                report.Add(result);
                if (result.Failed && (stopOnFailure || abort))
                {
                    report.Stopped = true;
                    break;
                }
                if (abort)
                {
                    report.Stopped = true;
                    break;
                }
            }
            return report;
        }

        static BuildCheckResult RunBinding(BuildCheckBinding binding, BuildCheckContext context, out bool abort)
        {
            abort = false;
            BuildCheckOutcome outcome;
            try
            {
                outcome = binding.Spec.Run(context);
            }
            catch (Exception exception)
            {
                switch (binding.ExceptionPolicy)
                {
                    case BuildCheckExceptionPolicy.Propagate:
                        throw;
                    case BuildCheckExceptionPolicy.CatchToAbort:
                        abort = true;
                        string abortProblem = FailureMessage(binding, exception);
                        return FailureResult(binding, abortProblem, exception);
                    case BuildCheckExceptionPolicy.CatchAsFailure:
                        Debug.LogException(exception);
                        return FailureResult(binding, "检查出错：" + exception.Message, exception);
                    case BuildCheckExceptionPolicy.LogWarningAndContinue:
                        string warning = "检查出错：" + exception.Message;
                        Debug.LogWarning($"[BuildCheck] {DisplayName(binding)}：{warning}");
                        return new BuildCheckResult(binding, BuildCheckStatus.Warning, problem: warning, exception: exception);
                    default:
                        throw;
                }
            }
            return Interpret(binding, outcome);
        }

        static BuildCheckResult Interpret(BuildCheckBinding binding, BuildCheckOutcome outcome)
        {
            if (outcome == null)
                return FailureResult(binding, "检查没有返回结果。", null);

            string line = RenderLine(binding, outcome);
            if (binding.Role == BuildCheckRole.Warning)
            {
                string warning = FirstText(outcome.Warning, outcome.Problem, outcome.Report, "检查给出警告。");
                Debug.LogWarning($"[BuildCheck] {DisplayName(binding)}：{warning}");
                return new BuildCheckResult(binding, BuildCheckStatus.Warning, report: outcome.Report, line: line);
            }

            if (!outcome.Ok)
            {
                string problem = string.IsNullOrEmpty(outcome.Problem) ? "检查没有通过（没有说明）。" : outcome.Problem;
                return FailureResult(binding, problem, null, outcome.Report, line);
            }

            BuildCheckStatus status;
            switch (binding.Role)
            {
                case BuildCheckRole.Info: status = BuildCheckStatus.Info; break;
                case BuildCheckRole.Prepare: status = BuildCheckStatus.Prepared; break;
                case BuildCheckRole.Cleanup: status = BuildCheckStatus.Cleaned; break;
                default: status = BuildCheckStatus.Pass; break;
            }
            return new BuildCheckResult(binding, status, report: outcome.Report, line: line);
        }

        static BuildCheckResult FailureResult(BuildCheckBinding binding, string problem, Exception exception,
            string report = null, string line = null)
        {
            if (line == null && binding.Entry == BuildCheckEntry.Release)
                line = $"{Label(binding)}：{problem}";
            return new BuildCheckResult(binding, BuildCheckStatus.Fail, problem, report, line, exception);
        }

        static string FailureMessage(BuildCheckBinding binding, Exception exception)
        {
            string message = null;
            if (binding.FailureText != null)
            {
                try
                {
                    message = binding.FailureText(exception);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                    message = null;
                }
            }
            return string.IsNullOrEmpty(message) ? "检查出错：" + exception.Message : message;
        }

        static string RenderLine(BuildCheckBinding binding, BuildCheckOutcome outcome)
        {
            string line = null;
            if (binding.ReleaseLine != null)
            {
                try
                {
                    line = binding.ReleaseLine(outcome);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                    line = null;
                }
            }
            return string.IsNullOrEmpty(line) ? outcome?.Line : line;
        }

        static string FirstText(params string[] values)
        {
            foreach (var value in values)
                if (!string.IsNullOrEmpty(value)) return value;
            return null;
        }

        static string DisplayName(BuildCheckBinding binding) =>
            !string.IsNullOrEmpty(binding.Name) ? binding.Name : binding.Spec != null ? binding.Spec.Name : binding.Spec?.Id;

        static string Label(BuildCheckBinding binding) =>
            !string.IsNullOrEmpty(binding.Label) ? binding.Label : DisplayName(binding);
    }
}
