using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build.AnalyzeRules;
using UnityEditor.AddressableAssets.Settings;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 重复打包检查：构建前查有没有资源被几个资源包各带一份，有就中止。
    /// docs/modules/assets-and-hot-update.md "分组规则"。跑 Addressables 自带的 Analyze 规则
    /// Check Duplicate Bundle Dependencies——没标记为 Addressable 的资源被几个包引用时，会在每个包里各复制一份。
    /// Addressables 完整构建和热更构建前都会跑（AddressablesBuild），有重复就中止；也可以用菜单 JunoFramework/检查/重复打包。
    /// 例外：只算 Test 组以外的包（Test 组不进正式内容，组内两个测试方块共用 URP 默认材质是已知的）。
    /// 修法：把重复的资源设为 Addressable，放进共用的分组（Common，或 Shared_ 开头的分组）；界面图放进图集（UiAssetRules）。
    /// </summary>
    public static class BundleDuplicateCheck
    {
        /// <summary>Analyze 报出的一条：某个资源被复制进了某个分组的某个包文件。</summary>
        public readonly struct Duplicate
        {
            public readonly string Group;
            public readonly string File;
            public readonly string AssetPath;

            public Duplicate(string group, string file, string assetPath)
            {
                Group = group;
                File = file;
                AssetPath = assetPath;
            }
        }

        internal static void CheckMenu()
        {
            if (Check(AddressableAssetSettingsDefaultObject.Settings, out string problem, out string report)) Debug.Log("[BundleDuplicateCheck] " + report);
            else Debug.LogError("[BundleDuplicateCheck] " + problem);
        }

        /// <summary>跑一遍 Analyze（要做一次不写文件的构建计算）。没问题返回 true，report 里是耗时和忽略的条数；有问题时 problem 列出每个重复的资源。</summary>
        public static bool Check(AddressableAssetSettings settings, out string problem, out string report)
        {
            var watch = Stopwatch.StartNew();
            var duplicates = new Rule().Run(settings);
            double seconds = watch.Elapsed.TotalSeconds;
            if (duplicates == null)
            {
                problem = "Addressables 的重复打包检查没有跑成（原因见上面 Addressables 的错误日志）";
                report = null;
                return false;
            }

            var problems = FindProblems(duplicates);
            int ignored = duplicates.Where(d => d.Group == AssetConventions.TestGroup).Select(d => d.AssetPath).Distinct().Count();
            problem = problems.Count == 0 ? null : $"有 {problems.Count} 个资源被复制进了几个包（把它设为 Addressable、放进共用的分组；界面图放进图集）：\n- " + string.Join("\n- ", problems);
            report = $"重复打包检查通过（{seconds:F1} 秒；{AssetConventions.TestGroup} 组里的 {ignored} 个重复资源不算）";
            return problems.Count == 0;
        }

        /// <summary>规则本身：去掉 Test 组的包以后，同一个资源还在两个以上的包文件里，就是问题。</summary>
        public static List<string> FindProblems(IEnumerable<Duplicate> duplicates)
        {
            return duplicates
                .Where(d => d.Group != AssetConventions.TestGroup)
                .GroupBy(d => d.AssetPath)
                .Where(g => g.Select(d => d.File).Distinct().Count() > 1)
                .OrderBy(g => g.Key)
                .Select(g => $"{g.Key}：{g.Select(d => d.File).Distinct().Count()} 份，在 {string.Join("、", g.Select(d => d.Group).Distinct().OrderBy(n => n))} 分组的包里")
                .ToList();
        }

        /// <summary>借 Addressables 的规则类拿到逐条的结果（它对外只给显示用的字符串）。</summary>
        sealed class Rule : CheckBundleDupeDependencies
        {
            public List<Duplicate> Run(AddressableAssetSettings settings)
            {
                var results = RefreshAnalysis(settings);
                // 构建计算失败、有未保存的场景时，结果里是一条说明，逐条的结果没有生成。
                if (results.Any(r => r.resultName.StartsWith(ruleName))) return null;
                return CheckDupeResults.Select(r => new Duplicate(r.Group != null ? r.Group.Name : "?", r.DuplicatedFile, r.AssetPath)).ToList();
            }
        }
    }
}
