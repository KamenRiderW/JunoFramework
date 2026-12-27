using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("JunoFramework.Editor")]

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>热更代码是从哪来的。</summary>
    public enum CodeSource
    {
        NotStarted,

        /// <summary>Editor：程序集本来就编译进来了。</summary>
        Editor,

        /// <summary>热更程序集编进了包里（Windows 用 Mono，代码不热更）。</summary>
        BuiltIn,

        /// <summary>从 Code 分组加载的（IL2CPP 平台，HybridCLR 解释执行）。</summary>
        Loaded,
    }

    /// <summary>
    /// 加载热更代码：读代码清单、补充元数据和热更程序集，再调所有 [GameInit] 和热更代码的入口。
    /// 细节见 docs/modules/assets-and-hot-update.md。Bootstrap 通常预加载完 Boot label 后调一次 StartAsync；
    /// 有热更补丁时 `Bootstrap.ApplyPatchAsync` 在激活新目录之前先调它（代码验证成功才继续启动）：
    /// 1. 代码清单（FrameworkKeys.Code_Manifest，出包时生成）：Code 分组在启动层、进包；变过的代码由补丁清单带上，
    ///    登录之前和其他补丁一起下完（热更新流程，见 docs/modules/assets-and-hot-update.md），这里不再下载；
    ///    有暂存目录时清单、补充元数据和 DLL 都从暂存 locator 读，不解析到旧目录的同名代码；
    /// 2. IL2CPP 平台：一次发起补充元数据和热更程序集的全部读取，**全部读成功之后**才按顺序加载（见 LoadFromBundlesAsync）：
    ///   先按清单的 `entries[]`逐文件核对实际字节的长度和 SHA-256，再加载补充元数据
    ///    （HybridCLR，热更代码用到随包代码里没实例化过的泛型时要）→ 按清单的顺序 Assembly.Load 热更程序集；
    ///    校验/读取失败时还没有任何 Assembly.Load，调用方可以当场回退旧版本；第一个 Assembly.Load 之后失败只能重启（FirstAssemblyLoaded）；
    ///    清单写着 builtin（Windows / Mono：热更程序集编进了包）时只在已加载的程序集里找；Editor 里不读清单，在已加载的程序集里找；
    /// 3. 调热更程序集里所有 [GameInit] 方法（先 Reset 再 Install）；
    /// 4. 建实现 IGameEntry 的类（只能有一个），调 StartAsync。
    /// 失败（清单读不到/不完整、条目校验不过、元数据加载不了、程序集加载不了、没有入口）抛给 Bootstrap，按初始化失败处理（游戏没法继续）。
    /// entries 校验和元数据加载都在第一个 Assembly.Load 之前（校验失败不写 pending；元数据失败 fatal）；
    /// 第一个 Assembly.Load 之后（FirstAssemblyLoaded）失败只能重启，靠 guard 在下一次启动回退。
    /// 每一段的用时和等了几帧打一行 [Code] Timing（冷启动里这一段 0.7 秒，先拆开看大头在哪），入口的 StartAsync 结束后再打一行。
    /// </summary>
    public static class CodeLoader
    {
        static readonly List<Assembly> LoadedAssemblies = new List<Assembly>();

        /// <summary>热更代码从哪来的；StartAsync 之前是 NotStarted。</summary>
        public static CodeSource Source { get; private set; }

        public static bool IsStarted => Source != CodeSource.NotStarted;

        /// <summary>
        /// 这个进程里已经执行过 Assembly.Load（加载了热更代码的 DLL）。从这里开始旧版同名程序集装不进同一进程，
        /// 之后的失败只能重启、靠 guard 在下一次启动回退（见 `docs/modules/assets-and-hot-update.md`）。
        /// 不用 Source / IsStarted 判断：它们表示“开始过了”，不代表程序集真的加载了（Editor、Windows 的代码随包都不加载 DLL）。
        /// </summary>
        public static bool FirstAssemblyLoaded { get; private set; }

        /// <summary>
        /// 最近一次 StartAsync 在**没有任何 Assembly.Load** 时失败（代码清单/补充元数据/DLL 读取失败）。
        /// 这时旧代码还在、可以当场卸掉暂存目录并从当前目录重新加载；StartAsync 重新开始时清掉。
        /// 第一个 Assembly.Load 之后失败、或者已经加载过代码时是 false，只能重启、靠 guard 回退。
        /// </summary>
        public static bool FailedBeforeAnyAssembly { get; private set; }

        /// <summary>热更程序集，按加载顺序（Editor 里是找到的、带 [GameInit] 或入口的那些）。</summary>
        public static IReadOnlyList<Assembly> Assemblies => LoadedAssemblies;

        /// <summary>一行说明（从哪来、多大、用时、[GameInit] 几个、入口），打 [Code] 日志，开发者面板和冒烟测试也看它。</summary>
        public static string Summary { get; private set; } = "";

        /// <summary>分段的用时（[Code] Timing 那一行，入口结束后补上入口的用时）；还没加载时为空。</summary>
        public static string Timing { get; private set; } = "";

        /// <summary>一段的用时和等了几帧。</summary>
        struct Lap
        {
            double _ms;
            int _frames;

            public static Lap Measure(Stopwatch watch, int startFrame) => new Lap { _ms = watch.Elapsed.TotalMilliseconds, _frames = Time.frameCount - startFrame };

            public void Add(Lap other)
            {
                _ms += other._ms;
                _frames += other._frames;
            }

            public override string ToString() => $"{_ms:F0} ms ({_frames} frames)";
        }

        static Lap _manifestLap, _readLap, _metadataLoadLap, _assemblyLoadLap;
        static int _reads;

        /// <param name="staged">
        /// 暂存的新目录（热更新补丁，激活之前）；null 时从当前目录读。有值时清单、补充元数据和热更程序集都固定在它里面查找，
        /// 同名代码不会解析到旧目录（WebGL 没有本地 hash，也照样按 locator 找，不靠 hash）。
        /// </param>
        /// <param name="beforeAssemblyLoad">
        /// 全部读取成功、真正加载程序集之前调（热更新流程用它写 pending）。返回 false 时不往下加载，抛异常交给调用方回退。
        /// Editor、Windows 的代码随包，没有程序集要加载：在找完程序集、调 [GameInit]/入口之前调。null 表示不写。
        /// </param>
        public static async UniTask StartAsync(IAssetManager assets, StagedCatalog staged, IProgress<float> progress, CancellationToken ct,
            Func<bool> beforeAssemblyLoad = null)
        {
            if (IsStarted) return;
            if (assets == null) throw new ArgumentNullException(nameof(assets));
            var watch = Stopwatch.StartNew();
            _manifestLap = _readLap = _metadataLoadLap = _assemblyLoadLap = default;
            _reads = 0;
            FailedBeforeAnyAssembly = false;
            string from;
#if UNITY_EDITOR
            // 先写 pending、再找程序集：写失败（BeginAttempt 返回 false）时这里还没算“开始过了”，
            // 调用方回退旧版后可以重新调 StartAsync（IsStarted 还是 false，也没有重复加程序集）。
            EnsureCanLoad(beforeAssemblyLoad);
            LoadedAssemblies.AddRange(Discover());
            Source = CodeSource.Editor;
            from = $"Editor: {LoadedAssemblies.Count} hot assembly(ies) compiled in";
#else
            var lapWatch = Stopwatch.StartNew();
            int lapFrame = Time.frameCount;
            CodeManifest manifest;
            try
            {
                manifest = await LoadManifestAsync(assets, staged, ct);
                _manifestLap = Lap.Measure(lapWatch, lapFrame);
                if (manifest.builtin)
                {
                    // 同上：Editor、Windows 的代码随包，没有 Assembly.Load，但 pending 写失败时也要能重新来。
                    EnsureCanLoad(beforeAssemblyLoad);
                    LoadedAssemblies.AddRange(FindLoaded(manifest.assemblies));
                    Source = CodeSource.BuiltIn;
                    from = $"built into the player: {LoadedAssemblies.Count} hot assembly(ies)";
                }
                else
                {
                    from = await LoadFromBundlesAsync(manifest, assets, staged, beforeAssemblyLoad, ct);
                    Source = CodeSource.Loaded;
                }
            }
            catch
            {
                // 清单/entries/补充元数据/DLL 读取或校验失败：没有任何 Assembly.Load 时调用方可以卸掉暂存目录，从当前目录重新加载旧代码；
                // 已经加载过程序集时这个进程装不回旧版，只能重启（Bootstrap 按 FirstAssemblyLoaded 处理）。
                FailedBeforeAnyAssembly = !FirstAssemblyLoaded;
                if (FailedBeforeAnyAssembly)
                    GameLog.Warn("[Code] Code loading failed before any Assembly.Load (FailedBeforeAnyAssembly=true); the previous version can be used.");
                else
                    GameLog.Error("[Code] Code loading failed after an Assembly.Load (FailedBeforeAnyAssembly=false); the app must restart and the guard restores the previous version on the next start.");
                throw;
            }
            if (!string.IsNullOrEmpty(manifest.note)) from += $" ({manifest.note})";
#endif
            progress?.Report(1f);
            var slowest = new List<(string Name, double Ms)>();
            var (reset, resetScan, resetRun) = Invoke(GameInitStage.Reset, slowest);
            var (install, installScan, installRun) = Invoke(GameInitStage.Install, slowest);
            var entryWatch = Stopwatch.StartNew();
            var entry = CreateEntry();
            double createMs = entryWatch.Elapsed.TotalMilliseconds;
            Summary = $"{from}; [GameInit] {reset} Reset, {install} Install; entry {entry.GetType().FullName}; {watch.Elapsed.TotalMilliseconds:F0} ms before the entry";
            GameLog.Info($"[Code] {Summary}");
            slowest.Sort((a, b) => b.Ms.CompareTo(a.Ms));
            Timing = $"manifest {_manifestLap}; {_reads} file(s) from the Code bundle requested at once, waited for them {_readLap} in total; " +
                     $"supplementary metadata load {_metadataLoadLap}; hot assemblies load {_assemblyLoadLap}; " +
                     $"[GameInit] Reset scan {resetScan:F0} ms, run {resetRun:F0} ms; Install scan {installScan:F0} ms, run {installRun:F0} ms " +
                     $"(slowest: {string.Join(", ", slowest.Take(3).Select(x => $"{x.Name} {x.Ms:F0} ms"))}); find and create the entry {createMs:F0} ms";
            GameLog.Info($"[Code] Timing: {Timing}");
            entryWatch.Restart();
            int entryFrame = Time.frameCount;
            await entry.StartAsync(ct);
            Timing += $"; entry StartAsync {Lap.Measure(entryWatch, entryFrame)}";
            GameLog.Info($"[Code] Entry {entry.GetType().Name}.StartAsync done: {Lap.Measure(entryWatch, entryFrame)}");
        }

        // ---- 清单和加载（真机上） ----

        static async UniTask<CodeManifest> LoadManifestAsync(IAssetManager assets, StagedCatalog staged, CancellationToken ct)
        {
            var task = staged != null
                ? assets.LoadAsync<TextAsset>(staged, FrameworkKeys.Code_Manifest, ct)
                : assets.LoadAsync<TextAsset>(FrameworkKeys.Code_Manifest, ct);
            using var handle = await task;
            var manifest = JsonUtility.FromJson<CodeManifest>(handle.Asset.text);
            if (manifest?.assemblies == null) throw new InvalidOperationException($"The code manifest '{FrameworkKeys.Code_Manifest}' could not be read.");
            return manifest;
        }

        /// <summary>
        /// 读、加载补充元数据和热更程序集（热更新流程）：一次发起全部读取，**全部读成功、条目校验通过之后**才按顺序加载。
        /// 清单的 entries[] 必须完整（每个 assemblies/metadata 文件恰好一条，kind 由清单列表决定）；
        /// 全部读取完成后、写 pending 前、LoadMetadata/Assembly.Load 前逐文件核对 bytes/SHA-256。任何条目问题都在没有 Assembly.Load 时失败。
        /// 读取全部同时发起、句柄拿到最后一起释放：Code 包在这期间只加载一次（读完一个放一个时，包每次都被卸载、下一次重新加载）。
        /// 补充元数据加载失败是 fatal：没有 Assembly.Load 时抛给调用方回退旧版；已经加载过就只能重启。
        /// </summary>
        static async UniTask<string> LoadFromBundlesAsync(CodeManifest manifest, IAssetManager assets, StagedCatalog staged,
            Func<bool> beforeAssemblyLoad, CancellationToken ct)
        {
            var metadataNames = manifest.metadata ?? new string[0];
            var missing = manifest.assemblies.Where(name => FindLoaded(name) == null).ToList();
            var keys = metadataNames.Select(CodeManifest.MetadataKey).Concat(missing.Select(CodeManifest.AssemblyKey)).ToList();

            // 清单完整性先查（旧的无 entries 清单在这里就拒绝，不会发起任何读取）；实际字节在全部读完后核对。
            if (!CodeManifest.TryMapEntries(manifest, out Dictionary<string, CodeManifest.Entry> entries, out string entriesProblem))
                throw RejectBeforeLoad(entriesProblem);

            var watch = Stopwatch.StartNew();
            var reads = new List<Func<CancellationToken, UniTask<CodeRead>>>(keys.Count);
            foreach (string key in keys) reads.Add(token => ReadAssetAsync(assets, staged, key, token));
            _reads = reads.Count;
            var readWatch = Stopwatch.StartNew();
            int readFrame = Time.frameCount;
            var contents = await ReadAllAsync(reads, ct);
            _readLap.Add(Lap.Measure(readWatch, readFrame));
            // 全部读取完成、还没写 pending：逐文件核对 Code bundle 里的实际字节（长度 + SHA-256）。
            VerifyEntryBytes(entries, keys, contents);
            GameLog.Info($"[Code] Code manifest entries verified: {entries.Count} entry(ies), {keys.Count} file(s) read " +
                         $"({metadataNames.Length} metadata, {missing.Count} hot assemblies); no Assembly.Load yet.");
            // 证据用（-contentSigningDiag 时提升为 Warn，正式包可见）：远程 Patch_Code 的正例没有 Info 日志时，
            // 这行证明 entries 校验发生在任何 Assembly.Load 之前、代码来自暂存 locator。
            SignedContentSource.LogEvidence($"[Code] EVIDENCE manifest entries verified={entries.Count} files={keys.Count} " +
                                            $"metadata={metadataNames.Length} assemblies={missing.Count} staged={staged != null} " +
                                            $"noAssembliesLoaded=true");
            // 全部读完、条目校验通过、还没加载任何程序集：这里才写 pending（失败时调用方可以不带 pending 地回退）。
            EnsureCanLoad(beforeAssemblyLoad);

            var loaded = new Dictionary<string, Assembly>();
            long metadataBytes = 0, assemblyBytes = 0;
            var lapWatch = new Stopwatch();
            // keys 的顺序：先补充元数据，再按清单顺序的热更程序集（missing 保持清单顺序），所以热更程序集的加载顺序和清单一样
            for (int i = 0; i < keys.Count; i++)
            {
                lapWatch.Restart();
                int lapFrame = Time.frameCount;
                byte[] bytes = contents[i];
                if (i < metadataNames.Length)
                {
                    metadataBytes += bytes.Length;
                    string error = LoadMetadata(bytes);
                    _metadataLoadLap.Add(Lap.Measure(lapWatch, lapFrame));
                    if (error != null)
                    {
                        // 元数据装载失败 fatal，不能带着半套元数据继续加载热更程序集。
                        string message = $"Supplementary metadata for '{metadataNames[i]}' failed to load ({error}).";
                        if (FirstAssemblyLoaded)
                        {
                            GameLog.Error($"[Code] {message} Hot assemblies were already loaded in this process; the app must restart.");
                            throw new InvalidOperationException(message + " Restart the app.");
                        }
                        GameLog.Error($"[Code] {message} Aborting before any Assembly.Load; the caller can fall back to the previous version.");
                        throw new InvalidOperationException(message);
                    }
                }
                else
                {
                    assemblyBytes += bytes.Length;
                    var assembly = Assembly.Load(bytes);
                    // 加载成功之后旧版同名程序集就装不进这个进程了：之后的失败只能重启、靠 guard 下次启动回退。
                    FirstAssemblyLoaded = true;
                    loaded[missing[i - metadataNames.Length]] = assembly;
                    _assemblyLoadLap.Add(Lap.Measure(lapWatch, lapFrame));
                }
            }

            foreach (string name in manifest.assemblies)
                LoadedAssemblies.Add(loaded.TryGetValue(name, out var assembly) ? assembly : FindLoaded(name));
            SignedContentSource.LogEvidence($"[Code] EVIDENCE assemblies loaded={missing.Count} metadataLoaded={metadataNames.Length} " +
                                            $"firstAssemblyLoaded={FirstAssemblyLoaded} staged={staged != null}");
            return $"loaded {missing.Count} hot assembly(ies) from the Code group ({assemblyBytes / 1024} KB) and metadata for " +
                   $"{metadataNames.Length} AOT assembly(ies) ({metadataBytes / 1024} KB); verified {entries.Count} manifest entry(ies); " +
                   $"read and load {watch.Elapsed.TotalMilliseconds:F0} ms";
        }

        /// <summary>
        /// 逐文件核对（字节长度 + SHA-256）；测试也走这一条（Editor 里用真实 Code bundle 的清单/字节）。
        /// 任何不符都在 Assembly.Load 之前抛异常，调用方按 FailedBeforeAnyAssembly 回退旧版。
        /// </summary>
        internal static void VerifyEntryBytes(IReadOnlyDictionary<string, CodeManifest.Entry> entries, IReadOnlyList<string> keys,
            IReadOnlyList<byte[]> contents)
        {
            if (!CodeManifest.TryVerifyBytes(entries, keys, contents, out string problem))
                throw RejectBeforeLoad(problem);
        }

        /// <summary>清单/条目问题必须在任何 Assembly.Load 之前停下来并留下日志。</summary>
        static InvalidOperationException RejectBeforeLoad(string problem)
        {
            GameLog.Error($"[Code] Code manifest entries rejected before any Assembly.Load: {problem}");
            return new InvalidOperationException(problem);
        }

        /// <summary>一个文件的读取结果：内容和要在全部读完之后释放的句柄（Code 包在这期间只加载一次）。</summary>
        public readonly struct CodeRead
        {
            public readonly byte[] Bytes;
            public readonly IDisposable Handle;

            public CodeRead(byte[] bytes, IDisposable handle)
            {
                Bytes = bytes;
                Handle = handle;
            }
        }

        /// <summary>
        /// 一次发起全部读取、按顺序等完，返回每个文件的内容；全部成功才返回（调用方随后才 Assembly.Load）。
        /// 任一读取失败（返回失败的任务，或者委托自己同步抛）：等已经发起的读取都结束、把已经拿到的句柄全部释放，再把原来那个错误抛出去——
        /// 不留还在跑的读取、不漏引用，也没有任何程序集被加载。委托同步抛以后面的读取不再发起。读取用委托注入（真实读取是 Code 分组里的 TextAsset），冒烟测试用它验证这个顺序。
        /// </summary>
        public static async UniTask<byte[][]> ReadAllAsync(IReadOnlyList<Func<CancellationToken, UniTask<CodeRead>>> reads, CancellationToken ct)
        {
            if (reads == null) throw new ArgumentNullException(nameof(reads));
            var tasks = new UniTask<CodeRead>[reads.Count];
            var results = new CodeRead[tasks.Length];
            int started = 0; // 实际发起过的读取（委托可能自己同步抛，后面的没发起）
            int awaited = 0; // 等过的读取（UniTask 只能等一次）
            try
            {
                for (; started < tasks.Length; started++)
                    tasks[started] = reads[started](ct);
                for (; awaited < started; awaited++)
                    results[awaited] = await tasks[awaited];
            }
            finally
            {
                // 出错时还没等的读取也要等它结束再释放（顺带把它的失败吞掉：已经在出错的路上，原错误更重要）。
                for (int i = awaited; i < started; i++)
                {
                    try
                    {
                        results[i] = await tasks[i];
                    }
                    catch (Exception)
                    {
                    }
                }
                for (int i = 0; i < started; i++) results[i].Handle?.Dispose();
            }

            var bytes = new byte[results.Length][];
            for (int i = 0; i < results.Length; i++) bytes[i] = results[i].Bytes;
            return bytes;
        }

        /// <summary>加载程序集之前的最后一关（写 pending）；返回 false 就抛，绝不能带着没记下来的补丁往下加载。</summary>
        static void EnsureCanLoad(Func<bool> beforeAssemblyLoad)
        {
            if (beforeAssemblyLoad != null && !beforeAssemblyLoad())
                throw new InvalidOperationException("The patch attempt could not be recorded before loading code; the patch was not loaded.");
        }

        static async UniTask<CodeRead> ReadAssetAsync(IAssetManager assets, StagedCatalog staged, string key, CancellationToken ct)
        {
            var handle = staged != null
                ? await assets.LoadAsync<TextAsset>(staged, key, ct)
                : await assets.LoadAsync<TextAsset>(key, ct);
            return new CodeRead(handle.Asset.bytes, handle);
        }

        /// <summary>补充元数据（HybridCLR，只在 IL2CPP 上有）。成功返回 null，失败返回原因。</summary>
        static string LoadMetadata(byte[] bytes)
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            var code = HybridCLR.RuntimeApi.LoadMetadataForAOTAssembly(bytes, HybridCLR.HomologousImageMode.SuperSet);
            return code == HybridCLR.LoadImageErrorCode.OK ? null : code.ToString();
#else
            return null;
#endif
        }

        // ---- 找程序集 ----

        static Assembly FindLoaded(string name)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (assembly.GetName().Name == name) return assembly;
            return null;
        }

        static IEnumerable<Assembly> FindLoaded(IEnumerable<string> names)
        {
            foreach (string name in names)
                yield return FindLoaded(name) ?? throw new InvalidOperationException($"Hot assembly '{name}' is listed in the code manifest as built in, but it is not loaded.");
        }

