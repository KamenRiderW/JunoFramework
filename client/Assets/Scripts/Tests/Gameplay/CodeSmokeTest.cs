using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
#if UNITY_EDITOR
using System.IO;
using System.Security.Cryptography;
#endif
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Generated;
using JunoFramework.Gameplay.Service;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Code 组：测热更代码加载进来了、热更代码的入口按顺序跑、热更代码里的泛型和脚本能用。
    /// 测的是：热更代码从哪来（Editor：编译进来的；Windows：编进包里的；IL2CPP 平台：从 Code 分组加载的）、
    /// 热更程序集的顺序、热更入口发布了 GameServices、[GameInit] 先 Reset 后 Install；热更代码里的泛型（用热更程序集里定义的值类型做参数，
    /// IL2CPP 上靠补充元数据）；热更程序集里定义的 ScriptableObject 能按类型加载、预制体上的热更脚本找得到，结构体数组字段读得回来。
    /// 这个测试本身就是热更代码（测试程序集），所以它能跑起来就说明加载成功了。不切场景，在哪个场景跑都行。
    /// 结果看 Console 里的 [CodeSmokeTest] 日志。Editor 19 项 PASS（多的一项是随包/热更基准拷贝的方法体一致），其它平台 18 项，没有预期的额外日志。
    /// </summary>
    public class CodeSmokeTest : MonoBehaviour
    {
        const string Tag = "[CodeSmokeTest]";

        static string _initOrder = "";

        // Reset 阶段先清空再记：关掉 Domain Reload 进 Play 时静态字段留着上一次的值。
        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad() => _initOrder = "R";

        [GameInit(GameInitStage.Install)]
        static void Install() => _initOrder += "I";

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
                Source();
                AssemblyOrder();
                EntryRan();
                InitOrder();
#if UNITY_EDITOR
                BenchCopyHashMatches();
#endif
                await ReadAllBeforeLoadAsync();
                await ReadFailureReleasesStartedReadsAsync();
                await ReadSyncThrowStillCleansUpAsync();
                foreach (var (name, run) in CodeTestGenerics.Cases) Generic(name, run);
                await AsyncGeneric();
                await ScriptableObjectLoads();
                await PrefabScript();
                Debug.Log("[CodeSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[CodeSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                Destroy(gameObject);
            }
        }

        static void Source()
        {
            Debug.Log("[CodeSmokeTest] -- Source");
#if UNITY_EDITOR
            const CodeSource expected = CodeSource.Editor;
#elif ENABLE_IL2CPP
            const CodeSource expected = CodeSource.Loaded;
#else
            const CodeSource expected = CodeSource.BuiltIn;
#endif
            Check(CodeLoader.Source == expected, $"the hot code comes from where this platform expects ({CodeLoader.Source}, expected {expected}): {CodeLoader.Summary}");
        }

        static void AssemblyOrder()
        {
            Debug.Log("[CodeSmokeTest] -- AssemblyOrder");
            var names = CodeLoader.Assemblies.Select(a => a.GetName().Name).ToList();
            int hot = names.IndexOf("JunoFramework.Game.Hot"), service = names.IndexOf("JunoFramework.Gameplay.Service"), gameplay = names.IndexOf("JunoFramework.Gameplay"),
                devHot = names.IndexOf("JunoFramework.Dev.Hot"), testsFramework = names.IndexOf("JunoFramework.Tests.Framework"),
                testsGameplay = names.IndexOf("JunoFramework.Tests.Gameplay");
            // 所有平台都是 BuildPlan.hotOrder 的新顺序（框架项在前）：Game.Hot → Dev.Hot → Tests.Framework → Service → Gameplay，
            // Full 下 Tests.Gameplay 最后。产品构建的 HybridCLR 名单、CodeBuild 编译和这里必须一致；旧顺序（游戏层在 Dev.Hot 前）不再通过。
            Check(hot >= 0 && devHot > hot && testsFramework > devHot && service > testsFramework && gameplay > service &&
                  (testsGameplay < 0 || testsGameplay > gameplay),
                $"hot assemblies follow BuildPlan.hotOrder (Game.Hot, Dev.Hot, Tests.Framework, Service, Gameplay, Tests.Gameplay last in Full): {string.Join(", ", names)}");
        }

        static void EntryRan()
        {
            Debug.Log("[CodeSmokeTest] -- EntryRan");
            Check(GameServices.IsPublished && GameServices.HasLogin && GameServices.HasNet && GameServices.HasLoginSdk && GameServices.HasAds && GameServices.HasPlayerData
                  && GameServices.Login != null && GameServices.Net != null && GameServices.LoginSdk != null && GameServices.PlayerData != null
                  && GameplayServices.IsReady && GameplayServices.Growth != null,
                "the hot entry published all of GameServices (login, SDK, ads, connection, player data) and the gameplay services (growth) were created when it did");
        }

        static void InitOrder()
        {
            Debug.Log("[CodeSmokeTest] -- InitOrder");
            Check(_initOrder == "RI", $"[GameInit] ran once, Reset before Install ('{_initOrder}')");
        }

