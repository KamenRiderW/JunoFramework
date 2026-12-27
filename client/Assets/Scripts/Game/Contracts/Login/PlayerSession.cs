using System;
using System.Runtime.CompilerServices;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using UnityEngine;

[assembly: InternalsVisibleTo("JunoFramework.Game.Hot")]
[assembly: InternalsVisibleTo("JunoFramework.Game.Login")]
[assembly: InternalsVisibleTo("JunoFramework.Tests.Gameplay")]

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 当前登录的玩家：各场景从这里取玩家信息，这一次登录结束时游戏层的服务跟着清掉数据。
    /// 登录场景收到 EnterGameEvent（服务器回的进入游戏）时用它带的玩家数据初始化，之后各场景从这里取玩家信息。
    /// Current 是可观察的数据：界面绑上它，进游戏、离开游戏时自动刷新。
    /// 只管玩家本身（编号、账号、名字……）；游戏自己的数据在游戏层的服务上（成长数值：GameplayServices.Growth.Growth），
    /// 它们登记在 Ended 上，这一次登录结束时清掉自己的数据——框架不知道有哪些游戏层的服务（挪进框架）。
    /// 结束它的只有 GameFlow.EndLogin（退出登录、切换账号、回登录场景、进主场景失败都经过它；同时断开连接，排着的结果才会作废）；
    /// ViaSdk 记着这次是不是 SDK 登录的（退出登录时要不要让 SDK 也登出）。
    /// </summary>
    public static class PlayerSession
    {
        static ObservableValue<PlayerInfo> _current = NewCurrent();

        /// <summary>当前玩家（可观察）；还没登录时为 null。</summary>
        public static IReadOnlyObservableValue<PlayerInfo> Current => _current;

        /// <summary>当前玩家（Current.Value）；还没登录时为 null。</summary>
        public static PlayerInfo Player => _current.Value;

        public static bool IsActive => Player != null;

        /// <summary>这次是用登录 SDK 登录的（不是账号密码）。没登录时为 false。</summary>
        public static bool ViaSdk { get; private set; }

        /// <summary>
        /// Begin 之后（玩家进了游戏；Player、ViaSdk 已经设好）。SdkRoleReporter 用它报"进游戏"。主线程。
        /// 订阅者一个一个调，抛异常只打错误日志：Begin 是在登录场景进主场景的路上调的，不能被它打断。
        /// </summary>
        public static event Action Began;

        /// <summary>
        /// End 之后（这一次登录结束：回到登录界面、进主场景失败；Player 已经是 null）。**没进到游戏也调**：
        /// 登录成功时数据已经交给游戏层的服务了，之后没 Begin 就回登录界面（登录途中在 SDK 里切了账号）也要清掉。
        /// 游戏层的服务在这里清掉这个玩家的数据（GameplayServices 在 [GameInit] 里登记）。订阅者一个一个调，抛异常只打错误日志（和 Began 一样）。主线程。
        /// - 调的时候连接还开着（GameFlow.EndLogin 先 End 再断开）：订阅者里发的请求马上随着断开作废，不要在这里发请求。
        /// - 没有 Begin 也可能连着调两次（例：进主场景途中切了账号回登录一次，接着进主场景失败又一次）：订阅者要能重复调。
        /// </summary>
        public static event Action Ended;

        /// <param name="player">服务器回的玩家数据（进入游戏事件里带的）。</param>
        /// <param name="viaSdk">这次是用登录 SDK 登录的（退出登录时 SDK 也要登出）。</param>
        public static void Begin(PlayerInfo player, bool viaSdk = false)
        {
            if (player == null) throw new ArgumentNullException(nameof(player));
            ViaSdk = viaSdk;
            _current.Value = player;
            GameLog.Info($"[Session] Player entered the game: {player}{(viaSdk ? " (via the login SDK)" : "")}.");
            Raise(Began, nameof(Began));
        }

        /// <summary>
        /// 结束（GameFlow.EndLogin：回到登录界面、进主场景失败）：之后 Player 是 null，直到下一次 Begin；
        /// 然后调 Ended（游戏层的服务清掉这个玩家的数据：成长数值回到 null）。没进到游戏也调 Ended（见它的说明）。
        /// internal：只清数据、不断开连接的话，已经收到、还排着的结果下一帧又会把上一个玩家的数据写回去，
        /// 所以只能经 GameFlow.EndLogin 调（它接着断开连接，会话代数变了，排着的结果作废）。
        /// </summary>
        internal static void End()
        {
            var player = Player;
            if (player != null)
            {
                GameLog.Info($"[Session] Player left the game: {player}.");
                ViaSdk = false;
                _current.Value = null;
            }
            Raise(Ended, nameof(Ended));
        }

        static void Raise(Action handlers, string name)
        {
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action)handler)();
                }
                catch (Exception e)
                {
                    GameLog.Error($"[Session] A handler of PlayerSession.{name} threw ({handler.Method.DeclaringType?.Name}.{handler.Method.Name}): {e}");
                }
            }
        }

        static ObservableValue<PlayerInfo> NewCurrent() => new ObservableValue<PlayerInfo>(null, "PlayerSession.Current");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _current = NewCurrent(); // 上一次 Play 留下的绑定一起扔掉
            ViaSdk = false;
            Began = null;
            Ended = null;
        }
    }
}
