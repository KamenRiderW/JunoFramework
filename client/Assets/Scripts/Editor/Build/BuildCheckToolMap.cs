using System;
using System.Collections.Generic;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 单项检查工具（JunoFramework/检查/…）到出包检查表 spec 的对应，证明菜单工具和 runner 执行的是同一底层检查。
    /// 只用于这张证明表：工具 ID、菜单路径、确认框和菜单包装自己的日志/前置都不因此改变。
    /// 例外不进表：check.release 是 Release 整入口（27 个 binding 的 runner），check.ui-layout-sheets 是截图工具；
    /// check.dependencies / check.dependencies-all / check.dependencies-build 是依赖报告菜单，不是能映射到 runner 的单项检查；
    /// check.resource-matrix-full 是受控重导入/写 Library 的 full 检查，只在菜单跑（effects OpensScenes|WritesLibraryFiles）；
    /// check.resource-paths 是单项清单诊断菜单，自动入口已由 preflight.resource-matrix 的复合检查覆盖。
    /// check.keys 和 Build/Preflight/Release 共用 AssetKeyValidator.ValidateAll（规则 + 场景/预制体/SO 内容扫描），
    /// 但菜单显示全部严重级、runner 只取 Error（两者有意不同）。
    /// </summary>
    public static class BuildCheckToolMap
    {
        /// <summary>一条 tool ID → spec ID 对应：期望的入口/角色/副作用、菜单包装方法和测试用的底层委托。</summary>
        public sealed class Mapping
        {
            /// <summary>JunoFrameworkTools 里的工具 ID（如 check.code）。</summary>
            public readonly string ToolId;

            /// <summary>BuildCheckDefinitions.Table 里的 spec ID（如 rules.code）。</summary>
            public readonly string SpecId;

            /// <summary>这个 spec 应该存在的入口；每个入口都要有一条 Check binding。</summary>
            public readonly BuildCheckEntry[] Entries;

            /// <summary>spec 声明的副作用；用来核对 Effects → 工具元数据。</summary>
            public readonly BuildCheckEffects Effects;

            /// <summary>菜单包装所在的类型；工具 Action 的方法应属于它。</summary>
            public readonly Type MenuType;

            /// <summary>菜单包装的方法名（CheckMenu / ValidateMenu）。</summary>
            public readonly string MenuMethod;

            /// <summary>同一 fixture 下跑 spec 委托时用的入口（Build 或 Preflight）。</summary>
            public readonly BuildCheckEntry FixtureEntry;

            /// <summary>菜单包装调用的底层检查；测试用它和 spec 委托对同一 fixture 比较结论。</summary>
            public readonly Func<BuildCheckContext, BuildCheckOutcome> Underlying;

            /// <summary>菜单和 runner 的严重级展示有意不同（只有 check.keys）。</summary>
            public readonly bool SeverityDifference;

            /// <summary>对应关系的说明；严重级差异等例外必须写在这里。</summary>
            public readonly string Note;

            public Mapping(string toolId, string specId, BuildCheckEffects effects, Type menuType, string menuMethod,
                BuildCheckEntry fixtureEntry, Func<BuildCheckContext, BuildCheckOutcome> underlying,
                BuildCheckEntry[] entries = null, bool severityDifference = false, string note = null)
            {
                ToolId = toolId;
                SpecId = specId;
                Entries = entries ?? new[] { BuildCheckEntry.Preflight, BuildCheckEntry.Release };
                Effects = effects;
                MenuType = menuType;
                MenuMethod = menuMethod;
                FixtureEntry = fixtureEntry;
                Underlying = underlying;
                SeverityDifference = severityDifference;
                Note = note;
            }
        }

        /// <summary>菜单专用工具：有 check.* 的 ID 和菜单，但不是能映射到 runner 检查的单项检查。</summary>
        public sealed class MenuOnlyTool
        {
            public readonly string ToolId;
            public readonly string Reason;

            public MenuOnlyTool(string toolId, string reason)
            {
                ToolId = toolId;
                Reason = reason;
            }
        }

        static readonly Mapping[] _mappings =
        {
            new Mapping("check.code", "rules.code", BuildCheckEffects.ReadOnly, typeof(CodeRules), "CheckMenu",
                BuildCheckEntry.Build, Code, new[] { BuildCheckEntry.Build, BuildCheckEntry.Release }),
            new Mapping("check.quality", "rules.quality", BuildCheckEffects.ReadOnly, typeof(QualityRules), "CheckMenu",
                BuildCheckEntry.Build, Quality, new[] { BuildCheckEntry.Build, BuildCheckEntry.Release }),
            new Mapping("check.audio", "preflight.audio", BuildCheckEffects.OpensScenes, typeof(AudioRules), "CheckMenu",
                BuildCheckEntry.Preflight, Audio),
            new Mapping("check.3d-assets", "preflight.3d-assets", BuildCheckEffects.ReadOnly, typeof(ThreeDAssetRules), "CheckMenu",
                BuildCheckEntry.Preflight, ThreeD),
            new Mapping("check.input", "preflight.input", BuildCheckEffects.ReadOnly, typeof(InputRules), "CheckMenu",
                BuildCheckEntry.Preflight, Input),
            new Mapping("check.tables", "preflight.tables",
                BuildCheckEffects.RunsExternalTool | BuildCheckEffects.WritesLibraryFiles, typeof(TableRules), "CheckMenu",
                BuildCheckEntry.Preflight, Tables),
            new Mapping("check.protocol", "preflight.protocol",
                BuildCheckEffects.RunsExternalTool | BuildCheckEffects.WritesLibraryFiles, typeof(ProtocolRules), "CheckMenu",
                BuildCheckEntry.Preflight, Protocol),
            new Mapping("check.duplicates", "preflight.duplicates",
                BuildCheckEffects.ClearsConsole | BuildCheckEffects.WritesLibraryFiles, typeof(BundleDuplicateCheck), "CheckMenu",
                BuildCheckEntry.Preflight, Duplicates),
            new Mapping("check.ui-assets", "preflight.ui-assets", BuildCheckEffects.ReadOnly, typeof(UiAssetRules), "CheckMenu",
                BuildCheckEntry.Preflight, UiAssets),
            new Mapping("check.ui-text", "preflight.ui-text", BuildCheckEffects.OpensScenes, typeof(UiTextRules), "CheckMenu",
                BuildCheckEntry.Preflight, UiText),
            new Mapping("check.ui-layout", "preflight.ui-layout", BuildCheckEffects.OpensScenes, typeof(UiLayoutRules), "CheckMenu",
                BuildCheckEntry.Preflight, UiLayout),
            new Mapping("check.android-sdk", "android.sdk-java",
                BuildCheckEffects.RunsExternalTool | BuildCheckEffects.WritesLibraryFiles, typeof(AndroidSdkCheck), "CheckMenu",
                BuildCheckEntry.Build, AndroidSdk, new[] { BuildCheckEntry.Build }),
            new Mapping("check.keys", "preflight.key-validation", BuildCheckEffects.OpensScenes,
                typeof(AssetKeysGenerator), "ValidateMenu", BuildCheckEntry.Preflight, Keys,
                new[] { BuildCheckEntry.Build, BuildCheckEntry.Preflight, BuildCheckEntry.Release },
                note: "同一个 AssetKeyValidator.ValidateAll（规则 + 场景/预制体/SO 内容扫描）：菜单显示 Error 和 Warning 全部严重级，runner 只取 Error（两者有意不同）。",
                severityDifference: true),
            new Mapping("check.resource-matrix", "preflight.resource-matrix", BuildCheckEffects.OpensScenes,
                typeof(ResourceMatrixScanner), "CheckMenu", BuildCheckEntry.Preflight, ResourceMatrix,
                note: "同一个复合检查：只读资源矩阵（ResourceMatrixScanner）+ 稳定资源路径清单校验（ResourcePathManifestCore.Validate）；" +
                      "不跑 BundleDuplicateCheck、不重导入、不写 Library。"),
        };

        static readonly MenuOnlyTool[] _menuOnly =
        {
            new MenuOnlyTool("check.release", "Release 整入口：跑 CheckReleaseContents 的 27 个 binding，不是单项检查。"),
            new MenuOnlyTool("check.ui-layout-sheets", "截图工具（UiLayoutRules.SheetsMenu），只出图，不给通过/失败结论。"),
            new MenuOnlyTool("check.dependencies", "依赖报告（组级近似）：只读诊断，不参与出包判定。"),
            new MenuOnlyTool("check.dependencies-all", "依赖报告（--all 排查）：只读诊断，显示默认过滤项。"),
            new MenuOnlyTool("check.dependencies-build", "依赖报告（最新 BuildLayout）：只读诊断，缺/坏/旧/别平台时明确回退。"),
            new MenuOnlyTool("check.resource-matrix-full",
                "full 检查只在菜单：effects OpensScenes|WritesLibraryFiles（受控重导入、打开场景、写 Library），" +
                "不进 preflight/Release 自动入口；自动入口只跑只读矩阵 + 清单校验（preflight.resource-matrix）。"),
            new MenuOnlyTool("check.resource-paths",
                "单项清单诊断菜单：只校验稳定资源路径清单；自动入口由 preflight.resource-matrix 的复合检查覆盖" +
                "（矩阵 + expected/keys/labels/组哈希/内容根漂移），这里保留逐维单跑。"),
        };

        /// <summary>映射表；顺序按工具菜单。</summary>
        public static IReadOnlyList<Mapping> Mappings => _mappings;

        /// <summary>菜单专用、明确不进表的 check.* 工具。</summary>
        public static IReadOnlyList<MenuOnlyTool> MenuOnly => _menuOnly;

        // ---- 菜单包装调用的底层检查（测试对同一 fixture 与 spec 委托比较结论） ----

        static BuildCheckOutcome Code(BuildCheckContext context) =>
            CodeRules.Check(out string problem) ? BuildCheckOutcome.Success() : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome Quality(BuildCheckContext context) =>
            QualityRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome Audio(BuildCheckContext context) =>
            AudioRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome ThreeD(BuildCheckContext context) =>
            ThreeDAssetRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome Input(BuildCheckContext context) =>
            InputRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome Tables(BuildCheckContext context) =>
            TableRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome Protocol(BuildCheckContext context) =>
            ProtocolRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome Duplicates(BuildCheckContext context) =>
            BundleDuplicateCheck.Check(context.Settings, out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome UiAssets(BuildCheckContext context) =>
            UiAssetRules.Check(context.Settings, out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome UiText(BuildCheckContext context) =>
            UiTextRules.Check(context.Settings, out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome UiLayout(BuildCheckContext context) =>
            UiLayoutRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome AndroidSdk(BuildCheckContext context) =>
            AndroidSdkCheck.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome ResourceMatrix(BuildCheckContext context) => ResourceMatrixPreflightCheck.Check();

        static BuildCheckOutcome Keys(BuildCheckContext context)
        {
            if (context.Settings == null) return BuildCheckOutcome.Failure("找不到 Addressables 设置。");
            var errors = new List<string>();
            foreach (var issue in AssetKeyValidator.ValidateAll(context.Settings))
                if (issue.Severity == IssueSeverity.Error) errors.Add(issue.Message);
            return errors.Count == 0
                ? BuildCheckOutcome.Success()
                : BuildCheckOutcome.Failure(string.Join("\n", errors));
        }
    }
}
