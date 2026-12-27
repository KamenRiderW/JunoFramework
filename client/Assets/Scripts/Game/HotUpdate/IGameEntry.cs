using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 热更代码的入口要实现的接口：热更程序集里只能有一个类实现它，框架加载完热更代码后调它的 StartAsync。
    /// 现在实现它的是 JunoFramework.Game.Hot 的 GameEntry，要有无参构造函数。
    /// CodeLoader 加载完热更代码、调完 [GameInit] 以后建它、调 StartAsync，之后 Bootstrap 进第一个场景。
    /// 这时 Services（资源、场景、界面）已经就绪；入口负责建框架的服务（连接、登录、SDK、广告）、发布 GameServices（游戏层的服务在发布时建，GameServices.WhenReady）、把表格挂到场景切换上。
    /// </summary>
    public interface IGameEntry
    {
        UniTask StartAsync(CancellationToken ct);
    }
}
