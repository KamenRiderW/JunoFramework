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
    /// PQ1002：业务代码里禁止 WebGL（单线程）不能用的异步写法：
    /// <list type="bullet">
    /// <item><c>async void</c> 方法/本地函数（异常不会被 await 到）；</item>
    /// <item><c>Task</c>/<c>Task&lt;T&gt;</c>/<c>ValueTask</c>/<c>ValueTask&lt;T&gt;</c> 的 <c>.Result</c>/<c>.Wait()</c>（阻塞主线程）；</item>
    /// <item><c>Task.Run</c>/<c>Task.Delay</c> 和 <c>System.Threading.ThreadPool</c> 的成员（起线程/线程池）。</item>
    /// </list>
    ///
    /// 范围与 PQ1001 一致：<c>Assets/Scripts</c> 下排除 Dev/、Tests/、Editor/（任意一层）、Core/Diagnostics/ 和生成代码；
    /// 例外文件登记在 <see cref="AsyncRuleRegistry"/>（每条带原因）。语义检查按符号的包含类型判断，
    /// 不会把协议消息的 <c>reply.Result</c> 或 <c>AsyncOperationHandle&lt;T&gt;.Result</c> 当成 Task 成员。
    /// 规则只产生 Warning；不改运行时行为，也不引用运行时程序集。
    ///
    /// compilation 开始时预计算“业务范围且不在例外表”的 syntax tree 集合，节点/操作 handler 只做 O(1)
    /// 查表，不重复归一化路径。
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class AsyncAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "PQ1002";

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            DiagnosticId,
            "异步写法在 WebGL 上不安全",
            "业务代码里不要用 {0}：{1}。改用 UniTask 和 await（异步统一用 UniTask）；确实必须用的文件在 Tools/Roslyn/JunoFramework.Analyzers/AsyncRuleRegistry.cs 登记原因并重编分析器。",
            "JunoFramework.Analyzers",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Business code must not use async void, Task/ValueTask blocking members, Task.Run, Task.Delay or ThreadPool because WebGL runs on a single thread.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(AnalyzeCompilationStart);
        }

        private static void AnalyzeCompilationStart(CompilationStartAnalysisContext context)
        {
            var scopedTrees = ImmutableHashSet.CreateBuilder<SyntaxTree>();
            foreach (var tree in AnalyzerScope.GetBusinessCodeTrees(context.Compilation))
            {
                if (!AsyncRuleRegistry.IsAllowed(tree.FilePath))
                {
                    scopedTrees.Add(tree);
                }
            }

            var trees = scopedTrees.ToImmutable();
            if (trees.IsEmpty)
            {
                return;
            }

            context.RegisterSyntaxNodeAction(ctx => AnalyzeMethod(ctx, trees), SyntaxKind.MethodDeclaration);
            context.RegisterSyntaxNodeAction(ctx => AnalyzeLocalFunction(ctx, trees), SyntaxKind.LocalFunctionStatement);
            context.RegisterOperationAction(
                ctx => AnalyzeOperation(ctx, trees),
                OperationKind.Invocation,
                OperationKind.PropertyReference);
        }

        private static void AnalyzeMethod(SyntaxNodeAnalysisContext context, ImmutableHashSet<SyntaxTree> scopedTrees)
        {
            var method = (MethodDeclarationSyntax)context.Node;
            if (!scopedTrees.Contains(method.SyntaxTree) || !IsAsyncVoid(method.Modifiers, method.ReturnType))
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                method.Identifier.GetLocation(),
                "async void 方法 '" + method.Identifier.ValueText + "'",
                "异常不会被 await 到，容易被吞掉"));
        }

        private static void AnalyzeLocalFunction(SyntaxNodeAnalysisContext context, ImmutableHashSet<SyntaxTree> scopedTrees)
        {
            var localFunction = (LocalFunctionStatementSyntax)context.Node;
            if (!scopedTrees.Contains(localFunction.SyntaxTree) ||
                !IsAsyncVoid(localFunction.Modifiers, localFunction.ReturnType))
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                localFunction.Identifier.GetLocation(),
                "async void 本地函数 '" + localFunction.Identifier.ValueText + "'",
                "异常不会被 await 到，容易被吞掉"));
        }

        private static bool IsAsyncVoid(SyntaxTokenList modifiers, TypeSyntax returnType)
        {
            return modifiers.Any(SyntaxKind.AsyncKeyword) &&
                returnType is PredefinedTypeSyntax predefined &&
                predefined.Keyword.IsKind(SyntaxKind.VoidKeyword);
        }

        private static void AnalyzeOperation(OperationAnalysisContext context, ImmutableHashSet<SyntaxTree> scopedTrees)
        {
            if (!scopedTrees.Contains(context.Operation.Syntax.SyntaxTree))
            {
                return;
            }

            switch (context.Operation)
            {
                case IInvocationOperation invocation:
                    AnalyzeInvocation(context, invocation);
                    break;
                case IPropertyReferenceOperation propertyReference:
                    AnalyzePropertyReference(context, propertyReference);
                    break;
            }
        }

        private static void AnalyzeInvocation(OperationAnalysisContext context, IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod;
            var containingType = method.ContainingType;
            if (containingType == null)
            {
                return;
            }

            if (IsThreadPool(containingType))
            {
                Report(context, "ThreadPool." + method.Name, "WebGL 没有线程池");
                return;
            }

            if (IsTaskLike(containingType) && method.Name == "Wait")
            {
                Report(context, TaskLikeName(containingType) + ".Wait()", "会阻塞主线程");
                return;
            }

            if (IsSystemTask(containingType) && method.Name == "Run")
            {
                Report(context, "Task.Run", "会在线程池上跑，WebGL 没有线程池");
                return;
            }

            if (IsSystemTask(containingType) && method.Name == "Delay")
            {
                Report(context, "Task.Delay", "WebGL 上不能在线程池上等，改用 UniTask.Delay");
            }
        }

        private static void AnalyzePropertyReference(OperationAnalysisContext context, IPropertyReferenceOperation propertyReference)
        {
            var property = propertyReference.Property;
            var containingType = property.ContainingType;
            if (containingType == null)
            {
                return;
            }

            if (IsThreadPool(containingType))
            {
                Report(context, "ThreadPool." + property.Name, "WebGL 没有线程池");
                return;
            }

            if (property.Name == "Result" && IsTaskLike(containingType))
            {
                Report(context, TaskLikeName(containingType) + ".Result", "会阻塞主线程");
            }
        }

        private static void Report(OperationAnalysisContext context, string usage, string detail = "WebGL 没有线程池")
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), usage, detail));
        }

        /// <summary>Task/Task&lt;T&gt;/ValueTask/ValueTask&lt;T&gt;（按元数据名判断，不受 using 影响）。</summary>
        private static bool IsTaskLike(ITypeSymbol type)
        {
            if (!(type is INamedTypeSymbol named) || !IsInNamespace(named, "System.Threading.Tasks"))
            {
                return false;
            }

            switch (named.OriginalDefinition.MetadataName)
            {
                case "Task":
                case "Task`1":
                case "ValueTask":
                case "ValueTask`1":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>非泛型 <c>System.Threading.Tasks.Task</c>（Task.Run/Task.Delay 所在类型）。</summary>
        private static bool IsSystemTask(ITypeSymbol type)
        {
            return type is INamedTypeSymbol named &&
                named.MetadataName == "Task" &&
                IsInNamespace(named, "System.Threading.Tasks");
        }

        private static bool IsThreadPool(ITypeSymbol type)
        {
            return type is INamedTypeSymbol named &&
                named.MetadataName == "ThreadPool" &&
                IsInNamespace(named, "System.Threading");
        }

        private static bool IsInNamespace(INamedTypeSymbol type, string namespaceName)
        {
            return type.ContainingNamespace != null &&
                type.ContainingNamespace.ToDisplayString() == namespaceName;
        }

        private static string TaskLikeName(ITypeSymbol type)
        {
            if (!(type is INamedTypeSymbol named))
            {
                return "Task";
            }

            switch (named.OriginalDefinition.MetadataName)
            {
                case "Task`1":
                    return "Task<T>";
                case "ValueTask":
                    return "ValueTask";
                case "ValueTask`1":
                    return "ValueTask<T>";
                default:
                    return "Task";
            }
        }
    }
}
