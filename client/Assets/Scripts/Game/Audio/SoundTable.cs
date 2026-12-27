using System;
using System.Collections.Generic;
using UnityEngine;

namespace JunoFramework.Game.Audio
{
    /// <summary>
    /// 声音的类别：决定 2D 还是 3D、用哪个音量、玩法暂停时停不停、用哪个接口放（第 19 项起 2D 只给界面，游戏世界里的声音一律 3D）。
    /// </summary>
    public enum SoundKind
    {
        /// <summary>界面音效（按钮等）：2D，一次性，用"音效"音量，玩法暂停时照常。GameAudio.Play(名字)。</summary>
        Ui,

        /// <summary>
        /// 玩法音效（开枪、命中、脚步、机关……）：3D（有位置，按最近 / 最远距离衰减），用"音效"音量，玩法暂停（GameTime 暂停）时跟着停。
        /// 一次性的 GameAudio.Play(名字, 位置 / 物体)，循环的 GameAudio.PlayLoop(名字, 位置 / 物体, 生命周期)。声音文件是单声道（Sfx/Short/、Sfx/Long/）。
        /// </summary>
        Sfx,

        /// <summary>音乐：2D，用"音乐"音量，循环播放，同一时间只有一首（GameAudio.PlayMusic）。</summary>
        Music,

        /// <summary>
        /// 环境声（风声、森林声这种铺满整个关卡的立体声背景）：2D，只能循环（GameAudio.PlayLoop(名字, 生命周期)），用"音效"音量，随玩法暂停。
        /// 声音文件在 Ambience/（保留立体声）。
        /// </summary>
        Ambience,
    }

    /// <summary>玩法音效的距离衰减方式（和 Unity 的 AudioRolloffMode 前两种一样；各平台同一套，WebGL 上也由 Unity 自己算）。</summary>
    public enum SoundRolloff
    {
        /// <summary>对数：最近距离以内原音量，再远按"最近距离 / 距离"变轻（离开最近距离后很快变轻、远处慢慢变轻，听起来自然；Unity 的默认）。</summary>
        Logarithmic,

        /// <summary>线性：从最近距离到最远距离均匀地变轻到 0。</summary>
        Linear,
    }

    /// <summary>
    /// 音效表：每个声音的名字对应哪个文件、多大声、能同时放几个，代码和界面只写名字。
    /// 名字 → 声音文件和播放设置。界面控件规矩第 3 条"集中配置"。代码、按钮音效（UiButtonSound）、
    /// 场景音乐、场景里的声源（SoundEmitter）都按名字引用，改这里全局生效。玩法音效的距离（最近 / 最远、衰减方式）也在这里。
    /// - 全局表（Assets/Data/Audio/Sounds.asset，key Audio/Sounds，Common 分组）：界面音效、几个场景共用的音乐和音效；第一次进场景前加载、常驻。
    /// - 场景自己的表：不用手动放进分组，作为场景的依赖跟着场景的资源包走；场景入口（SceneEntry）的 Inspector 引用它，进场景时登记、场景销毁时撤掉。
    /// 名字在所有表里不能重复（出包前检查；运行时重复的打 [Audio] 错误、先登记的生效）。声音文件放 Assets/Audio/ 下，导入设置按
    /// AssetConventions.AudioFormats 自动套用（docs/modules/audio.md）。
    /// </summary>
    [CreateAssetMenu(menuName = "JunoFramework/Sound Table", fileName = "Sounds")]
    public sealed class SoundTable : ScriptableObject
    {
        [Serializable]
        public sealed class Entry
        {
            [Tooltip("名字（英文字母和数字，首字母大写，例如 UiClick）。代码、按钮音效、场景音乐按它引用；所有表里不能重复。")]
            public string Name = "";

            [Tooltip("界面音效（2D）/ 玩法音效（3D）/ 音乐 / 环境声（2D 立体声循环）。")]
            public SoundKind Kind = SoundKind.Sfx;

