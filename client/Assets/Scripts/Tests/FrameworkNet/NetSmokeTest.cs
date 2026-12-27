using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Google.Protobuf;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;
using JunoFramework.Game.Net;
using JunoFramework.Game.Net.Transport;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;
using JunoFramework.Protocol.Player;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Net 组：要开着游戏服务器，测连接、请求和回复、心跳、断线重连和重发、被踢、会话过期。
    /// **要先开着本机的游戏服务器**（开发模式；Editor 里进 Play 会自动启动，包要用菜单
    /// JunoFramework/服务器/启动游戏服务器，安卓要 adb reverse tcp:59339）。每一例自己建 GameConnection（自己的事件总线、短的时限，日志打成这个测试自己的），
    /// 不碰游戏里的 GameServices.Net。用例：协议本身（编号、打包拆包）；玩家数据按模块分发（PlayerDataFeed，不连服务器）；第一次连接、请求和回复；心跳；100 条按顺序回来；200 KB 的大消息；
    /// 断线后恢复会话、排着的请求接着发；回复丢了（请求超时）重连后同一个编号重发、服务器回原来的结果、只收到一次；服务器卡住 → 心跳超时 → 重连；
    /// 断线太久放弃（GaveUp，会话和请求留着）→ Connect 接着试；被踢；会话过期；版本太旧；版本比服务器新（当成服务器维护，登录按维护失败）；连不上；自己关；
    /// 登录服务：连接结束时登录按什么失败（纯函数）；登录结果、断线恢复的全量同步已经收到、还没分发时会话结束（作废、数据不交出去，自己一帧一帧推进连接）。
    /// 传输层：拆包的边界（截断、过长的 varint、坏的消息体、空的消息体、多字节的请求编号）；假服务器（握手以后什么都不回）上的关闭超时和 Dispose，
    /// 收发循环都退出；整组跑完以后收发循环的个数回到开始时（WebGL 走浏览器的 WebSocket，假服务器那 3 项不测）。
    /// 结果看 [NetSmokeTest] 日志。预期的额外日志：没有（故意制造的断线、失败都打成这个测试自己的日志）。WebGL 54 项，Editor、Windows、安卓上 57 项（服务器没开时非 WebGL 只有前 21 项 + 1 项 FAIL，WebGL 只有前 20 项 + 1 项 FAIL）。
    /// </summary>
    public class NetSmokeTest : MonoBehaviour
    {
        const string Tag = "[NetSmokeTest]";
        const string NoServerUrl = "ws://127.0.0.1:59340/ws"; // 没有服务器在听的端口

        /// <summary>单独跑这一组：命令行参数 -runNetSmokeTest（安卓 am start ... -e unity "-runNetSmokeTest"）、WebGL 网址参数 ?runNetSmokeTest。整套冒烟测试里也有它。</summary>
        public const string RunArgument = "-runNetSmokeTest";

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            if (!SmokeTestRunner.HasArgument(RunArgument)) return;
            Debug.Log($"{Tag} {RunArgument} given, running this group only.");
            new GameObject(nameof(NetSmokeTest)).AddComponent<NetSmokeTest>();
        }

        const string LoginAccount = PublicTestAccounts.Net;
        const string LoginPassword = PublicTestAccounts.NetPassword;

        readonly List<GameConnection> _connections = new List<GameConnection>();
        GameConnection _manual; // 这条连接由用例自己一帧一帧推进（测"结果已经收到、还没分发"）
        readonly List<IDisposable> _subscriptions = new List<IDisposable>();

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
                int loopsBefore = WebSocketFactory.DevRunningLoops;
                await DelayGuards();
                RegistryLazy();
                ProtocolBasics();
                LoginFailureReasons();
                PlayerDataDispatch();
                ConnectionSettingsGate();
                if (!await ServerReachable()) return;
#if !UNITY_WEBGL || UNITY_EDITOR
                await TransportCloseTimeout();
