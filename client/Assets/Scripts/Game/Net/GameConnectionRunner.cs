using UnityEngine;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 让连接运转的物体：一直在、换场景不销毁，每帧推动连接，回到前台时马上查一次，退出时关掉连接。
    /// GameConnection 的常驻运行器（物体 [GameConnection]，热更代码的入口 GameEntry 建，跨场景）：每帧调 Tick；回到前台、拿回焦点时调 CheckNow；
    /// 退出应用（Editor 里是退出 Play）时正常关掉连接。
    /// </summary>
    sealed class GameConnectionRunner : MonoBehaviour
    {
        GameConnection _connection;

        public static void Create(GameConnection connection)
        {
            var go = new GameObject("[GameConnection]");
            DontDestroyOnLoad(go);
            go.AddComponent<GameConnectionRunner>()._connection = connection;
        }

        void Update() => _connection?.Tick();

        void OnApplicationPause(bool paused)
        {
            if (!paused) _connection?.CheckNow();
        }

        void OnApplicationFocus(bool focus)
        {
            if (focus) _connection?.CheckNow();
        }

        void OnApplicationQuit()
        {
            _connection?.Close();
            _connection?.Dispose();
        }
    }
}
