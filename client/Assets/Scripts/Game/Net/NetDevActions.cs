#if UNITY_EDITOR || DEVELOPMENT_BUILD
// Editor 里所有模块都在（没有产品构建的模块宏）；game-net 关闭的 Player 产品（例如 offline-windows development）
// 不编译这个文件：它在网络模块自己的程序集里。C-lite：动作登记在 Contracts 的 DevActionRegistry 上，
// 对话框由 Dev 安装的 IDevActionDialog 提供（不引用 JunoFramework.Dev 程序集）。
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Dev;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 开发者面板 Network 组的按钮：看连接状态，主动连、关，模拟断线和回复丢失，让服务器踢掉自己、卡住、删掉会话。
    /// 看连接状态、主动连 / 关、模拟断线和回复丢失（客户端这边），
    /// 让服务器踢掉自己、卡住一阵、删掉会话（服务器的开发指令，开发模式的服务器才认）。Net: Status 没连着时不连、也不问服务器
    /// （Net: Close 之后要先 Net: Connect 才看得到服务器的信息）。
    /// </summary>
    public static class NetDevActions
    {
        public const string StatusAction = "Net: Status";
        public const string ConnectAction = "Net: Connect";
        public const string DropAction = "Net: Drop";
        public const string IgnoreReplyAction = "Net: Ignore Reply";
        public const string KickAction = "Net: Server Kick";
        public const string StallAction = "Net: Server Stall 25s";
        public const string ExpireAction = "Net: Server Expire";
        public const string CloseAction = "Net: Close";

        static readonly string[] OkButton = { "OK" };

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            var group = DevGroups.Network;
            DevActionRegistry.RegisterAction(group, StatusAction, "Connection state and the server's info.", onClick: null, dialog: ShowStatusAsync);
            DevActionRegistry.RegisterAction(group, ConnectAction, "Connect now (sending connects anyway).", () => With(c => c.Connect()));
            DevActionRegistry.RegisterAction(group, DropAction, "Drop the connection without closing (reconnects).", () => With(c => c.DevDropConnection()));
            DevActionRegistry.RegisterAction(group, IgnoreReplyAction, "Ignore the next reply (timeout and resend).", () => With(c => c.DevIgnoreNextReply()));
            DevActionRegistry.RegisterAction(group, KickAction, "The server kicks this client.", () => With(c => c.DevServerCommand("kick", Report)));
            DevActionRegistry.RegisterAction(group, StallAction, "The server ignores this client for 25 s.", () => With(c => c.DevServerCommand("stall", Report, "25")));
            DevActionRegistry.RegisterAction(group, ExpireAction, "The server deletes this session.", () => With(c => c.DevServerCommand("expire", Report)));
            DevActionRegistry.RegisterAction(group, CloseAction, "Close on purpose and drop the session (no reconnect).", () => With(c => c.Close()));
        }

        static void With(System.Action<GameConnection> action)
        {
            if (GameServices.Net is GameConnection connection) action(connection);
            else GameLog.Info("[Net] This run has no connection (start from the Boot scene with the online entry).");
        }

        static void Report(bool ok, string message) => GameLog.Info($"[Net] Dev command: {(ok ? "ok" : "failed")} — {message}");

        static async UniTask ShowStatusAsync(IDevActionDialog dialog)
        {
            if (!(GameServices.Net is GameConnection connection))
            {
                await dialog.ShowPanelDialogAsync(StatusAction, "This run has no connection (start from the Boot scene with the online entry).", OkButton);
                return;
            }
            string server = "(not connected, not asked)";
            if (connection.State == ConnectionState.Connected)
            {
                var done = new UniTaskCompletionSource<string>();
                connection.DevServerCommand("info", (ok, message) => done.TrySetResult(ok ? message : "failed: " + message));
                var (answered, answer) = await UniTask.WhenAny(done.Task, UniTask.Delay(3000, true));
                server = answered ? answer : "(no answer within 3 s)";
            }
            await dialog.ShowPanelDialogAsync(StatusAction, connection.DevDescribe() + "\nserver: " + server, OkButton);
        }
    }
}
#endif