#if UNITY_EDITOR
        /// <summary>
        /// 三对随包/热更基准拷贝的规范化方法体必须相等（改了一边要改另一边）。
        /// 读的是源码文件，只在 Editor 跑（Player/WebGL 没有源码文件）：去掉注释、类名换成同一个占位符、空白压成一个空格后比 SHA-256。
        /// 失败时列出三对各自的名字和第一处差异，不中断 Code 组其余检查。
        /// </summary>
        static void BenchCopyHashMatches()
        {
            Debug.Log("[CodeSmokeTest] -- BenchCopyHashMatches");
            string root = Application.dataPath;
            var gameplayTypes = new[] { "GameplayBenchEnemyAot", "GameplayBenchEnemyHot", "GameplayBenchAot", "GameplayBenchHot" };
            var pairs = new[]
            {
                new BenchmarkCopyPair("CodeBenchmarkAot vs CodeTestGenerics",
                    root + "/Scripts/Dev/Benchmarks/CodeBenchmarkAot.cs", new[] { "public static long Arithmetic", "public static long Objects", "class Item" },
                    root + "/Scripts/Tests/Doubles/CodeTestGenerics.cs", new[] { "public static long Arithmetic", "public static long Objects", "class Item" },
                    new[] { "CodeBenchmarkAot", "CodeTestGenerics" }),
                new BenchmarkCopyPair("GameplayBenchAot vs GameplayBenchHot",
                    root + "/Scripts/Dev/Benchmarks/GameplayBenchAot.cs", new[] { "public static void TickAll" },
                    root + "/Scripts/Tests/Benchmarks/GameplayBenchHot.cs", new[] { "public static void TickAll" }, gameplayTypes),
                new BenchmarkCopyPair("GameplayBenchEnemyAot vs GameplayBenchEnemyHot",
                    root + "/Scripts/Dev/Benchmarks/GameplayBenchEnemyAot.cs", new[] { "class GameplayBenchEnemyAot" },
                    root + "/Scripts/Tests/Benchmarks/GameplayBenchEnemyHot.cs", new[] { "class GameplayBenchEnemyHot" }, gameplayTypes),
            };

            var report = new List<string>();
            bool ok = true;
            foreach (var pair in pairs)
            {
                string aot, hot;
                try
                {
                    aot = NormalizedMembers(pair.AotPath, pair.AotMarkers, pair.TypeNames);
                    hot = NormalizedMembers(pair.HotPath, pair.HotMarkers, pair.TypeNames);
                }
                catch (Exception e)
                {
                    ok = false;
                    report.Add($"{pair.Name}: {e.Message}");
                    continue;
                }
                string aotHash = Hash(aot), hotHash = Hash(hot);
                if (aotHash != hotHash)
                {
                    ok = false;
                    report.Add($"{pair.Name}: differs {FirstDifference(aot, hot)} ({Short(aotHash)} / {Short(hotHash)})");
                }
                else
                {
                    report.Add($"{pair.Name}: {Short(aotHash)}");
                }
            }
            Check(ok, $"the three benchmark copies (AOT vs hot) have the same method bodies after normalizing comments, whitespace and class names ({string.Join("; ", report)})");
        }

        sealed class BenchmarkCopyPair
        {
            public readonly string Name, AotPath, HotPath;
            public readonly string[] AotMarkers, HotMarkers, TypeNames;

            public BenchmarkCopyPair(string name, string aotPath, string[] aotMarkers, string hotPath, string[] hotMarkers, string[] typeNames)
            {
                Name = name;
                AotPath = aotPath;
                AotMarkers = aotMarkers;
                HotPath = hotPath;
                HotMarkers = hotMarkers;
                TypeNames = typeNames;
            }
        }

        /// <summary>去掉注释，把每段标记对应的花括号块接起来，类名换成同一个占位符，空白压成一个空格。</summary>
        static string NormalizedMembers(string path, string[] markers, string[] typeNames)
        {
            string text = StripComments(File.ReadAllText(path));
            var body = new StringBuilder();
            foreach (string marker in markers) body.Append(ExtractBody(text, marker));
            foreach (string name in typeNames) body.Replace(name, "BenchmarkType");
            return CollapseWhitespace(body.ToString());
        }

        /// <summary>去掉 // 和 /* */ 注释；字符串、字符字面量里的不算（保留原样）。</summary>
        static string StripComments(string text)
        {
            var output = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '"' || c == '\'')
                {
                    output.Append(c);
                    i++;
                    while (i < text.Length)
                    {
                        char s = text[i];
                        output.Append(s);
                        i++;
                        if (s == '\\' && i < text.Length)
                        {
                            output.Append(text[i]);
                            i++;
                            continue;
                        }
                        if (s == c) break;
                    }
                }
                else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    i += 2;
                    while (i < text.Length && text[i] != '\n') i++;
                }
                else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i = Math.Min(text.Length, i + 2);
                }
                else
                {
                    output.Append(c);
                    i++;
                }
            }
            return output.ToString();
        }

        /// <summary>标记之后第一对配平的花括号（含两端）。</summary>
        static string ExtractBody(string text, string marker)
        {
            int start = text.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) throw new InvalidOperationException($"'{marker}' was not found");
            int open = text.IndexOf('{', start);
            if (open < 0) throw new InvalidOperationException($"'{marker}' has no body");
            int depth = 0;
            for (int i = open; i < text.Length; i++)
            {
                if (text[i] == '{') depth++;
                else if (text[i] == '}' && --depth == 0) return text.Substring(open, i - open + 1);
            }
            throw new InvalidOperationException($"'{marker}' has an unbalanced body");
        }

        static string CollapseWhitespace(string text)
        {
            var output = new StringBuilder(text.Length);
            bool pending = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    pending = true;
                    continue;
                }
                if (pending && output.Length > 0) output.Append(' ');
                pending = false;
                output.Append(c);
            }
            return output.ToString();
        }

        static string Hash(string text)
        {
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var hex = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) hex.Append(b.ToString("x2"));
            return hex.ToString();
        }

        static string Short(string hash) => hash.Substring(0, 16);

        static string FirstDifference(string a, string b)
        {
            int n = Math.Min(a.Length, b.Length), i = 0;
            while (i < n && a[i] == b[i]) i++;
            return $"at char {i} ({Snippet(a, i)} vs {Snippet(b, i)}; lengths {a.Length}/{b.Length})";
        }

        static string Snippet(string text, int at)
        {
            int start = Math.Max(0, at - 30), end = Math.Min(text.Length, at + 30);
            return "\"" + text.Substring(start, end - start) + "\"";
        }
