using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

internal static class Program
{
    private const string DiagnosticIdPrefix = "PQ";
    private const string SmokeDiagnosticId = "PQ0001";
    private const string StaticStateDiagnosticId = "PQ1001";
    private const string AsyncDiagnosticId = "PQ1002";
    private const string NamespaceDiagnosticId = "PQ1003";
    private const string BoxingDiagnosticId = "PQ600";
    private const string AnonymousFunctionDiagnosticId = "PQ601";

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
    }

    /// <summary>
    /// 一个期望诊断：(ID, 数量, 行号, severity, 可选路径)。默认 Warning（现有 PQ 规则）；
    /// Player 构建用例显式传 DiagnosticSeverity.Error。
    /// Path 为 null 表示通配任意文件；多 tree 用例必须显式写 Path，锁定诊断来自哪棵源码树
    /// （只比 ID/severity/行号时，错树同 line 的诊断会假绿）。
    /// </summary>
    private sealed class ExpectedDiagnostic
    {
        public ExpectedDiagnostic(
            string id,
            int count,
            int line,
            DiagnosticSeverity severity = DiagnosticSeverity.Warning,
            string path = null)
        {
            Id = id;
            Count = count;
            Line = line;
            Severity = severity;
            Path = path;
        }

        public string Id { get; }

        public int Count { get; }

        public int Line { get; }

        public DiagnosticSeverity Severity { get; }

        public string Path { get; }
    }

    /// <summary>
    /// 一棵待分析的源码树：FilePath 决定分析器看到的路径；UnityEditor 决定解析时是否定义 UNITY_EDITOR。
    /// 默认定义（Editor 模式）；PlayerBuild 用例传 false（模拟 Player 构建）。
    /// </summary>
    private sealed class TestTree
    {
        public TestTree(string filePath, string source, bool unityEditor = true)
        {
            FilePath = filePath;
            Source = source;
            UnityEditor = unityEditor;
        }

        public string FilePath { get; }

        public string Source { get; }

        public bool UnityEditor { get; }
    }

    /// <summary>
    /// 一个验证用例：一棵或多棵源码树按各自的 FilePath/预处理符号解析，期望诊断列表必须和实际 PQ 诊断集合完全一致。
    /// 单 tree 构造函数默认 Editor（定义 UNITY_EDITOR）；playerBuild=true 表示解析时不定义 UNITY_EDITOR。
    /// 多 tree 用 TestTree[]：所有 tree 都定义 UNITY_EDITOR 才是 Editor，任一不含由分析器按 Player 处理；
    /// 空 tree 数组表示空 compilation，只用于验证“空 tree 不分析”。
    /// </summary>
    private sealed class TestCase
    {
        public TestCase(string name, string filePath, string source, params ExpectedDiagnostic[] expectedDiagnostics)
            : this(name, new[] { new TestTree(filePath, source) }, expectedDiagnostics)
        {
        }

        public TestCase(
            string name,
            string filePath,
            string source,
            bool playerBuild,
            params ExpectedDiagnostic[] expectedDiagnostics)
            : this(name, new[] { new TestTree(filePath, source, unityEditor: !playerBuild) }, expectedDiagnostics)
        {
        }

        public TestCase(string name, TestTree[] trees, params ExpectedDiagnostic[] expectedDiagnostics)
        {
            Name = name;
            Trees = trees ?? Array.Empty<TestTree>();
            ExpectedDiagnostics = expectedDiagnostics ?? Array.Empty<ExpectedDiagnostic>();
        }

        public string Name { get; }

        public IReadOnlyList<TestTree> Trees { get; }

        public IReadOnlyList<ExpectedDiagnostic> ExpectedDiagnostics { get; }
    }

    /// <summary>
    /// 诊断身份键：(ID, severity, 行号, 路径)。实际诊断总带路径；期望侧 Path 为 null 时是通配，
    /// 只用于单 tree 用例；多 tree 用例由 <see cref="ValidateCase"/> 强制要求显式 Path。
    /// </summary>
    private readonly struct DiagnosticKey : IEquatable<DiagnosticKey>
    {
        public DiagnosticKey(string id, DiagnosticSeverity severity, int line, string path = null)
        {
            Id = id;
            Severity = severity;
            Line = line;
            Path = path;
        }

        public string Id { get; }

        public DiagnosticSeverity Severity { get; }

        public int Line { get; }

        public string Path { get; }

        /// <summary>期望键是否匹配实际诊断：Path 为 null 时匹配任意路径，否则按 Ordinal 比路径。</summary>
        public bool Matches(DiagnosticKey actual) =>
            string.Equals(Id, actual.Id, StringComparison.Ordinal) &&
            Severity == actual.Severity &&
            Line == actual.Line &&
            (Path == null || string.Equals(Path, actual.Path, StringComparison.Ordinal));

        public bool Equals(DiagnosticKey other) =>
            string.Equals(Id, other.Id, StringComparison.Ordinal) &&
            Severity == other.Severity &&
            Line == other.Line &&
            string.Equals(Path, other.Path, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is DiagnosticKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Id, Severity, Line, Path);

        public override string ToString() =>
            Id + " " + Severity + " 第 " + Line + " 行 [" + (Path ?? "*") + "]";
    }

    private static string Lines(params string[] lines) => string.Join("\n", lines);

    /// <summary>
    /// JunoFramework.Core.Diagnostics.AllocCriticalAttribute 测试桩：FQN 和分析器识别的属性名一致，
    /// AttributeUsage 与真实属性相同。放在 Core/Diagnostics 路径下，PQ1003 也不会报命名空间不符。
    /// </summary>
    private static readonly TestTree AllocCriticalStub = new TestTree(
        "Assets/Scripts/Core/Diagnostics/AllocCriticalStub.cs",
        Lines(
            "namespace JunoFramework.Core.Diagnostics",
            "{",
            "    [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Property | System.AttributeTargets.Class | System.AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]",
            "    public sealed class AllocCriticalAttribute : System.Attribute { }",
            "}"));

    /// <summary>
    /// Player 模式（解析时不定义 UNITY_EDITOR）的同款属性测试桩；Player/多 tree 用例用它，
    /// 让整个 compilation 都没有 UNITY_EDITOR（或与另一棵 Editor tree 混用，验证“任一不含按 Player”）。
    /// </summary>
    private static readonly TestTree AllocCriticalStubPlayer = new TestTree(
        "Assets/Scripts/Core/Diagnostics/AllocCriticalStubPlayer.cs",
        Lines(
            "namespace JunoFramework.Core.Diagnostics",
            "{",
            "    [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Property | System.AttributeTargets.Class | System.AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]",
            "    public sealed class AllocCriticalAttribute : System.Attribute { }",
            "}"),
        unityEditor: false);

    private static async Task<int> Main(string[] args)
    {
        var dll = args.Length > 0
            ? args[0]
            : Path.Combine("Assets", "Scripts", "Analyzers", "JunoFramework.Analyzers.dll");
        dll = Path.GetFullPath(dll);
        if (!File.Exists(dll))
        {
            Console.Error.WriteLine("找不到分析器 DLL：" + dll);
            return 1;
        }

        var tpa = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (string.IsNullOrEmpty(tpa))
        {
            Console.Error.WriteLine("拿不到 TRUSTED_PLATFORM_ASSEMBLIES");
            return 1;
        }

        var references = tpa
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
        var analyzerReferences = ImmutableArray.Create<AnalyzerReference>(new AnalyzerFileReference(dll, new Loader()));
        var analyzers = analyzerReferences
            .SelectMany(reference => reference.GetAnalyzers(LanguageNames.CSharp))
            .ToImmutableArray();

        var cases = new[]
        {
            new TestCase(
                "P1 class AnalyzerSmokeClass",
                "Assets/Scripts/Verify/P1_AnalyzerSmokeClass.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class AnalyzerSmokeClass { }",
                    "}"),
                new ExpectedDiagnostic(SmokeDiagnosticId, 1, 3)),
            new TestCase(
                "P2 struct + record",
                "Assets/Scripts/Verify/P2_AnalyzerSmokeStructAndRecord.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal struct AnalyzerSmokeStruct { }",
                    "    internal record AnalyzerSmokeRecord;",
                    "}"),
                new ExpectedDiagnostic(SmokeDiagnosticId, 1, 3),
                new ExpectedDiagnostic(SmokeDiagnosticId, 1, 4)),
            new TestCase(
                "N1 名称不匹配/成员/命名空间",
                "Assets/Scripts/Verify/N1_NormalNames.cs",
                "namespace JunoFramework.Verify { internal class NormalClass { private int AnalyzerSmoke; private void AnalyzerSmokeMethod() { } } internal class MyAnalyzerSmokeClass { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "N2 生成代码",
                "Assets/Scripts/Generated/N2_AnalyzerSmokeGenerated.cs",
                "// <auto-generated/>\ninternal class AnalyzerSmokeGenerated { }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "P3 FilePath + 行号",
                "Assets/Scripts/Editor/VerifyFilePathCase.cs",
                Lines(
                    "// FilePath/行号断言：诊断必须落在下面的 AnalyzerSmoke 类型名上",
                    "namespace JunoFramework.EditorTools",
                    "{",
                    "    internal class AnalyzerSmokeVerifyFilePathCase { }",
                    "}"),
                new ExpectedDiagnostic(SmokeDiagnosticId, 1, 4)),
            new TestCase(
                "PQ1001 P1 未登记的 static 字段",
                "Assets/Scripts/Verify/PQ1001_PositiveField.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class UnregisteredStaticFieldState",
                    "    {",
                    "        private static int _counter;",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(StaticStateDiagnosticId, 1, 5)),
            new TestCase(
                "PQ1001 P2 未登记的 static 可写属性",
                "Assets/Scripts/Verify/PQ1001_PositiveProperty.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal static class UnregisteredStaticPropertyState",
                    "    {",
                    "        public static int Value { get; private set; }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(StaticStateDiagnosticId, 1, 5)),
            new TestCase(
                "PQ1001 N1 static readonly / const / 实例字段",
                "Assets/Scripts/Verify/PQ1001_ReadOnlyAndInstance.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class ReadOnlyStaticState",
                    "    {",
                    "        private static readonly int Value = 1;",
                    "        private const int Other = 2;",
                    "        private int _instance;",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N2 get-only static 属性",
                "Assets/Scripts/Verify/PQ1001_GetOnlyProperty.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class GetOnlyStaticState",
                    "    {",
                    "        public static int Value => 1;",
                    "        public static int Other { get; } = 2;",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N3 Generated/ 下无标记文件",
                "Assets/Scripts/Game/Generated/PQ1001_GeneratedWithoutMarker.cs",
                "internal class GeneratedStaticState { private static int _counter; }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N4 .g.cs 命名约定",
                "Assets/Scripts/Verify/PQ1001_Naming.g.cs",
                "internal class GeneratedNamingStaticState { private static int _counter; }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N5 Dev/ 路径",
                "Assets/Scripts/Dev/PQ1001_DevPath.cs",
                Lines(
                    "namespace JunoFramework.Dev",
                    "{",
                    "    internal class DevStaticState { private static int _counter; }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N6 Tests/ 路径",
                "Assets/Scripts/Tests/PQ1001_TestsPath.cs",
                Lines(
                    "namespace JunoFramework.Tests",
                    "{",
                    "    internal class TestsStaticState { private static int _counter; }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N7 Editor/ 路径",
                "Assets/Scripts/Editor/PQ1001_EditorPath.cs",
                Lines(
                    "namespace JunoFramework.EditorTools",
                    "{",
                    "    internal class EditorStaticState { private static int _counter; }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N8 Core/Diagnostics/ 路径",
                "Assets/Scripts/Core/Diagnostics/PQ1001_DiagnosticsPath.cs",
                Lines(
                    "namespace JunoFramework.Core.Diagnostics",
                    "{",
                    "    internal class DiagnosticsStaticState { private static int _counter; }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N9 已登记类型",
                "Assets/Scripts/Game/PQ1001_RegisteredType.cs",
                Lines(
                    "namespace JunoFramework.Game",
                    "{",
                    "    internal static class GameTime",
                    "    {",
                    "        private static int _testState;",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N10 Assets/Scripts 之外",
                "Assets/Other/PQ1001_OutsideScripts.cs",
                "internal class OutsideStaticState { private static int _counter; }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N11 嵌套 Editor/ 路径（与 CodeRules 的 /Editor/ 一致）",
                "Assets/Scripts/Core/Assets/Editor/PQ1001_NestedEditorPath.cs",
                Lines(
                    "namespace JunoFramework.Core.Assets.Editor",
                    "{",
                    "    internal class NestedEditorStaticState { private static int _counter; }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N12 LoadingInterfaceRegistry 已登记（Version 和 Changed 事件）",
                "Assets/Scripts/Game/Contracts/Loading/LoadingInterfaceRegistry.cs",
                Lines(
                    "using System;",
                    "",
                    "namespace JunoFramework.Game.Contracts",
                    "{",
                    "    public static class LoadingInterfaceRegistry",
                    "    {",
                    "        public static int Version { get; private set; }",
                    "",
                    "        public static event Action Changed;",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 N13 StartupSceneProvider 已登记（Current）",
                "Assets/Scripts/Game/Contracts/Loading/StartupSceneProvider.cs",
                Lines(
                    "namespace JunoFramework.Game.Contracts",
                    "{",
                    "    public static class StartupSceneProvider",
                    "    {",
                    "        public static string Current { get; private set; }",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1001 P3 同名不同类型未登记仍报（LoadingInterfaceRegistry）",
                "Assets/Scripts/Verify/PQ1001_UnregisteredSameNameLoadingRegistry.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    public static class LoadingInterfaceRegistry",
                    "    {",
                    "        public static int Version { get; private set; }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(StaticStateDiagnosticId, 1, 5)),
            new TestCase(
                "PQ1001 P4 同名不同类型未登记仍报（StartupSceneProvider）",
                "Assets/Scripts/Verify/PQ1001_UnregisteredSameNameStartupSceneProvider.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    public static class StartupSceneProvider",
                    "    {",
                    "        public static string Current { get; private set; }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(StaticStateDiagnosticId, 1, 5)),
            new TestCase(
                "PQ1002 P1 async void 方法",
                "Assets/Scripts/Verify/PQ1002_AsyncVoid.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class AsyncVoidCase",
                    "    {",
                    "        private async void Run()",
                    "        {",
                    "            await System.Threading.Tasks.Task.CompletedTask;",
                    "        }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 5)),
            new TestCase(
                "PQ1002 P1b async void 本地函数",
                "Assets/Scripts/Verify/PQ1002_AsyncVoidLocalFunction.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal static class AsyncVoidLocalFunctionCase",
                    "    {",
                    "        private static void Outer()",
                    "        {",
                    "            async void Run()",
                    "            {",
                    "            }",
                    "",
                    "            Run();",
                    "        }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 7)),
            new TestCase(
                "PQ1002 P2 Task.Run",
                "Assets/Scripts/Verify/PQ1002_TaskRun.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class TaskRunCase",
                    "    {",
                    "        private void Start()",
                    "        {",
                    "            System.Threading.Tasks.Task.Run(() => { });",
                    "        }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 7)),
            new TestCase(
                "PQ1002 P3 Task.Result / Task.Wait()",
                "Assets/Scripts/Verify/PQ1002_TaskBlocking.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class TaskBlockingCase",
                    "    {",
                    "        private int Read(System.Threading.Tasks.Task<int> task)",
                    "        {",
                    "            task.Wait();",
                    "            return task.Result;",
                    "        }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 7),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 8)),
            new TestCase(
                "PQ1002 P4 Task.Delay",
                "Assets/Scripts/Verify/PQ1002_TaskDelay.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class TaskDelayCase",
                    "    {",
                    "        private void Start()",
                    "        {",
                    "            System.Threading.Tasks.Task.Delay(1);",
                    "        }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 7)),
            new TestCase(
                "PQ1002 P5 ThreadPool",
                "Assets/Scripts/Verify/PQ1002_ThreadPool.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class ThreadPoolCase",
                    "    {",
                    "        private void Start()",
                    "        {",
                    "            System.Threading.ThreadPool.QueueUserWorkItem(_ => { });",
                    "        }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 7)),
            new TestCase(
                "PQ1002 P6 ValueTask<T>.Result",
                "Assets/Scripts/Verify/PQ1002_ValueTaskResult.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class ValueTaskBlockingCase",
                    "    {",
                    "        private int Read(System.Threading.Tasks.ValueTask<int> task) => task.Result;",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(AsyncDiagnosticId, 1, 5)),
            new TestCase(
                "PQ1002 N1 协议消息 reply.Result",
                "Assets/Scripts/Verify/PQ1002_ReplyResult.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class LoginReplyLike",
                    "    {",
                    "        public int Result { get; set; }",
                    "    }",
                    "",
                    "    internal class ReplyResultCase",
                    "    {",
                    "        private int Read(LoginReplyLike reply) => reply.Result;",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N2 AsyncOperationHandle<T>.Result",
                "Assets/Scripts/Verify/PQ1002_AddressablesResult.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal struct AsyncOperationHandle<T>",
                    "    {",
                    "        public T Result => default;",
                    "    }",
                    "",
                    "    internal class AddressablesResultCase",
                    "    {",
                    "        private string Read(AsyncOperationHandle<string> handle) => handle.Result;",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N3 UniTask.Delay",
                "Assets/Scripts/Verify/PQ1002_UniTaskDelay.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal static class UniTask",
                    "    {",
                    "        public static System.Threading.Tasks.ValueTask Delay(int milliseconds) => default;",
                    "    }",
                    "",
                    "    internal class UniTaskDelayCase",
                    "    {",
                    "        private void Start()",
                    "        {",
                    "            UniTask.Delay(1);",
                    "        }",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N4 DotNetWebSocket 例外文件",
                "Assets/Scripts/Game/Net/Transport/DotNetWebSocket.cs",
                Lines(
                    "namespace JunoFramework.Game.Net.Transport",
                    "{",
                    "    internal class DotNetWebSocketAllowedCase",
                    "    {",
                    "        private void Start()",
                    "        {",
                    "            System.Threading.Tasks.Task.Run(() => { });",
                    "            System.Threading.Tasks.Task.Delay(1);",
                    "        }",
                    "",
                    "        private async void Run()",
                    "        {",
                    "            await System.Threading.Tasks.Task.CompletedTask;",
                    "        }",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N5 Generated/ 下无标记文件",
                "Assets/Scripts/Game/Generated/PQ1002_GeneratedWithoutMarker.cs",
                Lines(
                    "internal class GeneratedAsyncCase",
                    "{",
                    "    private void Start()",
                    "    {",
                    "        System.Threading.Tasks.Task.Run(() => { });",
                    "    }",
                    "",
                    "    private async void Run()",
                    "    {",
                    "        await System.Threading.Tasks.Task.CompletedTask;",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N6 Dev/ 路径",
                "Assets/Scripts/Dev/PQ1002_DevPath.cs",
                "namespace JunoFramework.Dev { internal class DevAsyncCase { private void Start() { System.Threading.Tasks.Task.Run(() => { }); } } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N7 Tests/ 路径",
                "Assets/Scripts/Tests/PQ1002_TestsPath.cs",
                "namespace JunoFramework.Tests { internal class TestsAsyncCase { private void Start() { System.Threading.Tasks.Task.Run(() => { }); } } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N8 Editor/ 路径",
                "Assets/Scripts/Editor/PQ1002_EditorPath.cs",
                "namespace JunoFramework.EditorTools { internal class EditorAsyncCase { private void Start() { System.Threading.Tasks.Task.Run(() => { }); } } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N9 Core/Diagnostics/ 路径",
                "Assets/Scripts/Core/Diagnostics/PQ1002_DiagnosticsPath.cs",
                "namespace JunoFramework.Core.Diagnostics { internal class DiagnosticsAsyncCase { private void Start() { System.Threading.Tasks.Task.Run(() => { }); } } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N10 Assets/Scripts 之外",
                "Assets/Other/PQ1002_OutsideScripts.cs",
                "internal class OutsideAsyncCase { private void Start() { System.Threading.Tasks.Task.Run(() => { }); } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N12 嵌套 Editor/ 路径（与 CodeRules 的 /Editor/ 一致）",
                "Assets/Scripts/Gameplay/Editor/PQ1002_NestedEditorPath.cs",
                "namespace JunoFramework.Gameplay.EditorTools { internal class NestedEditorAsyncCase { private void Start() { System.Threading.Tasks.Task.Run(() => { }); } } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1002 N11 同名 Result/Wait/Run/Delay 成员",
                "Assets/Scripts/Verify/PQ1002_CustomNames.cs",
                Lines(
                    "namespace JunoFramework.Verify",
                    "{",
                    "    internal class CustomAsyncNames",
                    "    {",
                    "        public int Result { get; set; }",
                    "        public void Wait() { }",
                    "        public void Run() { }",
                    "        public void Delay(int milliseconds) { }",
                    "    }",
                    "",
                    "    internal class CustomAsyncNamesCase",
                    "    {",
                    "        private void Start(CustomAsyncNames value)",
                    "        {",
                    "            value.Wait();",
                    "            value.Run();",
                    "            value.Delay(1);",
                    "            _ = value.Result;",
                    "        }",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P1 错误命名空间",
                "Assets/Scripts/Verify/PQ1003_WrongNamespace.cs",
                Lines(
                    "namespace JunoFramework.Wrong",
                    "{",
                    "    internal class WrongNamespaceCase { }",
                    "}"),
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 P2 缺少 namespace",
                "Assets/Scripts/Verify/PQ1003_MissingNamespace.cs",
                "internal class MissingNamespaceCase { }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 P3 Editor/Build 错误命名空间",
                "Assets/Scripts/Editor/Build/PQ1003_EditorBuildWrong.cs",
                Lines(
                    "namespace JunoFramework.EditorTools.Build",
                    "{",
                    "    internal class EditorBuildWrongNamespaceCase { }",
                    "}"),
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 P4 嵌套 namespace 错误",
                "Assets/Scripts/Game/Audio/PQ1003_NestedWrong.cs",
                Lines(
                    "namespace JunoFramework.Game.Audio",
                    "{",
                    "    namespace Wrong",
                    "    {",
                    "        internal class NestedWrongNamespaceCase { }",
                    "    }",
                    "}"),
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 3)),
            new TestCase(
                "PQ1003 N1 普通文件夹正确",
                "Assets/Scripts/Game/Audio/PQ1003_CorrectGameAudio.cs",
                "namespace JunoFramework.Game.Audio { internal class CorrectGameAudioNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N2 Editor/Build 正确",
                "Assets/Scripts/Editor/Build/PQ1003_EditorBuildCorrect.cs",
                "namespace JunoFramework.EditorTools { internal class EditorBuildCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N3 Editor/Pipelines 正确",
                "Assets/Scripts/Editor/Pipelines/PQ1003_EditorPipelineCorrect.cs",
                "namespace JunoFramework.EditorTools { internal class EditorPipelineCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N4 Gameplay/Editor 正确",
                "Assets/Scripts/Gameplay/Editor/PQ1003_GameplayEditorCorrect.cs",
                "namespace JunoFramework.Gameplay.EditorTools { internal class GameplayEditorCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N5 Shared/Protocol 正确",
                "Assets/Scripts/Shared/Protocol/PQ1003_ProtocolCorrect.cs",
                "namespace JunoFramework.Protocol { internal class ProtocolCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N6 Shared/Rules 正确",
                "Assets/Scripts/Shared/Rules/PQ1003_SharedCorrect.cs",
                "namespace JunoFramework.Shared { internal class SharedCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N7 Game/AppUpdate 正确",
                "Assets/Scripts/Game/AppUpdate/PQ1003_AppUpdateCorrect.cs",
                "namespace JunoFramework.Game { internal class AppUpdateCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N8 Game/Loading 正确",
                "Assets/Scripts/Game/Loading/PQ1003_LoadingCorrect.cs",
                "namespace JunoFramework.Game { internal class LoadingCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N9 Game/Screen 正确",
                "Assets/Scripts/Game/Screen/PQ1003_ScreenCorrect.cs",
                "namespace JunoFramework.Game { internal class ScreenCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N10 Game/Time 正确",
                "Assets/Scripts/Game/Time/PQ1003_TimeCorrect.cs",
                "namespace JunoFramework.Game { internal class TimeCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N11 Dev/Hot/Gameplay 正确",
                "Assets/Scripts/Dev/Hot/Gameplay/PQ1003_DevHotCorrect.cs",
                "namespace JunoFramework.Dev.Hot { internal class DevHotCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N12 Dev/Actions 正确",
                "Assets/Scripts/Dev/Actions/PQ1003_DevCorrect.cs",
                "namespace JunoFramework.Dev { internal class DevCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N13 Tests/Framework 正确",
                "Assets/Scripts/Tests/Framework/PQ1003_TestsCorrect.cs",
                "namespace JunoFramework.Tests { internal class TestsCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N14 Game/Generated/ 无标记文件",
                "Assets/Scripts/Game/Generated/PQ1003_GeneratedWithoutMarker.cs",
                "namespace JunoFramework.Wrong { internal class GeneratedNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N15 .g.cs 命名约定",
                "Assets/Scripts/Verify/PQ1003_Naming.g.cs",
                "namespace JunoFramework.Wrong { internal class GeneratedNamingNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N16 Assets/Scripts 之外",
                "Assets/Other/PQ1003_OutsideScripts.cs",
                "namespace JunoFramework.Wrong { internal class OutsideNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N17 Core/Assets/Editor 正确",
                "Assets/Scripts/Core/Assets/Editor/PQ1003_CoreAssetsEditorCorrect.cs",
                "namespace JunoFramework.Core.Assets.Editor { internal class CoreAssetsEditorCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N18 Gameplay/Growth/Service 正确",
                "Assets/Scripts/Gameplay/Growth/Service/PQ1003_GameplayServiceCorrect.cs",
                "namespace JunoFramework.Gameplay.Growth.Service { internal class GameplayServiceCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N19 Shared/Protocol/Generated/ 无标记文件",
                "Assets/Scripts/Shared/Protocol/Generated/PQ1003_ProtocolGenerated.cs",
                "namespace JunoFramework.Wrong { internal class ProtocolGeneratedNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N20 Assets/Scripts 根目录正确",
                "Assets/Scripts/PQ1003_RootCorrect.cs",
                "namespace JunoFramework { internal class RootCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 N21 Game/Contracts/Loading 归类文件夹正确",
                "Assets/Scripts/Game/Contracts/Loading/PQ1003_ContractsLoadingCorrect.cs",
                "namespace JunoFramework.Game.Contracts { internal class ContractsLoadingCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P5 Game/Contracts/Loading 子命名空间不符",
                "Assets/Scripts/Game/Contracts/Loading/PQ1003_ContractsLoadingWrong.cs",
                "namespace JunoFramework.Game.Contracts.Loading { internal class ContractsLoadingWrongNamespaceCase { } }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 N22 Game/Contracts/Dev 归类文件夹正确",
                "Assets/Scripts/Game/Contracts/Dev/PQ1003_ContractsDevCorrect.cs",
                "namespace JunoFramework.Dev { internal class ContractsDevCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P6 Game/Contracts/Dev 子命名空间不符",
                "Assets/Scripts/Game/Contracts/Dev/PQ1003_ContractsDevWrong.cs",
                "namespace JunoFramework.Game.Contracts.Dev { internal class ContractsDevWrongNamespaceCase { } }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 N23 Game/Contracts/Ads 归类文件夹正确",
                "Assets/Scripts/Game/Contracts/Ads/PQ1003_ContractsAdsCorrect.cs",
                "namespace JunoFramework.Game.Ads { internal class ContractsAdsCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P7 Game/Contracts/Ads 子命名空间不符",
                "Assets/Scripts/Game/Contracts/Ads/PQ1003_ContractsAdsWrong.cs",
                "namespace JunoFramework.Game.Contracts.Ads { internal class ContractsAdsWrongNamespaceCase { } }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 N24 Game/Contracts/Login 归类文件夹正确",
                "Assets/Scripts/Game/Contracts/Login/PQ1003_ContractsLoginCorrect.cs",
                "namespace JunoFramework.Game.Login { internal class ContractsLoginCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P8 Game/Contracts/Login 子命名空间不符",
                "Assets/Scripts/Game/Contracts/Login/PQ1003_ContractsLoginWrong.cs",
                "namespace JunoFramework.Game.Contracts.Login { internal class ContractsLoginWrongNamespaceCase { } }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 N25 Game/Contracts/Net 归类文件夹正确",
                "Assets/Scripts/Game/Contracts/Net/PQ1003_ContractsNetCorrect.cs",
                "namespace JunoFramework.Game.Net { internal class ContractsNetCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P9 Game/Contracts/Net 子命名空间不符",
                "Assets/Scripts/Game/Contracts/Net/PQ1003_ContractsNetWrong.cs",
                "namespace JunoFramework.Game.Contracts.Net { internal class ContractsNetWrongNamespaceCase { } }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 N26 Game/Camera 归类文件夹正确",
                "Assets/Scripts/Game/Camera/PQ1003_CameraCorrect.cs",
                "namespace JunoFramework.Game { internal class CameraCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P10 Game/Camera 子命名空间不符",
                "Assets/Scripts/Game/Camera/PQ1003_CameraWrong.cs",
                "namespace JunoFramework.Game.Camera { internal class CameraWrongNamespaceCase { } }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),
            new TestCase(
                "PQ1003 N27 Game/Flow 归类文件夹正确",
                "Assets/Scripts/Game/Flow/PQ1003_FlowCorrect.cs",
                "namespace JunoFramework.Game { internal class FlowCorrectNamespaceCase { } }",
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ1003 P11 Game/Flow 子命名空间不符",
                "Assets/Scripts/Game/Flow/PQ1003_FlowWrong.cs",
                "namespace JunoFramework.Game.Flow { internal class FlowWrongNamespaceCase { } }",
                new ExpectedDiagnostic(NamespaceDiagnosticId, 1, 1)),

            // ---- PQ600：装箱（Warning；Error descriptor 在） ----
            new TestCase(
                "PQ600 P1 方法级标注装箱",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveMethod.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class MethodBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveMethod.cs")),
            new TestCase(
                "PQ600 P2 装箱目标 object/接口/ValueType/Enum",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTargets.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class BoxingTargetsCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run(int number, DayOfWeek day)",
                            "        {",
                            "            object boxedObject = number;",
                            "            IComparable comparable = number;",
                            "            ValueType boxedValueType = number;",
                            "            Enum boxedEnum = day;",
                            "            _ = boxedObject;",
                            "            _ = comparable;",
                            "            _ = boxedValueType;",
                            "            _ = boxedEnum;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 11, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTargets.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 12, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTargets.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 13, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTargets.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 14, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTargets.cs")),
            new TestCase(
                "PQ600 P3 属性级标注覆盖 get/set 访问器",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositivePropertyAccessors.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal class PropertyAccessorBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public object Value",
                            "        {",
                            "            get",
                            "            {",
                            "                object boxed = 1;",
                            "                return boxed;",
                            "            }",
                            "            set",
                            "            {",
                            "                object boxed = 2;",
                            "                _ = boxed;",
                            "            }",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 12, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositivePropertyAccessors.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 17, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositivePropertyAccessors.cs")),
            new TestCase(
                "PQ600 P4 属性级标注覆盖 init 访问器",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveInitAccessor.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal class InitAccessorBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public object Value",
                            "        {",
                            "            get { return null; }",
                            "            init",
                            "            {",
                            "                object boxed = 1;",
                            "                _ = boxed;",
                            "            }",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 13, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveInitAccessor.cs")),
            new TestCase(
                "PQ600 P5 表达式体属性",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionProperty.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal class ExpressionBodiedPropertyCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public object Value => 1;",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 8, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionProperty.cs")),
            new TestCase(
                "PQ600 P6 表达式体方法",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionMethod.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class ExpressionBodiedMethodCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static object Run() => 1;",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 8, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionMethod.cs")),
            new TestCase(
                "PQ600 P7 表达式体索引器",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionIndexer.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal class IndexerBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public object this[int index] => index;",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 8, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionIndexer.cs")),
            new TestCase(
                "PQ600 P8 类型级覆盖构造函数/析构函数/运算符/转换运算符/访问器/表达式体",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class TypeLevelBoxingCase",
                            "    {",
                            "        public TypeLevelBoxingCase()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "",
                            "        ~TypeLevelBoxingCase()",
                            "        {",
                            "            object boxed = 2;",
                            "            _ = boxed;",
                            "        }",
                            "",
                            "        public static TypeLevelBoxingCase operator +(TypeLevelBoxingCase left, TypeLevelBoxingCase right)",
                            "        {",
                            "            object boxed = 3;",
                            "            _ = boxed;",
                            "            return left;",
                            "        }",
                            "",
                            "        public static implicit operator int(TypeLevelBoxingCase value)",
                            "        {",
                            "            object boxed = 4;",
                            "            _ = boxed;",
                            "            return 0;",
                            "        }",
                            "",
                            "        public void Run()",
                            "        {",
                            "            object boxed = 5;",
                            "            _ = boxed;",
                            "        }",
                            "",
                            "        public object Value",
                            "        {",
                            "            get",
                            "            {",
                            "                object boxed = 6;",
                            "                return boxed;",
                            "            }",
                            "        }",
                            "",
                            "        public object Expression => 7;",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 16, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 22, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 29, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 36, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 44, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 49, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevel.cs")),
            new TestCase(
                "PQ600 P9 partial 方法合并标注",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositivePartialMethod.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static partial class PartialMethodBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        static partial void Declare();",
                            "",
                            "        static partial void Declare()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 12, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositivePartialMethod.cs")),
            new TestCase(
                "PQ600 P10 partial 类型跨文件合并标注",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositivePartialTypeA.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal partial class PartialTypeCase",
                            "    {",
                            "    }",
                            "}")),
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositivePartialTypeB.cs",
                        Lines(
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal partial class PartialTypeCase",
                            "    {",
                            "        public void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 7, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositivePartialTypeB.cs")),
            new TestCase(
                "PQ600 P11 override：标注自身生效、基类标注不继承",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveOverride.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal class BaseOverrideCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public virtual void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "",
                            "    internal class DerivedOverrideCase : BaseOverrideCase",
                            "    {",
                            "        public override void Run()",
                            "        {",
                            "            object boxed = 2;",
                            "            _ = boxed;",
                            "        }",
                            "",
                            "        [AllocCritical]",
                            "        public override string ToString()",
                            "        {",
                            "            object boxed = 3;",
                            "            return boxed.ToString();",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveOverride.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 26, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveOverride.cs")),
            new TestCase(
                "PQ600 P12 局部函数体内装箱按方法体检查",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveLocalFunction.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class LocalFunctionBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            void Local()",
                            "            {",
                            "                object boxed = 1;",
                            "                _ = boxed;",
                            "            }",
                            "",
                            "            Local();",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 12, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveLocalFunction.cs")),
            new TestCase(
                "PQ600 P13 运算符/转换运算符自身直接标注",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveOperatorAnnotation.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal struct DirectOperatorCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static DirectOperatorCase operator +(DirectOperatorCase left, DirectOperatorCase right)",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "            return left;",
                            "        }",
                            "",
                            "        [AllocCritical]",
                            "        public static implicit operator int(DirectOperatorCase value)",
                            "        {",
                            "            object boxed = 2;",
                            "            _ = boxed;",
                            "            return 0;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveOperatorAnnotation.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 18, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveOperatorAnnotation.cs")),
            new TestCase(
                "PQ600 P15 类型级 struct 标注覆盖方法体",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveStructTypeLevel.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal struct StructTypeLevelCase",
                            "    {",
                            "        public void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveStructTypeLevel.cs")),
            new TestCase(
                "PQ600 P16 类型级 record 标注覆盖方法体",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveRecordTypeLevel.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal record RecordTypeLevelCase",
                            "    {",
                            "        public void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveRecordTypeLevel.cs")),
            new TestCase(
                "PQ600 P17 类型级标注覆盖静态构造函数",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveStaticConstructor.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class StaticConstructorCase",
                            "    {",
                            "        static StaticConstructorCase()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveStaticConstructor.cs")),
            new TestCase(
                "PQ600 P18 类型级标注覆盖索引器访问器",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevelIndexer.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class TypeLevelIndexerCase",
                            "    {",
                            "        public object this[int index]",
                            "        {",
                            "            get",
                            "            {",
                            "                object boxed = 1;",
                            "                return boxed;",
                            "            }",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 12, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveTypeLevelIndexer.cs")),
            new TestCase(
                "PQ600 N1 泛型类型参数跳过",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeGeneric.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal struct GenericBox<T>",
                            "    {",
                            "        public T Value;",
                            "    }",
                            "",
                            "    internal static class GenericBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Direct<T>(T value) where T : struct",
                            "        {",
                            "            object boxed = value;",
                            "            _ = boxed;",
                            "        }",
                            "",
                            "        [AllocCritical]",
                            "        public static void Nested<T>()",
                            "        {",
                            "            object boxed = new GenericBox<T>();",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600 N2 嵌套类型不继承外层类型标注",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeNestedType.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class OuterBoxingCase",
                            "    {",
                            "        internal class NestedBoxingCase",
                            "        {",
                            "            public void Run()",
                            "            {",
                            "                object boxed = 1;",
                            "                _ = boxed;",
                            "            }",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N3 错误 FQN 的属性不生效",
                "Assets/Scripts/Game/AllocVerify/PQ600_NegativeWrongFqn.cs",
                Lines(
                    "using System;",
                    "",
                    "namespace JunoFramework.Game.AllocVerify",
                    "{",
                    "    [System.AttributeUsage(System.AttributeTargets.Method)]",
                    "    internal sealed class WrongAllocCriticalAttribute : System.Attribute { }",
                    "",
                    "    internal static class WrongFqnCase",
                    "    {",
                    "        [WrongAllocCritical]",
                    "        public static void Run()",
                    "        {",
                    "            object boxed = 1;",
                    "            Action action = () => { };",
                    "            _ = boxed;",
                    "            action();",
                    "        }",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N4 嵌套 Editor 路径不查",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Gameplay/Editor/PQ600_PathEditor.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Gameplay.EditorTools",
                            "{",
                            "    internal static class EditorPathCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            Action action = () => { };",
                            "            _ = boxed;",
                            "            action();",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N5 Dev 路径不查",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Dev/PQ600_PathDev.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Dev",
                            "{",
                            "    internal static class DevPathCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            Action action = () => { };",
                            "            _ = boxed;",
                            "            action();",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N6 Tests 路径不查",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Tests/PQ600_PathTests.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Tests",
                            "{",
                            "    internal static class TestsPathCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            Action action = () => { };",
                            "            _ = boxed;",
                            "            action();",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N7 Generated/ 路径不查",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/Generated/PQ600_PathGenerated.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.Generated",
                            "{",
                            "    internal static class GeneratedPathCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            Action action = () => { };",
                            "            _ = boxed;",
                            "            action();",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N8 Core/Diagnostics 路径不查",
                "Assets/Scripts/Core/Diagnostics/PQ600_PathCoreDiagnostics.cs",
                Lines(
                    "namespace JunoFramework.Core.Diagnostics",
                    "{",
                    "    [System.AttributeUsage(System.AttributeTargets.Method)]",
                    "    internal sealed class AllocCriticalAttribute : System.Attribute { }",
                    "",
                    "    internal static class CoreDiagnosticsPathCase",
                    "    {",
                    "        [AllocCritical]",
                    "        public static void Run()",
                    "        {",
                    "            object boxed = 1;",
                    "            System.Action action = () => { };",
                    "            _ = boxed;",
                    "            action();",
                    "        }",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),

            // ---- PQ601：lambda/匿名方法（Warning） ----
            new TestCase(
                "PQ601 P1 方法级 lambda 与匿名方法",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PositiveMethod.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class LambdaCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            Action action = () => { };",
                            "            action();",
                            "            Action anonymous = delegate { };",
                            "            anonymous();",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 11, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveMethod.cs"),
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 13, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveMethod.cs")),
            new TestCase(
                "PQ601 P2 属性级标注覆盖访问器内 lambda",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PositiveProperty.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal class LambdaPropertyCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public Action Callback",
                            "        {",
                            "            get { return () => { }; }",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 11, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveProperty.cs")),
            new TestCase(
                "PQ601 P3 类型级标注覆盖方法内 lambda",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PositiveTypeLevel.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class TypeLevelLambdaCase",
                            "    {",
                            "        public void Run()",
                            "        {",
                            "            Action action = () => { };",
                            "            action();",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 11, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveTypeLevel.cs")),
            new TestCase(
                "PQ601 P4 表达式体属性返回 lambda",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PositiveExpressionProperty.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal class LambdaExpressionPropertyCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public Func<int> Factory => () => 1;",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 9, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveExpressionProperty.cs")),
            new TestCase(
                "PQ601 P5 lambda 内装箱两条都报",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PositiveLambdaBoxing.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class LambdaBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            Action action = () =>",
                            "            {",
                            "                object boxed = 1;",
                            "                _ = boxed;",
                            "            };",
                            "            action();",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 11, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveLambdaBoxing.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 13, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveLambdaBoxing.cs")),
            new TestCase(
                "PQ601 P6 局部函数体内 lambda/装箱按方法体检查",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PositiveLocalFunctionBody.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class LocalFunctionBodyCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            void Local()",
                            "            {",
                            "                object boxed = 1;",
                            "                Action action = () => { };",
                            "                action();",
                            "                _ = boxed;",
                            "            }",
                            "",
                            "            Local();",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 13, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveLocalFunctionBody.cs"),
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 14, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveLocalFunctionBody.cs")),
            new TestCase(
                "PQ601 N1 方法组转换不算匿名函数",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_NegativeMethodGroup.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class MethodGroupCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            Action action = Target;",
                            "            action();",
                            "        }",
                            "",
                            "        private static void Target() { }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ601 N2 未标注方法里的 lambda",
                "Assets/Scripts/Game/AllocVerify/PQ601_NegativeUnannotated.cs",
                Lines(
                    "using System;",
                    "",
                    "namespace JunoFramework.Game.AllocVerify",
                    "{",
                    "    internal static class UnannotatedLambdaCase",
                    "    {",
                    "        public static void Run()",
                    "        {",
                    "            Action action = () => { };",
                    "            action();",
                    "        }",
                    "    }",
                    "}"),
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ601 N3 局部函数声明本身不报",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_NegativeLocalFunctionDeclaration.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class LocalFunctionDeclarationCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            void Local() { }",
                            "            Local();",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N9 未覆盖写法：foreach 值类型枚举器/字符串插值/params/初始化器",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeUncoveredSyntax.cs",
                        Lines(
                            "using System.Collections.Generic;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class UncoveredSyntaxCase",
                            "    {",
                            "        private object _field = 1;",
                            "",
                            "        public UncoveredSyntaxCase()",
                            "        {",
                            "        }",
                            "",
                            "        public static void Run(List<int> values)",
                            "        {",
                            "            foreach (var value in values)",
                            "            {",
                            "                _ = value;",
                            "            }",
                            "",
                            "            string text = $\"{1}\";",
                            "            _ = text;",
                            "",
                            "            TakesInts(1, 2);",
                            "        }",
                            "",
                            "        private static void TakesInts(params int[] values)",
                            "        {",
                            "            _ = values;",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N10 查询表达式不按 lambda 报",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeQueryExpression.cs",
                        Lines(
                            "using System.Collections.Generic;",
                            "using System.Linq;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal static class QueryExpressionCase",
                            "    {",
                            "        public static void Run(List<int> values)",
                            "        {",
                            "            var result = from value in values",
                            "                         where value > 0",
                            "                         select value;",
                            "            _ = result.ToArray();",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),

            // ---- G6 补充：事件访问器 / 表达式体构造函数与运算符 / init / 无方法体 / 同名不同命名空间 ----
            new TestCase(
                "PQ600/601 N11 事件访问器 add/remove 不在检查范围",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeEventAccessor.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class EventAccessorCase",
                            "    {",
                            "        private System.Action _handlers;",
                            "",
                            "        public event System.Action Changed",
                            "        {",
                            "            add",
                            "            {",
                            "                object boxed = 1;",
                            "                _ = boxed;",
                            "                _handlers += value;",
                            "            }",
                            "            remove",
                            "            {",
                            "                object boxed = 2;",
                            "                _ = boxed;",
                            "                _handlers -= value;",
                            "            }",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600 P14 类型级覆盖表达式体构造函数/运算符",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionBodiedCtorOperator.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class ExpressionBodiedCtorOperatorCase",
                            "    {",
                            "        public ExpressionBodiedCtorOperatorCase() => _ = (object)1;",
                            "",
                            "        public static object operator +(ExpressionBodiedCtorOperatorCase left, ExpressionBodiedCtorOperatorCase right) =>",
                            "            (object)left.GetHashCode();",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 8, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionBodiedCtorOperator.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 11, path: "Assets/Scripts/Game/AllocVerify/PQ600_PositiveExpressionBodiedCtorOperator.cs")),
            new TestCase(
                "PQ601 P7 类型级覆盖 init 访问器内 lambda",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PositiveTypeLevelInitLambda.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal class TypeLevelInitLambdaCase",
                            "    {",
                            "        public object Value",
                            "        {",
                            "            init",
                            "            {",
                            "                Func<int> factory = () => 1;",
                            "                _ = factory;",
                            "            }",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 13, path: "Assets/Scripts/Game/AllocVerify/PQ601_PositiveTypeLevelInitLambda.cs")),
            new TestCase(
                "PQ600/601 N12 抽象成员无方法体不报",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeAbstractMember.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    [AllocCritical]",
                            "    internal abstract class NoBodyMemberCase",
                            "    {",
                            "        public abstract void Run();",
                            "",
                            "        public abstract object Value { get; }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),
            new TestCase(
                "PQ600/601 N13 同名不同命名空间的属性不生效，真属性仍生效",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/SomeOther/AllocCriticalAttributeStub.cs",
                        Lines(
                            "using System;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify.SomeOther",
                            "{",
                            "    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]",
                            "    internal sealed class AllocCriticalAttribute : Attribute { }",
                            "}")),
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeSameNameAttribute.cs",
                        Lines(
                            "using JunoFramework.Game.AllocVerify.SomeOther;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class SameNameAttributeCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "            System.Func<int> factory = () => 1;",
                            "            _ = factory;",
                            "        }",
                            "",
                            "        [JunoFramework.Core.Diagnostics.AllocCritical]",
                            "        public static void PositiveControl()",
                            "        {",
                            "            object boxed = 2;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 19, path: "Assets/Scripts/Game/AllocVerify/PQ600_NegativeSameNameAttribute.cs")),
            new TestCase(
                "PQ600 N14 拆箱 (int)object 不算装箱",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_NegativeUnboxing.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class UnboxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run(object value)",
                            "        {",
                            "            int unboxed = (int)value;",
                            "            _ = unboxed;",
                            "        }",
                            "    }",
                            "}")),
                },
                Array.Empty<ExpectedDiagnostic>()),

            // ---- Player 构建升级 Error / pragma / 多 tree 符号不一致 / 空 tree ----
            new TestCase(
                "PQ600 Player 构建升级 Error",
                new[]
                {
                    AllocCriticalStubPlayer,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PlayerBuildError.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class PlayerBuildBoxingCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}"),
                        unityEditor: false),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, DiagnosticSeverity.Error, path: "Assets/Scripts/Game/AllocVerify/PQ600_PlayerBuildError.cs")),
            new TestCase(
                "PQ601 Player 构建升级 Error",
                new[]
                {
                    AllocCriticalStubPlayer,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ601_PlayerBuildError.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class PlayerBuildLambdaCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            Action action = () => { };",
                            "            action();",
                            "        }",
                            "    }",
                            "}"),
                        unityEditor: false),
                },
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 11, DiagnosticSeverity.Error, path: "Assets/Scripts/Game/AllocVerify/PQ601_PlayerBuildError.cs")),
            new TestCase(
                "PQ600/601 Editor pragma 抑制：抑制区内不报、区外仍报告",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_EditorPragma.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class EditorPragmaSuppressionCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "#pragma warning disable PQ600, PQ601 // Verify: Editor/Warning 路径的 pragma 豁免",
                            "            object boxed = 1;",
                            "            Action action = () => { };",
                            "#pragma warning restore PQ600, PQ601",
                            "            _ = boxed;",
                            "            action();",
                            "            object control = 2;",
                            "            _ = control;",
                            "        }",
                            "    }",
                            "}")),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 17, path: "Assets/Scripts/Game/AllocVerify/PQ600_EditorPragma.cs")),
            new TestCase(
                "PQ600/601 Player pragma 抑制：抑制区内不报、区外仍报 Error",
                new[]
                {
                    AllocCriticalStubPlayer,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PlayerPragma.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class PlayerPragmaSuppressionCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "#pragma warning disable PQ600, PQ601 // Verify: Player/Error 路径的 pragma 豁免",
                            "            object boxed = 1;",
                            "            Action action = () => { };",
                            "#pragma warning restore PQ600, PQ601",
                            "            _ = boxed;",
                            "            action();",
                            "            object control = 2;",
                            "            _ = control;",
                            "        }",
                            "    }",
                            "}"),
                        unityEditor: false),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 17, DiagnosticSeverity.Error, path: "Assets/Scripts/Game/AllocVerify/PQ600_PlayerPragma.cs")),
            new TestCase(
                "PQ600/601 Player pragma 只抑制指定 ID：PQ600 仍报 Error",
                new[]
                {
                    AllocCriticalStubPlayer,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_PlayerPragmaScoped.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class PlayerPragmaScopedCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "#pragma warning disable PQ601 // 只豁免 lambda；装箱仍按 Player/Error 拦截",
                            "            Action action = () => { };",
                            "#pragma warning restore PQ601",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "            action();",
                            "        }",
                            "    }",
                            "}"),
                        unityEditor: false),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 14, DiagnosticSeverity.Error, path: "Assets/Scripts/Game/AllocVerify/PQ600_PlayerPragmaScoped.cs")),
            new TestCase(
                "PQ600/601 多 tree 符号不一致按 Player/Error",
                new[]
                {
                    AllocCriticalStub,
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_MultiTreeEditorSide.cs",
                        Lines(
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class MultiTreeEditorSideCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            _ = boxed;",
                            "        }",
                            "    }",
                            "}")),
                    new TestTree(
                        "Assets/Scripts/Game/AllocVerify/PQ600_MultiTreePlayerSide.cs",
                        Lines(
                            "using System;",
                            "using JunoFramework.Core.Diagnostics;",
                            "",
                            "namespace JunoFramework.Game.AllocVerify",
                            "{",
                            "    internal static class MultiTreePlayerSideCase",
                            "    {",
                            "        [AllocCritical]",
                            "        public static void Run()",
                            "        {",
                            "            object boxed = 1;",
                            "            Action action = () => { };",
                            "            _ = boxed;",
                            "            action();",
                            "        }",
                            "    }",
                            "}"),
                        unityEditor: false),
                },
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 10, DiagnosticSeverity.Error, path: "Assets/Scripts/Game/AllocVerify/PQ600_MultiTreeEditorSide.cs"),
                new ExpectedDiagnostic(BoxingDiagnosticId, 1, 11, DiagnosticSeverity.Error, path: "Assets/Scripts/Game/AllocVerify/PQ600_MultiTreePlayerSide.cs"),
                new ExpectedDiagnostic(AnonymousFunctionDiagnosticId, 1, 12, DiagnosticSeverity.Error, path: "Assets/Scripts/Game/AllocVerify/PQ600_MultiTreePlayerSide.cs")),
            new TestCase(
                "PQ600/601 空 tree 不分析",
                Array.Empty<TestTree>(),
                Array.Empty<ExpectedDiagnostic>()),
        };

        var failures = 0;
        var registryProblem = ValidateStaticStateRegistry(dll);
        if (registryProblem != null)
        {
            Console.WriteLine("FAIL registry StaticStateRegistry：" + registryProblem);
            failures++;
        }

        var asyncRegistryProblem = ValidateAsyncRuleRegistry(dll);
        if (asyncRegistryProblem != null)
        {
            Console.WriteLine("FAIL registry AsyncRuleRegistry：" + asyncRegistryProblem);
            failures++;
        }

        var namespaceRegistryProblem = ValidateNamespaceRuleRegistry(dll);
        if (namespaceRegistryProblem != null)
        {
            Console.WriteLine("FAIL registry NamespaceRuleRegistry：" + namespaceRegistryProblem);
            failures++;
        }

        var generatedRegistryProblem = ValidateGeneratedCodeRegistry(dll);
        if (generatedRegistryProblem != null)
        {
            Console.WriteLine("FAIL registry GeneratedCodeRegistry：" + generatedRegistryProblem);
            failures++;
        }

        foreach (var testCase in cases)
        {
            var caseProblem = ValidateCase(testCase);
            if (caseProblem != null)
            {
                Console.WriteLine("FAIL " + testCase.Name + "：" + caseProblem);
                failures++;
                continue;
            }

            var trees = testCase.Trees
                .Select(source => CSharpSyntaxTree.ParseText(
                    source.Source,
                    ParseOptions(source.UnityEditor),
                    path: source.FilePath))
                .ToArray();
            // 程序集名只用于编译，不能带 "/"、"." 等字符（用例名里有），否则 CS8203。
            // 分析器不看程序集名，统一换成 ASCII 字母/数字/下划线即可。
            var assemblyName = "AnalyzerVerify_" + new string(testCase.Name
                .Select(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'
                    ? c
                    : '_')
                .ToArray());
            var compilation = CSharpCompilation.Create(
                assemblyName,
                trees,
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            // 用例源码本身必须编译通过：编译错误时分析器结果不可信，不能按“0 条”算 PASS。
            // 只把 Error 当失败；CS1998 这类编译警告（async 方法没有 await）可以接受。
            if (ReportCompilationErrors(testCase.Name, compilation, "") > 0)
            {
                failures++;
                continue;
            }

            var diagnostics = await compilation.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync();

            // 分析器跑完再查一次：分析器不应让用例源码变成编译不过，结果同样只认 Error。
            if (ReportCompilationErrors(testCase.Name, compilation, "分析器运行后") > 0)
            {
                failures++;
                continue;
            }

            var pqDiagnostics = diagnostics
                .Where(d => d.Id.StartsWith(DiagnosticIdPrefix, StringComparison.Ordinal))
                .OrderBy(LineOf)
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .ToArray();
            var otherDiagnostics = diagnostics
                .Where(d => !d.Id.StartsWith(DiagnosticIdPrefix, StringComparison.Ordinal))
                .OrderBy(d => d.Id, StringComparer.Ordinal)
                .ToArray();
            var pathMismatches = pqDiagnostics
                .Where(d => !IsInAnyFile(d, testCase))
                .ToArray();

            var expectedKeys = testCase.ExpectedDiagnostics
                .SelectMany(expected => Enumerable.Repeat(
                    new DiagnosticKey(expected.Id, expected.Severity, expected.Line, expected.Path),
                    expected.Count))
                .ToArray();
            var actualKeys = pqDiagnostics
                .Select(d => new DiagnosticKey(d.Id, d.Severity, LineOf(d), PathOf(d)))
                .ToArray();
            var (missing, unexpected) = CompareKeys(expectedKeys, actualKeys);
            var expectedTotal = testCase.ExpectedDiagnostics.Sum(expected => expected.Count);
            var ok = otherDiagnostics.Length == 0 &&
                pathMismatches.Length == 0 &&
                missing.Count == 0 &&
                unexpected.Count == 0;

            Console.WriteLine((ok ? "PASS " : "FAIL ") + testCase.Name + ": " + pqDiagnostics.Length +
                " 条（expected " + expectedTotal + " 条）");
            foreach (var diagnostic in pqDiagnostics)
            {
                Console.WriteLine("  " + diagnostic.Id + " " + diagnostic.Severity + " 第 " + LineOf(diagnostic) +
                    " 行 [" + PathOf(diagnostic) + "] " + diagnostic.GetMessage());
            }

            foreach (var diagnostic in otherDiagnostics)
            {
                Console.WriteLine("  非 PQ 诊断：" + diagnostic.Id + " " + diagnostic.Severity + " " +
                    diagnostic.GetMessage());
            }

            foreach (var diagnostic in pathMismatches)
            {
                Console.WriteLine("  路径不符：第 " + LineOf(diagnostic) + " 行诊断来自 [" + PathOf(diagnostic) +
                    "]，期望 [" + string.Join(" / ", testCase.Trees.Select(tree => tree.FilePath)) + "]");
            }

            foreach (var key in missing)
            {
                Console.WriteLine("  缺少诊断：" + key);
            }

            foreach (var key in unexpected)
            {
                Console.WriteLine("  未预期诊断：" + key);
            }

            if (!ok)
            {
                failures++;
            }
        }

        Console.WriteLine("SUMMARY: " + (failures == 0 ? "ALL OK" : failures + " FAILED"));
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// 反射读分析器里的 StaticStateRegistry（类型是 internal，不为测试改生产可见性）：
    /// 断言每条的 reason 非空、完全限定类型名不重复。返回 null 表示通过。
    /// </summary>
    private static string ValidateStaticStateRegistry(string dll)
    {
        try
        {
            var assembly = Assembly.LoadFrom(dll);
            var registry = assembly.GetType("JunoFramework.Analyzers.StaticStateRegistry", throwOnError: false);
            if (registry == null)
            {
                return "找不到 JunoFramework.Analyzers.StaticStateRegistry";
            }

            var entriesField = registry.GetField(
                "Entries",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (entriesField == null)
            {
                return "找不到 StaticStateRegistry.Entries";
            }

            if (entriesField.GetValue(null) is not Array entries)
            {
                return "StaticStateRegistry.Entries 不是数组";
            }

            var entryType = entries.GetType().GetElementType();
            var typeNameProperty = entryType?.GetProperty("TypeName", BindingFlags.Public | BindingFlags.Instance);
            var reasonProperty = entryType?.GetProperty("Reason", BindingFlags.Public | BindingFlags.Instance);
            if (typeNameProperty == null || reasonProperty == null)
            {
                return "StaticStateRegistry.Entry 缺少 TypeName/Reason 属性";
            }

            var typeNames = new HashSet<string>(StringComparer.Ordinal);
            var problems = new List<string>();
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries.GetValue(i);
                var typeName = typeNameProperty.GetValue(entry) as string;
                var reason = reasonProperty.GetValue(entry) as string;
                if (string.IsNullOrWhiteSpace(typeName))
                {
                    problems.Add("第 " + i + " 条的类型名为空");
                }
                else if (!typeNames.Add(typeName))
                {
                    problems.Add("类型名重复：" + typeName);
                }

                if (string.IsNullOrWhiteSpace(reason))
                {
                    problems.Add((string.IsNullOrWhiteSpace(typeName) ? "第 " + i + " 条" : typeName) + " 的原因未填");
                }
            }

            if (problems.Count > 0)
            {
                return string.Join("；", problems);
            }

            if (entries.Length == 0)
            {
                return "registry 为空";
            }

            Console.WriteLine("PASS registry StaticStateRegistry：" + entries.Length + " 个类型，原因均非空、类型名无重复");
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + "：" + ex.Message;
        }
    }

    /// <summary>
    /// 反射读分析器里的 AsyncRuleRegistry（类型是 internal，不为测试改生产可见性）：
    /// 断言每条的 RelativePath/Reason 非空、相对路径不重复。返回 null 表示通过。
    /// </summary>
    private static string ValidateAsyncRuleRegistry(string dll)
    {
        try
        {
            var assembly = Assembly.LoadFrom(dll);
            var registry = assembly.GetType("JunoFramework.Analyzers.AsyncRuleRegistry", throwOnError: false);
            if (registry == null)
            {
                return "找不到 JunoFramework.Analyzers.AsyncRuleRegistry";
            }

            var entriesField = registry.GetField(
                "Entries",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (entriesField == null)
            {
                return "找不到 AsyncRuleRegistry.Entries";
            }

            if (entriesField.GetValue(null) is not Array entries)
            {
                return "AsyncRuleRegistry.Entries 不是数组";
            }

            var entryType = entries.GetType().GetElementType();
            var pathProperty = entryType?.GetProperty("RelativePath", BindingFlags.Public | BindingFlags.Instance);
            var reasonProperty = entryType?.GetProperty("Reason", BindingFlags.Public | BindingFlags.Instance);
            if (pathProperty == null || reasonProperty == null)
            {
                return "AsyncRuleRegistry.Entry 缺少 RelativePath/Reason 属性";
            }

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var problems = new List<string>();
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries.GetValue(i);
                var path = pathProperty.GetValue(entry) as string;
                var reason = reasonProperty.GetValue(entry) as string;
                if (string.IsNullOrWhiteSpace(path))
                {
                    problems.Add("第 " + i + " 条的相对路径为空");
                }
                else if (!paths.Add(path))
                {
                    problems.Add("相对路径重复：" + path);
                }

                if (string.IsNullOrWhiteSpace(reason))
                {
                    problems.Add((string.IsNullOrWhiteSpace(path) ? "第 " + i + " 条" : path) + " 的原因未填");
                }
            }

            if (problems.Count > 0)
            {
                return string.Join("；", problems);
            }

            if (entries.Length == 0)
            {
                return "registry 为空";
            }

            Console.WriteLine("PASS registry AsyncRuleRegistry：" + entries.Length + " 个例外文件，原因均非空、路径无重复");
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + "：" + ex.Message;
        }
    }

    /// <summary>
    /// 反射读分析器里的 NamespaceRuleRegistry（类型是 internal，不为测试改生产可见性）：
    /// 断言每条的 FolderPrefix 以 / 结尾、ExpectedNamespace/Reason 非空、FolderPrefix 不重复。返回 null 表示通过。
    /// </summary>
    private static string ValidateNamespaceRuleRegistry(string dll)
    {
        try
        {
            var assembly = Assembly.LoadFrom(dll);
            var registry = assembly.GetType("JunoFramework.Analyzers.NamespaceRuleRegistry", throwOnError: false);
            if (registry == null)
            {
                return "找不到 JunoFramework.Analyzers.NamespaceRuleRegistry";
            }

            var entriesField = registry.GetField(
                "Entries",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (entriesField == null)
            {
                return "找不到 NamespaceRuleRegistry.Entries";
            }

            if (entriesField.GetValue(null) is not Array entries)
            {
                return "NamespaceRuleRegistry.Entries 不是数组";
            }

            var entryType = entries.GetType().GetElementType();
            var prefixProperty = entryType?.GetProperty("FolderPrefix", BindingFlags.Public | BindingFlags.Instance);
            var namespaceProperty = entryType?.GetProperty("ExpectedNamespace", BindingFlags.Public | BindingFlags.Instance);
            var reasonProperty = entryType?.GetProperty("Reason", BindingFlags.Public | BindingFlags.Instance);
            if (prefixProperty == null || namespaceProperty == null || reasonProperty == null)
            {
                return "NamespaceRuleRegistry.Entry 缺少 FolderPrefix/ExpectedNamespace/Reason 属性";
            }

            var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var problems = new List<string>();
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries.GetValue(i);
                var prefix = prefixProperty.GetValue(entry) as string;
                var expectedNamespace = namespaceProperty.GetValue(entry) as string;
                var reason = reasonProperty.GetValue(entry) as string;
                var label = string.IsNullOrWhiteSpace(prefix) ? "第 " + i + " 条" : prefix;
                if (string.IsNullOrWhiteSpace(prefix) || !prefix.EndsWith("/", StringComparison.Ordinal))
                {
                    problems.Add(label + " 的文件夹前缀为空或没有以 / 结尾");
                }
                else if (!prefixes.Add(prefix))
                {
                    problems.Add("文件夹前缀重复：" + prefix);
                }

                if (string.IsNullOrWhiteSpace(expectedNamespace))
                {
                    problems.Add(label + " 的期望命名空间为空");
                }

                if (string.IsNullOrWhiteSpace(reason))
                {
                    problems.Add(label + " 的原因未填");
                }
            }

            if (problems.Count > 0)
            {
                return string.Join("；", problems);
            }

            if (entries.Length == 0)
            {
                return "registry 为空";
            }

            Console.WriteLine("PASS registry NamespaceRuleRegistry：" + entries.Length +
                " 条例外，前缀/期望命名空间/原因均非空");
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + "：" + ex.Message;
        }
    }

    /// <summary>
    /// 反射读分析器里的 GeneratedCodeRegistry（类型是 internal，不为测试改生产可见性）：
    /// 断言每条的 RelativePath/Reason 非空、路径不重复、不落在 Generated/ 目录里、文件名也不符合生成代码命名约定（这些文件不用登记）。
    /// 例外表允许为空（初始状态）：生成代码只按 Generated/ 和命名约定判断。返回 null 表示通过。
    /// </summary>
    private static string ValidateGeneratedCodeRegistry(string dll)
    {
        try
        {
            var assembly = Assembly.LoadFrom(dll);
            var registry = assembly.GetType("JunoFramework.Analyzers.GeneratedCodeRegistry", throwOnError: false);
            if (registry == null)
            {
                return "找不到 JunoFramework.Analyzers.GeneratedCodeRegistry";
            }

            var entriesField = registry.GetField(
                "Exceptions",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (entriesField == null)
            {
                return "找不到 GeneratedCodeRegistry.Exceptions";
            }

            if (entriesField.GetValue(null) is not Array entries)
            {
                return "GeneratedCodeRegistry.Exceptions 不是数组";
            }

            var inGeneratedFolder = registry.GetMethod(
                "IsInGeneratedFolder",
                BindingFlags.NonPublic | BindingFlags.Static);
            var isGeneratedFileName = registry.GetMethod(
                "IsGeneratedFileName",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (inGeneratedFolder == null || isGeneratedFileName == null)
            {
                return "找不到 GeneratedCodeRegistry.IsInGeneratedFolder/IsGeneratedFileName";
            }

            var entryType = entries.GetType().GetElementType();
            var pathProperty = entryType?.GetProperty("RelativePath", BindingFlags.Public | BindingFlags.Instance);
            var reasonProperty = entryType?.GetProperty("Reason", BindingFlags.Public | BindingFlags.Instance);
            if (pathProperty == null || reasonProperty == null)
            {
                return "GeneratedCodeRegistry.Entry 缺少 RelativePath/Reason 属性";
            }

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var problems = new List<string>();
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries.GetValue(i);
                var path = pathProperty.GetValue(entry) as string;
                var reason = reasonProperty.GetValue(entry) as string;
                var label = string.IsNullOrWhiteSpace(path) ? "第 " + i + " 条" : path;
                if (string.IsNullOrWhiteSpace(path))
                {
                    problems.Add("第 " + i + " 条的相对路径为空");
                }
                else
                {
                    if (path.StartsWith("/", StringComparison.Ordinal) || path.Contains("\\"))
                    {
                        problems.Add(label + " 的路径要写成 Assets/Scripts 下的相对路径（/ 分隔，不带开头的 /）");
                    }

                    if (!paths.Add(path))
                    {
                        problems.Add("相对路径重复：" + path);
                    }

                    if ((bool)inGeneratedFolder.Invoke(null, new object[] { path }))
                    {
                        problems.Add(label + " 已经在 Generated/ 目录下，不用登记例外");
                    }

                    if ((bool)isGeneratedFileName.Invoke(null, new object[] { path }))
                    {
                        problems.Add(label + " 已符合生成代码的命名约定（.g.cs 等），不用登记例外");
                    }
                }

                if (string.IsNullOrWhiteSpace(reason))
                {
                    problems.Add(label + " 的原因未填");
                }
            }

            if (problems.Count > 0)
            {
                return string.Join("；", problems);
            }

            Console.WriteLine(entries.Length == 0
                ? "PASS registry GeneratedCodeRegistry：空例外表（生成代码只按 Generated/ 和命名约定判断）"
                : "PASS registry GeneratedCodeRegistry：" + entries.Length + " 条例外，原因均非空、路径无重复、不与目录/命名约定重叠");
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + "：" + ex.Message;
        }
    }

    private static string ValidateCase(TestCase testCase)
    {
        if (testCase.Trees.Count == 0 && testCase.ExpectedDiagnostics.Count > 0)
        {
            return "空 tree 用例不能有期望诊断（空 compilation 不分析）";
        }

        var filePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in testCase.Trees)
        {
            if (string.IsNullOrWhiteSpace(tree.FilePath))
            {
                return "每棵源码树必须带 FilePath";
            }

            if (tree.Source == null)
            {
                return "每棵源码树必须带 Source";
            }

            if (!filePaths.Add(tree.FilePath))
            {
                return "源码树 FilePath 重复：" + tree.FilePath;
            }
        }

        foreach (var expected in testCase.ExpectedDiagnostics)
        {
            if (string.IsNullOrWhiteSpace(expected.Id) || expected.Count <= 0 || expected.Line <= 0)
            {
                return "期望诊断格式不对：id=[" + expected.Id + "] count=" + expected.Count + " line=" + expected.Line;
            }

            if (!Enum.IsDefined(typeof(DiagnosticSeverity), expected.Severity))
            {
                return "期望诊断的 severity 不合法：" + expected.Severity;
            }

            if (expected.Path != null)
            {
                if (string.IsNullOrWhiteSpace(expected.Path))
                {
                    return "期望诊断的 Path 不能是空字符串；不需要锁定路径时请写 null";
                }

                if (!filePaths.Contains(expected.Path))
                {
                    return "期望诊断的 Path 不属于本用例的任何源码树：" + expected.Path;
                }
            }
        }

        if (testCase.Trees.Count > 1)
        {
            var withoutPath = testCase.ExpectedDiagnostics.FirstOrDefault(expected => expected.Path == null);
            if (withoutPath != null)
            {
                return "多 tree 用例的期望诊断必须显式写 Path：" + withoutPath.Id + " 第 " +
                    withoutPath.Line + " 行";
            }
        }

        var duplicate = testCase.ExpectedDiagnostics
            .GroupBy(expected => (expected.Id, expected.Severity, expected.Line, expected.Path))
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate != null)
        {
            return "期望诊断重复（同一 ID/severity/行/Path 请合并 count）：" + duplicate.Key.Id + " " +
                duplicate.Key.Severity + " 第 " + duplicate.Key.Line + " 行 [" +
                (duplicate.Key.Path ?? "*") + "]";
        }

        return null;
    }

    /// <summary>
    /// 一对一匹配期望和实际诊断。先匹配带显式 Path 的期望，再匹配 Path=null 的通配期望，
    /// 避免通配抢走显式路径的诊断；剩下的实际诊断就是“未预期”。
    /// </summary>
    private static (List<DiagnosticKey> Missing, List<DiagnosticKey> Unexpected) CompareKeys(
        IReadOnlyCollection<DiagnosticKey> expected,
        IReadOnlyCollection<DiagnosticKey> actual)
    {
        var remaining = new List<DiagnosticKey>(actual);
        var missing = new List<DiagnosticKey>();

        foreach (var expectedKey in expected
                     .Where(key => key.Path != null)
                     .Concat(expected.Where(key => key.Path == null)))
        {
            var index = remaining.FindIndex(actualKey => expectedKey.Matches(actualKey));
            if (index < 0)
            {
                missing.Add(expectedKey);
            }
            else
            {
                remaining.RemoveAt(index);
            }
        }

        return (missing, remaining);
    }

    private static int ReportCompilationErrors(string caseName, Compilation compilation, string stage)
    {
        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();
        if (errors.Length == 0)
        {
            return 0;
        }

        Console.WriteLine("FAIL " + caseName + "：" + stage + "用例源码编译失败，" + errors.Length + " 个 error");
        foreach (var diagnostic in errors)
        {
            Console.WriteLine("  " + diagnostic.Id + " " + diagnostic.Severity + " 第 " + LineOf(diagnostic) +
                " 行 " + diagnostic.GetMessage());
        }

        return errors.Length;
    }

    private static bool IsInAnyFile(Diagnostic diagnostic, TestCase testCase) =>
        diagnostic.Location.IsInSource &&
        testCase.Trees.Any(tree => string.Equals(PathOf(diagnostic), tree.FilePath, StringComparison.Ordinal));

    /// <summary>
    /// 用例源码的解析选项：Editor 模式定义 UNITY_EDITOR（默认），Player 模式不定义。
    /// 多 tree 用例每棵树按自己的 TestTree.UnityEditor 解析，分析器据此判断 Editor/Player。
    /// </summary>
    private static CSharpParseOptions ParseOptions(bool unityEditor) =>
        new CSharpParseOptions(
            LanguageVersion.CSharp9,
            preprocessorSymbols: unityEditor ? EditorPreprocessorSymbols : Array.Empty<string>());

    private static readonly string[] EditorPreprocessorSymbols = { "UNITY_EDITOR" };

    private static string PathOf(Diagnostic diagnostic) => diagnostic.Location.GetLineSpan().Path;

    private static int LineOf(Diagnostic diagnostic) =>
        diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1;
}
