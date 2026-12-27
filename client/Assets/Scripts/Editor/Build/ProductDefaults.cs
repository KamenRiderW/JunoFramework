using System;
using System.Linq;
using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 非产品工具（远程完整构建、热更构建、preflight、正式包内容检查、没有产品 scope 的旧入口）的唯一分发来源：
    /// 当前平台的在线产品。在线产品是给远程内容用的（update 不是 None），显式映射：
    /// StandaloneWindows64 → online-windows、Android → online-android、WebGL → online-webgl；
    /// 其它平台没有在线产品，fail-closed（给可操作错误，不猜平台级默认分发）。
    /// 产品构建仍用当前 BuildPlan（<see cref="BuildPlanScope.Current"/>）；只有没有计划时才经过这里。
    /// </summary>
    public static class ProductDefaults
    {
        public const string OnlineWindowsProductId = "online-windows";
        public const string OnlineAndroidProductId = "online-android";
        public const string OnlineWebGLProductId = "online-webgl";

        /// <summary>
        /// 当前平台对应的在线产品 id；未知平台抛 InvalidOperationException（fail-closed，带可操作说明）。
        /// </summary>
        public static string OnlineProductFor(BuildTarget target) =>
            TryOnlineProductFor(target, out string productId, out string problem)
                ? productId
                : throw new InvalidOperationException(problem);

        /// <summary>
        /// 当前平台对应的在线产品 id。未知平台返回 false 和可操作原因，不返回一个猜测的产品。
        /// </summary>
        public static bool TryOnlineProductFor(BuildTarget target, out string productId, out string problem)
        {
            problem = null;
            switch (target)
            {
                case BuildTarget.StandaloneWindows64:
                    productId = OnlineWindowsProductId;
                    return true;
                case BuildTarget.Android:
                    productId = OnlineAndroidProductId;
                    return true;
                case BuildTarget.WebGL:
                    productId = OnlineWebGLProductId;
                    return true;
                default:
                    productId = null;
                    problem = $"平台 {target} 没有对应的在线产品（非产品构建工具只支持 " +
                              $"StandaloneWindows64→{OnlineWindowsProductId}、Android→{OnlineAndroidProductId}、WebGL→{OnlineWebGLProductId}）。" +
                              "先切到要出包的平台（菜单 JunoFramework/切换平台），或改用带产品 id 的出包菜单/CLI；不会猜一个平台级分发方式。";
                    return false;
            }
        }

        /// <summary>
        /// 解析当前平台在线产品的 BuildPlan。未知平台、产品不存在/平台不符、分发/update 不合法都返回 false 和可操作原因；
        /// 调用方必须中止或把原因报成检查失败，不能回退旧的平台级分发。
        /// </summary>
        public static bool TryOnlinePlanFor(BuildTarget target, out BuildPlan plan, out string problem)
        {
            plan = null;
            if (!TryOnlineProductFor(target, out string productId, out problem)) return false;
            ResolutionResult result = ModuleResolver.ResolveProduct(productId,
                new ModuleResolveOptions { ExpectedBuildTarget = target });
            if (!result.Ok || result.Plan?.Product == null)
            {
                problem = $"在线产品 {productId} 解析失败：{Describe(result)}。" +
                          "检查 ProjectSettings/JunoFrameworkModules.json 的 products 是否声明了这个在线产品、平台是否和当前平台一致。";
                return false;
            }
            BuildPlan resolved = result.Plan;
            if (!BuildPlanScope.TryParseDistribution(resolved.Product.Distribution, out _))
            {
                problem = $"在线产品 {productId} 的 distribution \"{resolved.Product.Distribution}\" 不是 Web/Mobile/Standalone，" +
                          "不能用于非产品构建。";
                return false;
            }
            if (string.Equals(resolved.Product.Update, BuildPlanScope.UpdateNone, StringComparison.Ordinal))
            {
                problem = $"在线产品 {productId} 的 update 是 None（离线产品），不参与远程内容构建；检查 ProjectSettings/JunoFrameworkModules.json 的产品配置。";
                return false;
            }
            plan = resolved;
            return true;
        }

        /// <summary>解析当前平台在线产品的计划；未知平台/解析失败抛 InvalidOperationException（fail-closed）。</summary>
        public static BuildPlan OnlinePlanFor(BuildTarget target) =>
            TryOnlinePlanFor(target, out BuildPlan plan, out string problem)
                ? plan
                : throw new InvalidOperationException(problem);

        /// <summary>当前平台在线产品的分发方式；未知平台/解析失败返回 false 和可操作原因。</summary>
        public static bool TryOnlineDistributionFor(BuildTarget target, out AssetConventions.DistributionMode mode,
            out string problem)
        {
            mode = default;
            if (!TryOnlinePlanFor(target, out BuildPlan plan, out problem)) return false;
            if (BuildPlanScope.TryParseDistribution(plan.Product.Distribution, out mode)) return true;
            problem = $"在线产品 {plan.Product.Id} 的 distribution \"{plan.Product.Distribution}\" 不是 Web/Mobile/Standalone。";
            return false;
        }

        /// <summary>当前平台在线产品的分发方式；未知平台/解析失败抛 InvalidOperationException（fail-closed）。</summary>
        public static AssetConventions.DistributionMode OnlineDistributionFor(BuildTarget target) =>
            TryOnlineDistributionFor(target, out AssetConventions.DistributionMode mode, out string problem)
                ? mode
                : throw new InvalidOperationException(problem);

        static string Describe(ResolutionResult result)
        {
            if (result?.Report == null) return "没有解析结果";
            var errors = result.Report.Errors.Select(issue => $"{issue.RuleId}：{issue.Message}").ToList();
            return errors.Count > 0 ? string.Join("；", errors) : "没有可用的产品计划";
        }
    }
}
