using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：AssetConventions 的 facade 优先读产品 BuildPlanScope，scope 释放后回到 editor-all 快照。
    /// 覆盖 ActivePlan/HotAssemblies/ResidentGroups/LayerOf/IsHotAssembly：产品 scope 期间读产品计划，
    /// 释放后不再残留产品名单（G6-S8）。
    /// </summary>
    public static class FacadeScopePriorityCheckTest
    {
        const string Tag = "[FacadeScopePriorityCheckTest]";
        static int _pass, _fail;
        static readonly List<string> _failed = new List<string>();

        public static string Run()
        {
            _pass = _fail = 0;
            _failed.Clear();
            try
            {
                CheckPriority();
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

        static void CheckPriority()
        {
            Check(BuildPlanScope.Current == null, "前置：当前没有正在执行的产品构建 scope");
            BuildPlan editorAll = EditorAllSnapshot.Plan;
            Check(editorAll != null && AssetConventions.ActivePlan == editorAll,
                "正例：没有产品 scope 时 ActivePlan 回退 editor-all 快照");

            var hotBefore = AssetConventions.HotAssemblies;
            string[] residentBefore = AssetConventions.ResidentGroups;
            var scopeResidentLayerBefore = AssetConventions.LayerOf("Scope_Resident");

            BuildPlan plan = ProductPlan();
            BuildPlanScope scope = BuildPlanScope.Enter(plan, false, false, null, out string problem);
            Check(scope != null, $"进入产品 scope{(problem != null ? "：" + problem : "")}");
            if (scope == null) return;
            try
            {
                Check(AssetConventions.ActivePlan == plan,
                    "正例：产品 scope 期间 ActivePlan 优先读产品计划（不是 editor-all 快照）");
                var hot = AssetConventions.HotAssemblies;
                Check(hot.Length == 1 && hot[0].Name == "Scope.Hot" && !hot[0].DevOnly,
                    $"正例：产品 scope 期间 HotAssemblies 读产品 hotOrder（{Names(hot)}）");
                Check(AssetConventions.ResidentGroups.SequenceEqual(new[] { "Scope_Resident" }),
                    $"正例：产品 scope 期间 ResidentGroups 读产品 groups.resident（{string.Join(", ", AssetConventions.ResidentGroups)}）");
                Check(AssetConventions.LayerOf("Scope_Resident") == AssetConventions.ContentLayer.Resident &&
                      AssetConventions.LayerOf("Scope_OnDemand") == AssetConventions.ContentLayer.OnDemand,
                    "正例：产品 scope 期间 LayerOf 用产品计划的分层");
                Check(AssetConventions.IsHotAssembly("Scope.Hot") && !AssetConventions.IsHotAssembly("EditorAll.Not.Hot"),
                    "正例：产品 scope 期间 IsHotAssembly 只认产品名单");
                // editor-all 名单为空时没有可对照的名字，不构造断言（也不计 PASS）；ActivePlan 的优先级已由上面证明。
                if (residentBefore.Length > 0)
                    Check(AssetConventions.LayerOf(residentBefore[0]) == AssetConventions.ContentLayer.OnDemand,
                        $"正例：editor-all 的常驻分组 {residentBefore[0]} 在产品 scope 下按计划外算按需层");
                if (hotBefore.Length > 0)
                    Check(!AssetConventions.IsHotAssembly(hotBefore[0].Name),
                        $"正例：editor-all 的热更程序集 {hotBefore[0].Name} 在产品 scope 下不再算热更");
            }
            finally
            {
                scope.Dispose();
            }

            Check(BuildPlanScope.Current == null, "释放后 Current 为空");
            Check(AssetConventions.ActivePlan == EditorAllSnapshot.Plan &&
                  AssetConventions.ActivePlan.PlanKind == BuildPlan.EditorAllKind,
                "反例：scope 释放后 ActivePlan 回到 editor-all 快照，不再拿产品计划");
            var hotAfter = AssetConventions.HotAssemblies;
            Check(hotAfter.Length == hotBefore.Length &&
                  hotAfter.Select(h => h.Name).SequenceEqual(hotBefore.Select(h => h.Name)) &&
                  hotAfter.Select(h => h.DevOnly).SequenceEqual(hotBefore.Select(h => h.DevOnly)),
                $"反例：scope 释放后 HotAssemblies 回到 editor-all（{Names(hotAfter)}）");
            Check(AssetConventions.ResidentGroups.SequenceEqual(residentBefore),
                $"反例：scope 释放后 ResidentGroups 回到 editor-all（{string.Join(", ", AssetConventions.ResidentGroups)}）");
            Check(AssetConventions.LayerOf("Scope_Resident") == scopeResidentLayerBefore,
                "反例：scope 释放后 LayerOf 不再用产品计划的分层");
            Check(!AssetConventions.IsHotAssembly("Scope.Hot"),
                "反例：scope 释放后产品热更名不再算热更");
        }

        static BuildPlan ProductPlan() => new BuildPlan
        {
            PlanKind = BuildPlan.ProductKind,
            Product = new BuildPlanProduct
            {
                Id = "facade-scope-check",
                Platform = EditorUserBuildSettings.activeBuildTarget.ToString(),
                ScriptingBackend = "Mono",
                Distribution = "Standalone",
                Update = BuildPlanScope.UpdateNone,
            },
            Groups = new BuildPlanGroups
            {
                Local = new List<string> { "Boot" },
                Resident = new List<string> { "Scope_Resident" },
                OnDemand = new List<string> { "Scope_OnDemand" },
            },
            Defines = new List<string>(),
            HotUpdate = new BuildPlanHotUpdate
            {
                HotOrder = new List<BuildPlanHotEntry>
                {
                    new BuildPlanHotEntry { Name = "Scope.Hot", DevOnly = false },
                },
            },
        };

        static string Names((string Name, bool DevOnly)[] hot) =>
            string.Join(", ", hot.Select(h => h.Name + (h.DevOnly ? "(DevOnly)" : "")));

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
