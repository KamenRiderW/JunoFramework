using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Unity.Profiling;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Audio3D 组：在试验场景里测 3D 音效、循环音、环境声的远近和同时出声的个数，以及听者跟着谁。
    /// 说明在 docs/modules/audio.md。进试验场景：
    /// - 场景里的声源（SoundEmitter）：三根柱子上同一个嗡嗡声（同时最多 2 个）只有 2 个出声、绕圈的小球出声；听者跟着角色身上的 SoundListenerTarget、
    ///   朝向跟主相机；开发者面板能让听者只跟主相机；禁用声源时循环音停。
    /// - 用临时的音效表（代码生成的无声声音，不会真的出声；听者跟着测试自己放的一个物体）：一次性 3D 音效的位置和距离设置、太远不放、
    ///   同一帧里听者的目标瞬移后按新位置算远近、跟着物体、物体没了停在原地放完；按响度停最不响的、比在放的都轻就不放；池子满了时同样按响度，
    ///   界面音效有自己的池子不受影响；类别和接口对不上时报错、循环音和听者必须绑生命周期；循环音的开始、停（淡出）、生命周期结束、跟着的物体没了；
    ///   同一条只让最响的几个出声、只响一点的不换（余量）、太远的静着、靠近了接上；这一类的总上限；环境声（2D、同一帧开的一样响时先开的出声）；
    ///   玩法暂停、WebGL 解锁之前（模拟）；连放、每帧的更新都不产生托管内存分配；撤表时停；
    ///   听者在同一帧所有 LateUpdate 之后跟上目标、几个目标时最后登记的生效、撤销后退回前一个。
    /// - 回主场景：离开场景时（旧场景还没销毁）场景自己的循环音就开始淡出，之后停掉。
    /// 预期的额外日志：5 条 [Audio] 错误（界面音效给了位置、玩法音效没给位置、环境声给了位置、玩法音效当环境声放、放在空物体上，各一次）。
    /// 所有平台都是 33 项 PASS。结果看 Console 里的 [Audio3DSmokeTest] 日志。
    /// </summary>
    public class Audio3DSmokeTest : MonoBehaviour
    {
        const string Tag = "[Audio3DSmokeTest]";
        const int SandboxChecks = 32; // 进不了场景时这些都记 FAIL，PASS + FAIL 数不变
        const float PositionTolerance = 0.01f;
        const float FadeWait = 0.45f; // 循环音淡入淡出（SystemSettings 默认 0.2 秒）之后再看

        CancellationToken _ct;
        int _checked;
        SoundTable _table;
        CancellationTokenSource _tableLifetime;
        CancellationTokenSource _probeLifetime;
        Transform _probe;
        Transform _playerTarget;
        readonly Dictionary<string, AudioClip> _clips = new Dictionary<string, AudioClip>();
        readonly List<SoundLoop> _loops = new List<SoundLoop>();
        readonly List<GameObject> _temporary = new List<GameObject>();
        readonly List<SoundEmitter> _sceneEmitters = new List<SoundEmitter>();

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            _ct = destroyCancellationToken;
            try
            {
                if (await EnterSandbox())
                {
                    await SceneEmitters();
                    await DevListenerOnCamera();
                    await DisableEmitters();
                    CreateTable();
                    await PlaceProbe();
                    OneShotAtPosition();
                    await OneShotAfterTeleport();
                    await OneShotFollow();
                    OneShotLoudness();
                    PoolFull();
                    Misuse();
                    await LoopBasics();
                    await LoopFollowDestroyed();
                    await LoopNearestWins();
                    await LoopCap();
                    await Ambience();
                    await PauseAndLock();
                    NoAllocations();
                    await NoAllocationsPerFrame();
                    await Unregister();
                    await ListenerFollows();
                }
                for (int i = _checked; i < SandboxChecks; i++) Check(false, "(skipped: the sandbox scene is not set up for the 3D sound tests)");
                await ReturnToMain();
                Debug.Log($"{Tag} DONE");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                GameAudio.DevSimulateLocked(false);
                GameAudio.DevListenerOnCamera = false;
                foreach (var loop in _loops) loop.Stop(0f);
                _probeLifetime?.Cancel();
                _tableLifetime?.Cancel();
                foreach (var go in _temporary)
                    if (go != null) Destroy(go);
                if (_table != null) Destroy(_table);
                foreach (var clip in _clips.Values) Destroy(clip);
                Destroy(gameObject);
            }
        }

        // ---- 场景里的声源和听者 ----

        async UniTask<bool> EnterSandbox()
        {
            Debug.Log($"{Tag} -- EnterSandbox");
            var ui = UiManager.Instance;
            GameFlow.EnterGameplayAsync(AssetKeys.Test_Sandbox).Forget();
            bool entered = await SmokeTest.WaitUntil(Tag, () => FindObjectOfType<SandboxEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked, 30f, _ct);
            if (!entered) return false;
            _sceneEmitters.AddRange(FindObjectsOfType<SoundEmitter>());
            var target = FindObjectOfType<SoundListenerTarget>();
            _playerTarget = target != null ? target.transform : null;
            return true;
        }

        async UniTask SceneEmitters()
        {
            Debug.Log($"{Tag} -- SceneEmitters");
            int hums = 0, humsAudible = 0;
            bool orb = false;
            await SmokeTest.WaitFor(() =>
            {
                hums = humsAudible = 0;
                orb = false;
                foreach (var e in _sceneEmitters)
                {
                    if (e.Sound == "SandboxHum" && e.Loop != null && e.Loop.IsActive)
                    {
                        hums++;
                        if (e.Loop.IsAudible) humsAudible++;
                    }
                    if (e.Sound == "SandboxOrb" && e.Loop != null && e.Loop.IsAudible) orb = true;
                }
                return hums == 3 && humsAudible == 2 && orb;
            }, 3f, _ct);
            Check(hums == 3 && humsAudible == 2 && orb && GameAudio.PlayingCount(SoundPool.Loop) == 3,
                $"the sandbox's emitters play after the scene is entered: 3 pillars hum but only 2 are audible (MaxInstances 2), the orb is audible " +
                $"({hums} humming, {humsAudible} audible, orb {orb}, audible loops {GameAudio.PlayingCount(SoundPool.Loop)})");

            await AfterAudioTick();
            var camera = Camera.main;
            bool onTarget = _playerTarget != null && GameAudio.IsListenerOnTarget && GameAudio.ListenerTarget == _playerTarget
                            && Near(GameAudio.ListenerPosition, _playerTarget.position)
                            && camera != null && Quaternion.Angle(GameAudio.Listener.transform.rotation, camera.transform.rotation) < 0.1f;
            Check(onTarget, $"the listener follows the player's SoundListenerTarget and faces like the main camera " +
                            $"(target '{(GameAudio.ListenerTarget != null ? GameAudio.ListenerTarget.name : "none")}', at {GameAudio.ListenerPosition})");
        }

        async UniTask DevListenerOnCamera()
        {
            Debug.Log($"{Tag} -- DevListenerOnCamera");
            GameAudio.DevListenerOnCamera = true;
            await AfterAudioTick();
            var camera = Camera.main;
            bool onCamera = camera != null && GameAudio.ListenerTarget == camera.transform && Near(GameAudio.ListenerPosition, camera.transform.position)
                            && !GameAudio.IsListenerOnTarget;
            GameAudio.DevListenerOnCamera = false;
            await AfterAudioTick();
            bool back = _playerTarget != null && GameAudio.ListenerTarget == _playerTarget && GameAudio.IsListenerOnTarget;
            Check(onCamera && back, $"the developer switch puts the listener on the main camera (not on a target) and back on the target (camera {onCamera}, back {back})");
        }

        async UniTask DisableEmitters()
        {
            Debug.Log($"{Tag} -- DisableEmitters");
            var loops = new List<SoundLoop>();
            foreach (var e in _sceneEmitters)
            {
                if (e.Loop != null) loops.Add(e.Loop);
                e.enabled = false;
            }
            bool wereActive = loops.Count == _sceneEmitters.Count && loops.TrueForAll(l => l.IsActive);
            await Wait(FadeWait);
            bool stopped = wereActive && loops.TrueForAll(l => !l.IsActive) && GameAudio.PlayingCount(SoundPool.Loop) == 0;
            Check(stopped, $"disabling a SoundEmitter stops its loop ({loops.Count} loops, all active before {wereActive}, audible loops left {GameAudio.PlayingCount(SoundPool.Loop)})");
        }

        // ---- 临时的音效表、听者 ----

        void CreateTable()
        {
            _table = ScriptableObject.CreateInstance<SoundTable>();
            _table.name = "Audio3DSmokeTestSounds";
            _table.DevSetEntries(new[]
            {
                Sfx("TestShot", 2),
                Sfx("TestMany", 50),
                Sfx("TestLoop", 2),
                Sfx("TestLoopMany", 50),
                new SoundTable.Entry { Name = "TestAmbience", Kind = SoundKind.Ambience, Clips = new[] { Clip("TestAmbience") }, MaxInstances = 1 },
                new SoundTable.Entry { Name = "TestUi3D", Kind = SoundKind.Ui, Clips = new[] { Clip("TestUi3D") }, MaxInstances = 3, MinInterval = 0f },
            });
            _tableLifetime = new CancellationTokenSource();
            GameAudio.Register(_table, _tableLifetime.Token);
        }

        SoundTable.Entry Sfx(string name, int maxInstances) => new SoundTable.Entry
        {
            Name = name, Kind = SoundKind.Sfx, Clips = new[] { Clip(name) }, MaxInstances = maxInstances, MinInterval = 0f,
            MinDistance = 1f, MaxDistance = 10f, Rolloff = SoundRolloff.Linear,
        };

        /// <summary>每一条一个无声的声音（全是 0，2 秒）：靠声音文件认出是哪一条的声音源。</summary>
        AudioClip Clip(string name)
        {
            var clip = AudioClip.Create("Audio3DSmokeTest_" + name, 44100 * 2, 1, 44100, false);
            _clips[name] = clip;
            return clip;
        }

        async UniTask PlaceProbe()
        {
            var go = new GameObject("Audio3DSmokeTestListenerProbe");
            _temporary.Add(go);
            _probe = go.transform;
            _probe.position = new Vector3(200f, 0f, 200f); // 离场景里的东西远远的
            _probeLifetime = new CancellationTokenSource();
            GameAudio.FollowListener(_probe, _probeLifetime.Token);
            await AfterAudioTick();
        }

        /// <summary>听者（测试的物体）往右 d 米的地方。</summary>
        Vector3 At(float d) => _probe.position + new Vector3(d, 0f, 0f);

        // ---- 一次性的 3D ----

        void OneShotAtPosition()
        {
            Debug.Log($"{Tag} -- OneShotAtPosition");
            bool played = GameAudio.Play("TestShot", At(2f));
            var source = GameAudio.NewestVoice("TestShot");
            Check(played && source != null && GameAudio.OwnsSource(source) && Mathf.Approximately(source.spatialBlend, 1f) && Near(source.transform.position, At(2f))
                  && Mathf.Approximately(source.minDistance, 1f) && Mathf.Approximately(source.maxDistance, 10f) && source.rolloffMode == AudioRolloffMode.Linear
                  && source.dopplerLevel == 0f && !source.loop,
                "a gameplay sound plays in 3D at the position, with the table's distances and rolloff, no Doppler");
            bool far = GameAudio.Play("TestShot", At(11f));
            Check(!far && GameAudio.LastSkipReason.Contains("out of range"), $"a gameplay sound farther than its max distance is not played ({GameAudio.LastSkipReason})");
            StopOneShots();
        }

        /// <summary>
        /// 同一帧里听者跟的目标瞬移 30 米（比最远距离 10 米还远），在新位置旁边放：按新位置算远近，能放（
        /// 原来听者每帧最后才挪，这一帧还按旧位置算，判成"太远"）。之后的检查都按新位置（At 跟着测试的物体）。
        /// </summary>
        async UniTask OneShotAfterTeleport()
        {
            Debug.Log($"{Tag} -- OneShotAfterTeleport");
            await AfterAudioTick();
            var before = GameAudio.ListenerPosition;
            await UniTask.Yield(PlayerLoopTiming.Update, _ct); // 这一帧 GameAudio 还没挪听者
            _probe.position += new Vector3(0f, 0f, 30f);
            bool played = GameAudio.Play("TestShot", At(2f));
            string reason = GameAudio.LastSkipReason;
            Check(played && Vector3.Distance(before, At(2f)) > 10f && Near(GameAudio.ListenerPosition, _probe.position),
                $"in the frame the listener's target jumps 30 m, a sound 2 m from its new place plays (judged from the new place; {(played ? "played" : reason)})");
            StopOneShots();
            await AfterAudioTick();
        }

        async UniTask OneShotFollow()
        {
            Debug.Log($"{Tag} -- OneShotFollow");
            var mover = new GameObject("Audio3DSmokeTestMover");
            _temporary.Add(mover);
            mover.transform.position = At(3f);
            GameAudio.Play("TestShot", mover.transform);
            var source = GameAudio.NewestVoice("TestShot");
            mover.transform.position = At(5f) + Vector3.forward;
            await AfterAudioTick();
            bool follows = source != null && Near(source.transform.position, mover.transform.position);
            Check(follows, $"a sound played on an object follows it ({(source != null ? source.transform.position.ToString() : "no source")} vs {mover.transform.position})");
            var last = mover.transform.position;
            Destroy(mover);
            await NextFrames(2);
            await AfterAudioTick();
            Check(source != null && source.isPlaying && Near(source.transform.position, last),
                "when the object is destroyed, the sound finishes where the object was last");
            StopOneShots();
        }

        void OneShotLoudness()
        {
            Debug.Log($"{Tag} -- OneShotLoudness");
            GameAudio.Play("TestShot", At(2f));
            GameAudio.Play("TestShot", At(4f));
            bool quieter = GameAudio.Play("TestShot", At(8f));
            string reason = GameAudio.LastSkipReason;
            Check(!quieter && reason.Contains("quieter") && PlayingAt("TestShot").Count == 2,
                $"with MaxInstances (2) playing, a sound quieter than all of them is not played ({reason})");
            bool louder = GameAudio.Play("TestShot", At(1f));
            var positions = PlayingAt("TestShot");
            Check(louder && positions.Count == 2 && positions.Exists(p => Near(p, At(2f))) && positions.Exists(p => Near(p, At(1f))),
                "a louder one replaces the quietest (the one at 4 m)");
            StopOneShots();
        }

        void PoolFull()
        {
            Debug.Log($"{Tag} -- PoolFull");
            int n = GameAudio.MaxVoices(SoundPool.Sfx);
            for (int i = 0; i < n; i++) GameAudio.Play("TestMany", At(1.5f + 7.5f * i / Mathf.Max(1, n - 1)));
            bool quieter = GameAudio.Play("TestMany", At(9.6f));
            bool louder = GameAudio.Play("TestMany", At(0.5f));
            var positions = PlayingAt("TestMany");
            Check(!quieter && louder && positions.Count == n && GameAudio.VoiceCount(SoundPool.Sfx) == n
                  && positions.Exists(p => Near(p, At(0.5f))) && !positions.Exists(p => Near(p, At(9f))),
                $"when the gameplay pool ({n}) is full, a quieter sound is not played and a louder one replaces the quietest ({positions.Count} playing)");
            bool ui = GameAudio.Play("TestUi3D");
            Check(ui && GameAudio.CountPlaying("TestUi3D") == 1 && GameAudio.PlayingCount(SoundPool.Sfx) == n,
                "UI sounds have their own pool: they play while the gameplay pool is full");
            StopOneShots();
        }

        void Misuse()
        {
            Debug.Log($"{Tag} -- Misuse");
            bool uiAt = GameAudio.Play("TestUi3D", At(2f));
            bool sfxFlat = GameAudio.Play("TestShot");
            var ambienceAt = GameAudio.PlayLoop("TestAmbience", At(2f), _ct);
            var sfxAsAmbience = GameAudio.PlayLoop("TestLoop", _ct);
            bool onNull = GameAudio.Play("TestShot", (Transform)null);
            Check(!uiAt && !sfxFlat && !ambienceAt.IsActive && !sfxAsAmbience.IsActive && !onNull && GameAudio.CountPlaying("TestShot") == 0,
                "a UI sound with a position, a gameplay sound without one, ambience with a position, a gameplay sound as ambience and a missing object are refused " +
                "(one [Audio] error each)");
            bool loopNeedsLifetime = Throws(() => GameAudio.PlayLoop("TestLoop", At(2f), CancellationToken.None));
            bool listenerNeedsLifetime = Throws(() => GameAudio.FollowListener(_probe, CancellationToken.None));
            Check(loopNeedsLifetime && listenerNeedsLifetime, "loops and listener targets must be bound to a lifetime");
        }

        // ---- 循环音 ----

        async UniTask LoopBasics()
        {
            Debug.Log($"{Tag} -- LoopBasics");
            var loop = Loop("TestLoop", At(2f));
            await AfterAudioTick();
            var source = loop.Source;
            Check(loop.IsActive && loop.IsAudible && source != null && source.isPlaying && source.loop && Mathf.Approximately(source.spatialBlend, 1f)
                  && Near(source.transform.position, At(2f)) && GameAudio.PlayingCount(SoundPool.Loop) == 1,
                "a gameplay loop plays in 3D at its position");
            loop.Stop(0.1f);
            bool fading = loop.IsActive && !loop.IsAudible;
            await Wait(0.3f);
            Check(fading && !loop.IsActive && loop.Source == null && GameAudio.PlayingCount(SoundPool.Loop) == 0,
                "Stop fades the loop out, then it is gone and its voice is free");
            using (var cts = new CancellationTokenSource())
            {
                var bound = GameAudio.PlayLoop("TestLoop", At(2f), cts.Token);
                await AfterAudioTick();
                bool started = bound.IsAudible;
                cts.Cancel();
                await Wait(FadeWait);
                Check(started && !bound.IsActive, "a loop stops when its lifetime ends");
            }
        }

        async UniTask LoopFollowDestroyed()
        {
            Debug.Log($"{Tag} -- LoopFollowDestroyed");
            var mover = new GameObject("Audio3DSmokeTestLoopMover");
            _temporary.Add(mover);
            mover.transform.position = At(3f);
            var loop = GameAudio.PlayLoop("TestLoop", mover.transform, _ct);
            _loops.Add(loop);
            await AfterAudioTick();
            mover.transform.position = At(4f) + Vector3.forward;
            await AfterAudioTick();
            bool follows = loop.Source != null && Near(loop.Source.transform.position, mover.transform.position);
            Destroy(mover);
            await Wait(FadeWait);
            Check(follows && !loop.IsActive, $"a loop follows its object and stops when the object is gone (followed {follows}, still active {loop.IsActive})");
        }

        async UniTask LoopNearestWins()
        {
            Debug.Log($"{Tag} -- LoopNearestWins");
            var a = Loop("TestLoop", At(2f));
            var b = Loop("TestLoop", At(4f));
            var c = Loop("TestLoop", At(6f));
            await Wait(FadeWait);
            Check(a.IsAudible && b.IsAudible && c.IsActive && !c.IsAudible && c.Source == null,
                "of three loops of the same sound (MaxInstances 2), the two loudest are audible; the third stays silent without a voice");
            // 只比出声的里最轻的（b）响一半余量：不换（免得来回切）。线性衰减 1–10 米：响度 = 1 - (d - 1) / 9
            float margin = SystemSettings.Current.LoopSwitchMargin;
            float bLoud = 1f - (4f - 1f) / 9f, slightlyLouder = bLoud * (1f + margin * 0.5f);
            c.Position = At(1f + 9f * (1f - slightlyLouder));
            await Wait(FadeWait);
            bool kept = b.IsAudible && !c.IsAudible && c.IsActive;
            Check(margin > 0f && kept, $"a silent loop only a little louder ({slightlyLouder:F3} vs {bLoud:F3}, under the {margin:P0} margin) does not take over (kept {kept})");
            c.Position = At(1f);
            await Wait(FadeWait);
            bool swapped = a.IsAudible && c.IsAudible && !b.IsAudible && b.IsActive;
            a.Position = At(12f);
            await Wait(FadeWait);
            bool outOfRange = !a.IsAudible && a.IsActive && b.IsAudible;
            a.Position = At(2f);
            await Wait(FadeWait);
            bool backInRange = a.IsAudible && c.IsAudible && !b.IsAudible;
            Check(swapped && outOfRange && backInRange,
                $"when a silent loop comes nearer it takes over from the quietest; out of range a loop goes silent and comes back when near " +
                $"(swapped {swapped}, out of range {outOfRange}, back {backInRange})");
            StopLoops();
            await Wait(FadeWait);
        }

        async UniTask LoopCap()
        {
            Debug.Log($"{Tag} -- LoopCap");
            int cap = GameAudio.MaxVoices(SoundPool.Loop);
            var loops = new List<SoundLoop>();
            for (int i = 0; i <= cap; i++) loops.Add(Loop("TestLoopMany", At(2f + 6f * i / cap)));
            await Wait(FadeWait);
            int audible = loops.FindAll(l => l.IsAudible).Count;
            Check(audible == cap && !loops[cap].IsAudible && loops[cap].IsActive && GameAudio.VoiceCount(SoundPool.Loop) <= cap,
                $"at most {cap} gameplay loops are audible in all (the farthest stays silent; {audible} audible, {GameAudio.VoiceCount(SoundPool.Loop)} voices)");
            StopLoops();
            await Wait(FadeWait);
        }

        async UniTask Ambience()
        {
            Debug.Log($"{Tag} -- Ambience");
            // 两个在同一帧开（都还没出声、谁也没有余量）：一样响时先开的出声（排序的先后规则）
            var first = Loop("TestAmbience");
            var second = Loop("TestAmbience");
            await AfterAudioTick();
            Check(first.IsAudible && first.Source != null && Mathf.Approximately(first.Source.spatialBlend, 0f) && !first.IsSpatial
                  && GameAudio.PlayingCount(SoundPool.Ambience) == 1 && GameAudio.PlayingCount(SoundPool.Loop) == 0,
                "ambience plays in 2D in its own pool");
            await Wait(FadeWait);
            bool waits = second.IsActive && !second.IsAudible && first.IsAudible;
            first.Stop(0f);
            await Wait(FadeWait);
            Check(waits && second.IsAudible,
                "of two equally loud ambiences started in the same frame (MaxInstances 1) the earlier one is audible; when it stops, the other takes over");
            StopLoops();
            await Wait(FadeWait);
        }

        async UniTask PauseAndLock()
        {
            Debug.Log($"{Tag} -- PauseAndLock");
            var loop = Loop("TestLoop", At(2f));
            await AfterAudioTick();
            GameAudio.Play("TestShot", At(2f));
            var shot = GameAudio.NewestVoice("TestShot");
            var hold = GameTime.Pause("Audio3DSmokeTest: gameplay pause", _ct);
            await NextFrames(2);
            await AfterAudioTick();
            bool paused = loop.IsActive && loop.Source != null && !loop.Source.isPlaying && shot != null && !shot.isPlaying && GameAudio.IsPausedByGame("TestShot");
            bool refused = !GameAudio.Play("TestShot", At(2f)) && GameAudio.LastSkipReason.Contains("paused");
            hold.Dispose();
            await NextFrames(2);
            await AfterAudioTick();
            bool resumed = loop.Source != null && loop.Source.isPlaying && shot != null && shot.isPlaying;
            Check(paused && refused && resumed, $"gameplay loops and sounds pause with gameplay and resume after (paused {paused}, refused {refused}, resumed {resumed})");

            GameAudio.DevSimulateLocked(true);
            var locked = Loop("TestLoop", At(3f));
            await Wait(FadeWait);
            bool silent = locked.IsActive && !locked.IsAudible && !loop.IsAudible;
            bool dropped = !GameAudio.Play("TestShot", At(2f)) && GameAudio.LastSkipReason.Contains("locked");
            GameAudio.DevSimulateLocked(false);
            await Wait(FadeWait);
            Check(silent && dropped && locked.IsAudible && loop.IsAudible,
                $"before the first tap (WebGL, simulated) loops stay silent and one-shots are dropped; after it the loops start (silent {silent}, dropped {dropped})");
            StopLoops();
            StopOneShots();
            await Wait(FadeWait);
        }

        void NoAllocations()
        {
            Debug.Log($"{Tag} -- NoAllocations");
            // 用 Unity 的计数 "GC Allocated In Frame"（ProfilerRecorder，开发包和 Editor 里有）：同一帧里前后读两次 CurrentValue，差值就是这一段分配的字节，
            // 精确到字节、不受堆里有没有空位影响（GC.GetTotalMemory 不行：堆里有空位时小的分配不算进去；GC.GetAllocatedBytesForCurrentThread 在 Unity 的 Mono 上总是 0）。
            // 别的线程恰好这时分配也会算上，所以最多试三遍，有一遍是 0 就算过。
            for (int i = 0; i < 40; i++) GameAudio.Play("TestMany", At(1.5f + i % 10 * 0.8f)); // 池子先建满
            const int Plays = 2000;
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = -1;
            int played = 0, attempts = 0;
            while (attempts < 3 && allocated != 0)
            {
                attempts++;
                played = 0;
                long before = recorder.CurrentValue;
                for (int i = 0; i < Plays; i++)
                    if (GameAudio.Play("TestMany", At(1.5f + i % 10 * 0.8f)))
                        played++;
                allocated = recorder.CurrentValue - before;
            }
            // 核对计数会动：1000 个 100 字节的数组（约 140 KB）
            long probeBefore = recorder.CurrentValue;
            var probe = new object[1000];
            for (int i = 0; i < probe.Length; i++) probe[i] = new byte[100];
            bool measurable = recorder.Valid && recorder.CurrentValue - probeBefore >= 100000;
            GC.KeepAlive(probe);
            Check(measurable && allocated == 0 && played > 0,
                $"once the pool is full, {Plays} gameplay sounds (played or refused as quieter) allocate no managed memory " +
                $"({allocated} bytes on attempt {attempts}, {played} played, the counter moves for 1000 arrays of 100 bytes {measurable})");
            StopOneShots();
        }

        /// <summary>
        /// 每帧的更新（听者、跟着物体的音效、循环音和环境声的排名、淡入淡出）不分配托管内存（原来排名的 List.Sort 每帧分配约 128 字节）。
        /// 两类都放上几个（排名要真的排），先跑几十遍到稳定，再量 2000 遍。量法同 NoAllocations。
        /// </summary>
        async UniTask NoAllocationsPerFrame()
        {
            Debug.Log($"{Tag} -- NoAllocationsPerFrame");
            for (int i = 0; i < 4; i++) Loop("TestLoop", At(2f + i));
            Loop("TestAmbience");
            Loop("TestAmbience");
            await Wait(FadeWait);
            for (int i = 0; i < 50; i++) GameAudio.DevRunLateTick();
            const int Ticks = 2000;
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = -1;
            int attempts = 0;
            while (attempts < 3 && allocated != 0)
            {
                attempts++;
                long before = recorder.CurrentValue;
                for (int i = 0; i < Ticks; i++) GameAudio.DevRunLateTick();
                allocated = recorder.CurrentValue - before;
            }
            long probeBefore = recorder.CurrentValue;
            var probe = new object[1000];
            for (int i = 0; i < probe.Length; i++) probe[i] = new byte[100];
            bool measurable = recorder.Valid && recorder.CurrentValue - probeBefore >= 100000;
            GC.KeepAlive(probe);
            int loops = GameAudio.PlayingCount(SoundPool.Loop), ambience = GameAudio.PlayingCount(SoundPool.Ambience);
            Check(measurable && allocated == 0 && loops >= 2,
                $"{Ticks} per-frame updates (listener, followed sounds, ranking and fading {loops} audible loops of 4 and {ambience} ambience of 2) allocate no managed memory " +
                $"({allocated} bytes on attempt {attempts}; the counter moves for 1000 arrays of 100 bytes {measurable})");
            StopLoops();
            await Wait(FadeWait);
        }

        async UniTask Unregister()
        {
            Debug.Log($"{Tag} -- Unregister");
            var loop = Loop("TestLoop", At(2f));
            GameAudio.Play("TestShot", At(2f));
            await AfterAudioTick();
            bool before = loop.IsAudible && GameAudio.CountPlaying("TestShot") == 1;
            _tableLifetime.Cancel();
            Check(before && !loop.IsActive && GameAudio.CountPlaying("TestShot") == 0 && !GameAudio.Contains("TestShot") && GameAudio.PlayingCount(SoundPool.Loop) == 0,
                "when the table is unregistered its loops and sounds stop at once");
        }

        async UniTask ListenerFollows()
        {
            Debug.Log($"{Tag} -- ListenerFollows");
            // 在所有 LateUpdate 之后挪目标：同一帧里听者就跟上了（GameAudio 在 PostLateUpdate、Unity 更新声音之前挪）
            await UniTask.Yield(PlayerLoopTiming.LastPreLateUpdate, _ct);
            int frame = Time.frameCount;
            _probe.position = new Vector3(210f, 1f, 190f);
            await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate, _ct);
            Check(Time.frameCount == frame && Near(GameAudio.ListenerPosition, _probe.position),
                "the listener catches up with its target in the same frame, after every LateUpdate");

            var second = new GameObject("Audio3DSmokeTestListenerSecond");
            var third = new GameObject("Audio3DSmokeTestListenerThird");
            _temporary.Add(second);
            _temporary.Add(third);
            var follow = GameAudio.FollowListener(second.transform, _ct);
            await AfterAudioTick();
            bool latest = GameAudio.ListenerTarget == second.transform;
            follow.Dispose();
            await AfterAudioTick();
            bool backToProbe = GameAudio.ListenerTarget == _probe;
            GameAudio.FollowListener(third.transform, _ct);
            Destroy(third);
            await NextFrames(1);
            await AfterAudioTick();
            bool goneToProbe = GameAudio.ListenerTarget == _probe;
            _probeLifetime.Cancel();
            await AfterAudioTick();
            bool backToPlayer = _playerTarget != null && GameAudio.ListenerTarget == _playerTarget;
            Check(latest && backToProbe && goneToProbe && backToPlayer,
                $"the last registered target wins; when it is released or destroyed the listener goes back to the previous one, down to the scene's own target " +
                $"(latest {latest}, released {backToProbe}, destroyed {goneToProbe}, scene target {backToPlayer})");
        }

        async UniTask ReturnToMain()
        {
            Debug.Log($"{Tag} -- ReturnToMain");
            var loops = new List<SoundLoop>();
            bool wereActive = false, fadingBeforeUnload = false;
            if (FindObjectOfType<SandboxEntry>() != null)
            {
                foreach (var e in _sceneEmitters)
                    if (e != null) e.enabled = true;
                wereActive = await SmokeTest.WaitFor(() => _sceneEmitters.Count > 0 && _sceneEmitters.TrueForAll(e => e != null && e.Loop != null && e.Loop.IsActive), 3f, _ct);
                foreach (var e in _sceneEmitters)
                    if (e != null && e.Loop != null) loops.Add(e.Loop);
                await Wait(FadeWait);
                var audible = loops.FindAll(l => l.IsAudible); // 静着的（同一条超了上限的那根柱子）退出时没有声音源可淡出，直接停
                var ui = UiManager.Instance;
                var entry = FindObjectOfType<SandboxEntry>();
                GameFlow.ReturnToMainAsync().Forget();
                // 场景退出（SceneEntry.Exit：场景的表里的循环音淡出）以后、旧场景销毁以前，循环音还在、但已经不出声；
                // 只等声源组件自己被销毁时停的话，这一段里它们还在出声
                await SmokeTest.WaitUntil(Tag, () =>
                {
                    if (entry != null && entry.HasExited && audible.Count > 0 && audible.TrueForAll(l => l.IsActive && !l.IsAudible) && loops.TrueForAll(l => !l.IsAudible))
                        fadingBeforeUnload = true;
                    return FindObjectOfType<SandboxEntry>() == null && FindObjectOfType<SceneEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked;
                }, 30f, _ct);
                await NextFrames(3);
            }
            Check(wereActive && fadingBeforeUnload && loops.TrueForAll(l => !l.IsActive) && GameAudio.PlayingCount(SoundPool.Loop) == 0 && GameAudio.PlayingCount(SoundPool.Ambience) == 0,
                $"leaving the scene fades its loops out before the old scene is gone ({fadingBeforeUnload}) and then stops them " +
                $"({loops.Count} loops from the sandbox, all active before {wereActive}, audible loops left {GameAudio.PlayingCount(SoundPool.Loop)})");
        }

        // ---- 小工具 ----

        SoundLoop Loop(string soundName, Vector3 position)
        {
            var loop = GameAudio.PlayLoop(soundName, position, _ct);
            _loops.Add(loop);
            return loop;
        }

        SoundLoop Loop(string soundName)
        {
            var loop = GameAudio.PlayLoop(soundName, _ct);
            _loops.Add(loop);
            return loop;
        }

        void StopLoops()
        {
            foreach (var loop in _loops) loop.Stop(0f);
            _loops.Clear();
        }

        /// <summary>停掉测试放的一次性音效（直接停声音源，和 AudioSmokeTest 一样）。</summary>
        void StopOneShots()
        {
            foreach (var source in FindObjectsOfType<AudioSource>())
                if (GameAudio.OwnsSource(source) && !source.loop && IsTestClip(source.clip)) source.Stop();
        }

        /// <summary>这一条正在响的一次性音效的位置。</summary>
        List<Vector3> PlayingAt(string soundName)
        {
            var positions = new List<Vector3>();
            if (!_clips.TryGetValue(soundName, out var clip)) return positions;
            foreach (var source in FindObjectsOfType<AudioSource>())
                if (GameAudio.OwnsSource(source) && source.isPlaying && !source.loop && source.clip == clip) positions.Add(source.transform.position);
            return positions;
        }

        bool IsTestClip(AudioClip clip) => clip != null && _clips.ContainsValue(clip);

        static bool Throws(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        static bool Near(Vector3 a, Vector3 b) => (a - b).sqrMagnitude <= PositionTolerance * PositionTolerance;

        /// <summary>等到这一帧 GameAudio 挪完听者、排完循环音之后。</summary>
        UniTask AfterAudioTick() => UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate, _ct);

        async UniTask Wait(float seconds)
        {
            await UniTask.Delay(TimeSpan.FromSeconds(seconds), DelayType.Realtime, PlayerLoopTiming.Update, _ct);
            await AfterAudioTick();
        }

        async UniTask NextFrames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.NextFrame(_ct);
        }

        void Check(bool ok, string message)
        {
            _checked++;
            SmokeTest.Check(Tag, ok, message);
        }
    }
}