#endif
                await ConnectAndRequest();
                await GameConnectionSettingsGate();
                await OrderAndLargeMessage();
                await DropAndResume();
                await LostReplyIsResent();
                await StallTimesOutAndReconnects();
                await GiveUpThenRetry();
                await Kicked();
                await SessionExpired();
                await NeedUpdate();
                await NewerThanServer();
                await ConnectFailed();
                await ClosedByClient();
                await LoginResultsOfAnEndedSession();
                await LoopsExit(loopsBefore);
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                foreach (var subscription in _subscriptions) subscription.Dispose();
                foreach (var connection in _connections) connection.Dispose();
                Destroy(gameObject);
            }
        }

        // ---- 用例 ----

        static void ProtocolBasics()
        {
            Debug.Log($"{Tag} -- ProtocolBasics");
            var registry = ProtocolFiles.Registry;
            Check(registry.TryGetId(typeof(Heartbeat), out uint heartbeat) && heartbeat == 1 && registry.TryGetId(typeof(DevCommand), out uint dev) && dev == 900,
                $"message ids are read from the .proto options ({registry.Count} messages, protocol {ProtocolFiles.Version})");
            var command = new DevCommand { Name = "echo", Args = { "a", "b" } };
            bool decoded = Envelope.TryDecode(registry, Envelope.Encode(registry, 42, command), out uint id, out uint requestId, out IMessage body, out _);
            Check(decoded && id == 900 && requestId == 42 && command.Equals(body), "encode / decode keeps the message id, request id and content");
            bool bad = Envelope.TryDecode(registry, new byte[] { 0xE7, 0x07, 0x00 }, out _, out _, out _, out string error);
            Check(!bad && error.Contains("999"), $"unknown message ids are rejected without exceptions ({error})");

            // 拆包的边界（开头两个 varint 自己读，消息体用 Span）
            var plain = new DevCommand { Name = "echo" };
            bool far = Envelope.TryDecode(registry, Envelope.Encode(registry, 300000, plain), out uint farId, out uint farRequest, out IMessage farBody, out _);
            Check(far && farId == 900 && farRequest == 300000 && plain.Equals(farBody), "multi-byte request ids (300000) survive encode / decode");
            bool cut = Envelope.TryDecode(registry, new byte[] { 0x84 }, out _, out _, out _, out string cutError);
            Check(!cut && cutError.Contains("ended unexpectedly"), $"a cut-off header is rejected ({cutError})");
            bool tooLong = Envelope.TryDecode(registry, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 }, out _, out _, out _, out string longError);
            Check(!tooLong && longError.Contains("malformed varint"), $"a varint longer than 10 bytes is rejected ({longError})");
            // DevCommand（900）、请求 1，字段 1（字符串）说有 5 个字节、只有 1 个
            bool badBody = Envelope.TryDecode(registry, new byte[] { 0x84, 0x07, 0x01, 0x0A, 0x05, 0x61 }, out uint badId, out _, out _, out string bodyError);
            Check(!badBody && badId == 900 && bodyError.StartsWith("bad data for message id 900"), $"a cut-off message body is rejected with its message id ({bodyError})");
            bool empty = Envelope.TryDecode(registry, new byte[] { 0x01, 0x00 }, out uint emptyId, out uint emptyRequest, out IMessage emptyBody, out _);
            Check(empty && emptyId == 1 && emptyRequest == 0 && emptyBody is Heartbeat emptyHeartbeat && emptyHeartbeat.ClientTimeMs == 0, "a header with an empty body decodes to an empty message");
        }

        /// <summary>
        /// 协议注册表的懒初始化：背衬字段必须是 Lazy&lt;MessageRegistry&gt;（ExecutionAndPublication），
        /// 多个线程同时访问拿到同一个只读实例。WebGL 单线程，只测重复访问同一引用（少 1 项）。
        /// 前面若已有代码碰过 Registry，这里验证的仍是并发访问同一引用；背衬类型由第一条断言单独锁死。
        /// </summary>
        static void RegistryLazy()
        {
            Debug.Log($"{Tag} -- RegistryLazy");
            var field = typeof(ProtocolFiles).GetField("_registry", BindingFlags.NonPublic | BindingFlags.Static);
            Check(field != null && field.FieldType == typeof(Lazy<MessageRegistry>),
                $"_registry is Lazy<MessageRegistry> (actual: {(field == null ? "missing" : field.FieldType.Name)})");

#if UNITY_WEBGL && !UNITY_EDITOR
            Check(ReferenceEquals(ProtocolFiles.Registry, ProtocolFiles.Registry) && ProtocolFiles.Registry.Count > 0,
                "repeated access returns the same non-empty registry");
#else
            const int threadCount = 8;
            var results = new MessageRegistry[threadCount];
            using (var barrier = new Barrier(threadCount + 1))
            {
                var threads = new Thread[threadCount];
                for (int i = 0; i < threadCount; i++)
                {
                    int index = i;
                    threads[i] = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        results[index] = ProtocolFiles.Registry;
                    });
                    threads[i].IsBackground = true;
                    threads[i].Start();
                }
                barrier.SignalAndWait();
                foreach (var thread in threads) thread.Join();
            }
            bool same = true;
            foreach (var result in results) same &= ReferenceEquals(result, results[0]) && result != null && result.Count > 0;
            Check(same, $"{threadCount} threads accessing Registry together get the same instance");
