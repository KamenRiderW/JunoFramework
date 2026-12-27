using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Pooling;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试场景 SampleScene、PreloadFlowTest 的场景入口：进场景时用预加载的测试资源建一个对象池，也能故意让加载失败。
    /// 测试用的场景入口（SampleScene 和 PreloadFlowTest 场景里各放一个）：两个场景文件上都打了 Preload_TestScene
    /// （资源只有 Test/TestSceneItem），LoadAsync 里用它建一个对象池并预热 8 个。FailLoadTimes 大于 0 时 LoadAsync 抛异常并减一，
    /// 供 SceneFlowSmokeTest 验证失败分支。
    /// 用专用资源，是为了不和场景里自动运行的冒烟测试共用资源：全局 manager 一直持有的资源再加载会当帧完成，会让那些测试测不到"加载中途"。
    /// </summary>
    public class TestSceneEntry : SceneEntry
    {
        /// <summary>接下来多少次 LoadAsync 要模拟失败（所有实例共用）。</summary>
        public static int FailLoadTimes;

        /// <summary>OnExit 被调用的总次数（所有实例共用；场景销毁后实例就没了，所以记在静态字段里）。</summary>
        public static int ExitCalls;

        /// <summary>暂停键交给场景入口的总次数（所有实例共用，测试用）。</summary>
        public static int PauseKeyCalls;

        /// <summary>最近一次 OnExit 时本场景的 Scope 是否还没释放（应该还没释放：OnExit 在新场景加载前）。</summary>
        public static bool ScopeAliveAtLastExit;

        /// <summary>最近一次 LoadAsync 开始时 Camera.main 是不是本场景的主相机（Loading 还在显示）。</summary>
        public static bool CameraMainAtLastLoad;

        /// <summary>每次 LoadAsync 用的 Scope（重试时是新的），用来检查旧 Scope 是否已释放。</summary>
        public readonly List<AssetScope> Scopes = new List<AssetScope>();

        // 静态字段在关掉 Domain Reload 进 Play 时会留着上一次的值。
        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            FailLoadTimes = 0;
            ExitCalls = 0;
            PauseKeyCalls = 0;
            ScopeAliveAtLastExit = false;
            CameraMainAtLastLoad = false;
        }

        public PrefabPool Pool { get; private set; }
        public int LoadAttempts { get; private set; }
        public int EnterCount { get; private set; }

        protected override async UniTask LoadAsync(IProgress<float> progress, CancellationToken ct)
        {
            LoadAttempts++;
            Scopes.Add(Scope);
            var main = Camera.main;
            CameraMainAtLastLoad = main != null && main == UiManager.FindMainCamera(gameObject.scene);
            Pool = null;
            if (FailLoadTimes > 0)
            {
                FailLoadTimes--;
                await UniTask.Yield(ct);
                throw new InvalidOperationException("simulated SceneEntry.LoadAsync failure");
            }

            // Prefab 已经被预加载进 Scope，这里直接命中。
            Pool = await PrefabPool.CreateAsync(Scope, AssetKeys.Test_TestSceneItem, new PoolOptions { MaxInactive = 16 }, ct);
            await Pool.PrewarmAsync(8, perFrame: 2, progress: progress, ct: ct);
        }

        protected override void OnExit()
        {
            ExitCalls++;
            ScopeAliveAtLastExit = Scope != null && !Scope.IsDisposed && Pool != null && !Pool.IsDisposed;
        }

        protected override bool OnPauseKey()
        {
            PauseKeyCalls++;
            return true;
        }

        protected override void OnEnter()
        {
            EnterCount++;
            Debug.Log($"[TestSceneEntry] entered '{gameObject.scene.name}' (load attempts {LoadAttempts}, pool {(Pool != null ? Pool.CountInactive + " inactive" : "none")})");
        }
    }
}
