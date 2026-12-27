using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 资源作用域：一批一起还的资源，经它加载、预加载的都记在名下，Dispose 时一起还掉。
    /// 比如一个场景、一个 UI 面板、一场战斗各一个。Dispose 时取消进行中的加载并释放名下所有资源。注意：通过它实例化出的对象需由调用方自行销毁。
    /// </summary>
    public sealed class AssetScope : IDisposable
    {
        readonly IAssetManager _manager;
        readonly List<IDisposable> _handles = new List<IDisposable>();
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        readonly CancellationToken _token;

        public string Name { get; }
        public bool IsDisposed { get; private set; }

        /// <summary>作用域释放时取消。释放之后也能读（已取消的令牌），晚到的续体拿它去订阅、挂生命周期不会抛异常。</summary>
        public CancellationToken Token => _token; // 不能写 _cts.Token：Dispose 之后读它抛 ObjectDisposedException

        /// <summary>通常用 IAssetManager.CreateScope 创建；公开构造函数是为了自定义 manager（如测试替身）。</summary>
        public AssetScope(IAssetManager manager, string name)
        {
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
            Name = name;
            _token = _cts.Token;
        }

        public async UniTask<T> LoadAsync<T>(string key, CancellationToken ct = default) where T : UnityEngine.Object
        {
            ThrowIfDisposed();
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct))
            {
                var handle = await _manager.LoadAsync<T>(key, linked.Token);
                return Keep(handle, key).Asset;
            }
        }

        /// <summary>预加载一个 label，见 PreloadAsync(IReadOnlyList&lt;string&gt;, ...)。</summary>
        public UniTask<PreloadResult> PreloadAsync(string label, IProgress<float> progress = null, PreloadFailureHandler onFailure = null, CancellationToken ct = default)
            => PreloadAsync(new[] { label }, progress, onFailure, ct);

        /// <summary>
        /// 预加载若干 label 下的全部资源，句柄由本作用域持有（作用域释放时一起释放）。之后用同样的 key 和类型 LoadAsync 会直接命中、当帧完成。
        /// 同一个资源在 catalog 里每种类型一条，每条都加载一次；多个 label 之间去重；场景不加载。所有加载同时发出，不另做限流。
        /// 失败不抛异常：每次失败打一条 [Preload] 错误日志，交给 onFailure 决定 Retry / Skip / SkipAll；不传 onFailure 等于一律 Skip。
        /// 跳过的项算作完成，所以进度照样到 1。只有取消（作用域 Dispose 或 ct）会抛 OperationCanceledException。
        /// progress 报告 0–1：开始时 0，每完成一项更新一次，结束时 1。
        /// </summary>
        public async UniTask<PreloadResult> PreloadAsync(IReadOnlyList<string> labels, IProgress<float> progress = null, PreloadFailureHandler onFailure = null, CancellationToken ct = default)
        {
            if (labels == null) throw new ArgumentNullException(nameof(labels));
            ThrowIfDisposed();

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct))
            using (var prompts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
            {
                var run = new PreloadRun(this, linked.Token, prompts, progress, onFailure);
                progress?.Report(0f);

                var items = new List<(string Label, AssetLocation Location)>();
                var seen = new HashSet<AssetLocation>();
                foreach (var label in labels)
                {
                    IReadOnlyList<AssetLocation> locations;
                    try
                    {
                        locations = await _manager.ResolveLabelAsync(label, run.Token);
                    }
                    catch (Exception e) when (!run.Token.IsCancellationRequested)
                    {
                        GameLog.Error($"[Preload] Failed to resolve label '{label}' (scope '{Name}'), treating it as empty: {e}");
                        continue;
                    }
                    foreach (var location in locations)
                    {
                        if (seen.Add(location)) items.Add((label, location));
                    }
                }

                run.Total = items.Count;
                if (items.Count > 0)
                {
                    // 每项内部吞掉自己的异常，WhenAll 会等所有项结束，不会留下还在跑的加载。
                    var tasks = new UniTask[items.Count];
                    for (int i = 0; i < items.Count; i++)
                        tasks[i] = run.LoadOneAsync(items[i].Label, items[i].Location);
                    await UniTask.WhenAll(tasks);
                }

                run.Token.ThrowIfCancellationRequested();
                progress?.Report(1f);
                return new PreloadResult(labels, run.Total, run.Loaded, run.Failures);
            }
        }

        /// <summary>
        /// 登记一个随作用域一起释放的资源（如对象池）。作用域按登记的倒序释放：后登记的先释放，
        /// 所以依赖某个已加载资源的对象，要在该资源加载完成之后再登记，这样它会先于该资源被释放。
        /// </summary>
        public void Register(IDisposable resource)
        {
            if (resource == null) throw new ArgumentNullException(nameof(resource));
            ThrowIfDisposed();
            _handles.Add(resource);
        }

        /// <summary>
        /// 加载 Prefab 并实例化。Prefab 资源由本作用域持有，实例由调用方管理（不追踪）。
        /// 频繁实例化的对象（特效、子弹、UI 列表项）请改用 PrefabPool，它会追踪实例并保证实例不会比 Prefab 活得久。
        /// </summary>
        public async UniTask<GameObject> InstantiateAsync(string key, Transform parent = null, CancellationToken ct = default)
        {
            var prefab = await LoadAsync<GameObject>(key, ct);
            return UnityEngine.Object.Instantiate(prefab, parent);
        }

        /// <summary>
        /// 释放作用域：先标记 IsDisposed（取消回调里再调 Dispose 会直接返回，不会重入），再取消进行中的加载。
        /// 一个取消回调抛异常不会阻止其余回调，也不会跳过 CTS 和名下资源的释放：异常合成一条 [Assets] 错误日志，清理仍在 finally 里做完。
        /// 重复调用安全。
        /// </summary>
        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            try
            {
                try
                {
                    // false：一个回调抛异常时继续跑完其余回调，最后把所有异常合成 AggregateException 抛出来。
                    // 不写这句也会跑完回调（Cancel() 等于 Cancel(false)），但异常会跳过下面的 CTS/句柄释放，泄漏资源。
                    _cts.Cancel(throwOnFirstException: false);
                }
                catch (Exception e)
                {
                    GameLog.Error($"[Assets] Cancelling the scope '{Name}' threw; all callbacks ran and the resources are still released: {e}");
                }
            }
            finally
            {
                _cts.Dispose();
                for (int i = _handles.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        _handles[i].Dispose();
                    }
                    catch (Exception e)
                    {
                        GameLog.Error($"[Assets] Releasing a resource of scope '{Name}' threw; the rest are still released: {e}"); // 一个坏的不能让其余的漏掉
                    }
                }
                _handles.Clear();
            }
        }

        // 加载完成时作用域可能已经被 Dispose：这时立刻释放句柄并按取消处理，不会漏掉引用。
        AssetHandle<T> Keep<T>(AssetHandle<T> handle, string key) where T : UnityEngine.Object
        {
            if (IsDisposed)
            {
                handle.Dispose();
                throw new OperationCanceledException($"AssetScope '{Name}' was disposed while loading '{key}'.");
            }
            _handles.Add(handle);
            return handle;
        }

        void ThrowIfDisposed()
        {
            if (IsDisposed) throw new ObjectDisposedException($"AssetScope '{Name}'");
        }

        /// <summary>一次 PreloadAsync 的共享状态（全部在主线程上访问）。</summary>
        sealed class PreloadRun
        {
            readonly AssetScope _scope;
            readonly CancellationTokenSource _prompts;
            readonly IProgress<float> _progress;
            readonly PreloadFailureHandler _onFailure;
            bool _skipAll;
            int _completed;

            public readonly CancellationToken Token;
            public readonly List<PreloadFailure> Failures = new List<PreloadFailure>();
            public int Total;
            public int Loaded;

            public PreloadRun(AssetScope scope, CancellationToken token, CancellationTokenSource prompts, IProgress<float> progress, PreloadFailureHandler onFailure)
            {
                _scope = scope;
                Token = token;
                _prompts = prompts;
                _progress = progress;
                _onFailure = onFailure;
            }

            /// <summary>加载一项，直到成功或被跳过。不抛异常；取消时直接返回（由 PreloadAsync 统一抛出）。</summary>
            public async UniTask LoadOneAsync(string label, AssetLocation location)
            {
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        var handle = await _scope._manager.LoadAsync(location.Key, location.Type, Token);
                        _scope.Keep(handle, location.Key);
                        Loaded++;
                        break;
                    }
                    catch (OperationCanceledException) when (Token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        GameLog.Error($"[Preload] Failed to load '{location.Key}' ({location.Type.Name}) from label '{label}' " +
                                       $"(scope '{_scope.Name}', attempt {attempt}): {e}");
                        var failure = new PreloadFailure(label, location, e, attempt);
                        var decision = await DecideAsync(failure);
                        if (Token.IsCancellationRequested) return;
                        if (decision == PreloadDecision.Retry) continue;

                        Failures.Add(failure);
                        break;
                    }
                }

                _completed++;
                _progress?.Report(Total > 0 ? (float)_completed / Total : 1f);
            }

            async UniTask<PreloadDecision> DecideAsync(PreloadFailure failure)
            {
                if (_skipAll || _onFailure == null) return PreloadDecision.Skip;
                try
                {
                    var decision = await _onFailure(failure, _prompts.Token);
                    if (decision == PreloadDecision.SkipAll && !_skipAll)
                    {
                        _skipAll = true;
                        _prompts.Cancel(); // 关掉其他还在等回答的询问（比如排队中的对话框），它们按 Skip 处理
                    }
                    return decision;
                }
                catch (OperationCanceledException)
                {
                    return PreloadDecision.Skip;
                }
                catch (Exception e)
                {
                    GameLog.Exception(e);
                    return PreloadDecision.Skip; // 回调本身出错时不能卡住预加载
                }
            }
        }
    }
}