#endif
        }

        /// <summary>连接结束时登录按什么失败（NetLoginService.ReasonFor）。1 项。</summary>
        static void LoginFailureReasons()
        {
            Debug.Log($"{Tag} -- LoginFailureReasons");
            LoginFailureReason For(ConnectionEndReason reason, ConnectionKickReason kick = ConnectionKickReason.Unspecified) =>
                NetLoginService.ReasonFor(new ConnectionEndedEvent(reason, kick, null));
            Check(For(ConnectionEndReason.NeedUpdate) == LoginFailureReason.NeedUpdate
                  && For(ConnectionEndReason.Kicked, ConnectionKickReason.ServerMaintenance) == LoginFailureReason.ServerMaintenance
                  && For(ConnectionEndReason.Kicked, ConnectionKickReason.LoggedInElsewhere) == LoginFailureReason.NetworkError
                  && For(ConnectionEndReason.ClosedByClient) == LoginFailureReason.NetworkError && For(ConnectionEndReason.SessionExpired) == LoginFailureReason.NetworkError
                  && For(ConnectionEndReason.ConnectFailed) == LoginFailureReason.NetworkError && NetLoginService.ReasonFor(null) == LoginFailureReason.NetworkError,
                "a login ended by the connection fails as NeedUpdate or ServerMaintenance when the connection says so, otherwise as NetworkError");
        }

        /// <summary>
        /// 玩家数据按模块分发（PlayerDataFeed）。不连服务器，用 DevPublish 交数据；拿框架里现成的带编号的消息（DevCommand、DevCommandReply、Heartbeat）
        /// 当"模块"的数据，日志打成这个测试自己的。8 项。
        /// </summary>
        static void PlayerDataDispatch()
        {
            Debug.Log($"{Tag} -- PlayerDataDispatch");
            var lines = new List<string>();
            PlayerDataFeed Feed(bool report) => new PlayerDataFeed(report, (type, message) =>
            {
                lines.Add($"{type}: {message}");
                Debug.Log($"{Tag} (feed log, {type}) {message}");
            });
            int Errors() => lines.Count(l => l.StartsWith("Error"));

            // ① 各模块拿到按编号解析好的自己那份，AfterAll 在所有模块都交完以后
            var feed = Feed(true);
            var order = new List<string>();
            DevCommand command = null;
            DevCommandReply reply = null;
            PlayerDataContext seen = null;
            using (feed.Subscribe<DevCommand>((part, context) =>
                   {
                       command = part;
                       seen = context;
                       order.Add("command");
                       context.AfterAll(() => order.Add("after command"));
                   }))
            using (feed.Subscribe<DevCommandReply>((part, _) =>
                   {
                       reply = part;
                       order.Add("reply");
                   }))
                feed.DevPublish(Data(new DevCommand { Name = "a", Args = { "x" } }, new DevCommandReply { Ok = true, Message = "b" }), PlayerDataSource.Sync);
            Check(command?.Name == "a" && command.Args.Count == 1 && reply?.Message == "b" && seen?.PlayerId == 42 && seen.Source == PlayerDataSource.Sync
                  && string.Join(",", order) == "command,reply,after command" && Errors() == 0,
                $"each module gets its own part parsed by msg_id, with the player id and the source; AfterAll runs after every module ({string.Join(", ", order)})");

            // ② 这次没带的交 null
            bool called = false;
            var missing = new DevCommand();
            var quiet = Feed(false);
            using (quiet.Subscribe<DevCommand>((part, _) =>
                   {
                       called = true;
                       missing = part;
                   }))
                quiet.DevPublish(Data(), PlayerDataSource.Login);
            Check(called && missing == null && Errors() == 0, "a module whose part is not in the player data gets null (back to its defaults)");

            // ③ 两边对不上：打开报告的各打一条错误，别的模块照样拿到；没打开的不报
            DevCommand claimed = null;
            var reporting = Feed(true);
            using (reporting.Subscribe<DevCommand>((part, _) => claimed = part))
            using (reporting.Subscribe<Heartbeat>((_, _) => { }))
                reporting.DevPublish(Data(new DevCommand { Name = "c" }, new DevCommandReply { Message = "nobody" }), PlayerDataSource.Login);
            int reported = Errors();
            bool named = lines.Exists(l => l.StartsWith("Error") && l.Contains("DevCommandReply") && l.Contains("no module receives it"))
                         && lines.Exists(l => l.StartsWith("Error") && l.Contains("Heartbeat") && l.Contains("has no"));
            lines.Clear();
            var silent = Feed(false);
            using (silent.Subscribe<Heartbeat>((_, _) => { }))
                silent.DevPublish(Data(new DevCommandReply()), PlayerDataSource.Login);
            Check(reported == 2 && named && claimed?.Name == "c" && Errors() == 0,
                $"with reporting on, a part nobody receives and a received part that is missing are each logged as an error (naming the message) while the other modules still get theirs; with it off nothing is reported ({reported} errors)");

            // ④ 一种数据一个接收者；没有编号的消息不能登记
            var strict = Feed(false);
            bool twice = false, noId = false, again = false;
            using (strict.Subscribe<DevCommand>((_, _) => { }))
            {
                try
                {
                    strict.Subscribe<DevCommand>((_, _) => { });
                }
                catch (InvalidOperationException)
                {
                    twice = true;
                }
            }
            try
            {
                strict.Subscribe<PlayerData>((_, _) => { });
            }
            catch (ArgumentException)
            {
                noId = true;
            }
            using (strict.Subscribe<DevCommand>((_, _) => { })) again = true;
            Check(twice && noId && again, "a part has one receiver: subscribing the same message twice throws (fine again after the first is disposed); a message without msg_id cannot be subscribed");

            // ⑤ 一个模块抛异常，后面的照样拿到
            lines.Clear();
            DevCommandReply after = null;
            var throwing = Feed(false);
            using (throwing.Subscribe<DevCommand>((_, _) => throw new InvalidOperationException("test: this module throws")))
            using (throwing.Subscribe<DevCommandReply>((part, _) => after = part))
                throwing.DevPublish(Data(new DevCommand(), new DevCommandReply { Message = "still" }), PlayerDataSource.Login);
            Check(after?.Message == "still" && Errors() == 1 && lines.Exists(l => l.StartsWith("Error") && l.Contains("handler threw")),
                "a module that throws is logged as an error and the next modules still get their parts");

            // ⑥ 取消登记马上生效（交数据的途中也是），交数据的途中新登记的这一次不收
            var changing = Feed(false);
            int first = 0, late = 0, removed = 0;
            IDisposable lateSubscription = null, victim = null;
            var firstSubscription = changing.Subscribe<DevCommand>((_, _) =>
            {
                first++;
                lateSubscription ??= changing.Subscribe<Heartbeat>((_, _) => late++);
                victim?.Dispose();
            });
            victim = changing.Subscribe<DevCommandReply>((_, _) => removed++);
            changing.DevPublish(Data(), PlayerDataSource.Login);
            int lateInFirst = late;
            firstSubscription.Dispose();
            changing.DevPublish(Data(), PlayerDataSource.Login);
            lateSubscription?.Dispose();
            Check(first == 1 && lateInFirst == 0 && late == 1 && removed == 0,
                $"a disposed module stops receiving at once (even during a hand-out); one subscribed during a hand-out starts with the next one (first {first}, late {lateInFirst}/{late}, removed {removed})");

            // ⑦ AfterAll 的动作里再登记的接着跑；交完以后再登记抛异常（不会悄悄不执行）
            var chained = Feed(false);
            var steps = new List<string>();
            PlayerDataContext kept = null;
            using (chained.Subscribe<DevCommand>((_, context) =>
                   {
                       kept = context;
                       context.AfterAll(() =>
                       {
                           steps.Add("first");
                           context.AfterAll(() => steps.Add("added inside"));
                       });
                   }))
            using (chained.Subscribe<DevCommandReply>((_, context) => context.AfterAll(() => steps.Add("second"))))
                chained.DevPublish(Data(), PlayerDataSource.Login);
            bool lateThrows = false;
            try
            {
                kept?.AfterAll(() => steps.Add("too late"));
            }
            catch (InvalidOperationException)
            {
                lateThrows = true;
            }
            Check(string.Join(",", steps) == "first,second,added inside" && lateThrows,
                $"an AfterAll added inside another AfterAll still runs (last); AfterAll on a kept context after the hand-out throws instead of never running ({string.Join(", ", steps)})");

            // ⑧ 交过数据以后才登记（服务建晚了）：打开报告的打一条错误，这一次的那份错过了；交数据之前登记的不报
            lines.Clear();
            var timely = Feed(true);
            var early = timely.Subscribe<DevCommand>((_, _) => { });
            int beforeHandOut = Errors();
            timely.DevPublish(Data(new DevCommand()), PlayerDataSource.Login);
            var tardy = timely.Subscribe<DevCommandReply>((_, _) => { });
            bool lateLogged = lines.Exists(l => l.StartsWith("Error") && l.Contains("DevCommandReply") && l.Contains("after player data was already handed out"));
            early.Dispose();
            tardy.Dispose();
            Check(beforeHandOut == 0 && lateLogged && Errors() == 1,
                $"subscribing after player data was handed out is logged as an error when reporting is on (that login's part was missed); subscribing before is fine ({Errors()} errors)");
        }

        static PlayerData Data(params IMessage[] parts)
        {
            var data = new PlayerData { PlayerId = 42, Account = "feed_test", Name = "feed_test" };
            foreach (var part in parts) PlayerDataParts.Put(data, part);
            return data;
        }

        /// <summary>
        /// 运行时兜底：等待的秒数不可用（0、负数、NaN、±∞）或大到 TimeSpan 装不下时只等一帧，
        /// 不会永远不往下走，也不会让 TimeSpan.FromSeconds 抛异常。不连服务器，2 项。
        /// </summary>
        static async UniTask DelayGuards()
        {
            Debug.Log($"{Tag} -- DelayGuards");
            float[] bad = { 0f, -1f, float.NaN, float.PositiveInfinity, float.NegativeInfinity };
            int oneFrame = 0;
            for (int i = 0; i < bad.Length; i++)
            {
                var next = JunoFramework.Game.Async.Delay.DelayOrNextFrame(bad[i]);
                int winner = await UniTask.WhenAny(next, UniTask.Delay(500, true));
                if (winner == 0) oneFrame++;
            }
            Check(oneFrame == bad.Length,
                $"an unusable delay (0, negative, NaN, ±infinity) waits one frame instead of throwing or waiting forever ({oneFrame}/{bad.Length})");

            var huge = JunoFramework.Game.Async.Delay.DelayOrNextFrame(float.MaxValue);
            int hugeWinner = await UniTask.WhenAny(huge, UniTask.Delay(500, true));
            Check(hugeWinner == 0,
                $"a delay too large for TimeSpan also waits one frame instead of throwing or waiting forever ({hugeWinner})");
        }

        /// <summary>
        /// 运行时第二道门只换掉致命值（时限 / 间隔不是有限正数、重连间隔里有坏项），其余原样保留；
        /// 出包前的完整检查是 SystemSettingsCheck。不连服务器，1 项。
        /// </summary>
        static void ConnectionSettingsGate()
        {
            Debug.Log($"{Tag} -- ConnectionSettingsGate");
            var problems = new List<string>();
            var gate = ConnectionSettings.Sanitized(new ConnectionSettings
            {
                ServerUrl = "ws://example/ws",
                ConnectTimeoutSeconds = 0f,
                HeartbeatIntervalSeconds = float.NaN,
                HeartbeatTimeoutSeconds = float.NegativeInfinity,
                RequestTimeoutSeconds = float.PositiveInfinity,
                GiveUpSeconds = -2f,
                ResumeCheckSeconds = float.NaN,
                ReconnectDelays = new[] { -1f, float.NaN, float.PositiveInfinity, 2f },
            }, problems.Add);
            var defaults = new ConnectionSettings();
            bool fields = gate.ConnectTimeoutSeconds == defaults.ConnectTimeoutSeconds
                          && gate.HeartbeatIntervalSeconds == defaults.HeartbeatIntervalSeconds
                          && gate.HeartbeatTimeoutSeconds == defaults.HeartbeatTimeoutSeconds
                          && gate.RequestTimeoutSeconds == defaults.RequestTimeoutSeconds
                          && gate.GiveUpSeconds == defaults.GiveUpSeconds
                          && gate.ResumeCheckSeconds == defaults.ResumeCheckSeconds;
            var keep = ConnectionSettings.Sanitized(new ConnectionSettings { ServerUrl = "ws://keep/ws", ConnectTimeoutSeconds = 7f, ReconnectDelays = new[] { 3f } });
            bool kept = keep.ConnectTimeoutSeconds == 7f && keep.ReconnectDelays.SequenceEqual(new[] { 3f }) && keep.ServerUrl == "ws://keep/ws";
            var nullProblems = new List<string>();
            var nullDelays = ConnectionSettings.Sanitized(new ConnectionSettings { ReconnectDelays = null }, nullProblems.Add);
            var emptyProblems = new List<string>();
            var emptyDelays = ConnectionSettings.Sanitized(new ConnectionSettings { ReconnectDelays = new float[0] }, emptyProblems.Add);
            bool nullReported = nullDelays.ReconnectDelays.SequenceEqual(defaults.ReconnectDelays)
                                && nullProblems.Exists(p => p.Contains("ReconnectDelays is null"));
            bool emptyIsLegal = emptyDelays.ReconnectDelays.SequenceEqual(defaults.ReconnectDelays) && emptyProblems.Count == 0;
            var replacedFields = new[]
            {
                nameof(ConnectionSettings.ConnectTimeoutSeconds),
                nameof(ConnectionSettings.HeartbeatIntervalSeconds),
                nameof(ConnectionSettings.HeartbeatTimeoutSeconds),
                nameof(ConnectionSettings.RequestTimeoutSeconds),
                nameof(ConnectionSettings.GiveUpSeconds),
                nameof(ConnectionSettings.ResumeCheckSeconds),
            };
            bool delays = gate.ReconnectDelays.SequenceEqual(new[] { 2f }) && nullReported && emptyIsLegal;
            bool reported = replacedFields.All(field => problems.Exists(p => p.Contains(field)))
                            && problems.Exists(p => p.Contains("ReconnectDelays"));
            Check(fields && kept && delays && reported,
                $"the runtime gate replaces only unusable timeouts / intervals and reconnect delays, keeps usable values, and reports each replacement " +
                $"(fields {fields}, kept {kept}, delays {delays}, null {nullReported}, empty {emptyIsLegal}, reported {reported}: {string.Join("; ", problems)})");
        }

        async UniTask<bool> ServerReachable()
        {
            Debug.Log($"{Tag} -- ServerReachable");
            var (connection, log) = Create();
            connection.DevServerCommand("echo", null, "ping");
            bool connected = await SmokeTest.WaitFor(() => connection.State == ConnectionState.Connected || log.Ended.Count > 0, 10);
            bool ok = connected && connection.State == ConnectionState.Connected;
            Check(ok, $"the game server at {connection.Url} answers the handshake{(ok ? "" : $" — start it first (JunoFramework/服务器/启动游戏服务器; on Android also adb reverse tcp:59339). Last error: {connection.LastError}")}");
            connection.Close();
            if (!ok) Debug.Log($"{Tag} DONE (stopped: no server)");
            return ok;
        }

        async UniTask ConnectAndRequest()
        {
            Debug.Log($"{Tag} -- ConnectAndRequest");
            var (connection, log) = Create();
            Check(connection.State == ConnectionState.Disconnected && !connection.HasSession, "a new connection does not connect by itself");
            string reply = null;
            uint replyId = 0;
            uint id = connection.DevServerCommand("echo", (ok, message) => reply = message, "hello");
            Check(connection.State == ConnectionState.Connecting && connection.PendingCount == 1, "sending a request starts connecting; the request waits");
            await SmokeTest.WaitUntil(Tag, () => reply != null, 5f);
            Check(reply == "hello" && connection.State == ConnectionState.Connected && connection.HasSession && connection.PendingCount == 0,
                $"connects, says Hello, sends the waiting request and gets the reply (\"{reply}\", request {id})");
            Check(log.States.SequenceEqual(new[] { "Disconnected -> Connecting", "Connecting -> Connected" }), $"state events: {string.Join(", ", log.States)}");
            _subscriptions.Add(connection.On<DevCommandReply>((r, requestId) => replyId = requestId));
            uint second = connection.DevServerCommand("echo", null, "x");
            await SmokeTest.WaitUntil(Tag, () => replyId == second, 3f);
            Check(replyId == second && second == id + 1, $"request ids go up by one and replies carry them ({id}, {second})");
            await UniTask.Delay(1200, true);
            Check(connection.LastRoundTripMs >= 0 && connection.State == ConnectionState.Connected, $"heartbeats go back and forth (last round trip {connection.LastRoundTripMs:F1} ms)");
            connection.Close();
        }

        /// <summary>
        /// 直接 new 出来的坏设置也会在 GameConnection 构造时换成可用的（日志里逐条报出来），连接照常能连、能断线恢复。要服务器，1 项。
        /// </summary>
        async UniTask GameConnectionSettingsGate()
        {
            Debug.Log($"{Tag} -- GameConnectionSettingsGate");
            var (connection, log) = Create(s =>
            {
                s.ConnectTimeoutSeconds = 0f;
                s.HeartbeatIntervalSeconds = float.NaN;
                s.HeartbeatTimeoutSeconds = -5f;
                s.RequestTimeoutSeconds = float.PositiveInfinity;
                s.GiveUpSeconds = -1f;
                s.ResumeCheckSeconds = float.NaN;
                s.ReconnectDelays = new[] { float.NaN, float.PositiveInfinity, -1f };
            });
            await Echo(connection, "first");
            var replacedFields = new[]
            {
                nameof(ConnectionSettings.ConnectTimeoutSeconds),
                nameof(ConnectionSettings.HeartbeatIntervalSeconds),
                nameof(ConnectionSettings.HeartbeatTimeoutSeconds),
                nameof(ConnectionSettings.RequestTimeoutSeconds),
                nameof(ConnectionSettings.GiveUpSeconds),
                nameof(ConnectionSettings.ResumeCheckSeconds),
            };
            bool reported = replacedFields.All(field => log.Lines.Any(l => l.Contains("Unusable connection setting") && l.Contains(field)))
                            && log.Lines.Any(l => l.Contains("Unusable connection setting") && l.Contains("ReconnectDelays"));
            log.States.Clear();
            connection.DevDropConnection();
            string reply = null;
            connection.DevServerCommand("echo", (ok, message) => reply = message, "after drop");
            bool resumed = await SmokeTest.WaitFor(() => reply != null, 6);
            Check(reported && resumed && reply == "after drop" && connection.State == ConnectionState.Connected && log.Ended.Count == 0,
                $"settings built by hand are gated at connection time: bad timeouts and reconnect delays are reported and replaced, and the connection still works " +
                $"(reported {reported}, {reply ?? "no reply"}, states: {string.Join(", ", log.States)})");
        }

        async UniTask OrderAndLargeMessage()
        {
            Debug.Log($"{Tag} -- OrderAndLargeMessage");
            var (connection, _) = Create();
            var replies = new List<string>();
            for (int i = 0; i < 100; i++) connection.DevServerCommand("echo", (ok, message) => replies.Add(message), i.ToString());
            await SmokeTest.WaitUntil(Tag, () => replies.Count == 100, 10f);
            Check(replies.Count == 100 && replies.Select(int.Parse).SequenceEqual(Enumerable.Range(0, 100)), $"100 requests sent at once come back in order ({replies.Count})");
            string large = new string('x', 200_000);
            string echoed = null;
            connection.DevServerCommand("echo", (ok, message) => echoed = message, large);
            await SmokeTest.WaitUntil(Tag, () => echoed != null, 10f);
            Check(echoed == large, $"a 200 KB request and reply go through ({echoed?.Length ?? 0} chars back)");
            connection.Close();
        }

        async UniTask DropAndResume()
        {
            Debug.Log($"{Tag} -- DropAndResume");
            var (connection, log) = Create();
            await Echo(connection, "first");
            log.States.Clear();
            connection.DevDropConnection();
            string reply = null;
            connection.DevServerCommand("echo", (ok, message) => reply = message, "after drop");
            Check(connection.State == ConnectionState.Reconnecting && connection.HasSession, "a dropped connection reconnects with the session token");
            await SmokeTest.WaitUntil(Tag, () => reply != null, 5f);
            Check(reply == "after drop" && connection.State == ConnectionState.Connected && log.Ended.Count == 0,
                $"the session is resumed and the request sent while reconnecting is answered (states: {string.Join(", ", log.States)})");
            connection.Close();
        }

        async UniTask LostReplyIsResent()
        {
            Debug.Log($"{Tag} -- LostReplyIsResent");
            var (connection, log) = Create();
            await Echo(connection, "first");
            int replies = 0;
            string reply = null;
            uint id = 0;
            _subscriptions.Add(connection.On<DevCommandReply>((r, requestId) =>
            {
                if (requestId != id) return;
                replies++;
                reply = r.Message;
            }));
            connection.DevIgnoreNextReply();
            id = connection.DevServerCommand("echo", null, "only once");
            await SmokeTest.WaitUntil(Tag, () => replies > 0, 10f);
            await UniTask.Delay(300, true);
            Check(replies == 1 && reply == "only once" && log.States.Contains("Connected -> Reconnecting") && log.Ended.Count == 0,
                $"a lost reply times out, the connection is re-established and the same request id is resent; the server answers it once from its cache ({replies} reply)");
            Check(log.Lines.Any(l => l.Contains($"request {id}") && l.Contains("got no reply")), "the request timeout is what triggered the reconnect");
            connection.Close();
        }

        async UniTask StallTimesOutAndReconnects()
        {
            Debug.Log($"{Tag} -- StallTimesOutAndReconnects");
            var (connection, log) = Create(s => s.ConnectTimeoutSeconds = 1.5f);
            await Echo(connection, "first");
            bool stalled = false;
            connection.DevServerCommand("stall", (ok, message) => stalled = ok, "3");
            await SmokeTest.WaitUntil(Tag, () => stalled, 3f);
            await SmokeTest.WaitUntil(Tag, () => log.States.Contains("Connected -> Reconnecting"), 5f);
            Check(log.Lines.Any(l => l.Contains("nothing from the server")), "a silent server is noticed by the heartbeat timeout");
            string reply = null;
            connection.DevServerCommand("echo", (ok, message) => reply = message, "after stall");
            await SmokeTest.WaitUntil(Tag, () => reply != null, 12f);
            Check(reply == "after stall" && connection.State == ConnectionState.Connected && log.Ended.Count == 0,
                $"after the server answers again the session is resumed and the waiting request is answered (states: {string.Join(", ", log.States)})");
            connection.Close();
        }

        async UniTask GiveUpThenRetry()
        {
            Debug.Log($"{Tag} -- GiveUpThenRetry");
            var (connection, log) = Create(s =>
            {
                s.ConnectTimeoutSeconds = 1f;
                s.GiveUpSeconds = 2f;
            });
            await Echo(connection, "first");
            bool stalled = false;
            connection.DevServerCommand("stall", (ok, message) => stalled = ok, "6");
            await SmokeTest.WaitUntil(Tag, () => stalled, 3f);
            string reply = null;
            connection.DevServerCommand("echo", (ok, message) => reply = message, "kept");
            await SmokeTest.WaitUntil(Tag, () => log.Ended.Count > 0, 10f);
            Check(log.Ended.FirstOrDefault()?.Reason == ConnectionEndReason.GaveUp && connection.State == ConnectionState.Disconnected
                                                                                  && connection.HasSession && connection.PendingCount >= 1 && reply == null,
                $"reconnecting gives up after GiveUpSeconds, keeping the session and the waiting request ({log.Ended.FirstOrDefault()}, pending {connection.PendingCount})");
            await UniTask.Delay(4500, true); // 等服务器不卡了
            connection.Connect();
            await SmokeTest.WaitUntil(Tag, () => reply != null, 8f);
            Check(reply == "kept" && connection.State == ConnectionState.Connected, "Connect after giving up resumes the session and the kept request is answered");
            connection.Close();
        }

        async UniTask Kicked()
        {
            Debug.Log($"{Tag} -- Kicked");
            var (connection, log) = Create();
            await Echo(connection, "first");
            connection.DevServerCommand("kick", null);
            await SmokeTest.WaitUntil(Tag, () => log.Ended.Count > 0, 5f);
            var ended = log.Ended.FirstOrDefault();
            Check(ended?.Reason == ConnectionEndReason.Kicked && ended.KickReason == ConnectionKickReason.ByDeveloper && connection.State == ConnectionState.Disconnected && !connection.HasSession,
                $"a kick ends the connection without reconnecting ({ended})");
            await UniTask.Delay(500, true);
            Check(connection.State == ConnectionState.Disconnected && log.Ended.Count == 1, "it stays disconnected after a kick");
        }

        async UniTask SessionExpired()
        {
            Debug.Log($"{Tag} -- SessionExpired");
            var (connection, log) = Create();
            await Echo(connection, "first");
            connection.DevServerCommand("expire", null);
            await SmokeTest.WaitUntil(Tag, () => log.Ended.Count > 0, 6f);
            var ended = log.Ended.FirstOrDefault();
            Check(ended?.Reason == ConnectionEndReason.SessionExpired && !connection.HasSession && log.States.Contains("Connected -> Reconnecting"),
                $"when the server no longer has the session, resuming ends the connection as expired ({ended})");
        }

        async UniTask NeedUpdate()
        {
            Debug.Log($"{Tag} -- NeedUpdate");
            var (connection, log) = Create(protocolVersion: 0);
            RequestError error = null;
            uint id = connection.DevServerCommand("echo", null, "x");
            _subscriptions.Add(connection.On<RequestError>((e, requestId) =>
            {
                if (requestId == id) error = e;
            }));
            await SmokeTest.WaitUntil(Tag, () => log.Ended.Count > 0, 6f);
            Check(log.Ended.FirstOrDefault()?.Reason == ConnectionEndReason.NeedUpdate, $"a client with an old protocol version is told to update ({log.Ended.FirstOrDefault()})");
            Check(error?.Code == RequestErrorCode.ConnectionLost, $"its waiting request fails with CONNECTION_LOST ({error?.Code})");
        }

        async UniTask NewerThanServer()
        {
            Debug.Log($"{Tag} -- NewerThanServer");
            var (connection, log) = Create(protocolVersion: ProtocolFiles.Version + 1);
            var login = new NetLoginService(connection, log.Bus, 5f);
            LoginFailedEvent failed = null;
            _subscriptions.Add(log.Bus.Subscribe<LoginFailedEvent>(e => failed = e));
            login.Login("net-smoke-newer", "pw");
            await SmokeTest.WaitUntil(Tag, () => failed != null, 6f);
            var ended = log.Ended.FirstOrDefault();
            Check(ended?.Reason == ConnectionEndReason.Kicked && ended.KickReason == ConnectionKickReason.ServerMaintenance && !connection.HasSession
                  && failed?.Reason == LoginFailureReason.ServerMaintenance,
                $"a client newer than the server is told the server is under maintenance, and its login fails as ServerMaintenance ({ended}; {failed})");
        }

        async UniTask ConnectFailed()
        {
            Debug.Log($"{Tag} -- ConnectFailed");
            var (connection, log) = Create(s =>
            {
                s.ServerUrl = NoServerUrl;
                s.GiveUpSeconds = 1.5f;
            });
            string failure = null;
            connection.DevServerCommand("echo", (ok, message) => failure = ok ? null : message, "x");
            await SmokeTest.WaitUntil(Tag, () => log.Ended.Count > 0, 10f);
            Check(log.Ended.FirstOrDefault()?.Reason == ConnectionEndReason.ConnectFailed && connection.State == ConnectionState.Disconnected,
                $"a server that cannot be reached ends as ConnectFailed after GiveUpSeconds ({log.Ended.FirstOrDefault()})");
            Check(failure != null && failure.StartsWith("ConnectionLost"), $"the waiting request fails ({failure})");
            Check(log.Lines.Count(l => l.Contains("Connecting to") && l.Contains("failed:")) == 1, "a repeating connect error is logged once, not on every retry");
        }

        async UniTask ClosedByClient()
        {
            Debug.Log($"{Tag} -- ClosedByClient");
            var (connection, log) = Create();
            await Echo(connection, "first");
            connection.Close();
            Check(log.Ended.FirstOrDefault()?.Reason == ConnectionEndReason.ClosedByClient && connection.State == ConnectionState.Disconnected && !connection.HasSession,
                "Close ends the connection and forgets the session");
            string reply = null;
            connection.DevServerCommand("echo", (ok, message) => reply = message, "new session");
            await SmokeTest.WaitUntil(Tag, () => reply != null, 5f);
            Check(reply == "new session" && connection.HasSession, "sending again after Close starts a new session");
            connection.Close();
        }

        /// <summary>
        /// 登录服务：结果已经收到、还没分发时这一次会话结束了。用测试专用的账号，前后用开发指令删掉。2 项：
        /// ① 登录回复排着的时候还算登录中（再登录被拒）；同一帧 Close：登录成功作废、改报一个失败（连不上），数据不交给游戏层的服务；
        /// ② 断线恢复的全量同步排着的时候 Close：同步的事件不分发、数据不交出去（打一行 [Login]"dropped"）。
        /// </summary>
        async UniTask LoginResultsOfAnEndedSession()
        {
            Debug.Log($"{Tag} -- LoginResultsOfAnEndedSession");
            var (connection, log) = Create();
            var feed = new PlayerDataFeed();
            int fed = 0, synced = 0;
            _subscriptions.Add(feed.Subscribe<DevCommand>((_, context) =>
            {
                if (!NetTestCommands.IsTimeSync(context.SyncReason)) fed++; // 到点、拨时间推的全量不数
            })); // 随便登记一种：每次交数据都会调（没带就是 null），数交了几次
            var login = new NetLoginService(connection, log.Bus, 10f, feed);
            var entered = new List<EnterGameEvent>();
            var failed = new List<LoginFailedEvent>();
            _subscriptions.Add(log.Bus.Subscribe<EnterGameEvent>(e => entered.Add(e)));
            _subscriptions.Add(log.Bus.Subscribe<LoginFailedEvent>(e => failed.Add(e)));
            _subscriptions.Add(log.Bus.Subscribe<PlayerSyncedEvent>(e =>
            {
                if (!NetTestCommands.IsTimeSync(e.Reason)) synced++;
            }));
            await SendDevCommand(connection, "delete-account", LoginAccount);

            // ① 登录成功排着时会话结束
            bool queued = false, loggingInWhileQueued = false, refusedWhileQueued = false;
            _manual = connection;
            try
            {
                login.Login(LoginAccount, LoginPassword);
                float deadline = Time.realtimeSinceStartup + 10f;
                while (!queued && Time.realtimeSinceStartup < deadline)
                {
                    connection.Tick();
                    queued = log.Bus.PendingPostCount > 0; // 回复到了、结果排进了队列（下一帧才分发）
                    if (!queued) await UniTask.Yield();
                }
                loggingInWhileQueued = login.IsLoggingIn;
                refusedWhileQueued = !login.Login(LoginAccount, LoginPassword);
                connection.Close(); // 同一帧里回到登录界面
            }
            finally
            {
                _manual = null;
            }
            await UniTask.DelayFrame(3);
            Check(queued && loggingInWhileQueued && refusedWhileQueued && entered.Count == 0 && failed.Count == 1 && failed[0].Reason == LoginFailureReason.NetworkError
                  && fed == 0 && !login.IsLoggingIn,
                "a login result received but not yet dispatched still counts as logging in (another login is refused); when the session ends in that frame " +
                $"the success is dropped and reported as a failure ({(failed.Count > 0 ? failed[0].Reason.ToString() : "none")}), its data is not handed out");

            // ② 断线恢复的全量同步排着时会话结束
            login.Login(LoginAccount, LoginPassword);
            await SmokeTest.WaitUntil(Tag, () => entered.Count == 1, 10f);
            int fedBefore = fed, dropped = 0;
            bool syncQueued = false;
            Application.LogCallback onLog = (message, _, _) =>
            {
                if (message.Contains("arrived for a session that has ended; dropped") && !message.Contains("(TimeSwitch)") && !message.Contains("(DevTime)")) dropped++;
            };
            Application.logMessageReceived += onLog;
            _manual = connection;
            try
            {
                connection.DevDropConnection();
                float deadline = Time.realtimeSinceStartup + 10f;
                while (!syncQueued && Time.realtimeSinceStartup < deadline)
                {
                    connection.Tick();
                    syncQueued = log.Bus.PendingPostCount > 0; // 恢复了会话、服务器推的全量同步排进了队列
                    if (!syncQueued) await UniTask.Yield();
                }
                connection.Close();
            }
            finally
            {
                _manual = null;
            }
            await UniTask.DelayFrame(3);
            Application.logMessageReceived -= onLog;
            Check(entered.Count == 1 && syncQueued && dropped == 1 && synced == 0 && fed == fedBefore,
                $"a full sync received after resuming but not yet dispatched when the session ends is dropped: no PlayerSyncedEvent, its data is not handed out (dropped {dropped})");

            await SendDevCommand(connection, "delete-account", LoginAccount);
            connection.Close();
        }

