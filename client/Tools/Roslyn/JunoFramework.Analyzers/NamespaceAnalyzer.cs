using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// PQ1003：所有手写 <c>Assets/Scripts</c> 代码（含 Editor/Dev/Tests/Core.Diagnostics）的命名空间
    /// 必须等于“<c>JunoFramework</c> + 从 <c>Assets/Scripts</c> 往下的文件夹路径”，归类文件夹按
    /// <see cref="NamespaceRuleRegistry"/> 的例外表（docs/modules/modularity-and-build.md 和 10 个 <c>*.csproj.DotSettings</c>）。
    ///
    /// 文件里每个 namespace 声明（含嵌套）都按完整命名空间检查；没有 namespace 的文件报在第一个类型上。
    /// 生成代码不查（<see cref="GeneratedCodeRegistry"/>：任意 <c>Generated/</c> 目录和 <c>.g.cs</c> 等命名约定），
    /// <c>Assets/Scripts</c> 之外的文件也不查。注意不能用 <see cref="AnalyzerScope.IsBusinessCode"/>：
    /// 它排除 Editor/Dev/Tests，和本规则的范围相反。规则只产生 Warning；不改运行时行为，也不引用运行时程序集。
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class NamespaceAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "PQ1003";

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            DiagnosticId,
            "命名空间要和文件夹一致",
            "命名空间 {0} 与文件夹 '{1}' 不符：按 docs/modules/modularity-and-build.md 的约定应为 '{2}'。把 namespace 改成期望值，或把文件移到对应文件夹；例外文件夹以该文档和根目录 *.csproj.DotSettings 为准。",
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Hand-written Assets/Scripts code must use the JunoFramework namespace that matches its folder path; exception folders are listed in docs/modules/modularity-and-build.md.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(AnalyzeCompilationUnit, SyntaxKind.CompilationUnit);
        }

        private static void AnalyzeCompilationUnit(SyntaxNodeAnalysisContext context)
        {
            var root = (CompilationUnitSyntax)context.Node;
            var filePath = root.SyntaxTree.FilePath;
            if (filePath == null ||
                GeneratedCodeRegistry.GetScriptsRelativePath(filePath) == null ||
                GeneratedCodeRegistry.IsGeneratedCode(filePath))
            {
                return;
            }

            var expected = NamespaceRuleRegistry.GetExpectedNamespace(filePath);
            if (expected == null)
            {
                return;
            }

            var folder = FolderDisplay(filePath);
            var namespaceDeclarations = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().ToArray();
            if (namespaceDeclarations.Length == 0)
            {
                var firstType = root.DescendantNodes().FirstOrDefault(IsTypeDeclaration);
                if (firstType != null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        Rule,
                        IdentifierLocation(firstType),
                        "（无）",
                        folder,
                        expected));
                }

                return;
            }

            foreach (var declaration in namespaceDeclarations)
            {
                var actual = FullNamespaceName(declaration);
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        Rule,
                        declaration.Name.GetLocation(),
                        "'" + actual + "'",
                        folder,
                        expected));
                }
            }
        }

        /// <summary>声明的完整命名空间：把外层 namespace 的名字拼在前面（支持嵌套）。</summary>
        private static string FullNamespaceName(BaseNamespaceDeclarationSyntax declaration)
        {
            var name = declaration.Name.ToString();
            for (var parent = declaration.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is BaseNamespaceDeclarationSyntax parentNamespace)
                {
                    name = parentNamespace.Name.ToString() + "." + name;
                }
            }

            return name;
        }

        /// <summary>消息里的文件夹：<c>Assets/Scripts</c> 加上相对目录（根目录文件只显示 <c>Assets/Scripts</c>）。</summary>
        private static string FolderDisplay(string filePath)
        {
            var relativePath = GeneratedCodeRegistry.GetScriptsRelativePath(filePath);
            var lastSlash = relativePath.LastIndexOf('/');
            return lastSlash < 0 ? "Assets/Scripts" : "Assets/Scripts/" + relativePath.Substring(0, lastSlash);
        }

        private static bool IsTypeDeclaration(SyntaxNode node)
        {
            return node is BaseTypeDeclarationSyntax || node is DelegateDeclarationSyntax;
        }

        private static Location IdentifierLocation(SyntaxNode typeDeclaration)
        {
            switch (typeDeclaration)
            {
                case BaseTypeDeclarationSyntax baseType:
                    return baseType.Identifier.GetLocation();
                case DelegateDeclarationSyntax delegateDeclaration:
                    return delegateDeclaration.Identifier.GetLocation();
                default:
                    return typeDeclaration.GetLocation();
            }
        }
    }
}
