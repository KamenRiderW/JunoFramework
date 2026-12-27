using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// 分析器自检：类型名以 AnalyzerSmoke 开头时报告 PQ0001，用来确认分析器 DLL 已被 Unity 加载。
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class AnalyzerSmokeAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "PQ0001";

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            DiagnosticId,
            "分析器自检",
            "看到这条警告说明 JunoFramework.Analyzers 已加载；这是自检样例，不是业务违规。",
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(
                AnalyzeType,
                SyntaxKind.ClassDeclaration,
                SyntaxKind.StructDeclaration,
                SyntaxKind.InterfaceDeclaration,
                SyntaxKind.RecordDeclaration);
        }

        private static void AnalyzeType(SyntaxNodeAnalysisContext context)
        {
            var type = (TypeDeclarationSyntax)context.Node;
            if (type.Identifier.ValueText.StartsWith("AnalyzerSmoke", System.StringComparison.Ordinal))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, type.Identifier.GetLocation()));
            }
        }
    }
}