#if !UNITY_WEBGL || UNITY_EDITOR
        /// <summary>
        /// 传输层（DotNetWebSocket：收发不带取消令牌、关闭超时靠连接时登记一次的中断）：假服务器做完 WebSocket 握手以后什么都不回，
        /// 连客户端的关闭帧也不回。Close 以后在关闭超时（2 秒）左右结束、收发循环都退出；开着时 Dispose 马上结束、循环退出。3 项。
        /// </summary>
        async UniTask TransportCloseTimeout()
        {
            Debug.Log($"{Tag} -- TransportCloseTimeout");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(() => SilentServer(listener, 2));
            try
            {
                var socket = WebSocketFactory.Open($"ws://127.0.0.1:{port}/ws");
                await SmokeTest.WaitFor(() => socket.State != WebSocketState.Connecting, 5);
                bool open = socket.State == WebSocketState.Open;
                await SmokeTest.WaitFor(() => WebSocketFactory.DevRunningLoopsOf(socket) == 2, 2);
                var watch = Stopwatch.StartNew();
                socket.Close();
                await SmokeTest.WaitFor(() => socket.State == WebSocketState.Closed, 6);
                double seconds = watch.Elapsed.TotalSeconds;
                await SmokeTest.WaitFor(() => WebSocketFactory.DevRunningLoopsOf(socket) == 0, 3);
                Check(open && socket.State == WebSocketState.Closed && seconds > 1.5 && seconds < 4,
                    $"a server that never answers the close frame: Close ends the connection after the close timeout ({seconds:F1} s; opened {open}, error '{socket.Error}')");
                Check(WebSocketFactory.DevRunningLoopsOf(socket) == 0, $"... and the receive and send loops both exit ({WebSocketFactory.DevRunningLoopsOf(socket)} still running)");
                socket.Dispose();

                var second = WebSocketFactory.Open($"ws://127.0.0.1:{port}/ws");
                await SmokeTest.WaitFor(() => second.State != WebSocketState.Connecting, 5);
                bool secondOpen = second.State == WebSocketState.Open;
                await SmokeTest.WaitFor(() => WebSocketFactory.DevRunningLoopsOf(second) == 2, 2);
                second.Dispose();
                await SmokeTest.WaitFor(() => WebSocketFactory.DevRunningLoopsOf(second) == 0, 2);
                Check(secondOpen && second.State == WebSocketState.Closed && WebSocketFactory.DevRunningLoopsOf(second) == 0,
                    $"Dispose while open ends the connection at once and both loops exit (opened {secondOpen}, {WebSocketFactory.DevRunningLoopsOf(second)} still running)");
            }
            finally
            {
                listener.Stop();
            }
            await UniTask.WhenAny(server.AsUniTask(), UniTask.Delay(1000, true));
        }

        /// <summary>假服务器：接受 clients 个连接，回 WebSocket 握手，之后只读不回（客户端的关闭帧也不回），对方断开时关掉。</summary>
        static void SilentServer(TcpListener listener, int clients)
        {
            try
            {
                for (int n = 0; n < clients; n++)
                {
                    var client = listener.AcceptTcpClient();
                    var stream = client.GetStream();
                    string key = ReadHandshakeKey(stream);
                    string accept;
                    using (var sha1 = SHA1.Create())
                        accept = Convert.ToBase64String(sha1.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
                    stream.Write(response, 0, response.Length);
                    Task.Run(() =>
                    {
                        var buffer = new byte[1024];
                        try
                        {
                            while (stream.Read(buffer, 0, buffer.Length) > 0)
                            {
                            }
                        }
                        catch (Exception)
                        {
                            // 客户端中断了
                        }
                        client.Close();
                    });
                }
            }
            catch (Exception)
            {
                // listener.Stop() 以后 Accept 抛异常：结束
            }
        }

        /// <summary>读完 HTTP 升级请求（到空行），返回 Sec-WebSocket-Key。</summary>
        static string ReadHandshakeKey(NetworkStream stream)
        {
            var text = new StringBuilder();
            var one = new byte[1];
            while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && stream.Read(one, 0, 1) == 1) text.Append((char)one[0]);
            foreach (string line in text.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) return line.Substring("Sec-WebSocket-Key:".Length).Trim();
            return "";
        }
