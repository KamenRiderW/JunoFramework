using System;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// Editor-all BuildPlan 的只读快照（A-4）：Editor 里没有产品构建时，<see cref="AssetConventions"/> facade 读它。
    /// 生命周期：域加载时解析一次；项目变化（EditorApplication.projectChanged）时刷新。
    /// 解析失败时记错误并回退框架默认计划（<see cref="FrameworkPlan"/>），不让 Editor 卡死。
    /// 递归守卫：解析期间读快照拿到的是框架默认计划，避免 facade → 快照 → Resolver → facade 无限递归。
    /// </summary>
    [InitializeOnLoad]
    public static class EditorAllSnapshot
    {
        static BuildPlan _plan;
        static BuildPlan _frameworkPlan;
        static ResolutionReport _report;
        static bool _resolving;
        static int _version;

        static EditorAllSnapshot()
        {
            Refresh();
            EditorApplication.projectChanged += Refresh;
        }

        /// <summary>当前 editor-all 计划；永远不为 null（解析失败或解析中都是框架默认计划）。</summary>
        public static BuildPlan Plan
        {
            get
            {
                // 守卫必须排在 _plan 前面：刷新期间即使 _plan 还是上一版，也返回框架默认计划，读取方不会拿到半成品。
                if (_resolving) return FrameworkPlan;
                return _plan ?? FrameworkPlan;
            }
        }

        /// <summary>最近一次刷新的报告；刷新发生异常时为 null。</summary>
        public static ResolutionReport Report => _report;

        /// <summary>快照版本号：每次刷新/测试替换 +1，证书/证据可用来判断是否换过快照。</summary>
        public static int Version => _version;

        /// <summary>框架默认的 editor-all 计划（不读游戏 JSON），解析失败和递归守卫的兜底。</summary>
        public static BuildPlan FrameworkPlan
        {
            get
            {
                if (_frameworkPlan == null) _frameworkPlan = ModuleResolver.CreateFrameworkEditorAllPlan();
                return _frameworkPlan;
            }
        }

        /// <summary>重新解析 editor-all 计划。解析失败记错误、回退框架默认计划；重入时直接返回。</summary>
        public static void Refresh() => Refresh(ModuleResolver.ResolveEditorAll);

        /// <summary>测试用：换一个解析函数，验证异常/失败时 Report 清空、Plan 回退框架默认。</summary>
        internal static void RefreshForTest(Func<ResolutionResult> resolve) => Refresh(resolve);

        static void Refresh(Func<ResolutionResult> resolve)
        {
            if (_resolving) return;
            _resolving = true;
            try
            {
                ResolutionResult result = resolve != null ? resolve() : null;
                _report = result != null ? result.Report : null;
                if (result != null && result.Report != null)
                {
                    foreach (ResolutionIssue error in result.Report.Errors)
                        Debug.LogError($"[EditorAllSnapshot] {error.RuleId}: {error.Message}");
                }

                if (result == null || result.Plan == null || (result.Report != null && result.Report.HasErrors))
                {
                    if (result == null || (result.Report != null && !result.Report.HasErrors))
                        Debug.LogError("[EditorAllSnapshot] editor-all 解析没有返回可用计划；AssetConventions 回退框架默认计划。");
                    _plan = FrameworkPlan;
                }
                else
                {
                    _plan = result.Plan;
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[EditorAllSnapshot] editor-all 解析抛异常：{e.Message}；AssetConventions 回退框架默认计划。");
                // 异常时不能留着上一版报告，否则读者会以为是这次刷新的结果。
                _report = null;
                _plan = FrameworkPlan;
            }
            finally
            {
                _resolving = false;
                _version++;
            }
        }

        // ---- 测试钩子（CheckTests 用；正常构建不调用）----

        /// <summary>当前是否在解析/刷新中（递归守卫生效时读快照返回框架默认计划）。</summary>
        internal static bool IsResolvingForTest => _resolving;

        /// <summary>临时替换当前快照，Dispose 时还原；用来验证 facade 读的是 plan、不是框架静态名单。</summary>
        internal static IDisposable ReplacePlanForTest(BuildPlan plan)
        {
            BuildPlan previous = _plan;
            _version++;
            _plan = plan;
            return new RestoreAction(() =>
            {
                _plan = previous;
                _version++;
            });
        }

        /// <summary>模拟"解析进行中"：回调里读快照必须拿到框架默认计划（递归守卫负例）。</summary>
        internal static void RunWithResolvingForTest(Action action)
        {
            bool previous = _resolving;
            _resolving = true;
            try
            {
                action();
            }
            finally
            {
                _resolving = previous;
            }
        }

        sealed class RestoreAction : IDisposable
        {
            Action _restore;

            public RestoreAction(Action restore)
            {
                _restore = restore;
            }

            public void Dispose()
            {
                Action restore = _restore;
                _restore = null;
                restore?.Invoke();
            }
        }
    }
}
