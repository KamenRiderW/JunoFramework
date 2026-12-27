using System;
using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 一次构建/检查的“事实”来源。
    /// 产品构建用 BuildPlan 派生（<see cref="FromPlan"/>）；
    /// 正式包内容检查 / 独立检查没有产品计划时按当前平台的在线产品解析（<see cref="FromActive"/>，ProductDefaults，fail-closed）。
    /// 两类不能互相冒充：有 BuildPlan 的上下文不要再塞 TargetFacts，反之亦然。
    /// </summary>
    public sealed class BuildTargetFacts
    {
        public BuildTarget Target { get; private set; }
        public AssetConventions.DistributionMode Distribution { get; private set; }
        public string ScriptingBackend { get; private set; }
        public string Update { get; private set; }

        /// <summary>是否从产品 BuildPlan 派生（update 有效）。</summary>
        public bool FromProduct { get; private set; }

        BuildTargetFacts()
        {
        }

        public static BuildTargetFacts FromPlan(BuildPlan plan)
        {
            if (plan == null || !plan.IsProduct || plan.Product == null)
                throw new ArgumentException("BuildTargetFacts.FromPlan 只接受产品 BuildPlan（editor-all 不是产品）。", nameof(plan));
            if (!BuildPlanScope.TryParseTarget(plan.Product.Platform, out BuildTarget target))
                throw new ArgumentException($"产品 {plan.Product.Id} 的 platform \"{plan.Product.Platform}\" 不是有效 BuildTarget。", nameof(plan));
            if (!BuildPlanScope.TryParseDistribution(plan.Product.Distribution, out var distribution))
                throw new ArgumentException($"产品 {plan.Product.Id} 的 distribution \"{plan.Product.Distribution}\" 不是有效分发方式。", nameof(plan));
            return new BuildTargetFacts
            {
                Target = target,
                Distribution = distribution,
                ScriptingBackend = plan.Product.ScriptingBackend,
                Update = plan.Product.Update,
                FromProduct = true,
            };
        }

        /// <summary>
        /// 没有产品 BuildPlan 的入口（正式包内容检查、独立检查/测试）的“当前平台事实”：
        /// 按当前平台的在线产品解析（ProductDefaults），不再读旧的平台级分发设置。
        /// 未知平台或在线产品不可用时抛 InvalidOperationException（fail-closed，原因可直接显示）。
        /// </summary>
        public static BuildTargetFacts FromActive(BuildTarget target) =>
            TryFromActive(target, out BuildTargetFacts facts, out string problem)
                ? facts
                : throw new InvalidOperationException(problem);

        /// <summary>同 <see cref="FromActive"/>，失败时返回 false 和可操作原因，不抛异常。</summary>
        public static bool TryFromActive(BuildTarget target, out BuildTargetFacts facts, out string problem)
        {
            facts = null;
            if (!ProductDefaults.TryOnlinePlanFor(target, out BuildPlan plan, out problem)) return false;
            facts = FromPlan(plan);
            return true;
        }
    }
}