#endif

        /// <summary>整组跑完、这一组建的连接都 Dispose 以后，收发循环的个数回到开始时（断开、被踢、关闭、恢复会话时换掉的旧 socket 都退出了）。1 项。</summary>
        async UniTask LoopsExit(int loopsBefore)
        {
            Debug.Log($"{Tag} -- LoopsExit");
            foreach (var connection in _connections) connection.Dispose();
            await SmokeTest.WaitFor(() => WebSocketFactory.DevRunningLoops <= loopsBefore, 4);
            Check(WebSocketFactory.DevRunningLoops <= loopsBefore,
                $"after every connection of this group is disposed, the socket loops are back to where they were ({WebSocketFactory.DevRunningLoops} running, {loopsBefore} before)");
        }


        /// <summary>发一条开发指令，等它回来。</summary>
        static async UniTask SendDevCommand(GameConnection connection, string name, params string[] args)
        {
            bool replied = false;
            connection.DevServerCommand(name, (_, _) => replied = true, args);
            await SmokeTest.WaitUntil(Tag, () => replied, 10f);
        }

        // ---- 工具 ----

        sealed class Log
        {
            public readonly List<string> States = new List<string>();
            public readonly List<ConnectionEndedEvent> Ended = new List<ConnectionEndedEvent>();
            public readonly List<string> Lines = new List<string>();
            public EventBus Bus;
        }

        (GameConnection, Log) Create(Action<ConnectionSettings> configure = null, uint protocolVersion = ProtocolFiles.Version)
        {
            var settings = new ConnectionSettings
            {
                ServerUrl = ConnectionSettings.ResolveServerUrl(SystemSettings.Current),
                ConnectTimeoutSeconds = 5f,
                HeartbeatIntervalSeconds = 0.5f,
                HeartbeatTimeoutSeconds = 2f,
                RequestTimeoutSeconds = 2f,
                ReconnectDelays = new[] { 0.3f, 0.5f },
                GiveUpSeconds = 15f,
                ResumeCheckSeconds = 1f,
            };
            configure?.Invoke(settings);
            var bus = new EventBus("NetSmokeTest");
            var log = new Log { Bus = bus };
            _subscriptions.Add(bus.Subscribe<ConnectionStateChangedEvent>(e => log.States.Add(e.ToString())));
            _subscriptions.Add(bus.Subscribe<ConnectionEndedEvent>(e => log.Ended.Add(e)));
            var connection = new GameConnection(settings, bus, protocolVersion: protocolVersion, log: (type, message) =>
            {
                log.Lines.Add(message);
                Debug.Log($"{Tag} (connection log, {type}) {message}");
            });
            _connections.Add(connection);
            return (connection, log);
        }

        /// <summary>发一个 echo，等它回来（顺带把连接建好）。</summary>
        static async UniTask Echo(GameConnection connection, string text)
        {
            string reply = null;
            connection.DevServerCommand("echo", (ok, message) => reply = message, text);
            await SmokeTest.WaitUntil(Tag, () => reply != null, 5f);
            if (reply != text) Check(false, $"echo \"{text}\" came back as \"{reply}\" (state {connection.State}, last error {connection.LastError})");
        }

        void Update()
        {
            foreach (var connection in _connections)
                if (connection != _manual) connection.Tick();
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
