using JunoFramework.Game;
using JunoFramework.Game.Audio;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 系统设置 SystemSettings 的 Inspector：照常显示所有字段，最后提示声音源总数有没有超过 Unity 的发声上限。
    /// 照常画所有字段，最后显示声音源的总数（四类声音的上限 + 音乐的 2 条轨）和 Unity 同时真正发声的上限
    /// （项目设置 Audio 里的 Real Voices）。超了只提示，不在出包前强制：超了时 Unity 先掐掉优先级低的（3D 的），界面音效和音乐不受影响。
    /// </summary>
    [CustomEditor(typeof(SystemSettings))]
    public sealed class SystemSettingsEditor : Editor
    {
        const int MusicTracks = GameAudio.MusicTrackCount;

        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            var settings = (SystemSettings)target;
            int total = settings.UiVoices + settings.SfxVoices + settings.LoopVoices + settings.AmbienceVoices + MusicTracks;
            int real = AudioSettings.GetConfiguration().numRealVoices;
            string text = $"声音源总数 {total}（界面 {settings.UiVoices} + 玩法 {settings.SfxVoices} + 循环 {settings.LoopVoices} + 环境声 {settings.AmbienceVoices} + 音乐 {MusicTracks}），" +
                          $"Unity 同时真正发声的上限（项目设置 Audio 的 Real Voices）{real}。";
            EditorGUILayout.Space();
            if (total > real)
                EditorGUILayout.HelpBox(text + "\n超了：同时响的多了时 Unity 先掐掉优先级低的（3D 的），界面音效和音乐不受影响。要么调小上限，要么调大 Real Voices（手机上发声多了更费 CPU）。", MessageType.Warning);
            else
                EditorGUILayout.HelpBox(text, MessageType.Info);
        }
    }
}
