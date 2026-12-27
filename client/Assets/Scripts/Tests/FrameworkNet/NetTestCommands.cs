using Cysharp.Threading.Tasks;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Login;
using JunoFramework.Game.Net;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// Net 测试用的开发指令和时间同步判定。
    /// 从 <see cref="SmokeTest"/> 挪到这里（3b-B）；框架测试程序集不再引用 Login/Net 实现类型，
    /// 只有编进可选 Net 测试程序集（game-net + full profile）的构建里有它。
    /// 起 <see cref="DevCommandAsync"/> 的参数是契约 <see cref="IProtocolConnection"/>（工厂和游戏层都只看契约）；
    /// 开发指令只有真的 GameConnection 有，这里转回它（测试-only）。
    /// </summary>
    public static class NetTestCommands
    {
        /// <summary>
        /// 服务器为了时间推的全量（到了换天这类切换时刻、开发指令拨了业务时间）：什么时候都可能来
        /// （真的过北京时间 0 点、签到那组或别的客户端拨了时间），数"同步了几次"的测试不数它。
        /// </summary>
        public static bool IsTimeSync(FullSyncReason reason) =>
            reason == FullSyncReason.TimeSwitch || reason == FullSyncReason.DevTime;

        /// <summary>发一条开发指令（游戏服务器开发模式下才有），等回复（没连着会先连上），最多 15 秒；失败或没回复时打一条 FAIL。</summary>
        public static async UniTask<(bool Ok, string Message)> DevCommandAsync(string tag, IProtocolConnection connection,
            string name, params string[] args)
        {
            if (!(connection is GameConnection gameConnection))
            {
                const string notSupported = "the connection does not support dev commands";
                Debug.LogError($"{tag} FAIL: dev command '{name} {string.Join(" ", args)}' failed: {notSupported}");
                return (false, notSupported);
            }
            bool done = false, ok = false;
            string message = null;
            gameConnection.DevServerCommand(name, (o, m) =>
            {
                done = true;
                ok = o;
                message = m;
            }, args);
            await SmokeTest.WaitFor(() => done, 15f);
            if (!ok) Debug.LogError($"{tag} FAIL: dev command '{name} {string.Join(" ", args)}' failed: {message ?? "no reply"}");
            return (ok, message);
        }
    }
}
