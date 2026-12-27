using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 网络模块的入口：启动时把工厂注册到 Contracts 的 NetProvider，热更入口 GameEntry 经它创建连接。
    /// 工厂在 [GameInit] Install 时注册；游戏关掉网络模块时 GameEntry 拿到 null（这次运行不联网），
    /// Game.Hot 不需要引用这个程序集。建的连接由常驻的 GameConnectionRunner 每帧推进。
    /// </summary>
    internal static class NetServiceFactory
    {
        [GameInit(GameInitStage.Install)]
        static void Install() => NetProvider.SetFactory(Create);

        static IProtocolConnection Create(EventBus events)
        {
            var connection = new GameConnection(ConnectionSettings.FromSystemSettings(SystemSettings.Current), events);
            GameConnectionRunner.Create(connection);
            return connection;
        }
    }
}
