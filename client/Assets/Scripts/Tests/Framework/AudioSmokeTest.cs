using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.UI.Controls;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Audio 组：测按名字放音效、音量、音乐的淡入淡出、玩法暂停时停声和按钮音效。
    /// 在主场景跑（Run Smoke Tests 里排在 Growth、RecycleList 之后，这时在主场景）：
    /// - 唯一的 AudioListener 在 GameAudio 上，场景里没有别的声音组件；全局音效表加载了；主场景的音乐在放。
    /// - 用临时的音效表（代码生成的无声声音，不会真的出声；玩法音效在听者的位置放）：按名字播放、空名字不出声、找不到 / 用错类别打 [Audio] 错误（只打一次）、
    ///   同时最多几个、最短间隔、表的登记和撤掉（撤掉时停掉它的声音）、名字重复。
    /// - 音量：改了马上作用到正在响的声音和音乐，半秒后存进玩家存档。
    /// - 玩法暂停时玩法音效跟着停、不能新播，界面音效照常；游戏停住（切后台）时全部静音。
    /// - WebGL 解锁之前（模拟）：音效不播、音乐等解锁后开始。
    /// - 音乐：交叉淡入淡出、同一首不重来、停掉。
    /// - 按钮音效：Button 点了出声、选"不出声"的不出声；Toggle 玩家点了出声、代码改值不出声；主场景里按钮引用的声音都找得到。
    /// 预期的额外日志：4 条 [Audio] 错误（找不到的名字、Play 播音乐、PlayMusic 播音效、名字重复，各一次）。
    /// 3D 音效、循环音、环境声、听者在 Audio3DSmokeTest。所有平台都是 26 项 PASS（WebGL 要用允许自动播放的无界面 Chrome 跑，否则浏览器的音频没解锁，见 docs/modules/testing-and-dev-tools.md）。
    /// 结束时音量、音乐还原成测试前的样子。结果看 Console 里的 [AudioSmokeTest] 日志。
    /// </summary>
    public class AudioSmokeTest : MonoBehaviour
    {
        const string Tag = "[AudioSmokeTest]";

        SoundTable _table;
        AudioClip _clip;
        CancellationTokenSource _tableLifetime;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            string music = GameAudio.CurrentMusic;
            float musicVolume = GameAudio.MusicVolume, soundVolume = GameAudio.SoundVolume;
            bool savedVolumes = PlayerPrefs.HasKey(GameAudio.MusicVolumeKey) || PlayerPrefs.HasKey(GameAudio.SoundVolumeKey);
            try
            {
                SingleListener();
                await SceneMusic();
                CreateTable();
                PlayByName();
                await Limits();
                await Volumes();
                await GamePause();
                AppPause();
                await Locked();
                await Music();
                await ButtonSounds();
                Tables();
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                GameAudio.DevSimulateLocked(false);
                GameAudio.DevSimulateAppPaused(false);
                _tableLifetime?.Cancel();
                if (savedVolumes)
                {
                    GameAudio.MusicVolume = musicVolume;
                    GameAudio.SoundVolume = soundVolume;
                }
                else GameAudio.DevForgetVolumes();
                GameAudio.PlayMusic(music, 0f);
                if (_table != null) Destroy(_table);
                if (_clip != null) Destroy(_clip);
                Destroy(gameObject);
            }
        }

        static void SingleListener()
        {
            Debug.Log($"{Tag} -- SingleListener");
            var listeners = FindObjectsOfType<AudioListener>(true);
            Check(listeners.Length == 1 && listeners[0] == GameAudio.Listener && listeners[0].enabled,
                $"there is exactly one AudioListener and it is GameAudio's ({listeners.Length} found)");
            int foreign = 0;
            foreach (var source in FindObjectsOfType<AudioSource>(true))
                if (!GameAudio.OwnsSource(source)) foreign++;
            Check(foreign == 0, $"no AudioSource outside [GameAudio] ({foreign} found)");
        }

        static async UniTask SceneMusic()
        {
            Debug.Log($"{Tag} -- SceneMusic");
            Check(GameAudio.HasGlobalTable && GameAudio.Contains("UiClick") && GameAudio.Contains("UiBack") && GameAudio.Contains("Coin") && GameAudio.Contains("MenuTheme"),
                "the global sound table is loaded (UiClick, UiBack, Coin, MenuTheme)");
            var entry = FindObjectOfType<SceneEntry>();
            string expected = entry != null ? entry.Music : null;
            await SmokeTest.WaitUntil(Tag, () => GameAudio.MusicFade >= 1f || !GameAudio.IsUnlocked, 3f);
            Check(!string.IsNullOrEmpty(expected) && GameAudio.CurrentMusic == expected && (GameAudio.MusicFade >= 1f || GameAudio.IsMusicPending),
                $"the current scene's music is playing ({entry?.GetType().Name} wants '{expected}', current '{GameAudio.CurrentMusic}', fade {GameAudio.MusicFade:P0})");
        }

        void CreateTable()
        {
            // 无声的 PCM（全是 0），4 秒长（测"同一首不重来"时不能刚好绕回开头）：测"正在响"时不会真的出声。
            _clip = AudioClip.Create("AudioSmokeTestClip", 44100 * 4, 1, 44100, false);
            _table = ScriptableObject.CreateInstance<SoundTable>();
            _table.name = "AudioSmokeTestSounds";
            _table.DevSetEntries(new[]
            {
                new SoundTable.Entry { Name = "TestUi", Kind = SoundKind.Ui, Clips = new[] { _clip }, MaxInstances = 2, MinInterval = 0f },
                new SoundTable.Entry { Name = "TestSfx", Kind = SoundKind.Sfx, Clips = new[] { _clip }, MaxInstances = 3, MinInterval = 0.2f, Volume = 0.5f },
                new SoundTable.Entry { Name = "TestMusicA", Kind = SoundKind.Music, Clips = new[] { _clip } },
                new SoundTable.Entry { Name = "TestMusicB", Kind = SoundKind.Music, Clips = new[] { _clip } },
            });
            _tableLifetime = new CancellationTokenSource();
            GameAudio.Register(_table, _tableLifetime.Token);
        }

        static void PlayByName()
        {
            Debug.Log($"{Tag} -- PlayByName");
            bool played = GameAudio.Play("TestUi");
            Check(played && GameAudio.CountPlaying("TestUi") == 1, "Play by name starts the sound");
            bool silent = GameAudio.Play("");
            Check(!silent && GameAudio.LastSkipReason.Contains("silent"), "an empty name is silent (no error)");
            bool missing = GameAudio.Play("NoSuchSound") || GameAudio.Play("NoSuchSound");
            bool music = GameAudio.Play("TestMusicA");
            GameAudio.PlayMusic("TestSfx");
            Check(!missing && !music && GameAudio.CurrentMusic != "TestSfx",
                "a missing name, music through Play and a sound effect through PlayMusic are refused (one [Audio] error each, the repeated missing name only once)");
        }

        static async UniTask Limits()
        {
            Debug.Log($"{Tag} -- Limits");
            GameAudio.Play("TestUi");
            GameAudio.Play("TestUi");
            GameAudio.Play("TestUi");
            Check(GameAudio.CountPlaying("TestUi") == 2, $"at most MaxInstances (2) play at once; the oldest is replaced ({GameAudio.CountPlaying("TestUi")} playing)");
            bool first = GameAudio.Play("TestSfx", GameAudio.ListenerPosition);
            bool second = GameAudio.Play("TestSfx", GameAudio.ListenerPosition);
            string reason = GameAudio.LastSkipReason;
            await UniTask.Delay(TimeSpan.FromSeconds(0.25), DelayType.Realtime);
            bool later = GameAudio.Play("TestSfx", GameAudio.ListenerPosition);
            Check(first && !second && reason.Contains("too soon") && later && GameAudio.CountPlaying("TestSfx") == 2,
                "a sound within MinInterval (0.2 s) of the last one is skipped; after it the sound plays again");
        }

        static async UniTask Volumes()
        {
            Debug.Log($"{Tag} -- Volumes");
            GameAudio.PlayMusic("TestMusicA", 0f);
            GameAudio.SoundVolume = 0.5f;
            GameAudio.MusicVolume = 0.3f;
            var sfx = GameAudio.NewestVoice("TestSfx");
            var track = GameAudio.MusicSource;
            Check(sfx != null && Mathf.Approximately(sfx.volume, 0.5f * 0.5f) && track != null && Mathf.Approximately(track.volume, 0.3f),
                $"volumes apply at once to playing sounds and music (sfx {sfx?.volume}, music {track?.volume})");
            await UniTask.Delay(TimeSpan.FromSeconds(0.7), DelayType.Realtime);
            Check(Mathf.Approximately(PlayerPrefs.GetFloat(GameAudio.MusicVolumeKey, -1f), 0.3f) && Mathf.Approximately(PlayerPrefs.GetFloat(GameAudio.SoundVolumeKey, -1f), 0.5f),
                "volumes are saved to the player save half a second later");
            GameAudio.SoundVolume = 1f;
            GameAudio.MusicVolume = 1f;
        }

        async UniTask GamePause()
        {
            Debug.Log($"{Tag} -- GamePause");
            GameAudio.Play("TestSfx", GameAudio.ListenerPosition);
            var hold = GameTime.Pause("AudioSmokeTest: gameplay pause", destroyCancellationToken);
            await UniTask.NextFrame(destroyCancellationToken);
            await UniTask.NextFrame(destroyCancellationToken);
            var sfx = GameAudio.NewestVoice("TestSfx");
            bool paused = sfx != null && !sfx.isPlaying && GameAudio.IsPausedByGame("TestSfx");
            bool refused = !GameAudio.Play("TestSfx", GameAudio.ListenerPosition) && GameAudio.LastSkipReason.Contains("paused");
            bool ui = GameAudio.Play("TestUi");
            hold.Dispose();
            await UniTask.NextFrame(destroyCancellationToken);
            await UniTask.NextFrame(destroyCancellationToken);
            bool resumed = sfx != null && sfx.isPlaying && !GameAudio.IsPausedByGame("TestSfx");
            Check(paused && refused && ui, "while gameplay is paused, gameplay sounds pause and new ones are refused; UI sounds still play");
            Check(resumed, "gameplay sounds resume when the pause ends");
        }

        static void AppPause()
        {
            Debug.Log($"{Tag} -- AppPause");
            GameAudio.DevSimulateAppPaused(true);
            bool muted = AudioListener.pause;
            GameAudio.DevSimulateAppPaused(false);
            Check(muted && !AudioListener.pause, "all sound is muted while the game is stopped (in the background) and comes back after");
        }

        static async UniTask Locked()
        {
            Debug.Log($"{Tag} -- Locked");
            GameAudio.DevSimulateLocked(true);
            bool sound = GameAudio.Play("TestUi");
            string reason = GameAudio.LastSkipReason;
            GameAudio.PlayMusic("TestMusicB");
            bool pending = GameAudio.IsMusicPending && GameAudio.CurrentMusic == "TestMusicB";
            bool waiting = GameAudio.MusicSource == null || GameAudio.MusicSource.clip == null || !GameAudio.MusicSource.isPlaying || GameAudio.IsMusicPending;
            Check(!sound && reason.Contains("locked") && pending && waiting,
                "before the first tap (WebGL, simulated) sounds are dropped and music waits");
            GameAudio.DevSimulateLocked(false);
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            Check(!GameAudio.IsMusicPending && GameAudio.CurrentMusic == "TestMusicB" && GameAudio.MusicSource != null && GameAudio.MusicSource.isPlaying,
                "after unlocking, the waiting music starts");
        }

        static async UniTask Music()
        {
            Debug.Log($"{Tag} -- Music");
            GameAudio.PlayMusic("TestMusicA", 0.2f);
            await UniTask.Delay(TimeSpan.FromSeconds(0.35), DelayType.Realtime);
            var a = GameAudio.MusicSource;
            int playingTracks = GameAudio.PlayingMusicTracks;
            Check(GameAudio.CurrentMusic == "TestMusicA" && GameAudio.MusicFade >= 1f && a != null && a.isPlaying && playingTracks == 1,
                "changing music cross-fades: the new one fades in, the old one fades out and stops");
            // 重新开始的话会换到另一条音轨、从 0 淡入。不看 AudioSource.time：WebGL 上它不往前走（2026-10-12 实测）。
            GameAudio.PlayMusic("TestMusicA", 0.2f);
            bool sameRightAway = GameAudio.MusicSource == a && GameAudio.MusicFade >= 1f;
            await UniTask.Delay(TimeSpan.FromSeconds(0.1), DelayType.Realtime);
            Check(a != null && sameRightAway && GameAudio.MusicSource == a && a.isPlaying && GameAudio.MusicFade >= 1f,
                $"playing the same music again does not restart it (same source {GameAudio.MusicSource == a}, playing {a != null && a.isPlaying}, fade {GameAudio.MusicFade:P0})");
            GameAudio.StopMusic(0.1f);
            bool stopping = GameAudio.CurrentMusic == null;
            await UniTask.Delay(TimeSpan.FromSeconds(0.25), DelayType.Realtime);
            Check(stopping && !GameAudio.IsAnyMusicPlaying, "StopMusic fades the music out and stops it");
        }

        static async UniTask ButtonSounds()
        {
            Debug.Log($"{Tag} -- ButtonSounds");
            var go = new GameObject("AudioSmokeTestButton", typeof(RectTransform), typeof(Button));
            go.AddComponent<UiButtonSound>().Sound = "TestUi";
            var toggleGo = new GameObject("AudioSmokeTestToggle", typeof(RectTransform), typeof(Toggle));
            toggleGo.AddComponent<UiButtonSound>().Sound = "TestUi";
            try
            {
                await UniTask.Delay(TimeSpan.FromSeconds(0.05), DelayType.Realtime); // 上一组留下的 TestUi 不影响计数：先停掉
                StopAll("TestUi");
                // 测试自建合成按钮（不在 Canvas/EventSystem 里，只用来触发回调）：直接 Invoke，不经射线。
                go.GetComponent<Button>().onClick.Invoke();
                Check(GameAudio.CountPlaying("TestUi") == 1, "a button with UiButtonSound plays its sound when clicked");
                StopAll("TestUi");
                go.GetComponent<UiButtonSound>().Sound = "";
                // 同上：测试自建合成按钮，直接 Invoke 不经 EventSystem 射线。
                go.GetComponent<Button>().onClick.Invoke();
                Check(GameAudio.CountPlaying("TestUi") == 0, "a button set to silent plays nothing");

                var toggle = toggleGo.GetComponent<Toggle>();
                toggle.isOn = !toggle.isOn;
                bool silentByCode = GameAudio.CountPlaying("TestUi") == 0;
                var click = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
                ExecuteEvents.Execute(toggleGo, click, ExecuteEvents.pointerClickHandler);
                Check(silentByCode && GameAudio.CountPlaying("TestUi") == 1, "a toggle plays its sound when the player clicks it, not when code changes it");

                int missing = 0, total = 0;
                foreach (var sound in FindObjectsOfType<UiButtonSound>(true))
                {
                    if (sound.gameObject == go || sound.gameObject == toggleGo || sound.IsSilent) continue;
                    total++;
                    if (!GameAudio.Contains(sound.Sound)) missing++;
                }
                Check(total > 0 && missing == 0, $"every button sound in the current scene is found ({total} buttons, {missing} missing)");
            }
            finally
            {
                Destroy(go);
                Destroy(toggleGo);
            }
        }

        void Tables()
        {
            Debug.Log($"{Tag} -- Tables");
            bool rejected = false;
            try
            {
                GameAudio.Register(_table, CancellationToken.None);
            }
            catch (ArgumentException)
            {
                rejected = true;
            }
            Check(rejected, "a sound table must be registered with a lifetime");

            var duplicate = ScriptableObject.CreateInstance<SoundTable>();
            duplicate.name = "AudioSmokeTestDuplicate";
            duplicate.DevSetEntries(new[] { new SoundTable.Entry { Name = "TestUi", Kind = SoundKind.Ui, Clips = new[] { _clip } } });
            using (var cts = new CancellationTokenSource())
            {
                var registration = GameAudio.Register(duplicate, cts.Token);
                Check(GameAudio.Contains("TestUi"), "a duplicate name is reported ([Audio] error) and the earlier table wins");
                registration.Dispose();
            }
            Destroy(duplicate);

            GameAudio.Play("TestSfx", GameAudio.ListenerPosition);
            _tableLifetime.Cancel();
            Check(!GameAudio.Contains("TestUi") && GameAudio.CountPlaying("TestSfx") == 0 && GameAudio.CountPlaying("TestUi") == 0,
                "when the table's lifetime ends it is unregistered and its sounds stop");
        }

        // ---- 小工具 ----

        static void StopAll(string soundName)
        {
            for (var source = GameAudio.NewestVoice(soundName); source != null; source = GameAudio.NewestVoice(soundName)) source.Stop();
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
