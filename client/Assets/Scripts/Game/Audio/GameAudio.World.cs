using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Audio
{
    /// <summary>
    /// GameAudio 里游戏世界的声音：3D 玩法音效、循环音、环境声，还有听者跟着哪个物体走。
    /// 3D 的玩法音效分一次性的和循环的；听者就是听声音的那个位置。见 docs/modules/audio.md。
    /// - **声音源**：每类一个池子（SystemSettings：玩法音效 16、循环 6、环境声 2），常驻物体 [GameAudio] 的子物体各带一个 AudioSource，用到才建、
    ///   建到上限、之后一直复用；跟着物体的每帧抄位置（不挂到物体下面：物体被删时声音不会被掐断）。不做预制体、不往出声的物体上加组件。
    /// - **一次性的 3D**：最远距离以外不放；这一条到上限、或池子满了时停掉最不响的那个（响度 = 音量 × 距离衰减，一样响时停最早的），
    ///   新的比在放的都轻就不放。物体中途没了，停在最后的位置放完。
    /// - **循环的（3D）和环境声**：每帧按响度排，每一条最多"同时最多几个"、每类最多上限个出声，其余静着（不占声音源），靠近了自己接上、
    ///   从该到的位置接着放；正在出声的要被比它响 LoopSwitchMargin 的才换掉（免得来回切），切换时短暂淡入淡出。最远距离以外的静着。
    /// - **听者**：全游戏只有一个（常驻物体的子物体 Listener）。每帧挪到跟随的目标：默认主相机；FollowListener / SoundListenerTarget
    ///   改成跟别的物体（最后登记的生效，撤销或物体没了退回前一个，都没有退回主相机）。位置跟目标、朝向跟主相机（左右和屏幕一致）。
    /// - 时机：UniTask 的 PostLateUpdate（所有 LateUpdate 之后——Cinemachine 写完相机——Unity 更新声音之前），同一帧对得上。
    ///   放一次性的 3D 音效时听者先现挪到跟随的目标（同一帧里目标瞬移了也按新位置算远近、抢占；跟主相机时主相机这一帧可能还没被挪，仍差一帧）。
    /// - 每帧的更新不分配托管内存（冒烟测试量）。
    /// - 多普勒全关（声音源复用时位置一跳会变调，镜头切换时也会）。各平台同一套：WebGL 上 Unity 自己算距离衰减、浏览器只管声像。
    /// </summary>
    public static partial class GameAudio
    {
        /// <summary>循环音的声音源（循环池、环境声池各一组）。</summary>
        internal sealed class LoopSlot
        {
            public AudioSource Source;
            public SoundLoop Owner;
        }

        sealed class ListenerFollow : IDisposable
        {
            public Transform Target;
            public CancellationTokenRegistration LifetimeRegistration;
            public bool Released;

            public void Dispose() => Unfollow(this);
        }

        /// <summary>按"谁更响"排：分数高的在前，一样时先开的在前。</summary>
        sealed class LoopRanking : IComparer<SoundLoop>
        {
            public int Compare(SoundLoop a, SoundLoop b)
            {
                int byScore = b.Score.CompareTo(a.Score);
                return byScore != 0 ? byScore : a.StartedAt.CompareTo(b.StartedAt);
            }
        }

        const float SameLoudness = 1e-4f;

        static readonly List<Voice> SfxVoices = new List<Voice>();
        static readonly List<LoopSlot> LoopSlots = new List<LoopSlot>();
        static readonly List<LoopSlot> AmbienceSlots = new List<LoopSlot>();
        static readonly List<SoundLoop> Loops = new List<SoundLoop>();
        static readonly List<SoundLoop> Ranked = new List<SoundLoop>();
        static readonly Dictionary<SoundTable.Entry, int> PickedPerEntry = new Dictionary<SoundTable.Entry, int>();
        static readonly LoopRanking Ranking = new LoopRanking();
        static readonly List<ListenerFollow> ListenerFollows = new List<ListenerFollow>();

        static Transform _listenerTransform;
        static Transform _listenerAt;
        static bool _listenerOnTarget;
        static bool _loopsPaused;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static bool _devListenerOnCamera;
#endif

        // ---- 听者 ----

        /// <summary>听者现在的位置（每帧在 PostLateUpdate 挪到跟随的目标）。</summary>
        public static Vector3 ListenerPosition => _listenerTransform != null ? _listenerTransform.position : Vector3.zero;

        /// <summary>听者这一帧跟着的物体：登记的目标，或者主相机；都没有时为 null（停在原地）。</summary>
        public static Transform ListenerTarget => _listenerAt;

        /// <summary>听者这一帧实际跟着的是登记的目标（FollowListener / SoundListenerTarget），不是主相机；开发者面板让它只跟主相机时为 false。</summary>
        public static bool IsListenerOnTarget => _listenerOnTarget;

        /// <summary>
        /// 让听者跟着这个物体：位置跟它、朝向跟主相机。有主角的游戏跟主角（挂在头那个高度的子物体上）；俯视、策略这类跟相机看着的地面那一点。
        /// **必须绑定生命周期**，结束时（或返回的凭证 Dispose、物体没了）撤销。几个同时有时最后登记的生效，撤销后退回前一个，都没有时跟主相机。
        /// 不写代码时用组件 SoundListenerTarget（走的是同一个接口）。
        /// </summary>
        public static IDisposable FollowListener(Transform target, CancellationToken lifetime)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (!lifetime.CanBeCanceled)
                throw new ArgumentException("The listener must follow a target with a lifetime (destroyCancellationToken, ...).", nameof(lifetime));
            var follow = new ListenerFollow { Target = target };
            if (lifetime.IsCancellationRequested)
            {
                follow.Released = true;
                return follow;
            }
            ListenerFollows.Add(follow);
            follow.LifetimeRegistration = lifetime.Register(() => Unfollow(follow));
            return follow;
        }

        static void Unfollow(ListenerFollow follow)
        {
            if (follow.Released) return;
            follow.Released = true;
            follow.LifetimeRegistration.Dispose();
            ListenerFollows.Remove(follow);
        }

        /// <summary>登记的目标里最后一个还在的（没了的顺手撤掉）；没有时为 null。</summary>
        static Transform CurrentFollowTarget()
        {
            for (int i = ListenerFollows.Count - 1; i >= 0; i--)
            {
                var follow = ListenerFollows[i];
                if (follow.Target != null) return follow.Target;
                Unfollow(follow);
            }
            return null;
        }

        static void UpdateListener()
        {
            if (_listenerTransform == null) return;
            var camera = Camera.main;
            var target = CurrentFollowTarget();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (_devListenerOnCamera) target = null;
#endif
            var at = target != null ? target : camera != null ? camera.transform : null;
            _listenerAt = at;
            _listenerOnTarget = target != null;
            if (at == null) return; // 没有主相机（切场景的一瞬间）：停在原地。这时只有 2D 的声音在放。
            _listenerTransform.SetPositionAndRotation(at.position, camera != null ? camera.transform.rotation : at.rotation);
        }

        static string DescribeListener()
        {
            string where = _listenerAt == null ? "nothing (stays where it was)"
                : _listenerOnTarget ? $"target '{_listenerAt.name}'" : $"main camera '{_listenerAt.name}'";
            var p = ListenerPosition;
            return $"follows {where} at ({p.x:F1}, {p.y:F1}, {p.z:F1}); {ListenerFollows.Count} target(s) registered"
                   + (ListenerForcedToCamera() ? " (forced to the camera from the developer panel)" : "");
        }

        static bool ListenerForcedToCamera()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            return _devListenerOnCamera;
#else
            return false;
#endif
        }

        // ---- 一次性的 3D 玩法音效 ----

        /// <summary>
        /// 在某个位置放一次玩法音效（3D）。响了返回 true；没响返回 false（原因在 LastSkipReason）：名字空的 / 找不到 / 不是玩法音效（打 [Audio] 错误）、
        /// WebGL 上还没解锁、玩法暂停中、离上一次太近、比最远距离还远、比在放的都轻。
        /// </summary>
        public static bool Play(string soundName, Vector3 position) => PlayAt(soundName, position, null);

        /// <summary>跟着某个物体放一次玩法音效（3D），每帧跟着它的位置；物体中途没了就停在最后的位置放完。其余同 Play(名字, 位置)。</summary>
        public static bool Play(string soundName, Transform follow)
        {
            if (follow == null)
            {
                LastSkipReason = null;
                if (string.IsNullOrEmpty(soundName)) return Skip("no sound name (silent)");
                ReportOnce("nofollow:" + soundName, $"[Audio] '{soundName}' was played on a missing object (null); skipped.");
                return Skip("no object to play on");
            }
            return PlayAt(soundName, follow.position, follow);
        }

        static bool PlayAt(string soundName, Vector3 position, Transform follow)
        {
            LastSkipReason = null;
            if (!Prepare(soundName, Api.Sfx, out var table, out var entry, out var clip)) return false;
            if (!IsUnlocked)
            {
                GameLog.Info($"[Audio] '{soundName}' dropped: browser audio is locked until the first tap.");
                return Skip("audio is locked until the player taps (WebGL)");
            }
            if (GameTime.Scale == 0f) return Skip("gameplay is paused");
            float now = Time.realtimeSinceStartup;
            if (LastPlayed.TryGetValue(entry, out float last) && now - last < entry.MinInterval) return Skip("too soon after the last one");
            EnsureInitialized();
            UpdateListener(); // 听者现在就挪到跟随的目标（本来每帧最后才挪）：这一帧里目标瞬移了也按新位置算远近、抢占
            float loudness = LoudnessAt(entry, position);
            if (loudness <= 0f) return Skip("out of range (farther than its max distance)");

            var voice = TakeSfxVoice(entry, loudness);
            if (voice == null) return Skip("quieter than the sounds already playing");
            LastPlayed[entry] = now;
            Configure3D(voice.Source, entry);
            voice.Source.transform.position = position;
            StartVoice(voice, table, entry, clip, now, WorldPriority);
            voice.Follow = follow;
            return true;
        }

        /// <summary>
        /// 玩法音效的声音源：这一条到上限、或者池子满了时，停掉最不响的那个（一样响时停最早的）；新的比它还轻就不放（返回 null）。
        /// </summary>
        static Voice TakeSfxVoice(SoundTable.Entry entry, float loudness)
        {
            Voice weakestSame = null;
            float weakestSameLoudness = 0f;
            int same = 0;
            foreach (var v in SfxVoices)
            {
                if (v.Entry != entry || !v.IsBusy) continue;
                same++;
                float l = LoudnessAt(v.Entry, v.Source.transform.position);
                if (weakestSame == null || Weaker(l, v.StartedAt, weakestSameLoudness, weakestSame.StartedAt))
                {
                    weakestSame = v;
                    weakestSameLoudness = l;
                }
            }
            if (weakestSame != null && same >= Mathf.Max(1, entry.MaxInstances))
                return loudness < weakestSameLoudness - SameLoudness ? null : Reuse(weakestSame);

            foreach (var v in SfxVoices)
                if (!v.IsBusy) return v;
            if (SfxVoices.Count < MaxVoices(SoundPool.Sfx))
            {
                var voice = new Voice { Source = CreateWorldSource("Sfx " + SfxVoices.Count, true) };
                SfxVoices.Add(voice);
                return voice;
            }
            Voice weakest = null;
            float weakestLoudness = 0f;
            foreach (var v in SfxVoices)
            {
                float l = v.Entry != null ? LoudnessAt(v.Entry, v.Source.transform.position) : 0f;
                if (weakest == null || Weaker(l, v.StartedAt, weakestLoudness, weakest.StartedAt))
                {
                    weakest = v;
                    weakestLoudness = l;
                }
            }
            return loudness < weakestLoudness - SameLoudness ? null : Reuse(weakest);
        }

        /// <summary>a 比 b 更该让出来：更轻，或者一样响但开得更早。</summary>
        static bool Weaker(float loudnessA, float startedA, float loudnessB, float startedB) =>
            loudnessA < loudnessB - SameLoudness || Mathf.Abs(loudnessA - loudnessB) <= SameLoudness && startedA < startedB;

        // ---- 循环音、环境声 ----

        /// <summary>
        /// 放环境声（2D 立体声循环，SoundKind.Ambience），**必须绑定生命周期**，结束时停。返回的句柄能停、淡出、调音量。
        /// 名字找不到、不是环境声时打 [Audio] 错误，返回的句柄 IsActive 为 false。
        /// </summary>
        public static SoundLoop PlayLoop(string soundName, CancellationToken lifetime) => StartLoop(soundName, Api.Ambience, Vector3.zero, null, lifetime);

        /// <summary>在某个位置放循环的玩法音效（3D），**必须绑定生命周期**。位置能用句柄的 Position 挪。其余同环境声的 PlayLoop。</summary>
        public static SoundLoop PlayLoop(string soundName, Vector3 position, CancellationToken lifetime) => StartLoop(soundName, Api.SfxLoop, position, null, lifetime);

        /// <summary>跟着某个物体放循环的玩法音效（3D），**必须绑定生命周期**；物体没了也停。其余同环境声的 PlayLoop。</summary>
        public static SoundLoop PlayLoop(string soundName, Transform follow, CancellationToken lifetime)
        {
            if (follow == null)
            {
                if (!lifetime.CanBeCanceled) throw LifetimeRequired(nameof(lifetime));
                LastSkipReason = null;
                if (!string.IsNullOrEmpty(soundName)) ReportOnce("nofollow:" + soundName, $"[Audio] Loop '{soundName}' was played on a missing object (null); skipped.");
                Skip(string.IsNullOrEmpty(soundName) ? "no sound name (silent)" : "no object to play on");
                return new SoundLoop();
            }
            return StartLoop(soundName, Api.SfxLoop, follow.position, follow, lifetime);
        }

        static ArgumentException LifetimeRequired(string parameter) =>
            new ArgumentException("Loops must be played with a lifetime (destroyCancellationToken, ...).", parameter);

        static SoundLoop StartLoop(string soundName, Api api, Vector3 position, Transform follow, CancellationToken lifetime)
        {
            if (!lifetime.CanBeCanceled) throw LifetimeRequired(nameof(lifetime));
            LastSkipReason = null;
            var loop = new SoundLoop();
            if (lifetime.IsCancellationRequested)
            {
                Skip("the lifetime has already ended");
                return loop;
            }
            if (!Prepare(soundName, api, out var table, out var entry, out var clip)) return loop;
            EnsureInitialized();
            loop.Table = table;
            loop.Entry = entry;
            loop.Clip = clip;
            loop.Spatial = api == Api.SfxLoop;
            loop.Follow = follow;
            loop.Follows = follow != null;
            loop.Pos = position;
            loop.Pitch = PickPitch(entry);
            loop.StartedAt = Time.realtimeSinceStartup;
            loop.Active = true;
            Loops.Add(loop);
            loop.Lifetime = lifetime.Register(() => StopLoop(loop, -1f));
            return loop;
        }

        /// <summary>停掉一个循环音（SoundLoop.Stop）：在出声的淡出后停，静着的马上去掉。</summary>
        internal static void StopLoop(SoundLoop loop, float fadeSeconds)
        {
            if (loop == null || !loop.Active || loop.Stopping) return;
            loop.Lifetime.Dispose();
            float fade = fadeSeconds < 0f ? SystemSettings.Current.LoopFadeSeconds : fadeSeconds;
            // 静着的、不要淡出的、玩法暂停中的（声音源停着，淡出走不动）马上停。
            if (loop.Slot == null || fade <= 0f || loop.Fade <= 0f || GameTime.Scale == 0f)
            {
                ReleaseLoop(loop);
                return;
            }
            loop.Stopping = true;
            loop.StopFadeSpeed = 1f / fade;
        }

        /// <summary>离开场景时（SceneEntry.Exit）：来自这张表的循环音淡出（场景的表随场景卸载，和场景音乐一样）。</summary>
        internal static void StopLoopsFrom(SoundTable table, float fadeSeconds)
        {
            if (table == null) return;
            for (int i = Loops.Count - 1; i >= 0; i--)
                if (i < Loops.Count && Loops[i].Table == table) StopLoop(Loops[i], fadeSeconds);
        }

        /// <summary>撤表时：来自这张表的循环音马上停（声音文件跟着卸载）。</summary>
        static void StopLoopsOf(SoundTable table)
        {
            for (int i = Loops.Count - 1; i >= 0; i--)
            {
                if (i >= Loops.Count) continue;
                var loop = Loops[i];
                if (loop.Table != table) continue;
                loop.Lifetime.Dispose();
                ReleaseLoop(loop);
            }
        }

        /// <summary>循环音彻底停掉：还回声音源、从列表里去掉、句柄 IsActive 变 false。</summary>
        static void ReleaseLoop(SoundLoop loop)
        {
            ReleaseSlot(loop);
            loop.Active = false;
            loop.Stopping = false;
            Loops.Remove(loop);
        }

        /// <summary>循环音静下来：声音源还回池子（句柄还在，靠近了再接上）。</summary>
        static void ReleaseSlot(SoundLoop loop)
        {
            var slot = loop.Slot;
            if (slot == null) return;
            slot.Source.Stop();
            slot.Source.clip = null;
            slot.Owner = null;
            loop.Slot = null;
            loop.FadingOut = false;
            loop.Fade = 0f;
        }

        // ---- 每帧（PostLateUpdate） ----

        /// <summary>
        /// 每帧在所有 LateUpdate 之后、Unity 更新声音之前（GameAudioRunner 挂在 UniTask 的 PostLateUpdate）：听者挪到目标、
        /// 跟着物体的一次性音效抄位置、循环音和环境声排谁出声、淡入淡出、音量。
        /// </summary>
        internal static void LateTick()
        {
            if (_root == null) return;
            UpdateListener();
            foreach (var v in SfxVoices)
            {
                if (ReferenceEquals(v.Follow, null)) continue;
                if (v.Follow != null && v.IsBusy) v.Source.transform.position = v.Follow.position;
                else v.Follow = null;
            }
            TickLoops();
        }

        static void TickLoops()
        {
            float dt = Mathf.Min(Time.unscaledDeltaTime, Time.maximumDeltaTime);
            bool paused = GameTime.Scale == 0f;
            var settings = SystemSettings.Current;

            if (paused != _loopsPaused)
            {
                _loopsPaused = paused;
                foreach (var loop in Loops)
                {
                    if (loop.Slot == null) continue;
                    if (paused) loop.Slot.Source.Pause();
                    else loop.Slot.Source.UnPause();
                }
            }

            // 位置、跟着的物体没了、响度、放到哪了（静着的也往前走，接上时从该到的位置放）。
            for (int i = Loops.Count - 1; i >= 0; i--)
            {
                if (i >= Loops.Count) continue;
                var loop = Loops[i];
                if (loop.Follows)
                {
                    if (loop.Follow == null)
                    {
                        StopLoop(loop, -1f);
                        if (!loop.Active) continue;
                    }
                    else loop.Pos = loop.Follow.position;
                }
                loop.Audibility = loop.Stopping ? 0f : (loop.Spatial ? LoudnessAt(loop.Entry, loop.Pos) : loop.Entry.Volume) * loop.Volume;
                if (!paused && !AudioListener.pause) loop.Elapsed += dt * loop.Pitch;
            }

            if (!paused)
            {
                SelectAudible(true, MaxVoices(SoundPool.Loop), LoopSlots, settings.LoopSwitchMargin);
                SelectAudible(false, MaxVoices(SoundPool.Ambience), AmbienceSlots, settings.LoopSwitchMargin);
            }

            float fadeSeconds = settings.LoopFadeSeconds;
            for (int i = Loops.Count - 1; i >= 0; i--)
            {
                if (i >= Loops.Count) continue;
                var loop = Loops[i];
                var slot = loop.Slot;
                if (slot == null) continue;
                if (!paused)
                {
                    if (loop.Stopping)
                    {
                        loop.Fade -= dt * loop.StopFadeSpeed;
                        if (loop.Fade <= 0f)
                        {
                            ReleaseLoop(loop);
                            continue;
                        }
                    }
                    else if (loop.FadingOut)
                    {
                        loop.Fade = FadeStep(loop.Fade, dt, fadeSeconds, false);
                        if (loop.Fade <= 0f)
                        {
                            ReleaseSlot(loop);
                            continue;
                        }
                    }
                    else if (loop.Fade < 1f) loop.Fade = FadeStep(loop.Fade, dt, fadeSeconds, true);
                }
                slot.Source.volume = loop.Entry.Volume * SoundVolume * loop.Volume * Mathf.Clamp01(loop.Fade);
                if (loop.Spatial) slot.Source.transform.position = loop.Pos;
            }
        }

        /// <summary>淡入（fadeIn）或淡出走 dt 秒；时长 ≤ 0 时直接到头（不乘无穷大：时间增量是 0 的那一帧会得到 NaN，音量从此是 NaN）。</summary>
        static float FadeStep(float fade, float dt, float seconds, bool fadeIn)
        {
            if (!(seconds > 0f)) return fadeIn ? 1f : 0f;
            return Mathf.Clamp01(fade + (fadeIn ? dt : -dt) / seconds);
        }

        /// <summary>
        /// 按 Ranking 排 Ranked：插入排序（一类循环音只有几个到几十个，每帧的先后差不多不变；List.Sort 在 Mono 上每次都把比较方法包成新的委托、分配内存）。
        /// </summary>
        static void SortRanked()
        {
            for (int i = 1; i < Ranked.Count; i++)
            {
                var item = Ranked[i];
                int j = i - 1;
                while (j >= 0 && Ranking.Compare(Ranked[j], item) > 0)
                {
                    Ranked[j + 1] = Ranked[j];
                    j--;
                }
                Ranked[j + 1] = item;
            }
        }

        /// <summary>
        /// 一类循环音里排谁出声：按响度（正在出声的加 margin）排，每一条最多 MaxInstances 个、这一类最多 cap 个；太远的（响度 0）、
        /// WebGL 没解锁时都静着。该出声的拿声音源（池子被淡出中的占满时等下一帧），不该出声的淡出后还回声音源。
        /// </summary>
        static void SelectAudible(bool spatial, int cap, List<LoopSlot> slots, float margin)
        {
            Ranked.Clear();
            foreach (var loop in Loops)
            {
                if (loop.Spatial != spatial) continue;
                loop.Wanted = false;
                if (!loop.Active || loop.Stopping || loop.Audibility <= 0f) continue;
                bool audible = loop.Slot != null && !loop.FadingOut;
                loop.Score = loop.Audibility * (audible ? 1f + margin : 1f);
                Ranked.Add(loop);
            }
            if (IsUnlocked && Ranked.Count > 0)
            {
                SortRanked();
                PickedPerEntry.Clear();
                int picked = 0;
                foreach (var loop in Ranked)
                {
                    if (picked >= cap) break;
                    PickedPerEntry.TryGetValue(loop.Entry, out int sameEntry);
                    if (sameEntry >= Mathf.Max(1, loop.Entry.MaxInstances)) continue;
                    PickedPerEntry[loop.Entry] = sameEntry + 1;
                    picked++;
                    loop.Wanted = true;
                }
            }
            for (int i = Loops.Count - 1; i >= 0; i--)
            {
                if (i >= Loops.Count) continue;
                var loop = Loops[i];
                if (loop.Spatial != spatial || !loop.Active || loop.Stopping) continue;
                if (loop.Wanted)
                {
                    if (loop.Slot == null) TryAcquireSlot(loop, slots, cap);
                    else loop.FadingOut = false;
                }
                else if (loop.Slot != null) loop.FadingOut = true;
            }
        }

        static void TryAcquireSlot(SoundLoop loop, List<LoopSlot> slots, int cap)
        {
            LoopSlot free = null;
            foreach (var slot in slots)
                if (slot.Owner == null)
                {
                    free = slot;
                    break;
                }
            if (free == null)
            {
                if (slots.Count >= cap) return; // 淡出中的还占着：下一帧再来
                bool spatial = slots == LoopSlots;
                free = new LoopSlot { Source = CreateWorldSource((spatial ? "Loop " : "Ambience ") + slots.Count, spatial) };
                slots.Add(free);
            }
            free.Owner = loop;
            loop.Slot = free;
            loop.FadingOut = false;
            var source = free.Source;
            if (loop.Spatial)
            {
                Configure3D(source, loop.Entry);
                source.transform.position = loop.Pos;
            }
            source.clip = loop.Clip;
            source.loop = true;
            source.pitch = loop.Pitch;
            source.priority = loop.Spatial ? WorldPriority : AmbiencePriority;
            // 刚开的直接从头出声（声音文件自己的开头）；静着又接上的（含一开始就太远、后来才走近的）从该到的位置淡入，免得"咔"一下。
            float fadeSeconds = SystemSettings.Current.LoopFadeSeconds;
            bool fresh = !loop.EverAudible && Time.realtimeSinceStartup - loop.StartedAt <= fadeSeconds;
            loop.EverAudible = true;
            if (fresh) loop.Elapsed = 0f;
            loop.Fade = fresh ? 1f : 0f;
            source.volume = loop.Entry.Volume * SoundVolume * loop.Volume * loop.Fade;
            source.Play();
            float length = loop.Clip.length;
            if (!fresh && length > 0f) source.time = loop.Elapsed % length;
        }

        // ---- 共用 ----

        /// <summary>
        /// 一条玩法音效在这个位置、按现在的听者有多响（音效表里的音量 × 距离衰减，0–1；不含玩家的音效音量）。最远距离以外是 0。
        /// 不是玩法音效的（2D）是它的音量。名字找不到是 0。测试、排查用，玩法也可以拿来判断"听不听得到"。听者先现挪到跟随的目标（和 Play 一样）。
        /// </summary>
        public static float Loudness(string soundName, Vector3 position)
        {
            if (!Resolve(soundName, out _, out var entry)) return 0f;
            if (entry.Kind != SoundKind.Sfx) return entry.Volume;
            UpdateListener();
            return LoudnessAt(entry, position);
        }

        /// <summary>最近、最远距离的设置是对的（最近 > 0、最远 > 最近）。不对的登记时报过错，按"不衰减"处理（判断和声音源两边一致）。</summary>
        static bool HasValidDistances(SoundTable.Entry entry) => entry.MinDistance > 0f && entry.MaxDistance > entry.MinDistance;

        static float LoudnessAt(SoundTable.Entry entry, Vector3 position)
        {
            float min = entry.MinDistance, max = entry.MaxDistance;
            if (!HasValidDistances(entry)) return entry.Volume; // 设置不对（登记时报过错）：不衰减
            float distance = Vector3.Distance(position, ListenerPosition);
            if (distance > max) return 0f;
            if (distance <= min) return entry.Volume;
            float gain = entry.Rolloff == SoundRolloff.Linear ? 1f - (distance - min) / (max - min) : min / distance;
            return entry.Volume * gain;
        }

        static void Configure3D(AudioSource source, SoundTable.Entry entry)
        {
            if (!HasValidDistances(entry))
            {
                // 设置不对：和 LoudnessAt 一样不衰减——对数衰减、最近 = 最远时，Unity 在最近以内是满音量、最远以外不再衰减，哪儿都是满音量
                source.rolloffMode = AudioRolloffMode.Logarithmic;
                SetDistances(source, 1f, 1f);
                return;
            }
            source.rolloffMode = entry.Rolloff == SoundRolloff.Linear ? AudioRolloffMode.Linear : AudioRolloffMode.Logarithmic;
            SetDistances(source, entry.MinDistance, entry.MaxDistance);
        }

        /// <summary>先把最远放大、再设最近、最后设最远：每一步都是最近 ≤ 最远（不依赖 Unity 怎么处理反过来的值）。</summary>
        static void SetDistances(AudioSource source, float min, float max)
        {
            source.maxDistance = Mathf.Max(source.maxDistance, max);
            source.minDistance = min;
            source.maxDistance = max;
        }

        /// <summary>游戏世界的声音源：常驻物体的子物体（3D 的要有自己的位置）。多普勒、扩散都关。</summary>
        static AudioSource CreateWorldSource(string name, bool spatial)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_root.transform, false);
            var source = go.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.spatialBlend = spatial ? 1f : 0f;
            source.dopplerLevel = 0f;
            source.spread = 0f;
            return source;
        }

        static string DescribeLoops()
        {
            var sb = new StringBuilder();
            foreach (bool spatial in new[] { true, false })
            {
                int active = 0;
                var audible = new List<string>();
                foreach (var loop in Loops)
                {
                    if (loop.Spatial != spatial) continue;
                    active++;
                    if (loop.IsAudible) audible.Add(loop.Entry.Name);
                }
                var pool = spatial ? SoundPool.Loop : SoundPool.Ambience;
                sb.Append(spatial ? "Loops (3D): " : "Ambience (2D): ")
                    .Append($"{active} active, {audible.Count} audible / {VoiceCount(pool)} created / max {MaxVoices(pool)}")
                    .Append(audible.Count > 0 ? ": " + string.Join(", ", audible) : "");
                if (spatial) sb.AppendLine();
            }
            return sb.ToString();
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>开发者面板：让听者先不跟登记的目标、只跟主相机（对比听感用，不影响登记）。</summary>
        public static bool DevListenerOnCamera
        {
            get => _devListenerOnCamera;
            set => _devListenerOnCamera = value;
        }

        /// <summary>测试用：马上跑一遍每帧的更新（听者、跟着物体的音效、循环音的排名和淡入淡出），量它分配不分配内存。</summary>
        public static void DevRunLateTick() => LateTick();
#endif

        static void ResetWorld()
        {
            SfxVoices.Clear();
            LoopSlots.Clear();
            AmbienceSlots.Clear();
            Loops.Clear();
            Ranked.Clear();
            PickedPerEntry.Clear();
            ListenerFollows.Clear();
            _listenerTransform = null;
            _listenerAt = null;
            _listenerOnTarget = false;
            _loopsPaused = false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            _devListenerOnCamera = false;
#endif
        }
    }
}
