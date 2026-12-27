using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 一条按 key 预加载的请求：key、资源类型（用工厂方法）、失败时是否算整关失败、日志用的说明。
    /// </summary>
    /// <remarks>
    /// 场景入口在 LoadAsync 里用 <see cref="SceneEntry.PreloadKeyedAsync"/> 预加载 prefab/controller/material，全部完成后再在 OnEnter/OnGameplayStart 里实例化或启用玩法。
    /// 空 key 视为没配置，不产生请求。
    /// </remarks>
    public readonly struct KeyedAssetRequest
    {
        readonly Func<AssetScope, CancellationToken, UniTask<UnityEngine.Object>> _load;

        public KeyedAssetRequest(string key, Func<AssetScope, CancellationToken, UniTask<UnityEngine.Object>> load,
            bool required = true, string label = null)
        {
            Key = key ?? "";
            _load = load;
            Required = required;
            Label = string.IsNullOrEmpty(label) ? Key : label;
        }

        /// <summary>Addressables key。</summary>
        public string Key { get; }

        /// <summary>失败时是否让整关失败（玩家侧 true；敌人等可跳过的资源 false）。</summary>
        public bool Required { get; }

        /// <summary>日志里显示的说明（默认就是 key）。</summary>
        public string Label { get; }

        public bool IsEmpty => string.IsNullOrEmpty(Key);

        /// <summary>经场景作用域加载；资源和句柄归作用域，场景销毁时一起释放。</summary>
        public UniTask<UnityEngine.Object> LoadAsync(AssetScope scope, CancellationToken ct)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            if (_load == null)
                throw new InvalidOperationException($"Keyed asset request '{Label}' has no loader; use the KeyedAssetRequest factory methods.");
            return _load(scope, ct);
        }

        public static KeyedAssetRequest Prefab(string key, bool required = true, string label = null)
            => Of<GameObject>(key, required, label);

        public static KeyedAssetRequest Controller(string key, bool required = true, string label = null)
            => Of<RuntimeAnimatorController>(key, required, label);

        public static KeyedAssetRequest Material(string key, bool required = true, string label = null)
            => Of<Material>(key, required, label);

        public static KeyedAssetRequest Clip(string key, bool required = true, string label = null)
            => Of<AnimationClip>(key, required, label);

        /// <summary>其它类型（贴图、配音等）：T 必须是 UnityEngine.Object。</summary>
        public static KeyedAssetRequest Of<T>(string key, bool required = true, string label = null)
            where T : UnityEngine.Object
            => new KeyedAssetRequest(key, (scope, ct) => LoadAsAsync<T>(scope, key, ct), required, label);

        static async UniTask<UnityEngine.Object> LoadAsAsync<T>(AssetScope scope, string key, CancellationToken ct)
            where T : UnityEngine.Object
        {
            T asset = await scope.LoadAsync<T>(key, ct);
            return asset;
        }

        public override string ToString() => $"{Label} ('{Key}', {(Required ? "required" : "optional")})";
    }

    /// <summary>一次预加载里的单项失败。</summary>
    /// <remarks>不抛给调用方；整关失败/跳过由调用方按 Required 决定。</remarks>
    public readonly struct KeyedAssetFailure
    {
        public KeyedAssetFailure(KeyedAssetRequest request, Exception exception)
        {
            Request = request;
            Exception = exception;
        }

        public KeyedAssetRequest Request { get; }
        public Exception Exception { get; }

        public override string ToString() => $"{Request.Label}: {Exception?.Message}";
    }

    /// <summary>
    /// 一次按 key 预加载的结果：成功的资源按 key 取，失败按请求记录。
    /// </summary>
    /// <remarks>
    /// 同 key 后写覆盖；类型不对 TryGet 返回 false。
    /// 空集 = 没有配置请求（现有同步路径）。
    /// </remarks>
    public sealed class KeyedAssetSet
    {
        public static readonly KeyedAssetSet Empty = new KeyedAssetSet(
            new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal),
            Array.Empty<KeyedAssetFailure>(), 0);

        readonly Dictionary<string, UnityEngine.Object> _assets;

        public KeyedAssetSet(Dictionary<string, UnityEngine.Object> assets, IReadOnlyList<KeyedAssetFailure> failures, int requested)
        {
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            Failures = failures ?? Array.Empty<KeyedAssetFailure>();
            Requested = requested;
        }

        /// <summary>去掉空 key 后的请求数。</summary>
        public int Requested { get; }

        public int SucceededCount => _assets.Count;
        public IReadOnlyList<KeyedAssetFailure> Failures { get; }

        /// <summary>没有配置任何 key（走现有同步路径）。</summary>
        public bool IsEmpty => Requested == 0;

        public bool HasRequiredFailure
        {
            get
            {
                for (int i = 0; i < Failures.Count; i++)
                    if (Failures[i].Request.Required) return true;
                return false;
            }
        }

        public int RequiredFailureCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Failures.Count; i++)
                    if (Failures[i].Request.Required) count++;
                return count;
            }
        }

        public bool TryGet<T>(string key, out T asset) where T : UnityEngine.Object
        {
            if (!string.IsNullOrEmpty(key) && _assets.TryGetValue(key, out UnityEngine.Object value) && value is T typed)
            {
                asset = typed;
                return true;
            }
            asset = null;
            return false;
        }

        public bool TryGet(string key, Type type, out UnityEngine.Object asset)
        {
            asset = null;
            if (string.IsNullOrEmpty(key) || type == null || !_assets.TryGetValue(key, out UnityEngine.Object value)) return false;
            if (!type.IsInstanceOfType(value)) return false;
            asset = value;
            return true;
        }

        public string Describe() =>
            $"requested {Requested}, loaded {SucceededCount}, failed {Failures.Count} (required {RequiredFailureCount})";
    }

    /// <summary>按 key 预加载：所有请求同时发出，等全部结束。</summary>
    /// <remarks>
    /// 单项失败记录在结果里，不抛。
    /// 取消（作用域释放或 ct）抛 OperationCanceledException，已经完成的晚到结果不会返回。
    /// 仅限主线程（AssetScope 的约束）。
    /// </remarks>
    public static class KeyedAssetPreloader
    {
        public static async UniTask<KeyedAssetSet> LoadAsync(AssetScope scope,
            IReadOnlyList<KeyedAssetRequest> requests, CancellationToken ct, IProgress<float> progress = null)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope));

            var list = new List<KeyedAssetRequest>();
            if (requests != null)
                for (int i = 0; i < requests.Count; i++)
                    if (!requests[i].IsEmpty) list.Add(requests[i]);

            if (list.Count == 0)
            {
                progress?.Report(1f);
                return KeyedAssetSet.Empty;
            }

            var assets = new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal);
            var failures = new List<KeyedAssetFailure>();
            var tasks = new UniTask[list.Count];
            int completed = 0;
            progress?.Report(0f);

            for (int i = 0; i < list.Count; i++)
            {
                KeyedAssetRequest request = list[i];
                int total = list.Count;
                tasks[i] = LoadOneAsync(scope, request, assets, failures, () =>
                {
                    completed++;
                    progress?.Report((float)completed / total);
                }, ct);
            }

            await UniTask.WhenAll(tasks);
            ct.ThrowIfCancellationRequested();
            progress?.Report(1f);
            return new KeyedAssetSet(assets, failures, list.Count);
        }

        static async UniTask LoadOneAsync(AssetScope scope, KeyedAssetRequest request,
            Dictionary<string, UnityEngine.Object> assets, List<KeyedAssetFailure> failures, Action onCompleted, CancellationToken ct)
        {
            bool completed = false;
            try
            {
                UnityEngine.Object asset = await request.LoadAsync(scope, ct);
                ct.ThrowIfCancellationRequested();
                if (scope.IsDisposed) throw new OperationCanceledException($"AssetScope was disposed while loading '{request.Key}'.");
                if (asset == null) throw new InvalidOperationException($"Asset '{request.Key}' ({request.Label}) loaded as null.");
                assets[request.Key] = asset;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                // 作用域释放/取消时不做成“失败项”，按取消往上抛；晚到的结果不写进结果集。
                if (ct.IsCancellationRequested || scope.IsDisposed) throw new OperationCanceledException($"Preload of '{request.Key}' was cancelled.");
                failures.Add(new KeyedAssetFailure(request, e));
                GameLog.Error($"[Assets] Keyed preload failed for {request}: {e}");
                completed = true;
            }
            finally
            {
                if (completed || (!ct.IsCancellationRequested && !scope.IsDisposed)) onCompleted?.Invoke();
            }
        }
    }

    /// <summary>按 key 预加载的资源类型：决定按 prefab、controller、material 还是 clip 加载。</summary>
    public enum KeyedAssetKind
    {
        Prefab = 0,
        Controller = 1,
        Material = 2,
        Clip = 3,
    }

    /// <summary>Inspector 里配一条按 key 预加载：空 key 跳过，Kind 决定按哪种资源类型加载。</summary>
    [Serializable]
    public sealed class KeyedAssetKey
    {
        [Tooltip("Addressables key；空 = 不预加载。")]
        [SerializeField] [AddressableKey] string _key;

        [SerializeField] KeyedAssetKind _kind;

        public KeyedAssetKey()
        {
        }

        public KeyedAssetKey(string key, KeyedAssetKind kind)
        {
            _key = key;
            _kind = kind;
        }

        public string Key => _key ?? "";
        public KeyedAssetKind Kind => _kind;

        public KeyedAssetRequest ToRequest(bool required)
        {
            switch (_kind)
            {
                case KeyedAssetKind.Prefab: return KeyedAssetRequest.Prefab(_key, required);
                case KeyedAssetKind.Controller: return KeyedAssetRequest.Controller(_key, required);
                case KeyedAssetKind.Material: return KeyedAssetRequest.Material(_key, required);
                case KeyedAssetKind.Clip: return KeyedAssetRequest.Clip(_key, required);
                default: return KeyedAssetRequest.Prefab(_key, required);
            }
        }
    }
}
