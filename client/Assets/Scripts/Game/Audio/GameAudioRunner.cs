using System;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Audio
{
    /// <summary>
    /// GameAudio 的运行器：每帧做音乐的淡入淡出、暂停时停玩法音效、把听者挪到跟随的目标。
    /// 常驻，和唯一的 AudioListener、所有声音源在同一个物体 [GameAudio] 上，GameAudio 在第一个场景加载前创建：
    /// - Update：音乐的淡入淡出、等解锁的音乐、玩法暂停时停玩法音效、音量存盘；
    /// - UniTask 的 PostLateUpdate（所有 LateUpdate 之后——Cinemachine 写完相机——Unity 更新声音之前）：听者挪到目标、
    ///   跟着物体的声音抄位置、循环音排谁出声；
    /// - 把切后台、失去焦点、退出转给 GameAudio。
    /// </summary>
    sealed class GameAudioRunner : MonoBehaviour, IPlayerLoopItem
    {
        void Start() => PlayerLoopHelper.AddAction(PlayerLoopTiming.PostLateUpdate, this);

        void Update() => GameAudio.Tick();

        bool IPlayerLoopItem.MoveNext()
        {
            if (this == null) return false; // 物体销毁了（退出 Play、重新初始化）：从帧循环里撤掉
            try
            {
                GameAudio.LateTick();
            }
            catch (Exception e)
            {
                GameLog.Exception(e, this);
            }
            return true;
        }

        void OnApplicationPause(bool paused) => GameAudio.SetAppPaused(paused);

        void OnApplicationFocus(bool focus) => GameAudio.SetAppFocus(focus);

        void OnApplicationQuit() => GameAudio.OnQuit();
    }
}
