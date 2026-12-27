using System;
using UnityEngine;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// SDK 里切换账号时带来的新凭证的暂存处：SdkAccountWatcher 写，登录场景（Gameplay 的 LoginEntry）读。
    /// 凭证是一次性的票据，记下的只给登录场景用一次（TakePendingCredential）；
    /// 还没进游戏时收到切换会发 PendingCredentialArrived，登录场景空闲就马上用它登录。
    /// 状态在 Contracts（游戏层不引用 Login 实现程序集），每次进 Play 在 SubsystemRegistration 重置。仅限主线程。
    /// </summary>
    public static class SdkPendingCredentials
    {
        static SdkCredential _pending;

        /// <summary>有 SDK 里切换过来的新账号的凭证还没用。</summary>
        public static bool HasPendingCredential => _pending != null;

        /// <summary>还没进游戏时收到了切换（登录场景听这个，空闲就马上用新凭证登录）。主线程。</summary>
        public static event Action PendingCredentialArrived;

        /// <summary>登录场景取走记下的新凭证（只用一次；没有时为 null）。</summary>
        public static SdkCredential TakePendingCredential()
        {
            var credential = _pending;
            _pending = null;
            return credential;
        }

        /// <summary>SdkAccountWatcher 记下切换过来的新凭证（又来一次就换成最新的）；只给 Login 模块用。</summary>
        internal static void Put(SdkCredential credential) => _pending = credential;

        /// <summary>丢掉记下的凭证（SDK 自己登出时）；只给 Login 模块用。</summary>
        internal static void Clear() => _pending = null;

        /// <summary>记下凭证以后通知登录场景（还没进游戏时）；只给 Login 模块用。</summary>
        internal static void NotifyArrived() => PendingCredentialArrived?.Invoke();

        /// <summary>读一下记下的凭证但不取走（日志用）；只给 Login 模块用。</summary>
        internal static SdkCredential Peek() => _pending;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _pending = null;
            PendingCredentialArrived = null;
        }
    }
}
