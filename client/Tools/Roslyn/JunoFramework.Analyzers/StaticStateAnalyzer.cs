using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// PQ1001：业务代码里的静态可变状态（static 非 const/readonly 字段、带 setter 的 static 属性）
    /// 必须登记在 <see cref="StaticStateRegistry"/>。
    ///
    /// 范围与 CodeRules 的业务代码一致：Assets/Scripts 下排除 Dev/、Tests/、任意一层 Editor/、Core/Diagnostics/ 和生成代码。
    /// v1 只查字段/属性本身是否 static 可变，不查 static readonly 集合里装的运行时可变状态（spec Out of Scope）。
    /// 规则只产生 Warning；不改运行时行为，也不引用运行时程序集。
    ///
    /// compilation 开始时预计算业务范围的 syntax tree 集合，符号 handler 只做 O(1) 查表。
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class StaticStateAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "PQ1001";

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            DiagnosticId,
            "静态可变状态要登记",
            "静态可变成员 '{1}' 的包含类型 '{0}' 未登记为静态状态。先确认它是否必须有静态可变状态；需要保留就在 Tools/Roslyn/JunoFramework.Analyzers/StaticStateRegistry.cs 登记类型名和原因（谁创建、谁重置），再跑 python -I Tools/Roslyn/build.py 重编分析器。",
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Static mutable fields and static properties with a setter in business code must have their containing type registered in StaticStateRegistry.");
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(AnalyzeCompilationStart);
        }

        private static void AnalyzeCompilationStart(CompilationStartAnalysisContext context)
        {
            var scopedTrees = AnalyzerScope.GetBusinessCodeTrees(context.Compilation);
            if (scopedTrees.IsEmpty)
            {
                return;
            }

            context.RegisterSymbolAction(ctx => AnalyzeField(ctx, scopedTrees), SymbolKind.Field);
            context.RegisterSymbolAction(ctx => AnalyzeProperty(ctx, scopedTrees), SymbolKind.Property);
        }

        private static void AnalyzeField(SymbolAnalysisContext context, ImmutableHashSet<SyntaxTree> scopedTrees)
        {
            var field = (IFieldSymbol)context.Symbol;
            if (!field.IsStatic || field.IsConst || field.IsReadOnly || field.ContainingType == null)
            {
                return;
            }

            ReportIfUnregistered(context, scopedTrees, field, field.ContainingType, field.Name);
        }

        private static void AnalyzeProperty(SymbolAnalysisContext context, ImmutableHashSet<SyntaxTree> scopedTrees)
        {
            var property = (IPropertySymbol)context.Symbol;
            if (!property.IsStatic || property.SetMethod == null || property.ContainingType == null)
            {
                return;
            }

            ReportIfUnregistered(context, scopedTrees, property, property.ContainingType, property.Name);
        }

        private static void ReportIfUnregistered(
            SymbolAnalysisContext context,
            ImmutableHashSet<SyntaxTree> scopedTrees,
            ISymbol member,
            INamedTypeSymbol containingType,
            string memberName)
        {
            var location = member.Locations.FirstOrDefault(candidate => candidate.IsInSource);
            if (location == null || !scopedTrees.Contains(location.SourceTree))
            {
                return;
            }

            var typeName = containingType.ToDisplayString();
            if (StaticStateRegistry.Contains(typeName))
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(Rule, location, typeName, memberName));
        }
    }
}
