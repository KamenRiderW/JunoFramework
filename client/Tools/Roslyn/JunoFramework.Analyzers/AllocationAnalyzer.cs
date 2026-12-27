using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// PQ600/PQ601：检查标了 <c>[AllocCritical]</c> 的方法体、属性/索引器访问器（get/set/init）和类型内成员。
    /// <list type="bullet">
    /// <item>PQ600：值类型装箱到 <c>object</c>/接口/<c>System.ValueType</c>/<c>System.Enum</c>；</item>
    /// <item>PQ601：lambda/匿名方法（语法级保守检查，无捕获 lambda 也报；方法组不算）。</item>
    /// </list>
    ///
    /// 标注来源：方法/属性自身、包含类型（类型级覆盖方法、构造函数、析构函数、属性/索引器访问器
    /// （get/set/init）、运算符；嵌套类型不自动继承；事件访问器 add/remove 不注册、不在检查范围）。
    /// 构造器/析构器不能直接标，只按包含类型检查。局部函数不单独注册，
    /// 其声明本身不算 PQ601，体内 lambda/装箱随外层方法体 walker 检查。
    /// 范围是严格运行时业务代码（见 <see cref="AnalyzerScope.IsRuntimeBusinessCode"/>）：
    /// 任意 Editor/Dev/Tests 路径段、Generated/、Core/Diagnostics/ 都不查。
    /// 泛型类型参数导致的装箱跳过；不追被调方法、不查字段/属性初始化器和构造初始化器。
    ///
    /// 严重级别由编译单元决定：<see cref="CompilationStartAction"/> 逐个读
    /// <c>start.Compilation.SyntaxTrees</c> 的 <c>CSharpParseOptions.PreprocessorSymbolNames</c>，
    /// 所有 tree 都含 <c>UNITY_EDITOR</c> 才用 Warning descriptor；任一 tree 不含就用 Error descriptor
    /// （Player 构建）；空 tree 不分析。分析器源码不使用 <c>#if UNITY_EDITOR</c>——DLL 是预编译的，
    /// 源文件符号不会随被分析工程变化。
    ///
    /// 8 个成员处理器合并成同一个 <see cref="AnalyzeMember"/>；节点形状由 <see cref="MemberShapes"/> 描述表给出
    /// （取体/表达式体、是否允许直接标注、访问器是否从关联属性取标注）。compilation 开始时预计算范围内的
    /// syntax tree 集合，节点 handler 只做 O(1) 查表，不重复归一化路径。
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class AllocationAnalyzer : DiagnosticAnalyzer
    {
        public const string BoxingDiagnosticId = "PQ600";
        public const string AnonymousFunctionDiagnosticId = "PQ601";

        /// <summary>属性的完全限定名；分析器用字符串比较，不引用运行时程序集。</summary>
        internal const string AllocCriticalAttributeFqn = "JunoFramework.Core.Diagnostics.AllocCriticalAttribute";

        private static readonly SymbolDisplayFormat TypeDisplayFormat = SymbolDisplayFormat.MinimallyQualifiedFormat;

        private const string BoxingTitle = "分配敏感路径里出现装箱";
        private const string BoxingMessageFormat = "成员 '{0}' 在 [AllocCritical] 标注范围内，但这里把值类型 '{1}' 装箱成 '{2}'。热路径里不要装箱；确实需要时用 #pragma warning disable PQ600 加理由和复查日期。";
        private const string AnonymousFunctionTitle = "分配敏感路径里出现匿名函数";
        private const string AnonymousFunctionMessageFormat = "成员 '{0}' 在 [AllocCritical] 标注范围内，但这里用了 lambda/匿名方法，会生成委托/闭包对象。热路径里不要用；确实需要时用 #pragma warning disable PQ601 加理由和复查日期。";

        private static readonly DiagnosticDescriptor BoxingRule = new DiagnosticDescriptor(
            BoxingDiagnosticId,
            BoxingTitle,
            BoxingMessageFormat,
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Value types boxed to object, an interface, System.ValueType or System.Enum inside a member marked with [AllocCritical] allocate on the managed heap.");

        private static readonly DiagnosticDescriptor AnonymousFunctionRule = new DiagnosticDescriptor(
            AnonymousFunctionDiagnosticId,
            AnonymousFunctionTitle,
            AnonymousFunctionMessageFormat,
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Lambda expressions and anonymous methods inside a member marked with [AllocCritical] allocate delegates or closures. The rule is syntax-level and also reports non-capturing lambdas.");

        // 同 ID 的 Error descriptor 用于 Player 构建（严重级别升级）。RS2001 是 release tracking 对
        // “同一 ID 严重级别变化”的报告；这里只围绕两个 Error descriptor 局部抑制并说明理由，
        // 不做全局关闭（plan §4/§6；D-06 已验证 Unity Player 层 error PQxxxx 会让脚本编译失败）。
#pragma warning disable RS2001 // 有意为之：日常 Warning、Player 构建 Error（同 ID 的第二个 descriptor）。
        private static readonly DiagnosticDescriptor BoxingRuleInPlayer = new DiagnosticDescriptor(
            BoxingDiagnosticId,
            BoxingTitle,
            BoxingMessageFormat,
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Value types boxed to object, an interface, System.ValueType or System.Enum inside a member marked with [AllocCritical] allocate on the managed heap. Player builds promote this warning to an error.");

        private static readonly DiagnosticDescriptor AnonymousFunctionRuleInPlayer = new DiagnosticDescriptor(
            AnonymousFunctionDiagnosticId,
            AnonymousFunctionTitle,
            AnonymousFunctionMessageFormat,
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Lambda expressions and anonymous methods inside a member marked with [AllocCritical] allocate delegates or closures. The rule is syntax-level and also reports non-capturing lambdas. Player builds promote this warning to an error.");
#pragma warning restore RS2001

        private static readonly RuleSet EditorRules = new RuleSet(BoxingRule, AnonymousFunctionRule);
        private static readonly RuleSet PlayerRules = new RuleSet(BoxingRuleInPlayer, AnonymousFunctionRuleInPlayer);

        /// <summary>合并后的成员 handler 注册的节点种类（访问器三种只注册 get/set/init）。</summary>
        private static readonly SyntaxKind[] MemberSyntaxKinds =
        {
            SyntaxKind.MethodDeclaration,
            SyntaxKind.ConstructorDeclaration,
            SyntaxKind.DestructorDeclaration,
            SyntaxKind.OperatorDeclaration,
            SyntaxKind.ConversionOperatorDeclaration,
            SyntaxKind.PropertyDeclaration,
            SyntaxKind.IndexerDeclaration,
            SyntaxKind.GetAccessorDeclaration,
            SyntaxKind.SetAccessorDeclaration,
            SyntaxKind.InitAccessorDeclaration,
        };

        /// <summary>节点种类 → 成员形状；handler 用同一张表取体/符号/标注来源。</summary>
        private static readonly ImmutableDictionary<SyntaxKind, MemberShape> MemberShapes = CreateMemberShapes();

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(BoxingRule, AnonymousFunctionRule, BoxingRuleInPlayer, AnonymousFunctionRuleInPlayer);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(AnalyzeCompilationStart);
        }

        /// <summary>
        /// 所有 tree 都含 <c>UNITY_EDITOR</c> 才是 Editor（Warning）；任一 tree 不含（或读不到
        /// <see cref="CSharpParseOptions"/>）按 Player（Error）处理；空 compilation 不注册任何分析。
        /// 范围 tree 集合按 compilation 预计算一次，节点 handler 只做 O(1) 查表。
        /// </summary>
        private static void AnalyzeCompilationStart(CompilationStartAnalysisContext context)
        {
            var sawTree = false;
            var allEditor = true;
            foreach (var tree in context.Compilation.SyntaxTrees)
            {
                sawTree = true;
                if (!HasUnityEditorSymbol(tree))
                {
                    allEditor = false;
                    break;
                }
            }

            if (!sawTree)
            {
                return;
            }

            var rules = allEditor ? EditorRules : PlayerRules;
            var trees = AnalyzerScope.GetRuntimeBusinessCodeTrees(context.Compilation);
            context.RegisterSyntaxNodeAction(
                ctx => AnalyzeMember(ctx, rules, trees),
                MemberSyntaxKinds);
        }

        private static bool HasUnityEditorSymbol(SyntaxTree tree)
        {
            if (!(tree.Options is CSharpParseOptions options) || options.PreprocessorSymbolNames == null)
            {
                return false;
            }

            foreach (var symbol in options.PreprocessorSymbolNames)
            {
                if (string.Equals(symbol, "UNITY_EDITOR", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 所有成员节点共用的入口：按 <see cref="MemberShapes"/> 取体和符号，再判断标注来源。
        /// 方法/运算符重载自身或包含类型；构造器/析构器只看包含类型；访问器看关联属性或包含类型。
        /// </summary>
        private static void AnalyzeMember(
            SyntaxNodeAnalysisContext context,
            RuleSet rules,
            ImmutableHashSet<SyntaxTree> scopedTrees)
        {
            var node = context.Node;
            if (!scopedTrees.Contains(node.SyntaxTree) ||
                !MemberShapes.TryGetValue(node.Kind(), out var shape))
            {
                return;
            }

            var body = shape.GetBody(node);
            var expressionBody = shape.GetExpressionBody(node);
            if (body == null && expressionBody == null)
            {
                return;
            }

            var symbol = context.SemanticModel.GetDeclaredSymbol(node, context.CancellationToken);
            if (symbol == null)
            {
                return;
            }

            ISymbol member;
            if (shape.AnnotationFromAssociatedProperty)
            {
                // 访问器自身不直接标（AttributeTargets 不含访问器）；标注来源是关联属性或包含类型。
                // 只注册 get/set/init，事件访问器（add/remove）不注册。
                if (!(symbol is IMethodSymbol accessor) ||
                    !(accessor.AssociatedSymbol is IPropertySymbol property))
                {
                    return;
                }

                if (!IsAnnotated(property) && !IsAnnotated(accessor.ContainingType))
                {
                    return;
                }

                member = property;
            }
            else
            {
                // 构造器/析构器不能直接标（AttributeTargets.Method 不含 Constructor），只按包含类型检查。
                if (!(shape.DirectAnnotationAllowed && IsAnnotated(symbol)) &&
                    !IsAnnotated(symbol.ContainingType))
                {
                    return;
                }

                member = symbol;
            }

            AnalyzeBody(context, body, expressionBody, member, rules);
        }

        private static void AnalyzeBody(
            SyntaxNodeAnalysisContext context,
            SyntaxNode body,
            SyntaxNode expression,
            ISymbol member,
            RuleSet rules)
        {
            var root = (SyntaxNode)body ?? expression;
            var operation = context.SemanticModel.GetOperation(root, context.CancellationToken);
            if (operation == null)
            {
                return;
            }

            var walker = new AllocationWalker(
                context.ReportDiagnostic,
                member.ToDisplayString(TypeDisplayFormat),
                rules);
            walker.Visit(operation);
        }

        private static bool IsAnnotated(ISymbol symbol)
        {
            if (symbol == null)
            {
                return false;
            }

            foreach (var attribute in symbol.GetAttributes())
            {
                if (attribute.AttributeClass != null &&
                    string.Equals(
                        attribute.AttributeClass.ToDisplayString(),
                        AllocCriticalAttributeFqn,
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsTrackedBoxing(IConversionOperation operation)
        {
            if (!operation.GetConversion().IsBoxing)
            {
                return false;
            }

            var target = operation.Type;
            var operand = operation.Operand?.Type;
            if (target == null || operand == null)
            {
                return false;
            }

            if (!IsTrackedTarget(target))
            {
                return false;
            }

            // 泛型类型参数导致的潜在装箱不报（操作数或目标任意一层带类型参数都跳过）。
            return !ContainsTypeParameter(target) && !ContainsTypeParameter(operand);
        }

        private static bool IsTrackedTarget(ITypeSymbol type)
        {
            switch (type.SpecialType)
            {
                case SpecialType.System_Object:
                case SpecialType.System_ValueType:
                case SpecialType.System_Enum:
                    return true;
                default:
                    return type.TypeKind == TypeKind.Interface;
            }
        }

        private static bool ContainsTypeParameter(ITypeSymbol type)
        {
            if (type == null)
            {
                return false;
            }

            if (type is ITypeParameterSymbol)
            {
                return true;
            }

            if (type is IArrayTypeSymbol array)
            {
                return ContainsTypeParameter(array.ElementType);
            }

            if (type is INamedTypeSymbol named)
            {
                foreach (var argument in named.TypeArguments)
                {
                    if (ContainsTypeParameter(argument))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>一次 compilation 选定的两个描述符：Editor/Warning 或 Player/Error。</summary>
        private sealed class RuleSet
        {
            internal RuleSet(DiagnosticDescriptor boxing, DiagnosticDescriptor anonymousFunction)
            {
                Boxing = boxing;
                AnonymousFunction = anonymousFunction;
            }

            internal DiagnosticDescriptor Boxing { get; }

            internal DiagnosticDescriptor AnonymousFunction { get; }
        }

        /// <summary>一个成员节点的形状：从哪个字段取体、标注是否允许直接写在该符号上、访问器是否从关联属性取标注。</summary>
        private sealed class MemberShape
        {
            private readonly Func<SyntaxNode, SyntaxNode> _body;
            private readonly Func<SyntaxNode, SyntaxNode> _expressionBody;

            internal MemberShape(
                bool directAnnotationAllowed,
                bool annotationFromAssociatedProperty,
                Func<SyntaxNode, SyntaxNode> body,
                Func<SyntaxNode, SyntaxNode> expressionBody)
            {
                DirectAnnotationAllowed = directAnnotationAllowed;
                AnnotationFromAssociatedProperty = annotationFromAssociatedProperty;
                _body = body;
                _expressionBody = expressionBody;
            }

            internal bool DirectAnnotationAllowed { get; }

            internal bool AnnotationFromAssociatedProperty { get; }

            internal SyntaxNode GetBody(SyntaxNode node) => _body?.Invoke(node);

            internal SyntaxNode GetExpressionBody(SyntaxNode node) => _expressionBody?.Invoke(node);
        }

        private static ImmutableDictionary<SyntaxKind, MemberShape> CreateMemberShapes()
        {
            var builder = ImmutableDictionary.CreateBuilder<SyntaxKind, MemberShape>();

            AddShape(builder, SyntaxKind.MethodDeclaration, directAnnotationAllowed: true,
                body: node => ((MethodDeclarationSyntax)node).Body,
                expressionBody: node => ((MethodDeclarationSyntax)node).ExpressionBody);
            AddShape(builder, SyntaxKind.ConstructorDeclaration, directAnnotationAllowed: false,
                body: node => ((ConstructorDeclarationSyntax)node).Body,
                expressionBody: node => ((ConstructorDeclarationSyntax)node).ExpressionBody);
            AddShape(builder, SyntaxKind.DestructorDeclaration, directAnnotationAllowed: false,
                body: node => ((DestructorDeclarationSyntax)node).Body);
            AddShape(builder, SyntaxKind.OperatorDeclaration, directAnnotationAllowed: true,
                body: node => ((OperatorDeclarationSyntax)node).Body,
                expressionBody: node => ((OperatorDeclarationSyntax)node).ExpressionBody);
            AddShape(builder, SyntaxKind.ConversionOperatorDeclaration, directAnnotationAllowed: true,
                body: node => ((ConversionOperatorDeclarationSyntax)node).Body,
                expressionBody: node => ((ConversionOperatorDeclarationSyntax)node).ExpressionBody);
            AddShape(builder, SyntaxKind.PropertyDeclaration, directAnnotationAllowed: true,
                expressionBody: node => ((PropertyDeclarationSyntax)node).ExpressionBody);
            AddShape(builder, SyntaxKind.IndexerDeclaration, directAnnotationAllowed: true,
                expressionBody: node => ((IndexerDeclarationSyntax)node).ExpressionBody);

            var accessorShape = new MemberShape(
                directAnnotationAllowed: false,
                annotationFromAssociatedProperty: true,
                body: node => ((AccessorDeclarationSyntax)node).Body,
                expressionBody: node => ((AccessorDeclarationSyntax)node).ExpressionBody);
            builder.Add(SyntaxKind.GetAccessorDeclaration, accessorShape);
            builder.Add(SyntaxKind.SetAccessorDeclaration, accessorShape);
            builder.Add(SyntaxKind.InitAccessorDeclaration, accessorShape);

            return builder.ToImmutable();
        }

        private static void AddShape(
            ImmutableDictionary<SyntaxKind, MemberShape>.Builder builder,
            SyntaxKind kind,
            bool directAnnotationAllowed,
            Func<SyntaxNode, SyntaxNode> body = null,
            Func<SyntaxNode, SyntaxNode> expressionBody = null)
        {
            builder.Add(
                kind,
                new MemberShape(
                    directAnnotationAllowed,
                    annotationFromAssociatedProperty: false,
                    body,
                    expressionBody));
        }

        /// <summary>只 walk 标注成员的 operation 树；lambda 体内继续走，所以“lambda 内装箱”两条都报。</summary>
        private sealed class AllocationWalker : OperationWalker
        {
            private readonly Action<Diagnostic> _report;
            private readonly string _memberName;
            private readonly RuleSet _rules;

            internal AllocationWalker(Action<Diagnostic> report, string memberName, RuleSet rules)
            {
                _report = report;
                _memberName = memberName;
                _rules = rules;
            }

            public override void VisitConversion(IConversionOperation operation)
            {
                if (IsTrackedBoxing(operation))
                {
                    _report(Diagnostic.Create(
                        _rules.Boxing,
                        operation.Syntax.GetLocation(),
                        _memberName,
                        operation.Operand.Type.ToDisplayString(TypeDisplayFormat),
                        operation.Type.ToDisplayString(TypeDisplayFormat)));
                }

                base.VisitConversion(operation);
            }

            public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
            {
                // 只报源码里写的 lambda/匿名方法；查询表达式/编译器降级产生的匿名函数不算（plan §11）。
                if (operation.Syntax is LambdaExpressionSyntax ||
                    operation.Syntax is AnonymousMethodExpressionSyntax)
                {
                    _report(Diagnostic.Create(
                        _rules.AnonymousFunction,
                        operation.Syntax.GetLocation(),
                        _memberName));
                }

                base.VisitAnonymousFunction(operation);
            }
        }
    }
}