            [Tooltip("声音文件。有几个时每次随机挑一个（音乐只用第一个）。")]
            public AudioClip[] Clips = Array.Empty<AudioClip>();

            [Tooltip("这一条自己的音量，再乘玩家的音乐 / 音效音量。")]
            [Range(0f, 1f)] public float Volume = 1f;

            [Tooltip("音高的随机范围（最小、最大；1 是原样）。同一个声音连着响时稍微变一点，听起来不那么机械（循环的每次开始时挑一次）。音乐不用。")]
            public Vector2 Pitch = Vector2.one;

            [Tooltip("同时最多响几个。界面音效：再多时停掉最早的那个；玩法音效（一次性）：停掉最不响的，新的比在放的都轻就不放；" +
                     "循环的玩法音效、环境声：只让最响的几个出声，其余静着、靠近了自己接上。音乐不用。")]
            [Min(1)] public int MaxInstances = 3;

            [Tooltip("两次之间最短隔多久（秒）。比它还近的不响（同一帧发好几次只响一次）。只对一次性的音效有用。")]
            [Min(0f)] public float MinInterval = 0.05f;

            [Tooltip("玩法音效：最近距离（米）。这个距离以内是原音量，再远开始变轻。别的类别不用。")]
            public float MinDistance = 1f;

            [Tooltip("玩法音效：最远距离（米）。超过它听不到：一次性的不放，循环的静着。别的类别不用。")]
            public float MaxDistance = 25f;

            [Tooltip("玩法音效：距离衰减方式。对数 = 离开最近距离后很快变轻、远处慢慢变轻（听起来自然，Unity 的默认）；线性 = 从最近到最远均匀变轻。别的类别不用。")]
            public SoundRolloff Rolloff = SoundRolloff.Logarithmic;
        }

        [SerializeField] List<Entry> _entries = new List<Entry>();

        public IReadOnlyList<Entry> Entries => _entries;

        /// <summary>按名字找（区分大小写）；没有返回 null。</summary>
        public Entry Find(string soundName)
        {
            if (string.IsNullOrEmpty(soundName)) return null;
            foreach (var entry in _entries)
                if (entry.Name == soundName) return entry;
            return null;
        }

        /// <summary>名字的格式：英文字母和数字，首字母大写（和资源 key 的一段一样）。</summary>
        public static bool IsValidName(string soundName)
        {
            if (string.IsNullOrEmpty(soundName) || soundName[0] < 'A' || soundName[0] > 'Z') return false;
            foreach (char c in soundName)
                if (!(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9')) return false;
            return true;
        }

        /// <summary>这一条的设置问题（编辑器检查、运行时登记时用），没问题返回 null。</summary>
        public static string EntryProblem(Entry entry)
        {
            if (entry == null) return "空的条目";
            if (!IsValidName(entry.Name)) return $"名字 '{entry.Name}' 不合格式（英文字母和数字，首字母大写）";
            if (entry.Clips == null || entry.Clips.Length == 0) return $"'{entry.Name}' 没有声音文件";
            foreach (var clip in entry.Clips)
                if (clip == null) return $"'{entry.Name}' 有空的声音文件";
            if (entry.Pitch.x <= 0f || entry.Pitch.y < entry.Pitch.x) return $"'{entry.Name}' 的音高范围 {entry.Pitch} 不对（要 0 < 最小 ≤ 最大）";
            if (entry.Kind == SoundKind.Sfx && !(entry.MinDistance > 0f && entry.MaxDistance > entry.MinDistance))
                return $"'{entry.Name}' 的距离不对：最近 {entry.MinDistance}、最远 {entry.MaxDistance}（要 0 < 最近 < 最远）";
            return null;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试、编辑器工具用：整张表换成这些条目（冒烟测试在运行时建临时的表）。</summary>
        public void DevSetEntries(IEnumerable<Entry> entries) => _entries = new List<Entry>(entries);
#endif
    }
}
