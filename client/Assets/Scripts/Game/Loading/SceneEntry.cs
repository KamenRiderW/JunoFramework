using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Audio;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 场景入口的基类：每个场景放一个，管这个场景的作用域、预加载、进入和离开，还接返回键。
    /// 业务场景的入口都继承它。由 SceneLoader 驱动：（下载场景和它的 label →）场景加载完 → 创建本场景的 Scope
    /// → 预加载 PreloadLabels → LoadAsync（建池、预热）→ 隐藏 Loading → OnEnter；切到别的场景前 OnExit。
    /// 进入之后、离开之前，UI 系统没有窗口要处理的返回键交给 OnBack。
    /// 场景销毁时释放 Scope（池和预加载的资源一起释放）。
    /// 场景要用哪些 label 不写在这里：在 Addressables 里给场景文件打上 Preload_ label（进场景前要知道下载什么，那时场景还没加载）。
    /// 注意：
    /// - 场景里其他脚本的 Awake / Start 会在预加载完成之前执行，依赖预加载资源的逻辑放到 OnEnter 之后。
    /// - 没有经过 SceneLoader 进入的场景（例如直接 SceneManager.LoadScene）不会调用这些方法。
    /// - 预加载失败的资源会被跳过（打错误日志），LoadAsync 抛异常后也会照常进入场景，所以用到资源时要做防御。
    /// 声音：Inspector 上引用这个场景自己的音效表（不用手动放进分组，作为场景的依赖跟着场景的资源包走），预加载之前登记、场景销毁时撤掉；
    /// 场景音乐（音效表里的音乐名，空 = 这个场景没有音乐）在进入时淡入。离开时，来自场景自己的表的音乐和循环音淡出（声音文件随场景卸载）；
    /// 来自全局表的音乐接着放，到下一个场景再换（同一首不中断）。场景里的声源（SoundEmitter）等进入以后才出声。
    /// </summary>
    public abstract class SceneEntry : MonoBehaviour
    {
        [Tooltip("这个场景自己的音效表（不用手动放进分组，作为场景的依赖跟着场景下载）。全局音效表不用列，它一直在。")]
        [SerializeField] SoundTable[] _soundTables = Array.Empty<SoundTable>();

        [Tooltip("场景音乐（音效表里的音乐名）。空 = 这个场景没有音乐（进来时停掉之前的）。")]
        [SoundName(SoundKind.Music)] [SerializeField] string _music = "";

        bool _soundsRegistered;

        /// <summary>这个场景自己的音效表。</summary>
        public IReadOnlyList<SoundTable> SoundTables => _soundTables;

        /// <summary>场景音乐的名字（空 = 没有音乐）。</summary>
        public string Music => _music;

        /// <summary>本场景的资源作用域。SceneLoader 在预加载之前创建；场景销毁时释放。</summary>
        public AssetScope Scope { get; private set; }

        /// <summary>OnEnter 已经调用过。</summary>
        public bool HasEntered { get; private set; }

        /// <summary>OnExit 已经调用过（正在离开这个场景）。</summary>
        public bool HasExited { get; private set; }

        /// <summary>本场景预加载的 label：Addressables 里打在场景文件上的 Preload_ label，SceneLoader 在预加载之前填入。</summary>
        public IReadOnlyList<string> PreloadLabels { get; internal set; } = Array.Empty<string>();

        /// <summary>预加载和 LoadAsync 在进度条上的占比（默认 3:1）。</summary>
        public virtual float PreloadWeight => 3f;

        public virtual float LoadWeight => 1f;

        /// <summary>
        /// 预加载之后执行（例如 PrefabPool.CreateAsync(Scope, ...) 和 PrewarmAsync），进度报告到 progress（0–1）。
        /// 可能被重试（开发者模式下的 Retry）：重试时 Scope 是新的，旧 Scope 连同里面建的池已经释放，不要依赖上一次留下的状态。
        /// </summary>
        protected internal virtual UniTask LoadAsync(IProgress<float> progress, CancellationToken ct) => UniTask.CompletedTask;

        /// <summary>按 key 预加载一批资源（prefab/controller/material…），全部结束后才返回。</summary>
        /// <remarks>
        /// 在 LoadAsync 里调用，之后才在 OnEnter/OnGameplayStart 里实例化或启用玩法。
        /// 没有请求（key 全空）时立即完成，现有同步路径不变。
        /// 单项失败不抛，记录在结果里由调用方决定（玩家侧 Required 失败 → 整关失败；敌人侧可选失败 → 跳过生成点）。
        /// 场景销毁（Scope 释放）或 ct 取消时抛 OperationCanceledException，晚到的结果不返回，不会作用到已销毁的对象。
        /// 资源和句柄归本场景 Scope，场景销毁时一起释放。
        /// </remarks>
        protected UniTask<KeyedAssetSet> PreloadKeyedAsync(IReadOnlyList<KeyedAssetRequest> requests, CancellationToken ct,
            IProgress<float> progress = null)
        {
            if (Scope == null)
                throw new InvalidOperationException(
                    $"{GetType().Name}.PreloadKeyedAsync needs the scene scope; call it from LoadAsync (SceneLoader sets Scope before LoadAsync).");
            return KeyedAssetPreloader.LoadAsync(Scope, requests, ct, progress);
        }

        /// <summary>Loading 隐藏后调用，场景正式开始。</summary>
        protected internal virtual void OnEnter()
        {
        }

        /// <summary>
        /// 切到别的场景前调用（只对 OnEnter 过的场景）：新场景已经下载好、马上开始加载，这个场景还完整。
        /// 在这里把池里在用的对象收回（PrefabPool.ReleaseAll）、保存状态等；之后场景销毁、Scope 释放。
        /// 抛异常只打日志。新场景万一加载失败，会留在已经 OnExit 过的这个场景里（HasExited 为 true）。
        /// </summary>
        protected internal virtual void OnExit()
        {
        }

        /// <summary>
        /// 返回键（安卓返回键、Esc）：UI 系统没有窗口 / 弹窗要处理时交给当前场景，只在 OnEnter 之后、OnExit 之前。
        /// 处理了返回 true；默认不处理。玩法场景：暂停 / 继续 / 结算返回；主场景、登录场景：确认退出游戏。
        /// </summary>
        protected internal virtual bool OnBack() => false;

        /// <summary>
        /// 暂停键（玩法动作 Pause，手柄的 Start 键等）：和返回键一样，UI 系统没有窗口 / 弹窗要处理时才交给当前场景，
        /// 只在 OnEnter 之后、OnExit 之前。处理了返回 true；默认不处理。玩法场景：暂停 / 继续。
        /// </summary>
        protected internal virtual bool OnPauseKey() => false;

        protected virtual void OnDestroy()
        {
            Scope?.Dispose();
            Scope = null;
        }

        /// <summary>UiManager.HandleBack 调用：只在进入之后、离开之前交给 OnBack；抛异常只打日志。</summary>
        internal bool Back()
        {
            if (!HasEntered || HasExited) return false;
            try
            {
                return OnBack();
            }
            catch (Exception e)
            {
                GameLog.Exception(e, this);
                return false;
            }
        }

        /// <summary>UiManager 收到暂停键时调用：只在进入之后、离开之前交给 OnPauseKey；抛异常只打日志。</summary>
        internal bool PauseKey()
        {
            if (!HasEntered || HasExited) return false;
            try
            {
                return OnPauseKey();
            }
            catch (Exception e)
            {
                GameLog.Exception(e, this);
                return false;
            }
        }

        internal void SetScope(AssetScope scope)
        {
            Scope?.Dispose();
            Scope = scope;
            RegisterSounds();
        }

        internal void Enter()
        {
            HasEntered = true;
            try
            {
                OnEnter();
            }
            catch (Exception e)
            {
                GameLog.Exception(e, this);
            }
            GameAudio.PlayMusic(_music);
        }

        internal void Exit()
        {
            if (!HasEntered || HasExited) return;
            HasExited = true;
            try
            {
                OnExit();
            }
            catch (Exception e)
            {
                GameLog.Exception(e, this);
            }
            float fade = SystemSettings.Current.SceneMusicFadeOutSeconds;
            foreach (var table in _soundTables)
            {
                GameAudio.StopMusicFrom(table, fade);
                GameAudio.StopLoopsFrom(table, fade);
            }
        }

        /// <summary>
        /// 这个场景的入口（根物体上的 SceneEntry；没有时为 null）。场景里的声源（SoundEmitter）用它等场景进入以后再出声：
        /// 那时场景的音效表已经登记、Loading 已经隐藏。只查根物体（入口按约定放在根物体上），每次调用都会取一遍根物体，不要每帧调。
        /// </summary>
        public static SceneEntry Of(UnityEngine.SceneManagement.Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return null;
            foreach (var root in scene.GetRootGameObjects())
                if (root.TryGetComponent(out SceneEntry entry)) return entry;
            return null;
        }

        /// <summary>登记场景自己的音效表（预加载之前，只一次；重试时 Scope 换了，表还是同一批）。场景销毁时自动撤掉。</summary>
        void RegisterSounds()
        {
            if (_soundsRegistered) return;
            _soundsRegistered = true;
            foreach (var table in _soundTables)
            {
                if (table == null) GameLog.Error($"[Audio] Scene '{gameObject.scene.name}' lists an empty sound table on {GetType().Name}.", this);
                else GameAudio.Register(table, destroyCancellationToken);
            }
        }
    }
}