#if UNITY_EDITOR
        /// <summary>
        /// Editor 里调 [GameInit] 的顺序：开发包的热更名单（编辑器代码在加载时设，CodeBuild）。真机按代码清单的顺序调，清单就是这份名单，
        /// 所以两边一样（原来 Editor 按名字深度优先，没有依赖关系的两个程序集先后和真机不同）。
        /// 不在 ResetOnLoad 里清：关了域重载时编辑器的加载钩子不会再跑。
        /// </summary>
        public static IReadOnlyList<string> EditorHotAssemblyOrder { get; set; }
#endif

        /// <summary>
        /// Editor 里：JunoFramework 开头、带 [GameInit] 方法或入口的程序集。按 EditorHotAssemblyOrder 排（和真机一样）；不在名单里的排在后面、
        /// 按依赖排（被引用的在前），打一条 [Code] 警告（真机上不会调它们）。名单还没设时整个按依赖排、也打警告。
        /// </summary>
        static List<Assembly> Discover()
        {
            var found = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name.StartsWith("JunoFramework.", StringComparison.Ordinal) && HasInitOrEntry(a))
                .ToDictionary(a => a.GetName().Name);
            var byDependency = new List<Assembly>();
            var visited = new HashSet<string>();
            foreach (string name in found.Keys.OrderBy(n => n, StringComparer.Ordinal)) Visit(name, found, visited, byDependency);
