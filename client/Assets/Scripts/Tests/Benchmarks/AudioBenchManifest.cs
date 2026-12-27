using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 声音测量资源的清单：记着每份候选声音的 key、样本和设置，声音的测量工具和试听面板按它找资源。
    /// 它是编辑器菜单"自检工具/创建声音测量资源"（AudioBenchContent）生成的 Test/AudioBench/Manifest，
    /// AudioBenchmark（量）和 AudioListenPanel（听）按它找资源。格式和 AudioBenchContent 里写的一样。
    /// </summary>
    [Serializable]
    public sealed class AudioBenchManifest
    {
        public const string Key = "Test/AudioBench/Manifest";

        public List<Entry> entries = new List<Entry>();

        [Serializable]
        public sealed class Entry
        {
            public string key;
            public string sample;
            public string category;
            public string candidate;
            public string label;
            public string settings;
            public bool listen;
            public bool loop;
            public int voices;
            public int order;
            public float seconds;
        }

        /// <summary>样本名，按清单里的顺序。</summary>
        public IReadOnlyList<string> Samples => entries.Select(e => e.sample).Distinct().ToList();

        /// <summary>清单在不在（没生成测量资源时没有；不去加载，免得 Addressables 打 InvalidKey 错误）。</summary>
        public static async UniTask<bool> ExistsAsync()
        {
            var op = Addressables.LoadResourceLocationsAsync(Key, typeof(TextAsset));
            while (!op.IsDone) await UniTask.Yield();
            bool exists = op.Status == UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded && op.Result.Count > 0;
            Addressables.Release(op);
            return exists;
        }

        public static async UniTask<AudioBenchManifest> LoadAsync(AssetScope scope, CancellationToken ct)
        {
            var text = await scope.LoadAsync<TextAsset>(Key, ct);
            return JsonUtility.FromJson<AudioBenchManifest>(text.text);
        }

        /// <summary>这个 key 的资源包一共多大（catalog 里记的包大小；Test 组每个资源一个包）。找不到返回 -1。</summary>
        public static async UniTask<long> BundleBytesAsync(string key)
        {
            var op = Addressables.LoadResourceLocationsAsync(key, typeof(AudioClip));
            while (!op.IsDone) await UniTask.Yield();
            long total = -1;
            if (op.Status == UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded && op.Result.Count > 0)
            {
                total = 0;
                var seen = new HashSet<string>();
                foreach (var location in op.Result)
                {
                    if (!location.HasDependencies) continue;
                    foreach (var dependency in location.Dependencies)
                        if (dependency.Data is AssetBundleRequestOptions options && seen.Add(dependency.InternalId))
                            total += options.BundleSize;
                }
            }
            Addressables.Release(op);
            return total;
        }

        /// <summary>开发者面板上找不到测量资源时的说明。</summary>
        public const string MissingMessage =
            "No audio bench content in this build. In the Editor run JunoFramework/自检工具/创建声音测量资源 (needs the samples in TestOutput/AudioBench/samples/), " +
            "then build the development player again.";
    }
}
