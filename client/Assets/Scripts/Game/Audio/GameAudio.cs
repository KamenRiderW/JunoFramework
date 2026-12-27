using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace JunoFramework.Game.Audio
{
    /// <summary>声音源的池子（每类声音各一个，上限在 SystemSettings）。给测试、开发者面板读。</summary>
    public enum SoundPool
    {
        /// <summary>界面音效（2D，一次性）。</summary>
        Ui,

        /// <summary>玩法音效（3D，一次性）。</summary>
        Sfx,

        /// <summary>循环的玩法音效（3D）。</summary>
        Loop,

        /// <summary>环境声（2D 立体声循环）。</summary>
        Ambience,
    }

    /// <summary>
    /// 声音的统一入口：界面音效、玩法音效、循环音、环境声和音乐都经它放，音量也在这里管。
    /// 3D 音效、循环音、环境声、听者是第 19 项，在 GameAudio.World.cs。**业务代码不直接用 AudioSource / AudioListener**，
    /// 都通过这里：出包前的代码检查（CodeRules 第 6 条）拦下直接加声音组件、写 AudioListener.volume / pause、PlayClipAtPoint 的地方；场景、预制体里
    /// 不能放 AudioListener、AudioSource（声音规矩；场景里放声源用 SoundEmitter）；运行时发现多出来的 AudioListener 关掉并打 [Audio] 警告。
    /// 绕过入口的声音不受音量设置管，WebGL 上还会在解锁时一起响。
    /// - 四类声音（SoundKind），**2D 只给界面，游戏世界里的声音一律 3D**：界面音效 Play(名字)；玩法音效 Play(名字, 位置 / 物体)、
    ///   循环的 PlayLoop(名字, 位置 / 物体, 生命周期)；环境声 PlayLoop(名字, 生命周期)；音乐 PlayMusic(名字)（交叉淡入淡出，同一首不重来）、StopMusic。
    ///   类别和接口对不上的打一次 [Audio] 错误、不放。名字在音效表（SoundTable）里：全局表第一次进场景前加载、常驻（SceneLoader 调 EnsureGlobalTableAsync）；
    ///   场景自己的表由场景入口（SceneEntry）登记、场景销毁时撤掉；Register 可以登记别的表。找不到名字打 [Audio] 错误（每个名字只打一次）、跳过（本地配置类失败）。
    /// - 音量：MusicVolume、SoundVolume（0–1，界面、玩法音效和环境声共用"音效"）。存 PlayerPrefs（玩家存档，改了半秒后存盘），启动时读回；
    ///   没存过时用 SystemSettings 里的默认值。玩家看得到的滑条放在以后的设置界面。
    /// - 同时响的声音：每类自己一个声音源池子（用到才建、建到上限、之后一直复用；上限在 SystemSettings），互不影响。每一条有"同时最多几个"和"最短间隔"。
    ///   界面音效超了停掉最早的；3D 的规则在 GameAudio.World.cs。
    /// - WebGL：浏览器要玩家先点一下才出声（Unity 在按下时恢复浏览器的音频）。在那之前（IsUnlocked 为 false）一次性的音效直接不播（不排队，
    ///   免得点第一下时一起响），音乐、循环音等解锁后再开始；玩家按下以后（音频马上就恢复）照常播，所以点第一下的那个按钮音效听得到。其他平台总是解锁的。
    /// - 暂停：玩法暂停（GameTime 暂停）时玩法音效（一次性、循环）和环境声跟着停、恢复后接着放，界面音效和音乐照常；游戏停住时（手机切后台；
    ///   桌面、WebGL 失去焦点并且没开 Run In Background）全部静音，回来接着放。各平台同一套，平台差异在这里处理。
    /// 在第一个场景加载之前就生效（BeforeSceneLoad），常驻物体 [GameAudio] 上有唯一的 AudioListener（子物体 Listener，每帧挪到主相机或跟随的目标）
    /// 和所有声音源。开发者面板的 "Audio" 显示 Describe()。仅限主线程。
    /// </summary>
    public static partial class GameAudio
    {
        /// <summary>玩家存档里音量的 key。</summary>
        public const string MusicVolumeKey = "JunoFramework.Audio.MusicVolume";

        public const string SoundVolumeKey = "JunoFramework.Audio.SoundVolume";

        const float SaveDelaySeconds = 0.5f;

        /// <summary>音乐的声音源个数：两条轨，交叉淡入淡出用（SystemSettings 的 Inspector 算声音源总数时用）。</summary>
        public const int MusicTrackCount = 2;

        // Unity 的优先级（0 最高）：同时发声的超过项目设置的 Real Voices 时，Unity 先掐掉优先级低的。音乐、界面、环境声、3D 依次往后。
        const int MusicPriority = 0;
        const int UiPriority = 64;
        const int AmbiencePriority = 96;
        const int WorldPriority = 128;

        /// <summary>一个一次性音效的声音源（界面音效的在常驻物体上，玩法音效的各占一个子物体）。</summary>
        sealed class Voice
        {
            public AudioSource Source;
            public SoundTable Table;
            public SoundTable.Entry Entry;
            public float StartedAt;
            public bool PausedByGame;
            public Transform Follow; // 3D：跟着的物体（没了就停在最后的位置放完）

            public bool IsBusy => Source.isPlaying || PausedByGame;

            public void Clear()
            {
                Table = null;
                Entry = null;
                Follow = null;
                PausedByGame = false;
            }
        }

        sealed class Track
        {
            public AudioSource Source;
            public SoundTable Table;
            public SoundTable.Entry Entry;
            public float Fade;
            public float FadeSpeed; // 每秒变化多少（正数淡入、负数淡出）
            public bool Stopping;
        }

        sealed class Registration : IDisposable
        {
            public SoundTable Table;
            public SoundTable.Entry[] Entries; // 登记时的条目：撤掉时清 LastPlayed 用（那时表本身可能已经随场景卸载）
            public CancellationTokenRegistration LifetimeRegistration;
            public bool Released;

            public void Dispose() => Unregister(this);
        }

        /// <summary>播放接口：决定这次要的是哪一类声音（类别和接口对不上时报错）。</summary>
        enum Api
        {
            Ui,
            Sfx,
            SfxLoop,
            Ambience,
        }

        static readonly List<Registration> Tables = new List<Registration>();
        static readonly List<Voice> UiVoices = new List<Voice>();
        static readonly Dictionary<SoundTable.Entry, float> LastPlayed = new Dictionary<SoundTable.Entry, float>();
        static readonly HashSet<string> Reported = new HashSet<string>();

        static GameObject _root;
        static AudioListener _listener;
        static Track _trackA, _trackB, _current;
        static string _pendingMusic;
        static float _pendingFade;
        static float? _musicVolume, _soundVolume;
        static bool _saveDirty;
        static float _saveAt;
        static bool _gamePaused, _appPaused, _appUnfocused;
        static AssetScope _globalScope;
        static Registration _global;
        static bool _initialized;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static bool _devLocked;
#endif

        // ---- 音量 ----

        /// <summary>音乐音量（0–1）。改了马上生效，半秒后存进玩家存档。</summary>
        public static float MusicVolume
        {
            get => _musicVolume ?? SystemSettings.Current.DefaultMusicVolume;
            set => SetVolume(ref _musicVolume, value);
        }

        /// <summary>音效音量（0–1，界面音效、玩法音效、环境声共用）。</summary>
        public static float SoundVolume
        {
            get => _soundVolume ?? SystemSettings.Current.DefaultSoundVolume;
            set => SetVolume(ref _soundVolume, value);
        }

        // ---- 状态（开发者面板、测试读） ----

        /// <summary>能出声了：WebGL 上浏览器的音频已经恢复，或者玩家已经按过一下（马上就会恢复）；其他平台总是 true。</summary>
        public static bool IsUnlocked
        {
            get
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if (_devLocked) return false;
#endif
#if UNITY_WEBGL && !UNITY_EDITOR
                return JunoFrameworkAudio_CanPlay() != 0;
#else
                return true;
#endif
            }
        }

        /// <summary>正在放（或者等解锁后要放）的音乐的名字；没有时为 null。淡出中的那首不算。</summary>
        public static string CurrentMusic => _pendingMusic ?? (_current != null && !_current.Stopping ? _current.Entry.Name : null);

        /// <summary>音乐在等解锁（WebGL 上玩家还没点过）。</summary>
        public static bool IsMusicPending => _pendingMusic != null;

        /// <summary>当前那首音乐的淡入程度（0–1）；没有音乐时为 0。</summary>
        public static float MusicFade => _current != null && !_current.Stopping ? _current.Fade : 0f;

        /// <summary>上一次 Play / PlayLoop 没响的原因（响了为 null）。测试和排查用。</summary>
        public static string LastSkipReason { get; private set; }

        /// <summary>这个池子已经建了几个声音源（按需建，不超过 MaxVoices）。</summary>
        public static int VoiceCount(SoundPool pool)
        {
            switch (pool)
            {
                case SoundPool.Ui: return UiVoices.Count;
                case SoundPool.Sfx: return SfxVoices.Count;
                case SoundPool.Loop: return LoopSlots.Count;
                default: return AmbienceSlots.Count;
            }
        }

        /// <summary>这个池子最多几个声音源（SystemSettings）。</summary>
        public static int MaxVoices(SoundPool pool)
        {
            var settings = SystemSettings.Current;
            switch (pool)
            {
                case SoundPool.Ui: return Mathf.Max(1, settings.UiVoices);
                case SoundPool.Sfx: return Mathf.Max(1, settings.SfxVoices);
                case SoundPool.Loop: return Mathf.Max(1, settings.LoopVoices);
                default: return Mathf.Max(1, settings.AmbienceVoices);
            }
        }

        /// <summary>这个池子正在响的个数（一次性的含玩法暂停中的；循环的不算淡出中的）。</summary>
        public static int PlayingCount(SoundPool pool)
        {
            int count = 0;
            switch (pool)
            {
                case SoundPool.Ui:
                    foreach (var v in UiVoices)
                        if (v.IsBusy && v.Entry != null) count++;
                    break;
                case SoundPool.Sfx:
                    foreach (var v in SfxVoices)
                        if (v.IsBusy && v.Entry != null) count++;
                    break;
                default:
                    foreach (var slot in pool == SoundPool.Loop ? LoopSlots : AmbienceSlots)
                        if (slot.Owner != null && slot.Owner.IsAudible) count++;
                    break;
            }
            return count;
        }

        /// <summary>唯一的 AudioListener（常驻物体的子物体 Listener 上）。</summary>
        public static AudioListener Listener => _listener;

        /// <summary>这个声音源是不是 GameAudio 自己的（常驻物体和它的子物体上的）。测试查"场景里没有别的声音源"用。</summary>
        public static bool OwnsSource(AudioSource source) =>
            source != null && _root != null && (source.gameObject == _root || source.transform.parent == _root.transform);

        /// <summary>正在响的音乐轨有几条（交叉淡入淡出时短暂是 2）。测试用。</summary>
        public static int PlayingMusicTracks =>
            (_trackA != null && _trackA.Entry != null && _trackA.Source.isPlaying ? 1 : 0) + (_trackB != null && _trackB.Entry != null && _trackB.Source.isPlaying ? 1 : 0);

        /// <summary>全局音效表加载好了没有。</summary>
        public static bool HasGlobalTable => _global != null && !_global.Released;

        /// <summary>这个名字现在正在响的一次性音效个数（界面、玩法音效，含玩法暂停中的）。循环的看 SoundLoop。</summary>
        public static int CountPlaying(string soundName)
        {
            int count = 0;
            foreach (var v in UiVoices)
                if (v.IsBusy && v.Entry != null && v.Entry.Name == soundName) count++;
            foreach (var v in SfxVoices)
                if (v.IsBusy && v.Entry != null && v.Entry.Name == soundName) count++;
            return count;
        }

        /// <summary>这个名字最近开始响的那个一次性音效的声音源（含玩法暂停中的）；没有时为 null。测试和排查用，不要拿来改。</summary>
        public static AudioSource NewestVoice(string soundName)
        {
            Voice newest = null;
            foreach (var list in new[] { UiVoices, SfxVoices })
                foreach (var v in list)
                    if (v.IsBusy && v.Entry != null && v.Entry.Name == soundName && (newest == null || v.StartedAt >= newest.StartedAt)) newest = v;
            return newest?.Source;
        }

        /// <summary>这个名字有没有因为玩法暂停而停着的一次性音效。</summary>
        public static bool IsPausedByGame(string soundName)
        {
            foreach (var v in SfxVoices)
                if (v.PausedByGame && v.Entry != null && v.Entry.Name == soundName) return true;
            return false;
        }

        /// <summary>当前那首音乐的声音源（淡出中的不算）；没有时为 null。测试和排查用。</summary>
        public static AudioSource MusicSource => _current != null && !_current.Stopping && _current.Entry != null ? _current.Source : null;

        /// <summary>有没有音乐在响（含淡出中的）。</summary>
        public static bool IsAnyMusicPlaying => PlayingMusicTracks > 0;

        /// <summary>登记过的表里有没有这个名字。</summary>
        public static bool Contains(string soundName) => Resolve(soundName, out _, out _);

        /// <summary>这个名字是哪一类（登记过的表里找不到时为 null）。</summary>
        public static SoundKind? KindOf(string soundName) => Resolve(soundName, out _, out var entry) ? entry.Kind : (SoundKind?)null;

        // ---- 播放：界面音效、音乐 ----

        /// <summary>
        /// 播放界面音效（2D）。响了返回 true；没响返回 false（原因在 LastSkipReason）：名字是空的（不出声）、找不到（打 [Audio] 错误）、
        /// 不是界面音效（打 [Audio] 错误：玩法音效要给位置，环境声用 PlayLoop，音乐用 PlayMusic）、WebGL 上还没解锁、离上一次太近。
        /// </summary>
        public static bool Play(string soundName)
        {
            LastSkipReason = null;
            if (!Prepare(soundName, Api.Ui, out var table, out var entry, out var clip)) return false;
            if (!IsUnlocked)
            {
                GameLog.Info($"[Audio] '{soundName}' dropped: browser audio is locked until the first tap.");
                return Skip("audio is locked until the player taps (WebGL)");
            }
            float now = Time.realtimeSinceStartup;
            if (LastPlayed.TryGetValue(entry, out float last) && now - last < entry.MinInterval) return Skip("too soon after the last one");

            EnsureInitialized();
            var voice = TakeUiVoice(entry);
            LastPlayed[entry] = now;
            StartVoice(voice, table, entry, clip, now, UiPriority);
            return true;
        }

        /// <summary>
        /// 换音乐：和正在放的交叉淡入淡出（fadeSeconds &lt; 0 用 SystemSettings 的默认时长，0 立刻换）；同一首正在放时什么都不做。
        /// 名字为空等于 StopMusic。WebGL 上还没解锁时记下来，解锁后从头开始。
        /// </summary>
        public static void PlayMusic(string soundName, float fadeSeconds = -1f)
        {
            if (string.IsNullOrEmpty(soundName))
            {
                StopMusic(fadeSeconds);
                return;
            }
            if (!Resolve(soundName, out var table, out var entry))
            {
                ReportOnce("missing:" + soundName, $"[Audio] Music '{soundName}' was not found in any sound table ({TableNames()}).");
                return;
            }
            if (entry.Kind != SoundKind.Music)
            {
                ReportOnce("notmusic:" + soundName, $"[Audio] '{soundName}' is not music ({entry.Kind}); use GameAudio.Play / PlayLoop.");
                return;
            }
            if (entry.Clips == null || entry.Clips.Length == 0 || entry.Clips[0] == null)
            {
                ReportOnce("clip:" + soundName, $"[Audio] Music '{soundName}' in {table.name} has no audio clip.");
                return;
            }
            float fade = fadeSeconds < 0f ? SystemSettings.Current.MusicFadeSeconds : fadeSeconds;
            if (!IsUnlocked)
            {
                if (_pendingMusic != soundName) GameLog.Info($"[Audio] Music '{soundName}' waits for the first tap (browser audio is locked).");
                _pendingMusic = soundName;
                _pendingFade = fade;
                return;
            }
            _pendingMusic = null;
            EnsureInitialized();
            if (_current != null && _current.Entry == entry)
            {
                // 正在放的就是这首：什么都不做；刚开始淡出（StopMusic 之后马上又要）的掉头淡入，不从头开始、不在另一条轨上再放一份。
                if (_current.Stopping) TurnAround(_current, fade);
                return;
            }

            var other = _current == _trackA ? _trackB : _trackA;
            if (other.Entry == entry && other.Source.isPlaying)
            {
                // 刚换走的那首还在淡出：掉头淡入，不从头开始。
                FadeOut(_current, fade);
                TurnAround(other, fade);
                _current = other;
                return;
            }
            StopTrack(other);
            FadeOut(_current, fade);
            other.Table = table;
            other.Entry = entry;
            other.Stopping = false;
            other.Fade = fade > 0f ? 0f : 1f;
            other.FadeSpeed = fade > 0f ? 1f / fade : 0f;
            other.Source.clip = entry.Clips[0];
            other.Source.loop = true;
            other.Source.pitch = 1f;
            ApplyTrackVolume(other);
            other.Source.Play();
            _current = other;
        }

        /// <summary>停掉音乐（fadeSeconds &lt; 0 用默认时长淡出，0 立刻停）。等解锁的音乐也一起取消。</summary>
        public static void StopMusic(float fadeSeconds = -1f)
        {
            _pendingMusic = null;
            if (_current == null) return;
            FadeOut(_current, fadeSeconds < 0f ? SystemSettings.Current.MusicFadeSeconds : fadeSeconds);
        }

        /// <summary>正在放的音乐来自这张表时淡出（场景离开前调：场景的表随场景卸载，等不到下一个场景再换）。</summary>
        internal static void StopMusicFrom(SoundTable table, float fadeSeconds)
        {
            if (table == null) return;
            if (_pendingMusic != null && Resolve(_pendingMusic, out var pendingTable, out _) && pendingTable == table) _pendingMusic = null;
            if (_current != null && !_current.Stopping && _current.Table == table) FadeOut(_current, fadeSeconds);
        }

        // ---- 音效表 ----

        /// <summary>
        /// 登记一张音效表（场景入口登记自己的表时用；测试也用）。lifetime 必须能取消，结束时自动撤销；返回的凭证 Dispose 也撤销。
        /// 撤销时停掉还在用这张表里声音的声音源、循环音和音乐。名字和已登记的重复时打 [Audio] 错误，先登记的生效。
        /// </summary>
        public static IDisposable Register(SoundTable table, CancellationToken lifetime)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            if (!lifetime.CanBeCanceled)
                throw new ArgumentException("Sound tables must be registered with a lifetime (destroyCancellationToken, AssetScope.Token, ...).", nameof(lifetime));
            var registration = new Registration { Table = table, Entries = new List<SoundTable.Entry>(table.Entries).ToArray() };
            if (lifetime.IsCancellationRequested)
            {
                registration.Released = true;
                return registration;
            }
            ValidateOnRegister(table);
            Tables.Add(registration);
            registration.LifetimeRegistration = lifetime.Register(() => Unregister(registration));
            return registration;
        }

        /// <summary>
        /// 全局音效表（key 由调用方传，Common 分组）：第一次进场景前由 SceneLoader 调，加载进自己的常驻作用域、登记在最前面。
        /// 已经加载过时什么都不做；失败打 [Audio] 错误、这次没有全局的声音（下一次切场景再试）。
        /// </summary>
        internal static async UniTask EnsureGlobalTableAsync(IAssetManager assets, string key)
        {
            if (HasGlobalTable || assets == null) return;
            try
            {
                _globalScope ??= assets.CreateScope("Audio");
                var table = await _globalScope.LoadAsync<SoundTable>(key, _globalScope.Token);
                if (table == null || HasGlobalTable) return;
                var registration = (Registration)Register(table, _globalScope.Token);
                if (registration.Released) return;
                Tables.Remove(registration);
                Tables.Insert(0, registration);
                _global = registration;
                GameLog.Info($"[Audio] Global sound table '{key}' loaded: {table.Entries.Count} sound(s).");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                GameLog.Error($"[Audio] Could not load the global sound table '{key}': {e.Message}. Sounds from it will be silent.");
            }
        }

        // ---- 开发者面板 ----

        /// <summary>开发者面板显示的说明：音量、解锁、暂停、音乐、听者、每个池子正在响的声音、登记的表。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Volume: music {MusicVolume:P0}{(_musicVolume.HasValue ? "" : " (default)")}, sound {SoundVolume:P0}{(_soundVolume.HasValue ? "" : " (default)")}");
            sb.AppendLine($"Unlocked: {IsUnlocked}; gameplay paused: {GameTime.Scale == 0f}; muted while the game is stopped: {AudioListener.pause}");
            string music = _current != null && _current.Entry != null && _current.Source.isPlaying
                ? $"{_current.Entry.Name}{(_current.Stopping ? " (fading out)" : "")} fade {_current.Fade:P0}" : "none";
            if (_pendingMusic != null) music += $", '{_pendingMusic}' waits for the first tap";
            sb.AppendLine("Music: " + music);
            sb.AppendLine("Listener: " + DescribeListener());
            sb.AppendLine(DescribeVoices("UI sounds (2D)", UiVoices, SoundPool.Ui));
            sb.AppendLine(DescribeVoices("Gameplay sounds (3D)", SfxVoices, SoundPool.Sfx));
            sb.AppendLine(DescribeLoops());
            sb.AppendLine("Tables: " + TableNames());
            if (LastSkipReason != null) sb.AppendLine("Last skipped: " + LastSkipReason);
            return sb.ToString().TrimEnd();
        }

        static string DescribeVoices(string title, List<Voice> voices, SoundPool pool)
        {
            var playing = new List<string>();
            foreach (var v in voices)
                if (v.IsBusy && v.Entry != null) playing.Add(v.PausedByGame ? v.Entry.Name + " (paused)" : v.Entry.Name);
            return $"{title}: {playing.Count} playing / {voices.Count} created / max {MaxVoices(pool)}{(playing.Count > 0 ? ": " + string.Join(", ", playing) : "")}";
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试用：模拟 WebGL 上"还没解锁"（所有平台都能测解锁前的处理）。</summary>
        public static void DevSimulateLocked(bool locked) => _devLocked = locked;

        /// <summary>测试用：忘掉"已经报过的错"，让同一个名字的错误再打一次。</summary>
        public static void DevResetReported() => Reported.Clear();

        /// <summary>测试用：模拟游戏停住（切后台 / 失去焦点）和回来。</summary>
        public static void DevSimulateAppPaused(bool paused) => SetAppPaused(paused);

        /// <summary>测试用：忘掉玩家调过的音量（删掉存档里的两项，回到 SystemSettings 的默认值）。测试前没存过音量时，测完用它还原。</summary>
        public static void DevForgetVolumes()
        {
            _musicVolume = _soundVolume = null;
            _saveDirty = false;
            PlayerPrefs.DeleteKey(MusicVolumeKey);
            PlayerPrefs.DeleteKey(SoundVolumeKey);
            PlayerPrefs.Save();
            ApplySoundVolume();
            ApplyTrackVolume(_trackA);
            ApplyTrackVolume(_trackB);
        }

        static readonly List<AudioSource> DevSources = new List<AudioSource>();

        /// <summary>
        /// 测试用（声音的测量和试听）：不经音效表直接放一个声音，返回放它的声音源（只读着用）。音量按参数、不跟音乐 / 音效音量走；
        /// 声音源在 GameAudio 的常驻物体上另开（不占各类的池子），没在放的复用。从 time 秒开始放（测试听时切换候选接着同一个位置放）。
        /// </summary>
        public static AudioSource DevPlayClip(AudioClip clip, bool loop, float volume = 1f, float time = 0f)
        {
            if (clip == null) throw new ArgumentNullException(nameof(clip));
            EnsureInitialized();
            AudioSource source = null;
            foreach (var s in DevSources)
                if (s != null && !s.isPlaying)
                {
                    source = s;
                    break;
                }
            if (source == null)
            {
                source = _root.AddComponent<AudioSource>();
                source.playOnAwake = false;
                source.spatialBlend = 0f;
                DevSources.Add(source);
            }
            source.clip = clip;
            source.loop = loop;
            source.volume = volume;
            source.Play();
            if (time > 0f && time < clip.length) source.time = time;
            return source;
        }

        /// <summary>测试用：停掉 DevPlayClip 放的所有声音（声音源留着复用，clip 清掉，好让测试释放资源）。</summary>
        public static void DevStopClips()
        {
            foreach (var s in DevSources)
            {
                if (s == null) continue;
                s.Stop();
                s.clip = null;
            }
        }
#endif

        // ---- 运行器调用 ----

        /// <summary>每帧（运行器的 Update）：音乐的淡入淡出、等解锁的音乐、玩法暂停时停玩法音效、音量存盘。听者、3D 和循环音在 LateTick。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：GameAudioRunner.Update 每帧调；TickTrack 的淡入淡出、暂停切换在稳态每帧执行，是声音系统的每帧入口之一。
        /// 调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；没有逐方法基线（Audio3DSmokeTest 的“不分配”量的是 LateTick 的听者/3D/循环音，Tick 稳态只有音量数学；还没加 Tick 的 0 字节检查）。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（PlayMusic、GameLog、音频属性自己的分配另算）。
        /// 复查条件：改 Tick 的每帧工作，或性能巡检里主场景静置的周期分配来源指向声音时，先量并考虑加冒烟检查。
        /// </remarks>
        [AllocCritical]
        internal static void Tick()
        {
            float dt = Time.unscaledDeltaTime;
            TickTrack(_trackA, dt);
            TickTrack(_trackB, dt);

            if (_pendingMusic != null && IsUnlocked)
            {
                GameLog.Info($"[Audio] Audio unlocked; starting music '{_pendingMusic}'.");
                PlayMusic(_pendingMusic, _pendingFade);
            }

            bool paused = GameTime.Scale == 0f;
            if (paused != _gamePaused)
            {
                _gamePaused = paused;
                foreach (var v in SfxVoices)
                {
                    if (v.Entry == null) continue;
                    if (paused && v.Source.isPlaying)
                    {
                        v.Source.Pause();
                        v.PausedByGame = true;
                    }
                    else if (!paused && v.PausedByGame)
                    {
                        v.Source.UnPause();
                        v.PausedByGame = false;
                    }
                }
            }

            if (_saveDirty && Time.realtimeSinceStartup >= _saveAt) SaveVolumes();
        }

        internal static void SetAppPaused(bool paused)
        {
            _appPaused = paused;
            ApplyListenerPause();
            if (paused && _saveDirty) SaveVolumes();
        }

        internal static void SetAppFocus(bool focus)
        {
            _appUnfocused = !focus;
            ApplyListenerPause();
        }

        internal static void OnQuit()
        {
            if (_saveDirty) SaveVolumes();
        }

        // ---- 内部 ----

        static void ApplyListenerPause()
        {
            // 游戏停住时静音：手机切后台；桌面、WebGL 失去焦点并且没开 Run In Background（这时 Unity 停止更新）。
            // 手机上失去焦点（弹出输入法、下拉通知栏）游戏照常跑，不静音。
            bool stopped = _appPaused || _appUnfocused && !GameTime.IsNativeMobile && !Application.runInBackground;
            AudioListener.pause = stopped;
        }

        static bool Skip(string reason)
        {
            LastSkipReason = reason;
            return false;
        }

        static void ReportOnce(string id, string message)
        {
            if (Reported.Add(id)) GameLog.Error(message);
        }

        /// <summary>播放前的共同检查：名字、找得到、类别和接口对得上、有声音文件。不通过时报错（只一次）、记下原因、返回 false。</summary>
        static bool Prepare(string soundName, Api api, out SoundTable table, out SoundTable.Entry entry, out AudioClip clip)
        {
            clip = null;
            table = null;
            entry = null;
            if (string.IsNullOrEmpty(soundName)) return Skip("no sound name (silent)");
            if (!Resolve(soundName, out table, out entry))
            {
                ReportOnce("missing:" + soundName, $"[Audio] Sound '{soundName}' was not found in any sound table ({TableNames()}).");
                return Skip($"'{soundName}' not found");
            }
            string misuse = Misuse(soundName, entry.Kind, api);
            if (misuse != null)
            {
                ReportOnce($"kind:{api}:{soundName}", "[Audio] " + misuse);
                return Skip($"'{soundName}' is {entry.Kind}, not for this call");
            }
            clip = PickClip(entry);
            if (clip == null)
            {
                ReportOnce("clip:" + soundName, $"[Audio] '{soundName}' in {table.name} has no audio clip.");
                return Skip($"'{soundName}' has no clip");
            }
            return true;
        }

        /// <summary>类别和接口对不上时的说明（对得上返回 null）。</summary>
        static string Misuse(string soundName, SoundKind kind, Api api)
        {
            if (kind == SoundKind.Music) return $"'{soundName}' is music; use GameAudio.PlayMusic.";
            switch (api)
            {
                case Api.Ui:
                    if (kind == SoundKind.Sfx)
                        return $"'{soundName}' is a gameplay sound (3D); play it at a position: GameAudio.Play(name, position / transform) or PlayLoop(name, position / transform, lifetime).";
                    if (kind == SoundKind.Ambience) return $"'{soundName}' is ambience; use GameAudio.PlayLoop(name, lifetime).";
                    return null;
                case Api.Ambience:
                    if (kind == SoundKind.Sfx) return $"'{soundName}' is a gameplay sound (3D); loop it at a position: GameAudio.PlayLoop(name, position / transform, lifetime).";
                    if (kind == SoundKind.Ui) return $"'{soundName}' is a UI sound; UI sounds do not loop (GameAudio.Play(name)).";
                    return null;
                default:
                    if (kind == SoundKind.Ui) return $"'{soundName}' is a UI sound (2D); play it with GameAudio.Play(name), without a position.";
                    if (kind == SoundKind.Ambience) return $"'{soundName}' is ambience (2D); loop it with GameAudio.PlayLoop(name, lifetime), without a position.";
                    return null;
            }
        }

        static bool Resolve(string soundName, out SoundTable table, out SoundTable.Entry entry)
        {
            foreach (var r in Tables)
            {
                if (r.Released || r.Table == null) continue;
                entry = r.Table.Find(soundName);
                if (entry != null)
                {
                    table = r.Table;
                    return true;
                }
            }
            table = null;
            entry = null;
            return false;
        }

        static string TableNames()
        {
            var names = new List<string>();
            foreach (var r in Tables)
                if (!r.Released && r.Table != null) names.Add($"{r.Table.name} ({r.Table.Entries.Count})");
            return names.Count == 0 ? "none registered" : string.Join(", ", names);
        }

        static void ValidateOnRegister(SoundTable table)
        {
            foreach (var entry in table.Entries)
            {
                string problem = SoundTable.EntryProblem(entry);
                if (problem != null) ReportOnce($"entry:{table.GetInstanceID()}:{entry?.Name}", $"[Audio] Sound table {table.name}: {problem}.");
                if (entry == null || string.IsNullOrEmpty(entry.Name)) continue;
                if (Resolve(entry.Name, out var existing, out _) && existing != table)
                    ReportOnce($"dup:{entry.Name}:{table.GetInstanceID()}", $"[Audio] Sound '{entry.Name}' in {table.name} is already in {existing.name}; the earlier one is used. Names must be unique across sound tables.");
            }
        }

        static void Unregister(Registration registration)
        {
            if (registration.Released) return;
            registration.Released = true;
            registration.LifetimeRegistration.Dispose();
            Tables.Remove(registration);
            if (registration == _global) _global = null;
            // 这张表里的声音不能再响了（随场景卸载时声音文件也没了）。
            foreach (var list in new[] { UiVoices, SfxVoices })
            {
                foreach (var v in list)
                {
                    if (v.Table != registration.Table) continue;
                    v.Source.Stop();
                    v.Source.clip = null;
                    v.Clear();
                }
            }
            StopLoopsOf(registration.Table);
            foreach (var t in new[] { _trackA, _trackB })
                if (t != null && t.Table == registration.Table) StopTrack(t);
            if (_pendingMusic != null && !Resolve(_pendingMusic, out _, out _)) _pendingMusic = null;
            // 这张表的"上次什么时候响"也不要了：场景每进一次都是一张新表，不清会越攒越多。
            if (registration.Entries != null)
                foreach (var entry in registration.Entries)
                    if (entry != null) LastPlayed.Remove(entry);
        }

        static AudioClip PickClip(SoundTable.Entry entry)
        {
            var clips = entry.Clips;
            if (clips == null || clips.Length == 0) return null;
            if (clips.Length == 1) return clips[0];
            var clip = clips[UnityEngine.Random.Range(0, clips.Length)];
            return clip != null ? clip : Array.Find(clips, c => c != null);
        }

        static float PickPitch(SoundTable.Entry entry) =>
            Mathf.Approximately(entry.Pitch.x, entry.Pitch.y) ? entry.Pitch.x : UnityEngine.Random.Range(entry.Pitch.x, entry.Pitch.y);

        /// <summary>界面音效的声音源：这一条响到上限时停掉它最早的那个；池子满了停掉最早开始的那个。</summary>
        static Voice TakeUiVoice(SoundTable.Entry entry)
        {
            Voice oldestSame = null;
            int same = 0;
            foreach (var v in UiVoices)
            {
                if (v.Entry != entry || !v.IsBusy) continue;
                same++;
                if (oldestSame == null || v.StartedAt < oldestSame.StartedAt) oldestSame = v;
            }
            if (oldestSame != null && same >= Mathf.Max(1, entry.MaxInstances)) return Reuse(oldestSame);

            foreach (var v in UiVoices)
                if (!v.IsBusy) return v;
            if (UiVoices.Count < MaxVoices(SoundPool.Ui))
            {
                var source = _root.AddComponent<AudioSource>();
                source.playOnAwake = false;
                source.spatialBlend = 0f;
                var voice = new Voice { Source = source };
                UiVoices.Add(voice);
                return voice;
            }
            Voice oldest = UiVoices[0];
            foreach (var v in UiVoices)
                if (v.StartedAt < oldest.StartedAt) oldest = v;
            return Reuse(oldest);
        }

        static Voice Reuse(Voice voice)
        {
            voice.Source.Stop();
            voice.Clear();
            return voice;
        }

        /// <summary>声音源开始放这一条（一次性的）。</summary>
        static void StartVoice(Voice voice, SoundTable table, SoundTable.Entry entry, AudioClip clip, float now, int priority)
        {
            voice.Table = table;
            voice.Entry = entry;
            voice.StartedAt = now;
            voice.PausedByGame = false;
            var source = voice.Source;
            source.clip = clip;
            source.loop = false;
            source.priority = priority;
            source.pitch = PickPitch(entry);
            source.volume = entry.Volume * SoundVolume;
            source.Play();
        }

        /// <summary>淡出中的这条轨掉头淡入（fade 秒淡到满；0 立刻满）。</summary>
        static void TurnAround(Track track, float fade)
        {
            track.Stopping = false;
            if (fade > 0f) track.FadeSpeed = 1f / fade;
            else
            {
                track.Fade = 1f;
                track.FadeSpeed = 0f;
            }
            ApplyTrackVolume(track);
        }

        static void FadeOut(Track track, float fadeSeconds)
        {
            if (track == null || track.Entry == null) return;
            if (fadeSeconds <= 0f)
            {
                StopTrack(track);
                return;
            }
            track.Stopping = true;
            track.FadeSpeed = -1f / fadeSeconds;
        }

        static void StopTrack(Track track)
        {
            if (track == null) return;
            track.Source.Stop();
            track.Source.clip = null;
            track.Table = null;
            track.Entry = null;
            track.Fade = 0f;
            track.FadeSpeed = 0f;
            track.Stopping = false;
            if (_current == track) _current = null;
        }

        static void TickTrack(Track track, float dt)
        {
            if (track == null || track.Entry == null) return;
            if (track.FadeSpeed != 0f)
            {
                track.Fade = Mathf.Clamp01(track.Fade + track.FadeSpeed * dt);
                if (track.Fade >= 1f && track.FadeSpeed > 0f) track.FadeSpeed = 0f;
            }
            if (track.Stopping && track.Fade <= 0f)
            {
                StopTrack(track);
                return;
            }
            ApplyTrackVolume(track);
        }

        static void ApplyTrackVolume(Track track)
        {
            if (track?.Entry != null) track.Source.volume = track.Entry.Volume * MusicVolume * track.Fade;
        }

        /// <summary>音效音量改了：正在响的一次性音效马上跟着变（循环音每帧自己算）。</summary>
        static void ApplySoundVolume()
        {
            foreach (var list in new[] { UiVoices, SfxVoices })
                foreach (var v in list)
                    if (v.Entry != null) v.Source.volume = v.Entry.Volume * SoundVolume;
        }

        static void SetVolume(ref float? field, float value)
        {
            value = Mathf.Clamp01(float.IsNaN(value) ? 0f : value);
            if (field.HasValue && Mathf.Approximately(field.Value, value)) return;
            field = value;
            ApplySoundVolume();
            ApplyTrackVolume(_trackA);
            ApplyTrackVolume(_trackB);
            _saveDirty = true;
            _saveAt = Time.realtimeSinceStartup + SaveDelaySeconds;
        }

        static void SaveVolumes()
        {
            _saveDirty = false;
            if (_musicVolume.HasValue) PlayerPrefs.SetFloat(MusicVolumeKey, _musicVolume.Value);
            if (_soundVolume.HasValue) PlayerPrefs.SetFloat(SoundVolumeKey, _soundVolume.Value);
            PlayerPrefs.Save();
        }

        static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // 兜底：场景里不该有 AudioListener（出包前检查会拦），万一有就关掉，免得 Unity 报"有两个 AudioListener"、声音的位置算错。
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var listener in root.GetComponentsInChildren<AudioListener>(true))
                {
                    if (listener == _listener || !listener.enabled) continue;
                    listener.enabled = false;
                    GameLog.Warn($"[Audio] Scene '{scene.name}' has an AudioListener on '{listener.name}'; disabled it. The only listener is on [GameAudio] (remove it from the scene).");
                }
            }
        }

        static void EnsureInitialized()
        {
            if (_root == null) Initialize();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Tables.Clear();
            UiVoices.Clear();
            LastPlayed.Clear();
            Reported.Clear();
            _root = null;
            _listener = null;
            _trackA = _trackB = _current = null;
            _pendingMusic = null;
            _musicVolume = _soundVolume = null;
            _saveDirty = false;
            _gamePaused = _appPaused = _appUnfocused = false;
            _globalScope = null;
            _global = null;
            _initialized = false;
            LastSkipReason = null;
            ResetWorld();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            _devLocked = false;
            DevSources.Clear();
#endif
            SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize()
        {
            if (_initialized && _root != null) return;
            _initialized = true;
#if UNITY_WEBGL && !UNITY_EDITOR
            JunoFrameworkAudio_Init();
#endif
            if (PlayerPrefs.HasKey(MusicVolumeKey)) _musicVolume = Mathf.Clamp01(PlayerPrefs.GetFloat(MusicVolumeKey));
            if (PlayerPrefs.HasKey(SoundVolumeKey)) _soundVolume = Mathf.Clamp01(PlayerPrefs.GetFloat(SoundVolumeKey));

            _root = new GameObject("[GameAudio]");
            UnityEngine.Object.DontDestroyOnLoad(_root);
            var listenerObject = new GameObject("Listener");
            listenerObject.transform.SetParent(_root.transform, false);
            _listener = listenerObject.AddComponent<AudioListener>();
            _listenerTransform = listenerObject.transform;
            _root.AddComponent<GameAudioRunner>();
            _trackA = CreateTrack();
            _trackB = CreateTrack();
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded += OnSceneLoaded;
            for (int i = 0; i < SceneManager.sceneCount; i++) OnSceneLoaded(SceneManager.GetSceneAt(i), LoadSceneMode.Additive);
        }

        static Track CreateTrack()
        {
            var source = _root.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = true;
            source.spatialBlend = 0f;
            source.priority = MusicPriority;
            return new Track { Source = source };
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        // Assets/Plugins/WebGL/JunoFrameworkAudio.jslib
        [DllImport("__Internal")] static extern void JunoFrameworkAudio_Init();
        [DllImport("__Internal")] static extern int JunoFrameworkAudio_CanPlay();
#endif
    }
}
