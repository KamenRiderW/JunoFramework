using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试夹具场景 Test/LoadingInterfaceFixture 的场景入口：加载时等若干帧，让加载界面在场景切换期间可观测地停留。
    /// 仅测试/开发包使用；DelayFrames 可在测试里调小或调大。
    /// </summary>
    public sealed class LoadingInterfaceFixtureEntry : SceneEntry
    {
        /// <summary>LoadAsync 期间等待的帧数（默认足够截图工具和测试观察加载界面）。</summary>
        public static int DelayFrames = 24;

        /// <summary>最近一次进入回调次数（测试观察用）。</summary>
        public static int EnterCount;

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            DelayFrames = 24;
            EnterCount = 0;
        }

        protected override async UniTask LoadAsync(System.IProgress<float> progress, CancellationToken ct)
        {
            int frames = Mathf.Max(1, DelayFrames);
            for (int i = 0; i < frames; i++)
            {
                await UniTask.Yield(ct);
                progress?.Report((i + 1) / (float)frames);
            }
        }

        protected override void OnEnter()
        {
            EnterCount++;
            Debug.Log($"[LoadingInterfaceFixture] entered '{gameObject.scene.name}' (delay frames {DelayFrames})");
        }
    }
}