#if UNITY_EDITOR
            var order = EditorHotAssemblyOrder;
            if (order == null)
            {
                GameLog.Warn("[Code] The Editor does not know the hot assembly order yet; [GameInit] runs in dependency order, which may differ from devices.");
                return byDependency;
            }
            var ordered = order.Where(found.ContainsKey).Select(n => found[n]).ToList();
            var extra = byDependency.Where(a => !ordered.Contains(a)).ToList();
            if (extra.Count > 0)
                GameLog.Warn($"[Code] {string.Join(", ", extra.Select(a => a.GetName().Name))} have [GameInit] or an entry but are not hot assemblies; devices will not call them.");
            ordered.AddRange(extra);
            return ordered;
#else
            return byDependency;
#endif
        }

        static void Visit(string name, Dictionary<string, Assembly> found, HashSet<string> visited, List<Assembly> ordered)
        {
            if (!visited.Add(name)) return;
            var assembly = found[name];
            foreach (var reference in assembly.GetReferencedAssemblies())
                if (found.ContainsKey(reference.Name)) Visit(reference.Name, found, visited, ordered);
            ordered.Add(assembly);
        }

        static bool HasInitOrEntry(Assembly assembly) =>
            TypesOf(assembly).Any(t => IsEntry(t) || InitMethods(t).Any());

        // ---- [GameInit] 和入口 ----

        /// <summary>
        /// 调这一阶段的 [GameInit]：先按程序集、类型名、方法名找出来（反射扫描），再依次调。返回调了几个、扫描和调用各用了多久；
        /// 每个方法的用时记进 slowest（计时用）。
        /// </summary>
        static (int Count, double ScanMs, double RunMs) Invoke(GameInitStage stage, List<(string Name, double Ms)> slowest)
        {
            var scan = Stopwatch.StartNew();
            var methods = new List<(Type Type, MethodInfo Method)>();
            foreach (var assembly in LoadedAssemblies)
            foreach (var type in TypesOf(assembly).OrderBy(t => t.FullName, StringComparer.Ordinal))
            foreach (var method in InitMethods(type).OrderBy(m => m.Name, StringComparer.Ordinal))
                if (method.GetCustomAttribute<GameInitAttribute>().Stage == stage) methods.Add((type, method));
            double scanMs = scan.Elapsed.TotalMilliseconds;
            var run = Stopwatch.StartNew();
            foreach (var (type, method) in methods)
            {
                var one = Stopwatch.StartNew();
                try
                {
                    method.Invoke(null, null);
                }
                catch (TargetInvocationException e)
                {
                    GameLog.Error($"[Code] [GameInit({stage})] {type.FullName}.{method.Name} threw: {e.InnerException ?? e}");
                }
                catch (Exception e)
                {
                    GameLog.Error($"[Code] [GameInit({stage})] {type.FullName}.{method.Name} could not be called: {e}");
                }
                slowest.Add(($"{type.Name}.{method.Name}", one.Elapsed.TotalMilliseconds));
            }
            return (methods.Count, scanMs, run.Elapsed.TotalMilliseconds);
        }

        static IEnumerable<MethodInfo> InitMethods(Type type) =>
            type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(m => m.IsDefined(typeof(GameInitAttribute), false) && m.GetParameters().Length == 0);

        static bool IsEntry(Type type) => typeof(IGameEntry).IsAssignableFrom(type) && type.IsClass && !type.IsAbstract;

        static IGameEntry CreateEntry()
        {
            var entries = LoadedAssemblies.SelectMany(TypesOf).Where(IsEntry).ToList();
            if (entries.Count != 1)
                throw new InvalidOperationException($"Expected exactly one class implementing {nameof(IGameEntry)} in the hot assemblies, found {entries.Count}" +
                                                    (entries.Count > 0 ? $": {string.Join(", ", entries.Select(t => t.FullName))}" : "") + ".");
            return (IGameEntry)Activator.CreateInstance(entries[0]);
        }

        static IEnumerable<Type> TypesOf(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                GameLog.Error($"[Code] Some types in '{assembly.GetName().Name}' could not be loaded: {string.Join("; ", e.LoaderExceptions.Take(5).Select(x => x?.Message))}");
                return e.Types.Where(t => t != null);
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            LoadedAssemblies.Clear();
            Source = CodeSource.NotStarted;
            FirstAssemblyLoaded = false;
            FailedBeforeAnyAssembly = false;
            Summary = "";
            Timing = "";
        }
    }
}
