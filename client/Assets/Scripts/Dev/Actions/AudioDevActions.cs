using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板 Audio 组的按钮：看声音的状态，换音乐、音效的音量，换 3D 声音的"耳朵"跟谁走。
    ///
    /// - "Audio"：显示 GameAudio.Describe()（音量、解锁没有、音乐、正在响的声音、声音源、登记的表）。
    /// - "Audio: Music Vol" / "Audio: Sound Vol"（轮换行）：音乐 / 音效音量在 100% → 50% → 0% 之间轮换（和玩家改的一样存进玩家存档）。
    /// - "Audio: Listener"（轮换行）：听者在"跟登记的目标（比如试验场景的角色）/ 只跟主相机"之间切换（对比听感用，不保存）。
    /// 轮换行点了不关面板，现在的值写在那一行，不再弹 "Audio" 的内容。
    /// 玩家看得到的音量滑条放在以后的设置界面。
    /// </summary>
    public static class AudioDevActions
    {
        public const string AudioAction = "Audio";
        public const string MusicVolumeAction = "Audio: Music Vol";
        public const string SoundVolumeAction = "Audio: Sound Vol";
        public const string ListenerAction = "Audio: Listener";

        static readonly float[] Steps = { 1f, 0.5f, 0f };

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            var group = DevGroups.Audio;
            DevOverlay.RegisterAction(group, AudioAction, "Volumes, music, playing sounds, sound tables.", Show);
            DevOverlay.RegisterSetting(group, MusicVolumeAction, "Music volume 100 / 50 / 0% (the player's setting).", () => Percent(GameAudio.MusicVolume), () =>
            {
                GameAudio.MusicVolume = Next(GameAudio.MusicVolume);
                Debug.Log($"[Dev] Audio: music volume {Percent(GameAudio.MusicVolume)}.");
            });
            DevOverlay.RegisterSetting(group, SoundVolumeAction, "Sound volume 100 / 50 / 0% (the player's setting).", () => Percent(GameAudio.SoundVolume), () =>
            {
                GameAudio.SoundVolume = Next(GameAudio.SoundVolume);
                Debug.Log($"[Dev] Audio: sound volume {Percent(GameAudio.SoundVolume)}.");
            });
            DevOverlay.RegisterSetting(group, ListenerAction, "Listener follows the registered target / main camera.", ListenerState, () =>
            {
                GameAudio.DevListenerOnCamera = !GameAudio.DevListenerOnCamera;
                Debug.Log($"[Dev] Audio: listener {ListenerState()} (not saved).");
            });
        }

        static void Show() => DevOverlay.ShowPanelDialogAsync(AudioAction, GameAudio.Describe(), DevHooks.CloseButtons).Forget();

        static string Percent(float volume) => $"{Mathf.RoundToInt(volume * 100f)}%";

        static string ListenerState() => GameAudio.DevListenerOnCamera ? "main camera" : "registered target (main camera if none)";

        /// <summary>轮换到下一档：比当前小的第一档，没有时回到 100%。</summary>
        static float Next(float current)
        {
            foreach (float step in Steps)
                if (step < current - 0.01f) return step;
            return Steps[0];
        }
    }
}