#endif

        /// <summary>
        /// 代码补丁的读取顺序（热更新流程）：一次发起全部读取，全部读完才把内容交回去（调用方随后才 Assembly.Load）；
        /// Code 包的句柄拿到全部读完才释放，期间包只加载一次。真实读取是 Code 分组里的 TextAsset，这里注入假的读取记录先后。
        /// </summary>
        static async UniTask ReadAllBeforeLoadAsync()
        {
            Debug.Log("[CodeSmokeTest] -- ReadAllBeforeLoad");
            var events = new List<string>();
            var bytes = await CodeLoader.ReadAllAsync(new[]
            {
                FakeRead(events, "a", "1"),
                FakeRead(events, "b", "2"),
                FakeRead(events, "c", "3"),
            }, CancellationToken.None);
            string contents = string.Join(",", bytes.Select(b => Encoding.UTF8.GetString(b)));
            Check(contents == "1,2,3", $"every read's bytes are returned in the order the reads were started ({contents})");
            // 读取的完成顺序不定（同一帧恢复的 UniTask 先后没保证），要守住的是：所有读取都发起之后才开始等、所有句柄都到最后才释放。
            bool startedFirst = events.Take(3).SequenceEqual(new[] { "start a", "start b", "start c" });
            int firstRelease = events.FindIndex(e => e.StartsWith("release "));
            bool allReadBeforeRelease = firstRelease > 0 && events.Take(firstRelease).Count(e => e.StartsWith("read ")) == 3
                                        && events.Count(e => e.StartsWith("release ")) == 3;
            Check(startedFirst && allReadBeforeRelease,
                $"all reads are started before any of them is awaited, and every handle is kept until the last read finishes ({string.Join(", ", events)})");
        }

        /// <summary>
        /// 任一读取失败时（第一个 Assembly.Load 之前）：ReadAllAsync 不返回任何内容，等已经在读的都结束、把它们已经拿到的句柄释放掉，
        /// 再把原来那个错误抛出去。调用方因此可以在没有任何程序集被加载的情况下回退旧版本（热更新流程第 5/6 块）。
        /// </summary>
        static async UniTask ReadFailureReleasesStartedReadsAsync()
        {
            Debug.Log("[CodeSmokeTest] -- ReadFailureReleasesStartedReads");
            var events = new List<string>();
            string thrown = null;
            try
            {
                await CodeLoader.ReadAllAsync(new[]
                {
                    FakeRead(events, "a", "1"),
                    FakeRead(events, "b", "2", fail: true),
                    FakeRead(events, "c", "3"),
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                thrown = e.Message;
            }
            Check(thrown == "simulated read failure for b", $"a failed read is rethrown instead of returning contents to load ({thrown ?? "no exception"})");
            Check(events.Contains("read c") && events.Contains("release a") && events.Contains("release c") && !events.Contains("release b"),
                $"after a read fails the reads already started still finish and their handles are released ({string.Join(", ", events)})");
        }

        /// <summary>
        /// 读取的委托自己同步抛异常（还没返回 UniTask）：ReadAllAsync 也要把已经发起的读取等完、句柄释放后再把错误抛出去，
        /// 不能因为启动循环在 try 外面而漏掉收尾；抛在中间的那个读取之后的不再发起（和读取返回失败任务时一样）。
        /// </summary>
        static async UniTask ReadSyncThrowStillCleansUpAsync()
        {
            Debug.Log("[CodeSmokeTest] -- ReadSyncThrowStillCleansUp");
            var events = new List<string>();
            string thrown = null;
            try
            {
                await CodeLoader.ReadAllAsync(new[]
                {
                    FakeRead(events, "a", "1"),
                    FakeReadThrowsSynchronously(events, "b"),
                    FakeRead(events, "c", "3"),
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                thrown = e.Message;
            }
            await UniTask.NextFrame(); // 旧代码漏掉的读取要下一帧才结束；新代码在抛之前已经等完，这一帧只是给旧代码留证据
            Check(thrown == "simulated synchronous read failure for b"
                  && events.Contains("read a") && events.Contains("release a") && !events.Contains("start c"),
                $"a read that throws before returning its task still lets the reads already started finish and releases their handles ({string.Join(", ", events)})");
        }

        static Func<CancellationToken, UniTask<CodeLoader.CodeRead>> FakeReadThrowsSynchronously(List<string> events, string name)
        {
            return ct =>
            {
                events.Add($"start {name}");
                throw new InvalidOperationException($"simulated synchronous read failure for {name}");
            };
        }

        static Func<CancellationToken, UniTask<CodeLoader.CodeRead>> FakeRead(List<string> events, string name, string text, bool fail = false)
        {
            return async ct =>
            {
                events.Add($"start {name}");
                await UniTask.NextFrame(ct);
                if (fail) throw new InvalidOperationException($"simulated read failure for {name}");
                events.Add($"read {name}");
                return new CodeLoader.CodeRead(Encoding.UTF8.GetBytes(text), new ActionOnDispose(() => events.Add($"release {name}")));
            };
        }

        sealed class ActionOnDispose : IDisposable
        {
            readonly Action _action;

            public ActionOnDispose(Action action) => _action = action;

            public void Dispose() => _action();
        }

        static void Generic(string name, Func<string> run)
        {
            Debug.Log($"[CodeSmokeTest] -- Generic {name}");
            string result;
            try
            {
                result = run();
            }
            catch (Exception e)
            {
                result = $"{e.GetType().Name}: {e.Message}";
            }
            Check(result == "ok", $"generic with a hot value type: {name} ({result})");
        }

        static async UniTask AsyncGeneric()
        {
            Debug.Log("[CodeSmokeTest] -- AsyncGeneric");
            string result;
            try
            {
                result = await CodeTestGenerics.RunAsyncCase();
            }
            catch (Exception e)
            {
                result = $"{e.GetType().Name}: {e.Message}";
            }
            Check(result == "ok", $"generic with a hot value type: UniTask<CodePoint>, WhenAll ({result})");
        }

        static async UniTask ScriptableObjectLoads()
        {
            Debug.Log("[CodeSmokeTest] -- ScriptableObjectLoads");
            using var scope = Services.Assets.CreateScope("CodeSmokeTest");
            var data = await scope.LoadAsync<CodeTestData>(AssetKeys.Test_CodeTest_Data, scope.Token);
            string text = data != null ? data.Describe() : "null";
            Check(text == "label 'trial data', pairs [a=1,b=2]",
                $"a ScriptableObject whose type is in a hot assembly loads by its type through IAssetManager, with its struct array ({text})");
        }

        static async UniTask PrefabScript()
        {
            Debug.Log("[CodeSmokeTest] -- PrefabScript");
            using var scope = Services.Assets.CreateScope("CodeSmokeTest");
            var prefab = await scope.LoadAsync<GameObject>(AssetKeys.Test_CodeTest_Prefab, scope.Token);
            int before = CodeTestBehaviour.AwakeCount;
            var instance = Instantiate(prefab);
            try
            {
                var component = instance.GetComponent<CodeTestBehaviour>();
                string text = component != null ? component.Describe() : "component missing";
                Check(component != null && CodeTestBehaviour.AwakeCount == before + 1 && text == "label 'trial prefab', number 42, items [x,y], pairs [p=7]",
                    $"a prefab's hot MonoBehaviour is found, Awake runs and its fields (with a struct array) are read back ({text})");
            }
            finally
            {
                Object.Destroy(instance);
            }
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
